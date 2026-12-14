using System.Collections.Concurrent;
using System.IO.Ports;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>The real board is one: its tests never run at the same time (each opens its serial port).</summary>
[CollectionDefinition(Collection, DisableParallelization = true)]
public sealed class Esp32Board
{
    public const string Collection = "ESP32 board";
}

/// <summary>The theory form of <see cref="Esp32HardwareFactAttribute"/>: skipped, saying why, without KMILA_HW_PORT.</summary>
public sealed class Esp32HardwareTheoryAttribute : TheoryAttribute
{
    public Esp32HardwareTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)))
            Skip = $"needs a real ESP32 DevKit with the bridge firmware: set {Esp32HardwareFactAttribute.PortVariable} to its serial port.";
    }
}

/// <summary>
/// The board clock and the displays on the real ESP32 (HW-E2, plan tests 1–5), with no one at the board: BOOT
/// (GPIO0) is pressed through DTR, and the displays are checked from the pads the debug firmware reads back
/// (DISPLAY_TRACE), without a display wired. Needs KMILA_HW_PORT and the debug firmware 0.2.0.
/// </summary>
[Trait("Category", "Hardware")]
[Collection(Esp32Board.Collection)]
public class Esp32ClockHardwareTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");
    private static readonly byte[] Q = [2, 4, 16, 17];

    private sealed class Rig : IAsyncDisposable
    {
        public required string Port { get; init; }
        public required SerialPort Serial { get; init; }
        public required BoardSession Session { get; init; }
        public ConcurrentQueue<string> Logs { get; } = new();
        public ConcurrentQueue<IReadOnlyList<(byte Pin, bool High)>> Writes { get; } = new();
        public ConcurrentQueue<DisplayTrace> Traces { get; } = new();

        public static async Task<Rig> OpenAsync()
        {
            string port = Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)!;
            var serial = SerialLink.OpenPort(port);
            serial.RtsEnable = false;
            serial.DtrEnable = false;
            var session = new BoardSession(serial.BaseStream, port);
            var hello = await session.HelloAsync(TimeSpan.FromSeconds(3));
            Assert.True(hello.BoardId == Esp32.Id && hello.Capabilities.Has(BoardFeatures.ClockTimer | BoardFeatures.ClockPin | BoardFeatures.Display),
                $"{port}: these tests need the bridge firmware 0.2.0 on an {Esp32.Id}; the board says «{hello.BoardId}», firmware {hello.Firmware}, " +
                $"capabilities {hello.Capabilities.Features}. Flash it: cd firmware && pio run -e esp32dev_debug -t upload.");
            return new Rig { Port = port, Serial = serial, Session = session };
        }

        public BridgeOptions Options(MapClock clock) => new()
        {
            Clock = clock,
            Log = Logs.Enqueue,
            Wrote = Writes.Enqueue,
            DisplayTraced = Traces.Enqueue,
        };

        /// <summary>The count on the LEDs after each WRITE, from the first to the last.</summary>
        public int[] LedValues()
        {
            var levels = new Dictionary<byte, bool>();
            var values = new List<int>();
            foreach (var write in Writes)
            {
                foreach (var (pin, high) in write)
                    levels[pin] = high;
                int v = Q.Select((pin, bit) => levels.TryGetValue(pin, out bool on) && on ? 1 << bit : 0).Sum();
                if (values.Count == 0 || values[^1] != v)
                    values.Add(v);
            }
            return [.. values];
        }

        /// <summary>Presses BOOT (GPIO0 low) through DTR, as esptool does; RTS stays released so the chip is not reset.</summary>
        public void Boot(bool pressed) => Serial.DtrEnable = pressed;

        public string Context() => $" Board log: {string.Join(" | ", Logs.TakeLast(20))}.";

        public async ValueTask DisposeAsync()
        {
            Serial.DtrEnable = false;
            await Session.DisposeAsync();
            Serial.Dispose();
        }
    }

    private static LoadedDesign Contador() => DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]);
    private static PinMap ContadorMap() => PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json"));

    private static async Task<BridgeSummary> RunFor(BridgeRunner runner, Rig rig, TimeSpan time)
    {
        using var cts = new CancellationTokenSource(time);
        return await runner.RunAsync(rig.Session, cts.Token);
    }

    private static void AssertConsecutive(Rig rig, uint applied)
    {
        var values = rig.LedValues();
        for (int i = 1; i < values.Length; i++)
            Assert.True(values[i] == (values[i - 1] + 1) % 16,
                $"the LEDs went from {values[i - 1]} to {values[i]} (a cycle skipped or repeated); sequence: {string.Join(",", values)}.{rig.Context()}");
        Assert.True(values.Length > 0 && values[^1] == applied % 16,
            $"after {applied} cycles the LEDs should show {applied % 16}; they show {(values.Length > 0 ? values[^1] : -1)}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test1_the_board_timer_at_50_hz_paces_the_counter_exactly()
    {
        await using var rig = await Rig.OpenAsync();
        var runner = new BridgeRunner(Contador(), Esp32, ContadorMap(), rig.Options(new MapClock { Port = "clk", Hz = 50 }));
        var summary = await RunFor(runner, rig, TimeSpan.FromSeconds(5));
        var c = summary.Clock!;
        Assert.True(c.Applied == c.Issued && c.Lost == 0 && c.Issued >= 200,
            $"5 s at 50 Hz: every issued cycle applied, none lost, about 250 issued; issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.{rig.Context()}");
        // The timer itself is exact; if the PC fell behind, the waits lower the pace and the summary says so.
        Assert.True(c.TimerHz is { } hz && Math.Abs(hz - 50) <= 0.5,
            $"the board's timer, waits left out, should give 50 Hz ± 1 %; it gave {c.TimerHz} Hz (pace {c.MeasuredHz} Hz, " +
            $"{c.Waits} wait(s) of {c.Waited.TotalMilliseconds:0} ms in {c.Span.TotalSeconds:0.00} s).{rig.Context()}");
        Assert.True(c.Waits > 0 || c.MeasuredHz is { } pace && Math.Abs(pace - 50) <= 0.5,
            $"without waits the pace must be the timer's 50 Hz ± 1 %; it was {c.MeasuredHz} Hz.{rig.Context()}");
        AssertConsecutive(rig, c.Applied);
    }

    [Esp32HardwareTheory]
    [InlineData(2000)]
    [InlineData(10000)]
    public async Task Test2_a_fast_timer_waits_for_the_pc_and_never_loses_a_cycle(int hz)
    {
        await using var rig = await Rig.OpenAsync();
        var runner = new BridgeRunner(Contador(), Esp32, ContadorMap(), rig.Options(new MapClock { Port = "clk", Hz = hz }));
        var summary = await RunFor(runner, rig, TimeSpan.FromSeconds(3));
        var c = summary.Clock!;
        Assert.True(c.Lost == 0 && c.Applied == c.Issued,
            $"{hz} Hz: a timer never loses a cycle and the run ends with all applied; issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.{rig.Context()}");
        if (c.MeasuredHz is { } measured && measured < hz * 0.99)
            Assert.True(c.Waits > 0,
                $"{hz} Hz gave only {measured:0} Hz, so the board must have waited for the PC and said so; it reports {c.Waits} waits.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test3_BOOT_as_the_clock_steps_exactly_ten_cycles()
    {
        await using var rig = await Rig.OpenAsync();
        // rst is not bound (it stays '0'): BOOT is the clock. DTR gives clean edges; 2 ms of debounce is plenty.
        var map = ContadorMap() with { Bindings = [.. ContadorMap().Bindings.Where(b => b.Port != "rst")] };
        var clock = new MapClock { Port = "clk", Source = ClockKind.Pin, Pin = "GPIO0", Edge = ClockEdge.Falling, Pull = Pull.Up, DebounceMs = 2 };
        var runner = new BridgeRunner(Contador(), Esp32, map, rig.Options(clock));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(rig.Session, cts.Token);
        try
        {
            await BridgeTests.WaitUntil(() => rig.Logs.Any(l => l.Contains("GPIO0 (falling", StringComparison.Ordinal)), run, "the board clock on GPIO0 to start" + rig.Context());
            for (int i = 0; i < 10; i++)
            {
                rig.Boot(true);
                await Task.Delay(60);
                rig.Boot(false);
                await Task.Delay(120);
            }
            await Task.Delay(300);
        }
        finally
        {
            rig.Boot(false);
            await cts.CancelAsync();
        }
        var summary = await run;
        var c = summary.Clock!;
        Assert.True(c.Issued == 10 && c.Applied == 10 && c.Lost == 0,
            $"10 presses of BOOT are 10 cycles; issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.{rig.Context()}");
        AssertConsecutive(rig, 10);
    }

    [Esp32HardwareFact]
    public async Task Test4_BOOT_resets_the_counter_running_on_the_board_clock()
    {
        await using var rig = await Rig.OpenAsync();
        var runner = new BridgeRunner(Contador(), Esp32, ContadorMap(), rig.Options(new MapClock { Port = "clk", Hz = 20 }));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(rig.Session, cts.Token);
        int Last() => rig.LedValues() is { Length: > 0 } v ? v[^1] : -1;
        try
        {
            await BridgeTests.WaitUntil(() => Last() >= 3, run, "the counter to reach 3 on the LEDs" + rig.Context());
            rig.Boot(true);
            await BridgeTests.WaitUntil(() => Last() == 0, run, "the LEDs to show 0 with BOOT held" + rig.Context());
            await Task.Delay(500); // ten cycles at 20 Hz
            Assert.True(Last() == 0, $"with BOOT held the counter must stay at 0 for ten cycles; the LEDs show {Last()}.{rig.Context()}");
            rig.Boot(false);
            await BridgeTests.WaitUntil(() => Last() >= 2, run, "the counter to count again after releasing BOOT" + rig.Context());
        }
        finally
        {
            rig.Boot(false);
            await cts.CancelAsync();
        }
        var summary = await run;
        Assert.True(summary.Clock is { Lost: 0 } c && c.Applied == c.Issued, $"the run must end with every cycle applied: {summary.Clock}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test5_the_board_scans_contador_9999_steadily_without_a_display()
    {
        await using var rig = await Rig.OpenAsync();
        var design = DesignLoader.Load([Path.Combine(Dir("designs"), "contador_9999.vhdl")]);
        var demo = PinMap.Load(Path.Combine(Dir("maps"), "contador_9999-esp32.json"));
        // BOOT steps the clock (reset unbound, so '0'); the board reads its pads back to show what a display would.
        var map = demo with { Bindings = [], Displays = [demo.Displays[0] with { Trace = true }] };
        // A window of 500 cycles (50 Hz × 10 s): a busy host may fall behind, but no press is lost.
        var clock = new MapClock { Port = "clk", Source = ClockKind.Pin, Pin = "GPIO0", Edge = ClockEdge.Falling, Pull = Pull.Up, DebounceMs = 1, Hz = 50, MaxLagMs = 10_000 };
        var runner = new BridgeRunner(design, Esp32, map, rig.Options(clock));
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(rig.Session, cts.Token);
        DisplayTrace? after = null;
        try
        {
            await BridgeTests.WaitUntil(() => rig.Logs.Any(l => l.Contains("GPIO0 (falling", StringComparison.Ordinal)), run, "the board clock on GPIO0 to start" + rig.Context());
            for (int i = 0; i < 175; i++)
            {
                rig.Boot(true);
                await Task.Delay(8);
                rig.Boot(false);
                await Task.Delay(8);
            }
            int seen = rig.Traces.Count;
            await BridgeTests.WaitUntil(() => rig.Traces.Count >= seen + 3, run, "three display traces after the 175 cycles" + rig.Context());
            after = rig.Traces.Last();
        }
        finally
        {
            rig.Boot(false);
            await cts.CancelAsync();
        }
        var summary = await run;
        Assert.True(summary.Clock is { Issued: 175, Applied: 175 },
            $"175 presses of BOOT should be 175 cycles applied: {summary.Clock}.{rig.Context()}");

        foreach (var t in rig.Traces)
        {
            Assert.True(t.Samples.Count == 4 && t.SlotMicros == 2500,
                $"a trace of 4 digits at 100 scans/s has 4 slots of 2500 µs; got {t.Samples.Count} of {t.SlotMicros} µs.");
            for (int slot = 0; slot < 4; slot++)
            {
                // Digits are selected low (PNP): in slot k only digit k's pad is low.
                byte selected = (byte)(~t.Samples[slot].DigitPads & 0x0F);
                Assert.True(selected == 1 << slot,
                    $"slot {slot} should select only digit {slot}; the pads select 0x{selected:X} (digit pads 0x{t.Samples[slot].DigitPads:X2}).");
            }
        }
        // After 175 cycles at CLK_FREQ = 50 the count is 3: digits 0003, segments lit = pads low (common anode).
        string shown = string.Join(" ", after!.Samples.Reverse().Select(s => $"{(byte)(~s.SegmentPads & 0x7F):X2}"));
        Assert.True(shown == "3F 3F 3F 4F", $"the pads should show 0003 (3F 3F 3F 4F, thousands first); they show {shown}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test6_a_board_reset_mid_run_ends_the_run_with_a_clear_error()
    {
        await using var rig = await Rig.OpenAsync();
        var runner = new BridgeRunner(Contador(), Esp32, ContadorMap(), rig.Options(new MapClock { Port = "clk", Hz = 20 }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = runner.RunAsync(rig.Session, cts.Token);
        await BridgeTests.WaitUntil(() => rig.LedValues().Length >= 3, run, "the counter to count on the board clock" + rig.Context());
        rig.Serial.RtsEnable = true; // EN low: the chip resets, as if the cable were pulled out
        await Task.Delay(100);
        rig.Serial.RtsEnable = false;
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => run);
        Assert.True(ex is BoardException && !cts.IsCancellationRequested,
            $"a reset board must end the run with a BoardException before the 30 s limit; got {ex.GetType().Name}: «{ex.Message}».{rig.Context()}");
        Assert.True(ex.Message.Contains(rig.Port, StringComparison.Ordinal),
            $"the error must name the port {rig.Port}: «{ex.Message}».");
    }
}
