using System.Collections.Concurrent;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Transport;

/// <summary>A failure talking to a board; the message says what, where (the port) and what to do (rule 25).</summary>
public sealed class BoardException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// One conversation with a board over a byte stream (a serial port, or an in-memory stream in tests): handshake,
/// pin configuration, output writes, and the board's spontaneous messages (input edges; logs and stats of the debug
/// variant). Thread-safe for one writer at a time.
/// </summary>
public sealed class BoardSession : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly string _where;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly FrameReader _reader = new();
    private readonly ConcurrentDictionary<byte, TaskCompletionSource<AckStatus>> _pendingAcks = new();
    private readonly CancellationTokenSource _cts = new();
    private TaskCompletionSource<BoardHello>? _pendingHello;
    private TaskCompletionSource? _pendingPong;
    private Task? _readLoop;
    private int _seq;

    /// <summary>Opens a session on <paramref name="stream"/>; <paramref name="where"/> names it in messages (the port).</summary>
    public BoardSession(Stream stream, string where)
    {
        _stream = stream;
        _where = where;
    }

    /// <summary>The board's hello, once <see cref="HelloAsync"/> succeeded.</summary>
    public BoardHello? Board { get; private set; }

    /// <summary>Why the session stopped working (disconnect, a board error on a write); null while healthy.</summary>
    public BoardException? Fault { get; private set; }

    /// <summary>An input pin changed (board clock in µs).</summary>
    public event Action<InputEvent>? Input;
    /// <summary>A debug-variant board logged a line.</summary>
    public event Action<BoardLog>? Log;
    /// <summary>A debug-variant board sent its counters.</summary>
    public event Action<BoardStats>? Stats;
    /// <summary>Bytes that were not a frame (boot banner, noise), with the reason; informative only.</summary>
    public event Action<string>? Dropped;
    /// <summary>The session failed (see <see cref="Fault"/>).</summary>
    public event Action<BoardException>? Faulted;

    /// <summary>
    /// Says hello until the board answers or <paramref name="timeout"/> passes. Retries because opening a serial port
    /// may reboot the board (ESP32 auto-reset): the first hellos fall into its boot banner.
    /// </summary>
    public async Task<BoardHello> HelloAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        StartReader();
        var deadline = DateTime.UtcNow + timeout;
        int attempts = 0;
        while (DateTime.UtcNow < deadline)
        {
            ThrowIfFaulted();
            attempts++;
            var tcs = _pendingHello = new TaskCompletionSource<BoardHello>(TaskCreationOptions.RunContinuationsAsynchronously);
            await SendAsync(Messages.Hello(NextSeq()), ct).ConfigureAwait(false);
            var wait = TimeSpan.FromMilliseconds(Math.Min(400, Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds)));
            if (await Task.WhenAny(tcs.Task, Task.Delay(wait, ct)).ConfigureAwait(false) == tcs.Task)
            {
                var hello = await tcs.Task.ConfigureAwait(false);
                if (hello.ProtocolVersion != Frame.ProtocolVersion)
                    throw new BoardException(
                        $"{_where}: the board speaks protocol v{hello.ProtocolVersion}; this host speaks v{Frame.ProtocolVersion}. " +
                        $"Flash the firmware of this KmilaHardware version (firmware/, `pio run -e esp32dev_debug -t upload`).");
                Board = hello;
                return hello;
            }
        }
        throw new BoardException(
            $"{_where}: no answer to {attempts} hello(s) in {timeout.TotalSeconds:0.#} s. Check that the board has the Kmila " +
            "bridge firmware (firmware/, `pio run -e esp32dev_debug -t upload`), that this is its port, and that no other " +
            "program (serial monitor, Arduino IDE) has it open.");
    }

    /// <summary>Configures a pin and waits for the board's acknowledgement.</summary>
    public Task ConfigurePinAsync(byte pin, PinMode mode, bool initialHigh, TimeSpan timeout, CancellationToken ct = default) =>
        CommandAsync(Messages.ConfigPin(NextSeq(), pin, mode, initialHigh), timeout,
            $"configure pin {pin} as {mode}", ct);

    /// <summary>Returns every pin to input and waits for the acknowledgement.</summary>
    public Task ResetAsync(TimeSpan timeout, CancellationToken ct = default) =>
        CommandAsync(Messages.Reset(NextSeq()), timeout, "reset the pins", ct);

    /// <summary>Sets output levels. The board answers only on error; that error faults the session.</summary>
    public Task WriteAsync(IReadOnlyList<(byte Pin, bool High)> levels, CancellationToken ct = default)
    {
        ThrowIfFaulted();
        return levels.Count == 0 ? Task.CompletedTask : SendAsync(Messages.Write(NextSeq(), levels), ct);
    }

    /// <summary>Round trip to the board; the time it took.</summary>
    public async Task<TimeSpan> PingAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        StartReader();
        var tcs = _pendingPong = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = System.Diagnostics.Stopwatch.StartNew();
        await SendAsync(Messages.Ping(NextSeq()), ct).ConfigureAwait(false);
        if (await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false) != tcs.Task)
        {
            ThrowIfFaulted();
            throw new BoardException($"{_where}: no PONG in {timeout.TotalMilliseconds:0} ms.");
        }
        return started.Elapsed;
    }

    private async Task CommandAsync(Frame order, TimeSpan timeout, string what, CancellationToken ct)
    {
        StartReader();
        ThrowIfFaulted();
        var tcs = new TaskCompletionSource<AckStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingAcks[order.Seq] = tcs;
        try
        {
            await SendAsync(order, ct).ConfigureAwait(false);
            if (await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false) != tcs.Task)
            {
                ThrowIfFaulted();
                throw new BoardException($"{_where}: the board did not acknowledge «{what}» in {timeout.TotalMilliseconds:0} ms.");
            }
            var status = await tcs.Task.ConfigureAwait(false);
            if (status != AckStatus.Ok)
                throw new BoardException($"{_where}: the board refused to {what}: {Messages.Describe(status)}.");
        }
        finally
        {
            _pendingAcks.TryRemove(order.Seq, out _);
        }
    }

    private async Task SendAsync(Frame frame, CancellationToken ct)
    {
        var bytes = frame.Encode();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            throw Fail(new BoardException($"{_where}: could not send {frame.Type} to the board ({ex.Message}). Was it unplugged?", ex));
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void StartReader() => _readLoop ??= Task.Run(ReadLoopAsync);

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[512];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                int n = await _stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    Fail(new BoardException($"{_where}: the connection closed (board unplugged or reset)."));
                    return;
                }
                var (frames, dropped) = _reader.Feed(buffer.AsSpan(0, n));
                foreach (var reason in dropped)
                    Dropped?.Invoke(reason);
                foreach (var frame in frames)
                    Dispatch(frame);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Disposing the session cancels the read: not a failure.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            if (!_cts.IsCancellationRequested)
                Fail(new BoardException($"{_where}: reading from the board failed ({ex.Message}). Was it unplugged?", ex));
        }
    }

    private void Dispatch(Frame frame)
    {
        try
        {
            switch (frame.Type)
            {
                case MessageType.HelloReply:
                    _pendingHello?.TrySetResult(Messages.ParseHelloReply(frame));
                    break;
                case MessageType.Ack:
                    var (seq, status) = Messages.ParseAck(frame);
                    if (_pendingAcks.TryGetValue(seq, out var tcs))
                        tcs.TrySetResult(status);
                    else if (status != AckStatus.Ok)
                        Fail(new BoardException($"{_where}: the board rejected order #{seq}: {Messages.Describe(status)}."));
                    break;
                case MessageType.Input:
                    Input?.Invoke(Messages.ParseInput(frame));
                    break;
                case MessageType.Log:
                    Log?.Invoke(Messages.ParseLog(frame));
                    break;
                case MessageType.Stats:
                    Stats?.Invoke(Messages.ParseStats(frame));
                    break;
                case MessageType.Pong:
                    _pendingPong?.TrySetResult();
                    break;
                default:
                    Dropped?.Invoke($"unexpected message {frame.Type} (0x{(byte)frame.Type:x2}) from the board; ignored");
                    break;
            }
        }
        catch (FormatException ex)
        {
            // A malformed message from the board is reported and skipped: one bad frame must not end the session.
            Dropped?.Invoke(ex.Message);
        }
    }

    private BoardException Fail(BoardException fault)
    {
        if (Fault is null)
        {
            Fault = fault;
            _pendingHello?.TrySetException(fault);
            _pendingPong?.TrySetException(fault);
            foreach (var pending in _pendingAcks.Values)
                pending.TrySetException(fault);
            Faulted?.Invoke(fault);
        }
        return Fault;
    }

    private void ThrowIfFaulted()
    {
        if (Fault is { } f)
            throw f;
    }

    private byte NextSeq() => (byte)Interlocked.Increment(ref _seq);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_readLoop is not null)
        {
            try
            {
                await _readLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A serial read that ignores cancellation ends when the stream closes below.
            }
        }
        await _stream.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
