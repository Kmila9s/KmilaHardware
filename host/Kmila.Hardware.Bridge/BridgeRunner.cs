using System.Diagnostics;
using System.Threading.Channels;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Kmila.Shared.Services.VisualRun;

namespace Kmila.Hardware.Bridge;

/// <summary>A bridge run that cannot start or stops with an error; the message says what, where and what to do.</summary>
public sealed class BridgeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>How a bridge run ended, and what it did.</summary>
public sealed record BridgeSummary(TimeSpan Elapsed, ulong Ticks, long WritesSent, long InputEdges, string Ending)
{
    /// <summary>The board clock's account; null with the PC clock.</summary>
    public ClockSummary? Clock { get; init; }
    /// <summary>Changes of the design shown on the displays.</summary>
    public long DisplayChanges { get; init; }
    /// <summary>States of multiplexed displays merged away because the link could not keep up.</summary>
    public long DisplayStatesMerged { get; init; }
    /// <summary>Output states merged into a later write because the link could not keep up.</summary>
    public long OutputStatesMerged { get; init; }
    /// <summary>The board's last link counters (debug firmware, every 5 s), or null (raw firmware, or a short run).</summary>
    public BoardStats? BoardStats { get; init; }
    /// <summary>Frames from the board the PC dropped (bad CRC, bad COBS, malformed body).</summary>
    public long FramesDropped { get; init; }
}

/// <summary>What the board clock did (counts from the board, applied from the host).</summary>
/// <param name="Port">The design's clock input.</param>
/// <param name="Issued">Cycles the board issued.</param>
/// <param name="Applied">Cycles Kmila applied.</param>
/// <param name="Waits">Times the board's timer waited for the PC.</param>
/// <param name="Waited">How long it waited in all.</param>
/// <param name="Lost">Edges of a pin source that came with the window full.</param>
/// <param name="RequestedHz">The timer's frequency asked for (null for a pin source).</param>
/// <param name="MeasuredHz">Cycles per second by the board's own clock, waits included: the pace the design really had (null with too few reports).</param>
/// <param name="DesignHz">The frequency the design was written for (the map's designHz), or null.</param>
/// <param name="Span">Board time between its first and last announcement.</param>
public sealed record ClockSummary(string Port, uint Issued, uint Applied, uint Waits, TimeSpan Waited, uint Lost,
    double? RequestedHz, double? MeasuredHz, double? DesignHz, TimeSpan Span)
{
    /// <summary>The timer's own frequency: cycles per second of board time not spent waiting for the PC (null for a pin, or with too few reports).</summary>
    public double? TimerHz => RequestedHz is not null && Span > Waited && Issued > 0 ? Issued / (Span - Waited).TotalSeconds : null;

    /// <summary>Seconds one second of the design takes here (designHz ÷ measured Hz), or null.</summary>
    public double? SecondsPerDesignSecond => DesignHz is { } d && MeasuredHz is { } m && m > 0 ? d / m : null;
}

/// <summary>Options of a bridge run.</summary>
public sealed record BridgeOptions
{
    /// <summary>Delay per engine tick in ms (0: as fast as the engine goes). Null: Visual mode's normal speed. Not with <see cref="Clock"/>.</summary>
    public int? TickDelayMs { get; init; }
    /// <summary>The board clock (D-HW12); null: the PC clock (Visual mode's auto-clock).</summary>
    public MapClock? Clock { get; init; }
    /// <summary>How long to wait for the board's answers. Null: the link's own (<see cref="BoardSession.Timeout"/>).</summary>
    public TimeSpan? Timeout { get; init; }
    /// <summary>Lines for the person (configuration, logs of a debug board, dropped bytes).</summary>
    public Action<string>? Log { get; init; }
    /// <summary>Each set of pin levels sent to the board (only the pins that changed), after the board took it.</summary>
    public Action<IReadOnlyList<(byte Pin, bool High)>>? Wrote { get; init; }
    /// <summary>Each announcement of the board clock, as it arrives.</summary>
    public Action<ClockReport>? ClockAnnounced { get; init; }
    /// <summary>Each scan round a debug board read back from a display's pads (maps with "trace": true).</summary>
    public Action<DisplayTrace>? DisplayTraced { get; init; }
}

