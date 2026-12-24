using System.Collections.Concurrent;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Transport;

/// <summary>A failure talking to a board; the message says what, where (the port) and what to do (rule 25).</summary>
public sealed class BoardException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>What kind of failure this is, for whoever decides what comes next (ask again, or connect again).</summary>
    public BoardFailure Kind { get; internal set; }
}

/// <summary>What kind of failure a <see cref="BoardException"/> is; its message says the rest (what, where, what to do).</summary>
public enum BoardFailure
{
    /// <summary>Anything else: an address that leads nowhere, a busy board, a firmware without what was asked, a key…</summary>
    Other,
    /// <summary>The order went out and no answer came in time (the board busy, or the answer lost on the link): asking
    /// again may work.</summary>
    NoAnswer,
    /// <summary>The board answered and refused the order (an ACK with a status): asking the same again gets the same.</summary>
    Refused,
    /// <summary>The session stopped working (the link closed, the board restarted, a frame altered on the way): every
    /// later order fails the same way until the board is connected again.</summary>
    SessionEnded,
}

/// <summary>What carries a session's bytes: a serial port (USB) or a TCP connection over Wi-Fi (revision 2).</summary>
public enum BoardLinkKind
{
    Serial,
    Tcp,
}

/// <summary>The outcome of <see cref="BoardSession.NegotiateBaudAsync"/>: the rate the link runs at, and why if it is not the one asked.</summary>
public sealed record BaudOutcome(int Baud, bool Negotiated, string? Reason);

