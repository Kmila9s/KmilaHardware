using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>The board clock (D-HW12): the gate alone, tick by tick, and the bridge end to end with a fake board.</summary>
public class BoardClockTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");

    internal static readonly BoardCapabilities Rev1 = new(
        BoardFeatures.ClockTimer | BoardFeatures.ClockPin | BoardFeatures.Display | BoardFeatures.DisplayTrace, 10, 10_000_000, 2, 8);

    // ---- The gate alone: what reaches the design, and on which tick ----

    private sealed class Recorder
    {
        public ulong Tick;
        public readonly List<(ulong Lands, string Port, string Value)> Writes = [];
        public void Write(string port, string value) => Writes.Add((Tick + 1, port, value));
        public string Describe() => string.Join(" ", Writes.Select(w => $"{w.Port}={w.Value}@{w.Lands}"));
    }

    private static void Run(BoardClockGate gate, Recorder r, ulong fromTick, ulong toTick)
    {
        for (ulong t = fromTick; t <= toTick; t++)
        {
            r.Tick = t;
            gate.OnFrame(t);
        }
    }

    private static ClockReport Report(uint issued) => new(issued, 0, 0, 0, 0, 0);

    [Fact]
    public void A_board_ahead_gives_the_auto_clocks_timeline()
    {
        var r = new Recorder();
        var gate = new BoardClockGate("clk", r.Write);
        gate.Announce(Report(3));
        Run(gate, r, 0, 60);
        var clk = r.Writes.Where(w => w.Port == "clk").Select(w => $"{w.Value}@{w.Lands}").ToList();
        // The auto-clock toggles on ticks 8, 16, 24… (VisualRunCoordinator): three cycles, then the board has no more.
        string expected = "1@8 0@16 1@24 0@32 1@40 0@48";
        Assert.True(string.Join(" ", clk) == expected, $"clock edges expected {expected}; got {string.Join(" ", clk)}.");
        Assert.True(gate.Applied == 3, $"3 cycles announced should be 3 applied; applied {gate.Applied}.");
    }

    [Fact]
    public void Without_an_announced_cycle_there_is_no_edge_and_the_engine_idles()
    {
        var r = new Recorder();
        var gate = new BoardClockGate("clk", r.Write);
        int delay = 0;
        for (ulong t = 0; t < 40; t++)
        {
            r.Tick = t;
            delay = gate.OnFrame(t);
        }
        Assert.True(r.Writes.Count == 0, $"no cycle announced, yet the gate wrote: {r.Describe()}.");
        Assert.True(delay == BoardClockGate.IdleTickDelayMs, $"waiting for the board the delay should be {BoardClockGate.IdleTickDelayMs} ms; got {delay}.");
        gate.Announce(Report(1));
        r.Tick = 40;
        Assert.True(gate.OnFrame(40) == 0, "with a cycle to apply the engine must run at full speed (delay 0).");
        Assert.True(r.Writes.SingleOrDefault() == (41UL, "clk", "1"), $"the announced cycle should rise on tick 41; got {r.Describe()}.");
    }

    [Fact]
    public void A_stamped_input_lands_after_its_cycle_and_before_the_next_even_when_the_host_lags()
    {
        var r = new Recorder();
        var gate = new BoardClockGate("clk", r.Write);
        // The board ran ahead: it issued 3 cycles and saw rst rise after cycle 1, all before the host applied any.
        gate.Enqueue(1, "rst", "1");
        gate.Announce(Report(3));
        Run(gate, r, 0, 60);
        var rises = r.Writes.Where(w => w.Port == "clk" && w.Value == "1").Select(w => w.Lands).ToList();
        var rst = r.Writes.Single(w => w.Port == "rst").Lands;
        Assert.True(rises.Count == 3 && rst > rises[0] && rst < rises[1],
            $"rst (stamped cycle 1) must land after rise 1 and strictly before rise 2; writes: {r.Describe()}.");
    }

    [Fact]
    public void An_input_due_when_the_next_edge_is_due_delays_that_edge_one_tick()
    {
        var r = new Recorder();
        var gate = new BoardClockGate("clk", r.Write);
        gate.Announce(Report(1));
        Run(gate, r, 0, 14); // cycle 1 rises on 8; it falls on 16
        gate.Enqueue(1, "en", "0");
        gate.Announce(Report(2));
        Run(gate, r, 15, 40);
        var en = r.Writes.Single(w => w.Port == "en").Lands;
        var second = r.Writes.Where(w => w.Port == "clk" && w.Value == "1").Select(w => w.Lands).ElementAt(1);
        Assert.True(en < second, $"en must reach the design before the second rise, not with it; writes: {r.Describe()}.");
    }

    [Fact]
    public void An_older_announcement_does_not_take_cycles_back()
    {
        var gate = new BoardClockGate("clk", (_, _) => { });
        gate.Announce(Report(10));
        gate.Announce(Report(7));
        Assert.True(gate.Issued == 10, $"after announcements 10 then 7 the board has issued 10; the gate says {gate.Issued}.");
    }

    // ---- End to end with the fake board ----

    private static (FakeBoard Board, BoardSession Session) Connect(BoardCapabilities? caps = null)
    {
        var (host, boardEnd) = PipeEnd.Create();
        var usable = Esp32.Pins.Where(p => p.Reserved is null).Select(p => p.Number);
        var inputOnly = Esp32.Pins.Where(p => !p.Caps.Contains(PinCapability.Out)).Select(p => p.Number);
        var board = new FakeBoard(boardEnd, "esp32-devkitc", usable, inputOnly) { Capabilities = caps };
        board.InputLevels[0] = true;  // BOOT released: rst = '0'
        board.InputLevels[13] = true; // en loose with its pull-up: '1'
        return (board, new BoardSession(host, "fake-port"));
    }

    private static (LoadedDesign Design, PinMap Map) Contador() =>
        (DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]),
         PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json")));

    private static async Task<(BridgeSummary Summary, List<(byte Pin, bool High)> History)> RunFor(
        FakeBoard board, BoardSession session, BridgeRunner runner, Func<Task<bool>> until, string what)
    {
        using var boardCts = new CancellationTokenSource();
        var boardTask = board.RunAsync(boardCts.Token);
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(session, cts.Token);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!await until())
        {
            if (run.IsCompleted)
            {
                await run;
                Assert.Fail($"the run ended before {what}.");
            }
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"timed out after 20 s waiting for {what}.");
            await Task.Delay(10);
        }
        await cts.CancelAsync();
        var summary = await run;
        var history = board.HistorySnapshot();
        await session.DisposeAsync();
        await boardCts.CancelAsync();
        await boardTask;
        return (summary, history);
    }

    /// <summary>
    /// The count the LEDs showed after each WRITE (q[0..3] on GPIO2, 4, 16, 17). One WRITE carries every pin that
    /// changed together, so the values are whole counts, never a half-written one.
    /// </summary>
    private sealed class Leds
    {
        private readonly Lock _lock = new();
        private readonly List<IReadOnlyList<(byte Pin, bool High)>> _writes = [];
        public void Wrote(IReadOnlyList<(byte Pin, bool High)> changes)
        {
            lock (_lock)
                _writes.Add(changes);
        }
        public int[] Values()
        {
            lock (_lock)
                return CounterValues(_writes);
        }
    }

    private static int[] CounterValues(IEnumerable<IReadOnlyList<(byte Pin, bool High)>> writes)
    {
        int[] q = [2, 4, 16, 17];
        var levels = new Dictionary<byte, bool>();
        var values = new List<int>();
        foreach (var write in writes)
        {
            foreach (var (pin, high) in write)
                levels[pin] = high;
            int v = 0;
            for (int b = 0; b < 4; b++)
                if (levels.TryGetValue((byte)q[b], out bool on) && on)
                    v |= 1 << b;
            if (values.Count == 0 || values[^1] != v)
                values.Add(v);
        }
        return [.. values];
    }

    [Fact]
    public async Task The_board_timer_paces_the_counter_one_cycle_per_cycle_issued()
    {
        var (design, map) = Contador();
        var (board, session) = Connect(Rev1);
        var clock = new MapClock { Port = "clk", Source = ClockKind.Timer, Hz = 100 };
        var leds = new Leds();
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { Clock = clock, Wrote = leds.Wrote });
        var (summary, _) = await RunFor(board, session, runner, () => Task.FromResult(board.Issued >= 60), "60 cycles of the board timer");

        var c = summary.Clock!;
        Assert.True(summary.Ending == "stopped by the user", $"run ended with «{summary.Ending}»; expected «stopped by the user».");
        Assert.True(c.Applied == c.Issued && c.Lost == 0,
            $"every issued cycle must be applied and none lost: issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.");
        var start = board.ClockStarts.Single();
        Assert.True(start.Source == ClockSource.Timer && start.MilliHz == 100_000 && start.Window == 10,
            $"CLOCK_START should ask the timer for 100 Hz with a window of 10 (100 Hz × 100 ms); got {start}.");
        var values = leds.Values();
        // The LEDs show the count after each cycle: 1, 2, 3… with none skipped, ending at applied mod 16.
        for (int i = 1; i < values.Length; i++)
            Assert.True(values[i] == (values[i - 1] + 1) % 16,
                $"the LEDs went from {values[i - 1]} to {values[i]} (cycle skipped or repeated); sequence: {string.Join(",", values)}.");
        Assert.True(values.Length > 0 && values[^1] == c.Applied % 16,
            $"after {c.Applied} cycles the LEDs should show {c.Applied % 16}; they show {(values.Length > 0 ? values[^1] : -1)}.");
        Assert.True(c.MeasuredHz is > 50 and < 150, $"the fake board's timer at 100 Hz measured {c.MeasuredHz} Hz.");
    }

    [Fact]
    public async Task A_fast_timer_waits_for_the_pc_and_loses_no_cycle()
    {
        var (design, map) = Contador();
        var (board, session) = Connect(Rev1);
        // 2 kHz with 1 ms of allowed lag: a window of 2 cycles, which a host can only keep with the board waiting.
        var clock = new MapClock { Port = "clk", Source = ClockKind.Timer, Hz = 2000, MaxLagMs = 1 };
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { Clock = clock });
        var (summary, _) = await RunFor(board, session, runner, () => Task.FromResult(board.Issued >= 300), "300 cycles at 2 kHz");
        var c = summary.Clock!;
        Assert.True(c.Waits > 0, $"with a window of 2 the board must have waited for the PC; waits {c.Waits}, issued {c.Issued}.");
        Assert.True(c.Lost == 0 && c.Applied == c.Issued,
            $"a timer never loses a cycle: issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.");
    }

    [Fact]
    public async Task A_pin_clock_steps_exactly_and_counts_edges_beyond_the_window_as_lost()
    {
        var (design, map) = Contador();
        var (board, session) = Connect(Rev1);
        // A button on GPIO15 (falling edge, pull-up): one cycle per press; window 1.
        var clock = new MapClock { Port = "clk", Source = ClockKind.Pin, Pin = "GPIO15", Edge = ClockEdge.Falling, Pull = Pull.Up, DebounceMs = 20 };
        var leds = new Leds();
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { Clock = clock, Wrote = leds.Wrote });
        int pressed = 0, lost = 0;
        async Task<bool> Step()
        {
            if (pressed < 10)
            {
                // Press, then wait for the host to apply it before the next press: a person at human speed.
                if (board.ClockStarts.Count == 0)
                    return false;
                if (await board.PulseClockPinAsync())
                    pressed++;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (board.ClockDones.LastOrDefault() < pressed && DateTime.UtcNow < deadline)
                    await Task.Delay(5);
                return false;
            }
            // Then three fast edges with the window full: the first is issued, the next two are lost.
            if (lost == 0)
            {
                for (int i = 0; i < 3; i++)
                    if (!await board.PulseClockPinAsync())
                        lost++;
            }
            return true;
        }
        var (summary, _) = await RunFor(board, session, runner, Step, "10 presses and 3 fast edges");
        var c = summary.Clock!;
        Assert.True(lost == 2 && c.Lost == 2, $"3 edges with a window of 1 and no CLOCK_DONE between: 1 issued, 2 lost; the board lost {lost}, the summary says {c.Lost}.");
        Assert.True(c.Issued == 11 && c.Applied == 11, $"10 presses + 1 fast edge = 11 cycles; issued {c.Issued}, applied {c.Applied}.");
        var values = leds.Values();
        Assert.True(values.Length > 0 && values[^1] == 11, $"after 11 cycles the counter should show 11; LEDs went {string.Join(",", values)}.");
    }

    [Fact]
    public async Task A_board_without_the_clock_is_refused_with_what_to_do()
    {
        var (design, map) = Contador();
        var (board, session) = Connect(caps: null); // firmware 0.1.0: no capabilities in its hello
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = board.RunAsync(cts.Token);
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { Clock = new MapClock { Port = "clk", Hz = 10 } });
        var ex = await Assert.ThrowsAsync<BoardException>(() => runner.RunAsync(session, cts.Token));
        Assert.True(ex.Message.Contains("0.1.0", StringComparison.Ordinal) && ex.Message.Contains("--clock pc", StringComparison.Ordinal)
                    && ex.Message.Contains("pio run", StringComparison.Ordinal),
            $"the error should name the firmware, how to flash it and the --clock pc way out: {ex.Message}");
        Assert.True(board.Resets >= 2, $"the pins must go back to inputs after the refusal; resets: {board.Resets}.");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A_board_that_restarts_mid_run_ends_it_with_a_clear_error()
    {
        var (design, map) = Contador();
        var (board, session) = Connect(Rev1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = board.RunAsync(cts.Token);
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { Clock = new MapClock { Port = "clk", Hz = 100 } });
        var run = runner.RunAsync(session, cts.Token);
        await BridgeTests.WaitUntil(() => board.Issued >= 3, run, "the board clock to issue 3 cycles");
        // Its clock stops with it: only the keep-alive PING still goes out, and it must be enough to notice.
        board.Restart();
        var ex = await Assert.ThrowsAsync<BoardException>(() => run);
        Assert.True(!cts.IsCancellationRequested && ex.Message.Contains("no session", StringComparison.Ordinal)
                    && ex.Message.Contains("start the run again", StringComparison.Ordinal),
            $"a restarted board must end the run before the 20 s limit, saying it lost its session and what to do; got «{ex.Message}».");
        await session.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NO_SESSION_says_whether_this_PCs_silence_or_a_restart_ended_the_session(bool silent)
    {
        var (board, session) = Connect(Rev1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = board.RunAsync(cts.Token);
        await session.HelloAsync(TimeSpan.FromSeconds(2));
        if (silent)
            await Task.Delay(session.Timeout + TimeSpan.FromMilliseconds(200)); // longer than the board's limit (3 s over USB)
        board.Restart(); // the fake board ends the session either way: only the PC's silence before it differs
        var ex = await Assert.ThrowsAsync<BoardException>(() => session.ResetAsync(TimeSpan.FromSeconds(2)));
        string expected = silent ? "the board ended the session for that silence" : "the board restarted";
        Assert.True(ex.Message.Contains(expected, StringComparison.Ordinal),
            $"after {(silent ? "a silence longer than the board's limit" : "a restart within it")}, NO_SESSION must say «{expected}»; got «{ex.Message}».");
        await session.DisposeAsync();
    }

    // ---- Which clock: the CLI's choice (D-HW13) ----

    private static BoardHello Hello(BoardCapabilities caps) =>
        new(0, new Version(0, 2, 0), FirmwareVariant.Debug, "esp32-devkitc") { Capabilities = caps };

    [Fact]
    public void By_default_the_board_generates_the_designs_clock_at_4_hz()
    {
        var (design, map) = Contador();
        var notes = new List<string>();
        var clock = ClockChoice.Resolve(null, map, design, Hello(Rev1), notes.Add);
        Assert.True(clock is { Port: "clk", Source: ClockKind.Timer, Hz: 4.0 }, $"expected the board timer at 4 Hz on clk; got {clock}.");
        Assert.True(notes.Any(n => n.Contains("--clock", StringComparison.Ordinal)), $"the person should be told how to change it; notes: {string.Join(" | ", notes)}");
    }

    [Fact]
    public void Old_firmware_falls_back_to_the_pc_clock_and_says_so()
    {
        var (design, map) = Contador();
        var notes = new List<string>();
        var clock = ClockChoice.Resolve(null, map, design, Hello(BoardCapabilities.None), notes.Add);
        Assert.True(clock is null, $"without a board clock the PC must drive clk; got {clock}.");
        Assert.True(notes.Any(n => n.Contains("pio run", StringComparison.Ordinal)), $"the note should say how to get the board clock: {string.Join(" | ", notes)}");
    }

    [Theory]
    [InlineData("pc", null)]
    [InlineData("timer:50", "timer 50 rising none 0")]
    [InlineData("pin:GPIO0:falling:up:20ms", "pin  falling up 20")]
    public void The_clock_option_is_read_as_written(string option, string? expected)
    {
        var (design, map) = Contador();
        var clock = ClockChoice.Resolve(option, map, design, Hello(Rev1), _ => { });
        string? got = clock is null ? null
            : $"{clock.Source.ToString().ToLowerInvariant()} {clock.Hz} {clock.Edge.ToString().ToLowerInvariant()} {clock.Pull.ToString().ToLowerInvariant()} {clock.DebounceMs}";
        Assert.True(got == expected, $"--clock {option}: expected «{expected ?? "PC clock"}», got «{got ?? "PC clock"}».");
    }

    [Theory]
    [InlineData("timer:abc", "not a frequency")]
    [InlineData("pin:GPIO0:sideways", "not falling, rising")]
    [InlineData("oscillator", "write pc, timer:HZ")]
    public void A_wrong_clock_option_says_what_to_write(string option, string expected)
    {
        var (design, map) = Contador();
        var ex = Assert.Throws<BridgeException>(() => ClockChoice.Resolve(option, map, design, Hello(Rev1), _ => { }));
        Assert.True(ex.Message.Contains(expected, StringComparison.Ordinal), $"--clock {option}: the error should contain «{expected}»: {ex.Message}");
    }

    // ---- The map's clock section ----

    [Theory]
    [InlineData("{ \"port\": \"q\" }", "is an output of the design")]
    [InlineData("{ \"port\": \"rst\" }", "is also fed by binding #5")]
    [InlineData("{ \"port\": \"clk\", \"source\": \"pin\" }", "needs \"pin\"")]
    [InlineData("{ \"port\": \"clk\", \"source\": \"pin\", \"pin\": \"GPIO13\" }", "already used by binding #6")]
    [InlineData("{ \"port\": \"clk\", \"echoPin\": \"GPIO34\" }", "cannot be an output")]
    [InlineData("{ \"port\": \"clk\", \"hz\": 0 }", "above 0")]
    [InlineData("{ \"port\": \"clk\", \"maxLagMs\": 0 }", "maxLagMs")]
    public void A_wrong_clock_section_names_the_map_the_port_and_why(string clockJson, string expected)
    {
        var (design, _) = Contador();
        string json = File.ReadAllText(Path.Combine(Dir("maps"), "contador-esp32.json")).TrimEnd().TrimEnd('}') + $", \"clock\": {clockJson} }}";
        string path = Path.Combine(Path.GetTempPath(), $"kmila-clock-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        try
        {
            var problems = PinMap.Load(path).Validate(Esp32, design.Ports);
            Assert.True(problems.Any(p => p.Contains(expected, StringComparison.Ordinal) && p.StartsWith($"{path}: clock", StringComparison.Ordinal)),
                $"clock {clockJson}: expected a problem «{path}: clock … {expected}»; got:\n  {string.Join("\n  ", problems)}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_window_follows_the_frequency_and_the_allowed_lag()
    {
        (MapClock Clock, uint Window)[] cases =
        [
            (new MapClock { Port = "clk" }, 1),                          // 4 Hz × 100 ms
            (new MapClock { Port = "clk", Hz = 50 }, 5),
            (new MapClock { Port = "clk", Hz = 10_000 }, 1000),
            (new MapClock { Port = "clk", Source = ClockKind.Pin, Pin = "GPIO0" }, 1), // a button: no expected frequency
        ];
        foreach (var (clock, window) in cases)
            Assert.True(clock.Window == window, $"{clock.Source} at {clock.EffectiveHz?.ToString() ?? "?"} Hz, lag {clock.MaxLagMs} ms: window {window} expected, got {clock.Window}.");
    }
}