/// <summary>
/// M-Puente: runs a design in Kmila's engine (<see cref="VisualRunCoordinator"/>, consumed as Visual mode uses it)
/// and makes a board its hands and eyes: mapped outputs drive pins, mapped input pins feed ports, the board's clock
/// sets the pace (<see cref="BoardClockGate"/>), and the board scans 7-segment displays (<see cref="DisplayFeeder"/>).
/// </summary>
public sealed class BridgeRunner
{
    /// <summary>The fewest time between two CLOCK_DONE while less than half the window is unanswered (docs/PROTOCOLO.md).</summary>
    public static readonly TimeSpan ClockDoneInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>How long the engine may take to apply the cycles the board issued before it stopped.</summary>
    public static readonly TimeSpan CatchUpLimit = TimeSpan.FromSeconds(2);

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
        _options = options ?? new BridgeOptions();
        // The clock a run uses is the options' (kmila-board passes the map's, or the one --clock chose).
        _map = map.ForBoard(board) with { Clock = _options.Clock };
        if (_options.Clock is not null && _options.TickDelayMs is not null)
            throw new BridgeException("a tick delay and the board clock exclude each other: with the board clock the board sets the pace.");
        EnsureUsable(design, board, _map);
        foreach (var b in _map.Bindings)
        {
            byte pin = (byte)board.Pin(b.Pin)!.Number;
            if (b.Dir == BindingDirection.Out)
                _outputs.Add((b, pin));
            else
                _inputsByPin[pin] = b;
        }
    }

    /// <summary>Throws, with every reason one per line, when <paramref name="map"/> cannot drive <paramref name="board"/> with <paramref name="design"/>.</summary>
    public static void EnsureUsable(LoadedDesign design, BoardModel board, PinMap map)
    {
        var problems = map.Validate(board, design.Ports).ToList();
        if (board.WhyNoBridge is { } noBridge)
            problems.Insert(0, noBridge);
        if (problems.Count > 0)
            throw new BridgeException(
                $"the map cannot drive {board.Name} with design '{design.Top}' ({design.Path}):\n  - " + string.Join("\n  - ", problems));
    }

    /// <summary>
    /// Runs until <paramref name="ct"/> is cancelled, the design ends, or the board fails. The board's pins go back to
    /// inputs at the end, whatever the ending.
    /// </summary>
    public async Task<BridgeSummary> RunAsync(BoardSession session, CancellationToken ct)
    {
        var log = _options.Log ?? (_ => { });
        var timeout = _options.Timeout ?? session.Timeout;
        var hello = session.Board ?? await session.HelloAsync(timeout, ct).ConfigureAwait(false);
        if (!string.Equals(hello.BoardId, _board.Id, StringComparison.OrdinalIgnoreCase))
            throw new BridgeException(
                $"the board on this port says it is '{hello.BoardId}', but the map is for '{_board.Id}'. " +
                $"Use a map for '{hello.BoardId}' or connect a {_board.Name}.");
        log($"board: {hello.BoardId}, firmware {hello.Firmware} ({hello.Variant.ToString().ToLowerInvariant()}), protocol v{hello.ProtocolVersion}");

        await session.ResetAsync(timeout, ct).ConfigureAwait(false);
        foreach (var (b, pin) in _outputs)
        {
            // Logical 0 at start: an active-low LED starts electrically high (off).
            await session.ConfigurePinAsync(pin, PinMode.Output, b.ActiveLow, timeout, ct).ConfigureAwait(false);
            log($"  {b.Port,-12} → {b.Pin} (output{(b.ActiveLow ? ", active low" : "")})");
        }

        // Inputs are driven by the board: the auto-clock of Visual mode must not toggle them, nor the board's clock.
        var clock = _map.Clock;
        var driven = _inputsByPin.Values.Select(b => PinMap.SplitPort(b.Port).Name)
            .Concat(clock is null ? [] : [clock.Port])
            .Distinct(StringComparer.OrdinalIgnoreCase);
        using var coordinator = new VisualRunCoordinator(_design.Ir, ringCapacity: 64, userDrivenPorts: driven)
        {
            SourceName = _design.Path,
            CustomTickDelayMs = clock is null ? _options.TickDelayMs : BoardClockGate.IdleTickDelayMs,
        };

        var applied = Channel.CreateBounded<uint>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var gate = clock is null
            ? null
            : new BoardClockGate(clock.Port, coordinator.WriteInput) { AppliedChanged = n => applied.Writer.TryWrite(n) };

        long inputEdges = 0;
        void OnInput(InputEvent e)
        {
            if (!_inputsByPin.TryGetValue(e.Pin, out var b))
            {
                log($"board reported pin {e.Pin}, which the map does not use; ignored");
                return;
            }
            Interlocked.Increment(ref inputEdges);
            string value = e.High ^ b.ActiveLow ? "1" : "0";
            if (gate is null)
                coordinator.WriteInput(b.Port, value);
            else
                gate.Enqueue(e.Cycle, b.Port, value);
        }
        void OnLog(BoardLog l) => log($"[board] {l.Text}");
        long dropped = 0;
        BoardStats? stats = null;
        void OnDropped(string why)
        {
            Interlocked.Increment(ref dropped);
            log($"[serial] {why}");
        }
        void OnStats(BoardStats s) => Volatile.Write(ref stats, s);
        void OnClock(ClockReport r)
        {
            gate?.Announce(r);
            _options.ClockAnnounced?.Invoke(r);
        }
        void OnTrace(DisplayTrace t) => _options.DisplayTraced?.Invoke(t);
        var ending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFaulted(BoardException fault) => ending.TrySetException(fault);
        Action finishPumps = () => { };
        session.Input += OnInput;
        session.Log += OnLog;
        session.Dropped += OnDropped;
        session.Stats += OnStats;
        session.Clock += OnClock;
        session.DisplayTrace += OnTrace;

        var feeders = new List<DisplayFeeder>();
        var outputs = new OutputSampler(_outputs, coordinator.LatestSlicedValue, coordinator.LatestPortValue,
            clock is null ? OutputSampler.MaxPendingWrites : OutputSampler.ForBoardClock(clock.Window));
        long writes = 0;
        bool clockStarted = false;
        var started = Stopwatch.StartNew();
        // Not linked to ct: when the person stops the run, the pumps must not finish first and turn the stop into an
        // OperationCanceledException; they are cancelled below, once the ending is decided.
        using var stop = new CancellationTokenSource();
        Task pump = Task.CompletedTask;
        string endingText;
        try
        {
            foreach (var (pin, b) in _inputsByPin)
            {
                var mode = b.Pull.ToPinMode();
                // The board answers a configured input with its current level (an INPUT message), so the design starts
                // with the real value, not a guess.
                await session.ConfigurePinAsync(pin, mode, false, timeout, ct).ConfigureAwait(false);
                log($"  {b.Port,-12} ← {b.Pin} (input{(b.Pull == Pull.None ? "" : $", pull-{b.Pull.ToString().ToLowerInvariant()}")}{(b.ActiveLow ? ", active low" : "")})");
            }
            for (int i = 0; i < _map.Displays.Count; i++)
            {
                var d = _map.Displays[i];
                var config = DisplayFeeder.ConfigFor((byte)i, d, _board);
                await session.ConfigureDisplayAsync(config, timeout, ct).ConfigureAwait(false);
                feeders.Add(new DisplayFeeder((byte)i, d, coordinator.LatestSlicedValue, coordinator.LatestPortValue));
                log($"  display #{i + 1}: {d.Type}, {d.Digits} digit(s), {d.Config.Mode}{(d.IsMux ? $" ({d.Config.Wiring}, persistence {(d.Config.Persistence ? "on" : "off")})" : "")}, " +
                    $"{d.RefreshHz} scans/s, flags {config.Flags}");
            }

            var outputsChanged = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
            var displayChanged = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
            coordinator.OnFrame += tick =>
            {
                if (gate is not null)
                    coordinator.CustomTickDelayMs = gate.OnFrame(tick);
                if (outputs.Sample())
                    outputsChanged.Writer.TryWrite(true);
                foreach (var f in feeders)
                    if (f.Sample())
                        displayChanged.Writer.TryWrite(true);
            };
            coordinator.OnError += message => ending.TrySetException(new BridgeException($"{_design.Path}: the simulation stopped: {message}"));
            coordinator.OnEnded += message => ending.TrySetResult($"the design ended: {message}");
            session.Faulted += OnFaulted;

            // Every state waiting goes in one batch (one USB transfer), in order.
            async Task SendOutputsAsync()
            {
                var batch = new List<IReadOnlyList<(byte Pin, bool High)>>();
                while (outputs.Take() is { } changes)
                    batch.Add(changes);
                if (batch.Count == 0)
                    return;
                await session.WriteBatchAsync(batch).ConfigureAwait(false);
                writes += batch.Count;
                foreach (var changes in batch)
                    _options.Wrote?.Invoke(changes);
            }

            async Task SendDisplaysAsync()
            {
                foreach (var f in feeders)
                {
                    if (f.TakeDigits() is { } digits)
                        await session.DisplayDigitsAsync(f.Id, 0, digits).ConfigureAwait(false);
                    for (var states = f.TakeFeed(); states.Count > 0; states = f.TakeFeed())
                        await session.DisplayFeedAsync(f.Id, states).ConfigureAwait(false);
                }
            }

            // The output and display pumps are not cancelled: they end when their channel is completed, after the engine
            // stopped, so every state the design reached (the last one included) goes to the board.
            async Task PumpAsync(ChannelReader<bool> changed, Func<Task> send)
            {
                await foreach (var _ in changed.ReadAllAsync().ConfigureAwait(false))
                {
                    await send().ConfigureAwait(false);
                    // Over Wi-Fi the states of the next few milliseconds gather into one batch (BoardSession.SendSpacing).
                    if (session.SendSpacing > TimeSpan.Zero)
                        await Task.Delay(session.SendSpacing).ConfigureAwait(false);
                }
            }

            // The board returns every pin to input after 3 s without a frame (docs/PROTOCOLO.md): a design whose outputs
            // do not change still keeps the session alive, and a host that dies leaves no pin driven.
            async Task KeepAliveAsync(CancellationToken token)
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    await session.PingAsync(timeout, token).ConfigureAwait(false);
                }
            }

            // Tells the board what the engine applied: at once when half the window is unanswered, else every 20 ms.
            async Task PumpClockDoneAsync(CancellationToken token)
            {
                uint sent = 0;
                uint halfWindow = Math.Max(1, clock!.Window / 2);
                long lastSend = 0;
                await foreach (var _ in applied.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    uint now = gate!.Applied;
                    if (now - sent < halfWindow && Stopwatch.GetElapsedTime(lastSend) is var since && since < ClockDoneInterval)
                    {
                        await Task.Delay(ClockDoneInterval - since, token).ConfigureAwait(false);
                        now = gate.Applied;
                    }
                    if (now == sent)
                        continue;
                    await session.ClockDoneAsync(now, token).ConfigureAwait(false);
                    sent = now;
                    lastSend = Stopwatch.GetTimestamp();
                }
            }

            await coordinator.StartAsync().ConfigureAwait(false);
            var pumps = new List<Task>
            {
                Task.Run(() => PumpAsync(outputsChanged.Reader, SendOutputsAsync), CancellationToken.None),
                Task.Run(() => KeepAliveAsync(stop.Token), CancellationToken.None),
            };
            if (gate is not null)
                pumps.Add(Task.Run(() => PumpClockDoneAsync(stop.Token), CancellationToken.None));
            pumps.Add(Task.Run(() => PumpAsync(displayChanged.Reader, SendDisplaysAsync), CancellationToken.None));
            finishPumps = () =>
            {
                // The engine has stopped: what it sampled last is queued; the pumps send it and end.
                outputsChanged.Writer.TryWrite(true);
                outputsChanged.Writer.Complete();
                displayChanged.Writer.TryWrite(true);
                displayChanged.Writer.Complete();
            };
            pump = Task.WhenAll(pumps);
            if (clock is not null)
            {
                var start = ClockStartFor(clock);
                await session.StartClockAsync(start, timeout, ct).ConfigureAwait(false);
                clockStarted = true;
                log(clock.Source == ClockKind.Timer
                    ? $"  {clock.Port,-12} ← board timer at {clock.EffectiveHz:0.###} Hz (window {clock.Window} cycle(s){(clock.EchoPin is null ? "" : $", echo on {clock.EchoPin}")})"
                    : $"  {clock.Port,-12} ← {clock.Pin} ({clock.Edge.ToString().ToLowerInvariant()} edges, debounce {clock.DebounceMs:0.#} ms, window {clock.Window} cycle(s))");
            }

            var cancelled = Task.Delay(Timeout.Infinite, ct);
            var first = await Task.WhenAny(ending.Task, pump, cancelled).ConfigureAwait(false);
            if (first == pump)
                await pump.ConfigureAwait(false); // surfaces the write, keep-alive or display failure
            endingText = first == cancelled ? "stopped by the user" : await ending.Task.ConfigureAwait(false);
        }
        finally
        {
            if (clockStarted && session.Fault is null)
                await StopClockAsync(session, timeout, gate!, coordinator, log).ConfigureAwait(false);
            coordinator.Stop();
            await coordinator.WaitForStopAsync().ConfigureAwait(false);
            finishPumps();
            await stop.CancelAsync().ConfigureAwait(false); // the keep-alive and the CLOCK_DONE pump
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The keep-alive and the CLOCK_DONE pump end by cancellation once the run is over: expected.
            }
            catch (BoardException ex)
            {
                // Already reported as the run's ending when it caused it; logged here when it came during shutdown
                // (the design's last state may not have reached the board).
                log($"while stopping: {ex.Message}");
            }
            if (session.Fault is null)
            {
                try
                {
                    await session.ResetAsync(timeout, CancellationToken.None).ConfigureAwait(false);
                }
                catch (BoardException ex)
                {
                    // Best effort: the run is over either way; the person is told the pins may still be driven.
                    log($"could not return the pins to inputs: {ex.Message}. Unplug the board or press its reset button.");
                }
            }
            session.Input -= OnInput;
            session.Log -= OnLog;
            session.Dropped -= OnDropped;
            session.Stats -= OnStats;
            session.Clock -= OnClock;
            session.DisplayTrace -= OnTrace;
            session.Faulted -= OnFaulted;
        }
        return new BridgeSummary(started.Elapsed, coordinator.CurrentTick, writes, Interlocked.Read(ref inputEdges), endingText)
        {
            Clock = gate is null ? null : Summarize(clock!, gate),
            DisplayChanges = feeders.Sum(f => f.Changes),
            DisplayStatesMerged = feeders.Sum(f => f.Merged),
            OutputStatesMerged = outputs.Merged,
            BoardStats = Volatile.Read(ref stats),
            FramesDropped = Interlocked.Read(ref dropped),
        };
    }

    /// <summary>
    /// Stops the board clock, then lets the engine apply what the board issued before it stopped, so the run ends with
    /// every issued cycle applied (bounded by <see cref="CatchUpLimit"/>; a design that already ended applies no more).
    /// </summary>
    private async Task StopClockAsync(BoardSession session, TimeSpan timeout, BoardClockGate gate, VisualRunCoordinator coordinator, Action<string> log)
    {
        try
        {
            await session.StopClockAsync(timeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (BoardException ex)
        {
            log($"could not stop the board clock: {ex.Message}");
            return;
        }
        var waited = Stopwatch.StartNew();
        while (coordinator.IsRunning && gate.Applied < gate.Issued && waited.Elapsed < CatchUpLimit)
            await Task.Delay(5, CancellationToken.None).ConfigureAwait(false);
        // The last edge reaches the design on the tick after it was written: let that tick run.
        ulong landed = coordinator.CurrentTick + 2;
        while (coordinator.IsRunning && coordinator.CurrentTick < landed && waited.Elapsed < CatchUpLimit)
            await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);
        if (gate.Applied < gate.Issued)
            log($"the board issued {gate.Issued} cycles and Kmila applied {gate.Applied}: " +
                (coordinator.IsRunning ? $"the engine did not catch up within {CatchUpLimit.TotalSeconds:0} s." : "the simulation had already stopped."));
    }

    /// <summary>The CLOCK_START of a map's clock on this board.</summary>
    private ClockStart ClockStartFor(MapClock clock)
    {
        byte Pin(string? name) => name is null ? Messages.NoPin : (byte)_board.Pin(name)!.Number;
        return clock.Source == ClockKind.Timer
            ? new ClockStart(ClockSource.Timer, (uint)Math.Round(clock.EffectiveHz!.Value * 1000), Messages.NoPin, false, PinMode.Input,
                0, clock.Window, Pin(clock.EchoPin))
            : new ClockStart(ClockSource.Pin, 0, Pin(clock.Pin), clock.Edge == ClockEdge.Falling,
                clock.Pull.ToPinMode(),
                (uint)Math.Round(clock.DebounceMs * 1000), clock.Window, Pin(clock.EchoPin));
    }

    private static ClockSummary Summarize(MapClock clock, BoardClockGate gate)
    {
        var (first, last) = gate.Reports;
        double? measured = null;
        uint micros = 0;
        if (first is not null && last is not null && last.Issued > first.Issued)
        {
            micros = last.TimestampMicros - first.TimestampMicros; // unsigned: the board's clock wraps every 71 min
            if (micros > 0)
                measured = (last.Issued - first.Issued) / (micros / 1e6);
        }
        return new ClockSummary(clock.Port, gate.Issued, gate.Applied, last?.Waits ?? 0,
            TimeSpan.FromTicks((long)(last?.WaitedMicros ?? 0) * 10), last?.Lost ?? 0,
            clock.Source == ClockKind.Timer ? clock.EffectiveHz : null, measured, clock.DesignHz, TimeSpan.FromTicks(micros * 10L));
    }

    /// <summary>A std_logic or bit read as a pin level: '1' and 'H' drive high; '0', 'L', 'U', 'X', 'Z', '-' and '' drive low.</summary>
    public static bool IsLogicHigh(string value) => value is "1" or "H" or "h";
}
