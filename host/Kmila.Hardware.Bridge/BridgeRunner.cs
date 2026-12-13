using System.Threading.Channels;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Kmila.Shared.Services.VisualRun;

namespace Kmila.Hardware.Bridge;

/// <summary>A bridge run that cannot start or stops with an error; the message says what, where and what to do.</summary>
public sealed class BridgeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>How a bridge run ended, and what it did.</summary>
public sealed record BridgeSummary(TimeSpan Elapsed, ulong Ticks, long WritesSent, long InputEdges, string Ending);

/// <summary>Options of a bridge run.</summary>
public sealed record BridgeOptions
{
    /// <summary>Delay per engine tick in ms (0: as fast as the engine goes). Null: Visual mode's normal speed.</summary>
    public int? TickDelayMs { get; init; }
    /// <summary>How long to wait for the board's answers.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Lines for the person (configuration, logs of a debug board, dropped bytes).</summary>
    public Action<string>? Log { get; init; }
    /// <summary>Each set of pin levels sent to the board (only the pins that changed), after the board took it.</summary>
    public Action<IReadOnlyList<(byte Pin, bool High)>>? Wrote { get; init; }
}

/// <summary>
/// M-Puente: runs a design in Kmila's engine (<see cref="VisualRunCoordinator"/>, consumed as Visual mode uses it)
/// and makes a board its hands and eyes: mapped outputs drive pins, mapped input pins feed ports.
/// </summary>
public sealed class BridgeRunner
{
    private readonly LoadedDesign _design;
    private readonly BoardModel _board;
    private readonly PinMap _map;
    private readonly BridgeOptions _options;
    private readonly List<(PinBinding Binding, byte Pin)> _outputs = [];
    private readonly Dictionary<byte, PinBinding> _inputsByPin = [];

    public BridgeRunner(LoadedDesign design, BoardModel board, PinMap map, BridgeOptions? options = null)
    {
        _design = design;
        _board = board;
        _map = map;
        _options = options ?? new BridgeOptions();
        var problems = map.Validate(board, design.Ports);
        if (problems.Count > 0)
            throw new BridgeException(
                $"the map cannot drive {board.Name} with design '{design.Top}' ({design.Path}):\n  - " + string.Join("\n  - ", problems));
        foreach (var b in map.Bindings)
        {
            byte pin = (byte)board.Pin(b.Pin)!.Number;
            if (b.Dir == BindingDirection.Out)
                _outputs.Add((b, pin));
            else
                _inputsByPin[pin] = b;
        }
    }