/// <summary>
/// One conversation with a board over a byte stream (a serial port, a TCP connection, or an in-memory stream in tests):
/// handshake, pin configuration, output writes, the board clock and displays (revision 1), Wi-Fi settings, pairing,
/// AUTH and signed frames, and the baud rate (revision 2), and the board's spontaneous messages (input edges, clock
/// announcements; logs, stats and display traces of the debug variant). Sends are serialized, so several tasks may
/// send at once; each frame is encoded inside that lock, so a signed session's counters follow the order on the wire.
/// </summary>
public sealed partial class BoardSession : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly string _where;
    private readonly BoardLinkKind _link;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    // When this PC last wrote to the board (Stopwatch ticks; 0 = never): a NO_SESSION answer says whether the silence
    // before it was long enough for the board to end the session, or the board restarted.
    private long _lastSentAt;
    private readonly FrameReader _reader = new();
    // Orders waiting for their answer (an ACK, or a reply that carries the order's seq), by seq.
    private readonly ConcurrentDictionary<byte, TaskCompletionSource<Frame>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile IFrameGuard _guard = PlainFrames.Instance;
    private (byte Seq, TaskCompletionSource<BoardHello> Reply)? _pendingHello;
    private TaskCompletionSource? _pendingPong;
    private PendingAuth? _pendingAuth;
    private Task? _readLoop;
    private int _seq;

    private sealed record PendingAuth(byte Seq, byte[] BoardTag, byte[] SessionKey);

    /// <summary>
    /// Opens a session on <paramref name="stream"/>; <paramref name="where"/> names it in messages (the port, or the
    /// board's name and address), and <paramref name="link"/> says what carries it.
    /// </summary>
    public BoardSession(Stream stream, string where, BoardLinkKind link = BoardLinkKind.Serial)
    {
        _stream = stream;
        _where = where;
        _link = link;
    }

    /// <summary>Over Wi-Fi after AUTH: the frames this host signed and the board's frames it checked; null otherwise.</summary>
    public (uint Sent, uint Received)? Signing => _guard is SignedFrames s ? (s.Sent, s.Received) : null;

    /// <summary>The board's hello, once <see cref="HelloAsync"/> succeeded.</summary>
    public BoardHello? Board { get; private set; }

    /// <summary>Something the session could not do as asked but went on without (informative; rule 25: never silent).</summary>
    public event Action<string>? Notice;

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
    /// <summary>The board clock announced its counters (revision 1).</summary>
    public event Action<ClockReport>? Clock;
    /// <summary>A debug-variant board read a display's pads back (revision 1).</summary>
    public event Action<DisplayTrace>? DisplayTrace;

    /// <summary>
    /// Says hello until the board answers or <paramref name="timeout"/> passes. Over USB it retries because opening a
    /// serial port may reboot the board (ESP32 auto-reset): the first hellos fall into its boot banner. Only the answer to
    /// the latest hello counts: over Wi-Fi each hello brings a new challenge, and AUTH must answer the last one.
    /// </summary>
    public async Task<BoardHello> HelloAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        StartReader();
        var deadline = DateTime.UtcNow + timeout;
        int attempts = 0;
        // TCP neither loses nor garbles bytes: one hello waits the whole time instead of chasing late answers.
        double perAttemptMs = _link == BoardLinkKind.Tcp ? timeout.TotalMilliseconds : 400;
        while (DateTime.UtcNow < deadline)
        {
            ThrowIfFaulted();
            attempts++;
            var tcs = new TaskCompletionSource<BoardHello>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hello = Messages.Hello(NextSeq());
            _pendingHello = (hello.Seq, tcs);
            await SendAsync(hello, ct).ConfigureAwait(false);
            var wait = TimeSpan.FromMilliseconds(Math.Min(perAttemptMs, Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds)));
            if (await Task.WhenAny(tcs.Task, Task.Delay(wait, ct)).ConfigureAwait(false) == tcs.Task)
            {
                var reply = await tcs.Task.ConfigureAwait(false);
                if (reply.ProtocolVersion != Frame.ProtocolVersion)
                    throw new BoardException(
                        $"{_where}: the board speaks protocol v{reply.ProtocolVersion}; this host speaks v{Frame.ProtocolVersion}. " +
                        $"Flash the firmware of this KmilaHardware version (firmware/, `pio run -e esp32dev_debug -t upload`).");
                Board = reply;
                return reply;
            }
        }
        throw new BoardException(_link == BoardLinkKind.Tcp
            ? $"{_where}: the connection opened but the board did not answer HELLO in {timeout.TotalSeconds:0.#} s. Is it a " +
              "Kmila board with firmware 0.3.0 or later? Check it over USB: kmila-board wifi status --port …"
            : $"{_where}: no answer to {attempts} hello(s) in {timeout.TotalSeconds:0.#} s. Check that the board has the Kmila " +
              "bridge firmware (firmware/, `pio run -e esp32dev_debug -t upload`), that this is its port, and that no other " +
              "program (serial monitor, Arduino IDE) has it open.");
    }

    /// <summary>Fails, saying who holds the board, when <paramref name="hello"/> says another link or PC has the session.</summary>
    internal static void ThrowIfBusy(BoardHello hello, string where)
    {
        if (!hello.LinkState.HasFlag(BoardLinkState.Busy))
            return;
        bool wifi = hello.LinkState.HasFlag(BoardLinkState.OwnerOverWifi);
        var limit = wifi ? WifiTimeout : UsbTimeout;
        throw new BoardException($"{where}: the board is busy: {(wifi ? "a PC over Wi-Fi" : "a PC over USB")} has its session. End that run; " +
                                 $"if that PC went silent, the board frees itself {limit.TotalSeconds:0} s after its last frame.");
    }

    /// <summary>
    /// Over Wi-Fi (revision 2): proves this PC holds <paramref name="key"/> (paired over USB), checks the board's own
    /// proof, and from the board's AUTH_OK on signs and checks every frame. Needs the hello's challenge.
    /// </summary>
    public async Task AuthenticateAsync(byte[] key, TimeSpan timeout, CancellationToken ct = default)
    {
        var hello = Board ?? throw new InvalidOperationException("AuthenticateAsync before HelloAsync.");
        if (key.Length != Messages.PairingKeyBytes)
            throw new ArgumentException($"a pairing key has {Messages.PairingKeyBytes} bytes; got {key.Length}.", nameof(key));
        ThrowIfBusy(hello, _where);
        if (hello.Nonce is not { } boardNonce)
            throw new BoardException($"{_where}: the board did not ask this link for AUTH; its firmware {hello.Firmware} does not follow " +
                                     "revision 2 (only a TCP link of a board with firmware 0.3.0 or later does). Over Wi-Fi, flash this " +
                                     "KmilaHardware version's firmware over USB.");
        var hostNonce = LinkAuth.NewNonce();
        var order = Messages.Auth(NextSeq(), hostNonce, LinkAuth.HostTag(key, boardNonce, hostNonce));
        _pendingAuth = new PendingAuth(order.Seq, LinkAuth.BoardTag(key, boardNonce, hostNonce), LinkAuth.SessionKey(key, boardNonce, hostNonce));
        try
        {
            await RequestAsync(order, timeout, "authenticate this PC", ct).ConfigureAwait(false);
        }
        finally
        {
            _pendingAuth = null;
        }
    }

    /// <summary>
    /// Over USB (revision 2; D-HW21): asks the board for <paramref name="baud"/>, switches this side with
    /// <paramref name="switchPort"/> and checks the new rate with a PING, sent up to <see cref="BaudPings"/> times within the
    /// board's 1 s trial. If none gets a PONG (or the port refuses the rate), both sides go back to
    /// <see cref="SerialLink.DefaultBaud"/> (the board by itself after 1 s without a valid frame) and the outcome says why.
    /// Throws only if the board answers at neither rate.
    /// </summary>
    public async Task<BaudOutcome> NegotiateBaudAsync(int baud, Action<int> switchPort, TimeSpan timeout, CancellationToken ct = default)
    {
        var hello = Board ?? throw new InvalidOperationException("NegotiateBaudAsync before HelloAsync.");
        if (!hello.Capabilities.Has(BoardFeatures.BaudSwitch))
            return new BaudOutcome(SerialLink.DefaultBaud, false, $"the board's firmware {hello.Firmware} cannot switch its baud rate (0.3.0 or later can)");
        if (baud > hello.MaxBaud)
            return new BaudOutcome(SerialLink.DefaultBaud, false, $"the board goes up to {hello.MaxBaud} baud, not {baud}");
        await CommandAsync(Messages.SetBaud(NextSeq(), (uint)baud), timeout, $"switch to {baud} baud", ct).ConfigureAwait(false);
        string? reason = Switch(baud, switchPort) ?? await PingUntilAsync(BaudPingWait * BaudPings, ct).ConfigureAwait(false);
        if (reason is null)
            return new BaudOutcome(baud, true, null);
        // The board goes back by itself after 1 s without a valid frame at the new rate; if one of the PINGs reached it and
        // only the PONGs were lost, it stays there until the session ends for silence: the PINGs at the default rate go on
        // until `timeout`, and the first one it reads back at its default answers.
        await Task.Delay(TimeSpan.FromMilliseconds(1200), ct).ConfigureAwait(false);
        string? back = Switch(SerialLink.DefaultBaud, switchPort) ?? await PingUntilAsync(timeout, ct).ConfigureAwait(false);
        if (back is not null)
            throw Fail(new BoardException($"{_where}: after switching to {baud} baud the board answered neither at {baud} ({reason}) " +
                                          $"nor back at {SerialLink.DefaultBaud} ({back}). Unplug it or press its reset button, and run again."));
        return new BaudOutcome(SerialLink.DefaultBaud, false, $"{reason} at {baud} baud; back to {SerialLink.DefaultBaud}");
    }

    /// <summary>PINGs that check a new baud rate, <see cref="BaudPingWait"/> apart: a PONG lost on the way back (the DevKit's
    /// CP2102 at 921 600 baud drops the board's bytes now and then) does not undo a rate that works.</summary>
    public const int BaudPings = 3;

    public static readonly TimeSpan BaudPingWait = TimeSpan.FromMilliseconds(400);

    // Switches this side of the link (no frame goes out halfway); null, or why the port refused the rate.
    private string? Switch(int baud, Action<int> switchPort)
    {
        _writeLock.Wait();
        try
        {
            switchPort(baud);
            return null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            return $"this computer's serial port refused {baud} baud ({ex.Message})";
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // A PING every BaudPingWait until one gets its PONG (null) or `span` passes (why not: the last PING's failure).
    private async Task<string?> PingUntilAsync(TimeSpan span, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int pings = 1; ; pings++)
        {
            try
            {
                await PingAsync(BaudPingWait, ct).ConfigureAwait(false);
                return null;
            }
            catch (BoardException ex) when (Fault is null)
            {
                if (watch.Elapsed + BaudPingWait > span)
                    return $"{ex.Message.TrimEnd('.')} ({pings} PINGs in {watch.Elapsed.TotalMilliseconds:0} ms).";
            }
        }
    }

    /// <summary>Wi-Fi networks the board sees (revision 2, USB only): the strongest first, as many as fit in one frame.</summary>
    public async Task<WifiScanResult> ScanWifiAsync(TimeSpan timeout, CancellationToken ct = default) =>
        Messages.ParseWifiScanReply(await RequestAsync(Messages.WifiScan(NextSeq()), timeout, "scan Wi-Fi networks", ct).ConfigureAwait(false));

    /// <summary>The board's Wi-Fi: mode, state, address, last failure and paired PCs (revision 2, USB only).</summary>
    public async Task<WifiStatusReport> WifiStatusAsync(TimeSpan timeout, CancellationToken ct = default) =>
        Messages.ParseWifiStatusReply(await RequestAsync(Messages.WifiStatus(NextSeq()), timeout, "report its Wi-Fi", ct).ConfigureAwait(false));

    /// <summary>Saves Wi-Fi settings in the board and applies them (revision 2, USB only). Checked here first.</summary>
    public Task ConfigureWifiAsync(WifiSettings settings, TimeSpan timeout, CancellationToken ct = default) =>
        CommandAsync(Messages.WifiConfig(NextSeq(), settings), timeout, $"use the Wi-Fi settings {settings}", ct);

    /// <summary>Erases the board's Wi-Fi settings (revision 2, USB only); the paired PCs stay.</summary>
    public Task ForgetWifiAsync(TimeSpan timeout, CancellationToken ct = default) =>
        CommandAsync(Messages.WifiForget(NextSeq()), timeout, "forget its Wi-Fi settings", ct);

    /// <summary>Gives the board a PC's key under <paramref name="name"/> (revision 2, USB only).</summary>
    public Task PairAsync(string name, byte[] key, TimeSpan timeout, CancellationToken ct = default) =>
        CommandAsync(Messages.Pair(NextSeq(), name, key), timeout, $"pair the PC «{name}»", ct);

    /// <summary>Forgets the PC <paramref name="name"/>, or every PC with null (revision 2, USB only).</summary>
    public Task UnpairAsync(string? name, TimeSpan timeout, CancellationToken ct = default) =>
        CommandAsync(Messages.Unpair(NextSeq(), name), timeout, name is null ? "forget every paired PC" : $"forget the PC «{name}»", ct);

    /// <summary>Tests only (debug variant, USB): the board leaves its network for <paramref name="milliseconds"/>.</summary>
    public Task DropWifiAsync(uint milliseconds, TimeSpan timeout, CancellationToken ct = default) =>
        CommandAsync(Messages.WifiDrop(NextSeq(), milliseconds), timeout, $"leave its network for {milliseconds} ms", ct);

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

    /// <summary>Bytes of frames sent in one write by <see cref="WriteBatchAsync"/> (the board's serial buffer holds 1 KiB).</summary>
    public const int MaxBatchBytes = 512;

    /// <summary>
    /// Over Wi-Fi, the least time between two sends of a stream of states: the states that come meanwhile go in the next
    /// batch. A packet per state (a thousand a second at 10 kHz) overruns the ESP32's Wi-Fi buffers, and every lost packet
    /// costs a TCP retransmission of hundreds of milliseconds (docs/MEDICIONES.md). USB has no such cost: zero.
    /// </summary>
    private static readonly TimeSpan TcpSendSpacing = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// How long to wait for an answer over USB when the caller says nothing else: the board ends a USB session after 3 s
    /// without frames (docs/PROTOCOLO.md).
    /// </summary>
    public static readonly TimeSpan UsbTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The same over Wi-Fi: 15 s, the board's limit there. Under load the ESP32's Wi-Fi stalls for seconds at a time and
    /// TCP recovers by itself (bench, 2026-12-18: up to 9.7 s at 10 kHz); a clean close, a BYE or a restart still ends
    /// the run at once.
    /// </summary>
    public static readonly TimeSpan WifiTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The wait for an answer on this session's link (<see cref="UsbTimeout"/> or <see cref="WifiTimeout"/>).</summary>
    public TimeSpan Timeout => _link == BoardLinkKind.Tcp ? WifiTimeout : UsbTimeout;

    /// <summary>How long a stream of states waits between sends on this link (<see cref="TcpSendSpacing"/> over Wi-Fi).</summary>
    public TimeSpan SendSpacing => _link == BoardLinkKind.Tcp ? TcpSendSpacing : TimeSpan.Zero;

    /// <summary>
    /// Several WRITEs, in order, in as few writes to the link as fit in <see cref="MaxBatchBytes"/>: one USB transfer and
    /// one flush for many states, instead of one each. No answer unless it is an error.
    /// </summary>
    public Task WriteBatchAsync(IReadOnlyList<IReadOnlyList<(byte Pin, bool High)>> writes, CancellationToken ct = default)
    {
        ThrowIfFaulted();
        var frames = writes.Where(levels => levels.Count > 0).Select(levels => Messages.Write(NextSeq(), levels)).ToList();
        return frames.Count == 0 ? Task.CompletedTask : SendAsync(frames, ct, MaxBatchBytes);
    }

    /// <summary>
    /// Starts the board clock (revision 1) and waits for the acknowledgement. A board without it (older firmware, or a
    /// source it lacks) is refused here with what to do, before anything is sent.
    /// </summary>
    public Task StartClockAsync(ClockStart clock, TimeSpan timeout, CancellationToken ct = default)
    {
        var caps = (Board ?? throw new InvalidOperationException("StartClockAsync before HelloAsync.")).Capabilities;
        var needed = clock.Source == ClockSource.Timer ? BoardFeatures.ClockTimer : BoardFeatures.ClockPin;
        if (!caps.Has(needed))
            throw new BoardException(
                $"{_where}: the board's firmware {Board.Firmware} has no {(clock.Source == ClockSource.Timer ? "timer" : "pin")} clock " +
                "(it is older than this host, or its variant lacks it). Flash this KmilaHardware version's firmware " +
                "(firmware/, `pio run -e esp32dev_debug -t upload`), or run with --clock pc.");
        if (clock.Source == ClockSource.Timer)
            CheckTimerRange(caps, clock.MilliHz);
        _clockStopped = false;
        return CommandAsync(Messages.StartClock(NextSeq(), clock), timeout, "start the clock", ct);
    }

    // Set when CLOCK_STOP is sent: a CLOCK_DONE after it would only be ignored by the board, so it is not sent.
    private volatile bool _clockStopped;

    /// <summary>Tells the board how many cycles the host applied (revision 1). No answer unless it is an error.</summary>
    public Task ClockDoneAsync(uint applied, CancellationToken ct = default)
    {
        ThrowIfFaulted();
        return _clockStopped ? Task.CompletedTask : SendAsync(Messages.ClockDone(NextSeq(), applied), ct);
    }

    /// <summary>
    /// Stops the board clock and waits for the acknowledgement (the board sends its final CLOCK first). From here on
    /// <see cref="ClockDoneAsync"/> sends nothing.
    /// </summary>
    public Task StopClockAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        _clockStopped = true;
        return CommandAsync(Messages.StopClock(NextSeq()), timeout, "stop the clock", ct);
    }

    /// <summary>Configures a display the board scans itself (revision 1) and waits for the acknowledgement.</summary>
    public Task ConfigureDisplayAsync(DisplayConfig display, TimeSpan timeout, CancellationToken ct = default)
    {
        var caps = (Board ?? throw new InvalidOperationException("ConfigureDisplayAsync before HelloAsync.")).Capabilities;
        if (!caps.Has(BoardFeatures.Display))
            throw new BoardException(
                $"{_where}: the board's firmware {Board.Firmware} cannot scan displays (it is older than this host). Flash this " +
                "KmilaHardware version's firmware (firmware/, `pio run -e esp32dev_debug -t upload`).");
        if (display.Id >= caps.MaxDisplays || display.DigitPins.Count > caps.MaxDigits)
            throw new BoardException(
                $"{_where}: display #{display.Id + 1} with {display.DigitPins.Count} digit(s) does not fit: the board scans " +
                $"{caps.MaxDisplays} display(s) of up to {caps.MaxDigits} digits.");
        if (display.Flags.HasFlag(DisplayFlags.Trace) && !caps.Has(BoardFeatures.DisplayTrace))
            throw new BoardException(
                $"{_where}: \"trace\" needs the debug variant of the firmware; this board runs {Board.Variant.ToString().ToLowerInvariant()}. " +
                "Flash `pio run -e esp32dev_debug -t upload`, or remove \"trace\" from the map.");
        return CommandAsync(Messages.ConfigureDisplay(NextSeq(), display), timeout, $"configure display #{display.Id + 1}", ct);
    }

    /// <summary>Sets the segments of some digits (bit 0 = a … bit 7 = dp, 1 = lit). No answer unless it is an error.</summary>
    public Task DisplayDigitsAsync(byte id, byte first, IReadOnlyList<byte> segments, CancellationToken ct = default)
    {
        ThrowIfFaulted();
        return SendAsync(Messages.DisplayDigits(NextSeq(), id, first, segments), ct);
    }

    /// <summary>What a multiplexed design drove, in order. No answer unless it is an error.</summary>
    public Task DisplayFeedAsync(byte id, IReadOnlyList<(byte Segments, byte Selected)> states, CancellationToken ct = default)
    {
        ThrowIfFaulted();
        return SendAsync(Messages.DisplayFeed(NextSeq(), id, states), ct);
    }

    /// <summary>Round trip to the board; the time it took.</summary>
    public async Task<TimeSpan> PingAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        StartReader();
        var tcs = _pendingPong = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = System.Diagnostics.Stopwatch.StartNew();
        await SendAsync(Messages.Ping(NextSeq()), ct).ConfigureAwait(false);
        try
        {
            // The session may fail while waiting: that failure, not a PONG. WaitAsync drops its timer with the PONG (a
            // keep-alive pings every second).
            await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ThrowIfFaulted();
            throw new BoardException($"{_where}: no PONG in {timeout.TotalMilliseconds:0} ms.{SilenceHint}") { Kind = BoardFailure.NoAnswer };
        }
        return started.Elapsed;
    }

    /// <summary>How often <see cref="KeepOpenAsync"/> pings: well inside the board's 3 s over USB.</summary>
    public static readonly TimeSpan KeepOpenEvery = TimeSpan.FromSeconds(1);

    /// <summary>How long since the last frame went to the board: the silence the board counts (3 s over USB, 15 s over Wi-Fi).</summary>
    internal TimeSpan SinceLastSent => Volatile.Read(ref _lastSentAt) is var at and not 0 ? System.Diagnostics.Stopwatch.GetElapsedTime(at) : TimeSpan.MaxValue;

    /// <summary>
    /// Waits <paramref name="time"/> with the session open: a PING every <see cref="KeepOpenEvery"/>. A board ends a
    /// session after 3 s without frames over USB (15 s over Wi-Fi) and, over USB, goes back to its default speed, so a
    /// silent wait longer than that loses every later answer (docs/PROTOCOLO.md).
    /// </summary>
    public async Task KeepOpenAsync(TimeSpan time, CancellationToken ct = default)
    {
        // The pings go by the clock (at 1 s, 2 s, … before the end), not by what is left after each wait: Task.Delay may
        // end a moment early, and a ping a moment before the end is one too many. The caller's own order ends the wait.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var due = KeepOpenEvery; due < time; due += KeepOpenEvery)
        {
            if (due - watch.Elapsed is { Ticks: > 0 } wait) await Task.Delay(wait, ct).ConfigureAwait(false);
            await PingAsync(Timeout, ct).ConfigureAwait(false);
        }
        if (time - watch.Elapsed is { Ticks: > 0 } rest) await Task.Delay(rest, ct).ConfigureAwait(false);
    }

    private Task CommandAsync(Frame order, TimeSpan timeout, string what, CancellationToken ct) =>
        RequestAsync(order, timeout, what, ct, acknowledged: true);

    // Sends an order and waits for its answer: an ACK (refused unless OK) or a reply carrying the order's seq. A refusal
    // says the status and, with `explain`, what the board adds about it (the FPGA orders' problem, from FPGA_STATUS).
    private async Task<Frame> RequestAsync(Frame order, TimeSpan timeout, string what, CancellationToken ct, bool acknowledged = false,
                                           Func<CancellationToken, Task<string>>? explain = null)
    {
        StartReader();
        ThrowIfFaulted();
        var tcs = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[order.Seq] = tcs;
        TimeSpan? silence = _lastSentAt == 0 ? null : System.Diagnostics.Stopwatch.GetElapsedTime(_lastSentAt);
        try
        {
            await SendAsync(order, ct).ConfigureAwait(false);
            if (await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false) != tcs.Task)
            {
                ThrowIfFaulted();
                throw new BoardException(acknowledged
                    ? $"{_where}: the board did not acknowledge «{what}» in {timeout.TotalMilliseconds:0} ms.{SilenceHint}"
                    : $"{_where}: the board did not answer «{what}» in {timeout.TotalMilliseconds:0} ms.{SilenceHint}") { Kind = BoardFailure.NoAnswer };
            }
            var answer = await tcs.Task.ConfigureAwait(false);
            if (answer.Type == MessageType.Ack && Messages.ParseAck(answer).Status is var status && status != AckStatus.Ok)
            {
                // The board has no session for this PC (it restarted, or stopped hearing from it): this session is over, as
                // when an unasked ACK says so; nothing more can be asked of it, not even why.
                if (status == AckStatus.NoSession)
                    throw Fail(new BoardException($"{_where}: the board refused to {what}: {Messages.Describe(status)}.{SilenceBefore(status, silence)}"));
                string more = explain is null ? "" : await explain(ct).ConfigureAwait(false);
                throw new BoardException($"{_where}: the board refused to {what}: {Messages.Describe(status)}{more}.{SilenceBefore(status, silence)}")
                    { Kind = BoardFailure.Refused };
            }
            return answer;
        }
        finally
        {
            _pending.TryRemove(order.Seq, out _);
        }
    }

    private Task SendAsync(Frame frame, CancellationToken ct) => SendAsync([frame], ct);

    // Encodes and writes the frames in order, inside the write lock (a signed guard counts each frame as it encodes it),
    // in writes of at most maxChunk bytes, each followed by a flush.
    private async Task SendAsync(IReadOnlyList<Frame> frames, CancellationToken ct, int maxChunk = int.MaxValue)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var chunk = new List<byte>();
            foreach (var frame in frames)
            {
                var bytes = _guard.Encode(frame);
                if (chunk.Count > 0 && chunk.Count + bytes.Length > maxChunk)
                {
                    await WriteChunkAsync(chunk, ct).ConfigureAwait(false);
                    chunk.Clear();
                }
                chunk.AddRange(bytes);
            }
            await WriteChunkAsync(chunk, ct).ConfigureAwait(false);
            Volatile.Write(ref _lastSentAt, System.Diagnostics.Stopwatch.GetTimestamp());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            throw Fail(new BoardException($"{_where}: could not send {string.Join(", ", frames.Select(f => f.Type).Distinct())} to the board ({ex.Message}). Was it unplugged?", ex));
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteChunkAsync(List<byte> chunk, CancellationToken ct)
    {
        await _stream.WriteAsync(chunk.ToArray(), ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private void StartReader() => _readLoop ??= Task.Run(ReadLoopAsync);

    // After NO_SESSION: which of the two causes Messages.Describe names it was, from this PC's silence before the order.
    private string SilenceBefore(AckStatus status, TimeSpan? silence)
    {
        if (status != AckStatus.NoSession || silence is not { } s)
            return "";
        return s >= Timeout
            ? $" This PC had sent nothing for {s.TotalSeconds:0.0} s before this order, more than the board's {Timeout.TotalSeconds:0} s: " +
              "the board ended the session for that silence. Open the session right before using it (load the design first)."
            : $" This PC's previous frame went {s.TotalSeconds:0.0} s before, within the board's {Timeout.TotalSeconds:0} s: the board restarted.";
    }

    // What to do when the Wi-Fi link fails: where to look at the board.
    private const string CheckOverWifi =
        " See where it is with kmila-board find, or over USB with kmila-board wifi status --port … (it says the network and the last reason).";

    // A silence over Wi-Fi is most often the board off its network: said after a timeout (USB has no such case).
    private string SilenceHint => _link == BoardLinkKind.Tcp
        ? " Over Wi-Fi a silent board has usually lost its network or restarted." + CheckOverWifi
        : "";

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
                    Fail(new BoardException(_link == BoardLinkKind.Tcp
                        ? $"{_where}: the board closed the Wi-Fi connection: it restarted (power, reset button, a flash), " +
                          "lost its network, or ended the session after 15 s without frames from this PC." + CheckOverWifi
                        : $"{_where}: the connection closed (board unplugged or reset)."));
                    return;
                }
                // Frame by frame: AUTH_OK switches the reader to signed frames for the very next bytes.
                _reader.Feed(buffer.AsSpan(0, n), Dispatch, OnDropped);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Disposing the session cancels the read: not a failure.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            if (!_cts.IsCancellationRequested)
                Fail(new BoardException(_link == BoardLinkKind.Tcp
                    ? $"{_where}: the Wi-Fi connection to the board broke ({ex.Message}): it restarted or lost its network." + CheckOverWifi
                    : $"{_where}: reading from the board failed ({ex.Message}). Was it unplugged?", ex));
        }
    }

    private void OnDropped(string reason)
    {
        // Over Wi-Fi after AUTH, a frame that does not check is an attack or a broken link: the session cannot go on.
        if (_reader.Guard is SignedFrames)
            Fail(new BoardException($"{_where}: {reason}. The session ended; if nobody tampers with this network, the Wi-Fi " +
                                    "link is corrupting data: move the board closer, or use USB."));
        else
            Dropped?.Invoke(reason);
    }

    // The board's timer range (revision 1), checked before an order that runs it is sent: the range in the message.
    private void CheckTimerRange(BoardCapabilities caps, uint milliHz)
    {
        if (milliHz < caps.MinMilliHz || milliHz > caps.MaxMilliHz)
            throw new BoardException(
                $"{_where}: the board's timer gives {caps.MinMilliHz / 1000.0:0.###} Hz to {caps.MaxMilliHz / 1000.0:0.###} Hz; " +
                $"{milliHz / 1000.0:0.###} Hz is outside. Choose a frequency in that range.");
    }

    private void Dispatch(Frame frame)
    {
        try
        {
            switch (frame.Type)
            {
                case MessageType.HelloReply:
                    if (_pendingHello is { } hello && hello.Seq == frame.Seq)
                        hello.Reply.TrySetResult(Messages.ParseHelloReply(frame));
                    break;
                case MessageType.Ack:
                    var (seq, status) = Messages.ParseAck(frame);
                    if (_pending.TryGetValue(seq, out var tcs))
                        tcs.TrySetResult(frame);
                    else if (status == AckStatus.BadCrc && Board is null)
                        // Before the hello is answered: opening the port rebooted the board and a hello fell into its
                        // boot, arriving damaged. HelloAsync sends another one; this is noise, not a refusal.
                        Dropped?.Invoke("the board received a damaged frame while it was starting (opening the port reboots it); saying hello again");
                    else if (status != AckStatus.Ok)
                        Fail(new BoardException($"{_where}: the board rejected order #{seq}: {Messages.Describe(status)}."));
                    break;
                case MessageType.AuthOk:
                    OnAuthOk(frame);
                    break;
                case var type when Messages.AnswersBySeq(type):
                    if (_pending.TryGetValue(frame.Seq, out var reply))
                        reply.TrySetResult(frame);
                    else
                        Dropped?.Invoke($"{frame.Type} for order #{frame.Seq}, which nobody is waiting for (it came too late); ignored");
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
                case MessageType.Clock:
                    Clock?.Invoke(Messages.ParseClock(frame));
                    break;
                case MessageType.DisplayTrace:
                    DisplayTrace?.Invoke(Messages.ParseDisplayTrace(frame));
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

    // The board proved it holds the same key: from the next frame on, both directions are signed.
    private void OnAuthOk(Frame frame)
    {
        if (_pendingAuth is not { } auth || auth.Seq != frame.Seq || !_pending.TryGetValue(frame.Seq, out var waiting))
        {
            Fail(new BoardException($"{_where}: the board sent AUTH_OK for order #{frame.Seq}, which was not an AUTH waiting for it."));
            return;
        }
        if (!LinkAuth.Same(Messages.ParseAuthOk(frame), auth.BoardTag))
        {
            Fail(new BoardException($"{_where}: the board's answer to AUTH does not prove it holds this PC's key: it is not the " +
                                    "board this PC paired with, or something else answers at that address. Nothing was sent to it."));
            return;
        }
        var guard = SignedFrames.ForHost(auth.SessionKey);
        _reader.Guard = guard;
        _guard = guard;
        waiting.TrySetResult(frame);
    }

    private BoardException Fail(BoardException fault)
    {
        if (Fault is null)
        {
            fault.Kind = BoardFailure.SessionEnded;
            Fault = fault;
            _pendingHello?.Reply.TrySetException(fault);
            _pendingPong?.TrySetException(fault);
            foreach (var pending in _pending.Values)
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
        await SayByeAsync().ConfigureAwait(false);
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

    // Revision 2: ends this link's session at once (pins to input, USB back to its first baud rate) instead of leaving
    // the board to notice the silence (3 s over USB, 15 s over Wi-Fi). Only when this session holds the board.
    private async Task SayByeAsync()
    {
        if (Fault is not null || Board is not { MaxBaud: > 0 } hello || hello.LinkState.HasFlag(BoardLinkState.Busy) ||
            (_link == BoardLinkKind.Tcp && _guard is not SignedFrames))
            return;
        try
        {
            await CommandAsync(Messages.Bye(NextSeq()), TimeSpan.FromMilliseconds(500), "end the session", CancellationToken.None).ConfigureAwait(false);
        }
        catch (BoardException ex)
        {
            // Best effort while closing: the board ends the session by itself after its silence limit (or when TCP closes).
            Notice?.Invoke($"{ex.Message} The board ends the session by itself within {Timeout.TotalSeconds:0} s.");
        }
    }
}