    /// <summary>
    /// Runs until <paramref name="ct"/> is cancelled, the design ends, or the board fails. The board's pins go back to
    /// inputs at the end, whatever the ending.
    /// </summary>
    public async Task<BridgeSummary> RunAsync(BoardSession session, CancellationToken ct)
    {
        var log = _options.Log ?? (_ => { });
        var hello = session.Board ?? await session.HelloAsync(_options.Timeout, ct).ConfigureAwait(false);
        if (!string.Equals(hello.BoardId, _board.Id, StringComparison.OrdinalIgnoreCase))
            throw new BridgeException(
                $"the board on this port says it is '{hello.BoardId}', but the map is for '{_board.Id}'. " +
                $"Use a map for '{hello.BoardId}' or connect a {_board.Name}.");
        log($"board: {hello.BoardId}, firmware {hello.Firmware} ({hello.Variant.ToString().ToLowerInvariant()}), protocol v{hello.ProtocolVersion}");

        await session.ResetAsync(_options.Timeout, ct).ConfigureAwait(false);
        foreach (var (b, pin) in _outputs)
        {
            // Logical 0 at start: an active-low LED starts electrically high (off).
            await session.ConfigurePinAsync(pin, PinMode.Output, b.ActiveLow, _options.Timeout, ct).ConfigureAwait(false);
            log($"  {b.Port,-12} → {b.Pin} (output{(b.ActiveLow ? ", active low" : "")})");
        }

        // Inputs are driven by the board: the auto-clock of Visual mode must not toggle them.
        var driven = _inputsByPin.Values.Select(b => PinMap.SplitPort(b.Port).Name).Distinct(StringComparer.OrdinalIgnoreCase);
        using var coordinator = new VisualRunCoordinator(_design.Ir, ringCapacity: 64, userDrivenPorts: driven)
        {
            SourceName = _design.Path,
            CustomTickDelayMs = _options.TickDelayMs,
        };

        long inputEdges = 0;
        void OnInput(InputEvent e)
        {
            if (!_inputsByPin.TryGetValue(e.Pin, out var b))
            {
                log($"board reported pin {e.Pin}, which the map does not use; ignored");
                return;
            }
            Interlocked.Increment(ref inputEdges);
            coordinator.WriteInput(b.Port, e.High ^ b.ActiveLow ? "1" : "0");
        }
        void OnLog(BoardLog l) => log($"[board] {l.Text}");
        void OnDropped(string why) => log($"[serial] {why}");
        session.Input += OnInput;
        session.Log += OnLog;
        session.Dropped += OnDropped;

        foreach (var (pin, b) in _inputsByPin)
        {
            var mode = b.Pull switch { Pull.Up => PinMode.InputPullUp, Pull.Down => PinMode.InputPullDown, _ => PinMode.Input };
            // The board answers a configured input with its current level (an INPUT message), so the design starts
            // with the real value, not a guess.
            await session.ConfigurePinAsync(pin, mode, false, _options.Timeout, ct).ConfigureAwait(false);
            log($"  {b.Port,-12} ← {b.Pin} (input{(b.Pull == Pull.None ? "" : $", pull-{b.Pull.ToString().ToLowerInvariant()}")}{(b.ActiveLow ? ", active low" : "")})");
        }

        var ending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = Channel.CreateBounded<ulong>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        coordinator.OnFrame += tick => frames.Writer.TryWrite(tick);
        coordinator.OnError += message => ending.TrySetException(new BridgeException($"{_design.Path}: the simulation stopped: {message}"));
        coordinator.OnEnded += message => ending.TrySetResult($"the design ended: {message}");
        session.Faulted += fault => ending.TrySetException(fault);

        long writes = 0;
        var last = new Dictionary<byte, bool>();
        foreach (var (b, pin) in _outputs)
            last[pin] = b.ActiveLow;

        async Task PumpOutputsAsync(CancellationToken token)
        {
            var changes = new List<(byte Pin, bool High)>(_outputs.Count);
            await foreach (var _ in frames.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                changes.Clear();
                foreach (var (b, pin) in _outputs)
                {
                    bool high = IsLogicHigh(coordinator.LatestSlicedValue(b.Port)) ^ b.ActiveLow;
                    if (last[pin] != high)
                    {
                        last[pin] = high;
                        changes.Add((pin, high));
                    }
                }
                if (changes.Count > 0)
                {
                    await session.WriteAsync(changes, token).ConfigureAwait(false);
                    writes++;
                    _options.Wrote?.Invoke([.. changes]);
                }
            }
        }

        // The board returns every pin to input after 3 s without a frame (docs/PROTOCOLO.md): a design whose outputs do
        // not change still keeps the session alive, and a host that dies leaves no pin driven.
        async Task KeepAliveAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                await session.PingAsync(_options.Timeout, token).ConfigureAwait(false);
            }
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        // Not linked to ct: when the person stops the run, the pumps must not finish first and turn the stop into an
        // OperationCanceledException; they are cancelled below, once the ending is decided.
        using var stop = new CancellationTokenSource();
        await coordinator.StartAsync().ConfigureAwait(false);
        var pump = Task.WhenAll(
            Task.Run(() => PumpOutputsAsync(stop.Token), CancellationToken.None),
            Task.Run(() => KeepAliveAsync(stop.Token), CancellationToken.None));
        string endingText;
        try
        {
            var cancelled = Task.Delay(Timeout.Infinite, ct);
            var first = await Task.WhenAny(ending.Task, pump, cancelled).ConfigureAwait(false);
            if (first == pump)
                await pump.ConfigureAwait(false); // surfaces the write or keep-alive failure
            endingText = first == cancelled ? "stopped by the user" : await ending.Task.ConfigureAwait(false);
        }
        finally
        {
            coordinator.Stop();
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The pump ends by cancellation once the run is over: expected.
            }
            catch (BoardException ex)
            {
                // Already reported as the run's ending when it caused it; logged here when it came during shutdown.
                log($"while stopping: {ex.Message}");
            }
            session.Input -= OnInput;
            session.Log -= OnLog;
            session.Dropped -= OnDropped;
            if (session.Fault is null)
            {
                try
                {
                    await session.ResetAsync(_options.Timeout, CancellationToken.None).ConfigureAwait(false);
                }
                catch (BoardException ex)
                {
                    // Best effort: the run is over either way; the person is told the pins may still be driven.
                    log($"could not return the pins to inputs: {ex.Message}. Unplug the board or press its reset button.");
                }
            }
        }
        return new BridgeSummary(started.Elapsed, coordinator.CurrentTick, writes, Interlocked.Read(ref inputEdges), endingText);
    }

    /// <summary>A std_logic or bit read as a pin level: '1' and 'H' drive high; '0', 'L', 'U', 'X', 'Z', '-' and '' drive low.</summary>
    public static bool IsLogicHigh(string value) => value is "1" or "H" or "h";
}
