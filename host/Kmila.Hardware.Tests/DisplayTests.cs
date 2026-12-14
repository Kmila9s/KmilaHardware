using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>7-segment displays: read like Visual mode's widgets, configured on the board, fed end to end.</summary>
public class DisplayTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");

    private static (LoadedDesign Design, PinMap Map) Contador9999() =>
        (DesignLoader.Load([Path.Combine(Dir("designs"), "contador_9999.vhdl")]),
         PinMap.Load(Path.Combine(Dir("maps"), "contador_9999-esp32.json")));

    // ---- Reading the design as the widgets do ----

    [Theory]
    [InlineData("0000001", true, 0x3F)]  // Contador_9999's 0 on a common anode: a..f lit
    [InlineData("0000110", true, 0x4F)]  // its 3: a, b, c, d, g
    [InlineData("1111110", false, 0x3F)] // a 0 on a common cathode
    [InlineData("UUUUUUU", false, 0x00)] // unknown segments do not light on a cathode (the widget reads '1' only)
    public void Segment_bits_light_as_the_widget_shows_them(string abcdefg, bool anode, int expected)
    {
        byte got = DisplayFeeder.LitMask(abcdefg, anode);
        Assert.True(got == expected, $"{abcdefg} ({(anode ? "anode" : "cathode")}): segments lit expected 0x{expected:X2}, got 0x{got:X2}.");
    }

    [Theory]
    [InlineData("0011", "hex", 0x4F)]
    [InlineData("1010", "hex", 0x77)]
    [InlineData("1010", "dec", 0x00)] // dec blanks above 9
    [InlineData("0X01", "hex", 0x00)] // an unknown bit blanks
    public void Decoded_digits_use_kmilas_patterns(string nibble, string mode, int expected)
    {
        byte got = DisplayFeeder.Decoded(nibble, mode);
        Assert.True(got == expected, $"{nibble} in {mode}: expected 0x{expected:X2}, got 0x{got:X2}.");
    }

    [Fact]
    public void A_mux_display_reads_segments_and_the_selected_digit_from_the_bindings()
    {
        var (_, map) = Contador9999();
        var values = new Dictionary<string, string>();
        void Drive(string segmentos, string anodos)
        {
            for (int i = 0; i < 7; i++)
                values[$"segmentos[{6 - i}]"] = segmentos[i].ToString(); // segmentos(6 downto 0) = abcdefg
            for (int i = 0; i < 4; i++)
                values[$"anodos[{3 - i}]"] = anodos[i].ToString();
            values["segmentos"] = segmentos;
            values["anodos"] = anodos;
        }
        var feeder = new DisplayFeeder(0, map.Displays[0], b => values.GetValueOrDefault(b, ""), p => values.GetValueOrDefault(p, ""));
        Drive("0000110", "1110"); // digit 0 shows 3
        Assert.True(feeder.Sample(), "the first state of the design must be queued.");
        Drive("0000001", "1101"); // digit 1 shows 0
        feeder.Sample();
        Assert.False(feeder.Sample(), "an unchanged design must not queue anything.");
        var states = feeder.TakeFeed();
        string got = string.Join(" ", states.Select(s => $"{s.Segments:X2}/{s.Selected}"));
        Assert.True(got == "4F/1 3F/2", $"expected 4F on digit 0 then 3F on digit 1 (segments/selected mask); got {got}.");
    }

    [Fact]
    public void The_board_gets_the_physical_wiring_and_the_designs_polarity_by_default()
    {
        var (_, map) = Contador9999();
        var config = DisplayFeeder.ConfigFor(0, map.Displays[0], Esp32);
        string segs = string.Join(",", config.SegmentPins);
        string digits = string.Join(",", config.DigitPins);
        var expected = DisplayFlags.SegmentsActiveLow | DisplayFlags.DigitsActiveLow | DisplayFlags.Persistence;
        Assert.True(segs == "18,19,21,22,23,25,26,255" && digits == "27,32,33,14" && config.Flags == expected && config.RefreshHz == 100,
            $"expected segments 18..26 + no dp, digits 27,32,33,14, flags {expected}, 100 Hz; got segments {segs}, digits {digits}, flags {config.Flags}, {config.RefreshHz} Hz.");
    }

    // ---- The map's displays section ----

    [Theory]
    [InlineData("\"type\": \"lcd\"", "unknown type")]
    [InlineData("\"digitPins\": [ \"GPIO27\", \"GPIO32\", \"GPIO33\" ]", "has 3 pin(s); this display has 4")]
    [InlineData("\"digitPins\": [ \"GPIO27\", \"GPIO32\", \"GPIO33\", \"GPIO0\" ]", "already used by binding #1")]
    [InlineData("\"digitPins\": [ \"GPIO27\", \"GPIO32\", \"GPIO33\", \"GPIO34\" ]", "cannot be an output")]
    [InlineData("\"digitPins\": [ \"GPIO27\", \"GPIO32\", \"GPIO33\", \"GPIO2\" ]", "already used by the clock's echo")]
    [InlineData("\"refreshHz\": 5000", "refreshHz")]
    [InlineData("\"bindings\": { \"a\": \"segmentos[6]\" }", "has no \"b\"")]
    [InlineData("\"bindings\": { \"a\": \"reset\" }", "is an input of the design")]
    public void A_wrong_display_names_the_map_the_display_and_why(string replacement, string expected)
    {
        var (design, _) = Contador9999();
        string json = File.ReadAllText(Path.Combine(Dir("maps"), "contador_9999-esp32.json"));
        string key = replacement[..(replacement.IndexOf(':') + 1)];
        int at = json.IndexOf(key, json.IndexOf("\"displays\"", StringComparison.Ordinal), StringComparison.Ordinal);
        int end = key switch
        {
            "\"bindings\":" => json.IndexOf('}', at) + 1, // its values hold ']' (segmentos[6])
            "\"digitPins\":" => json.IndexOf(']', at) + 1,
            _ => json.IndexOfAny([',', '\n'], at),
        };
        json = json[..at] + replacement + json[end..];
        string path = Path.Combine(Path.GetTempPath(), $"kmila-display-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        try
        {
            var problems = PinMap.Load(path).Validate(Esp32, design.Ports);
            Assert.True(problems.Any(p => p.StartsWith($"{path}: display #1", StringComparison.Ordinal) && p.Contains(expected, StringComparison.Ordinal)),
                $"with {replacement}: expected a problem «{path}: display #1 … {expected}»; got:\n  {string.Join("\n  ", problems)}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_demo_map_is_valid_for_contador_9999()
    {
        var (design, map) = Contador9999();
        var problems = map.Validate(Esp32, design.Ports);
        Assert.True(problems.Count == 0, $"maps/contador_9999-esp32.json should be valid:\n  {string.Join("\n  ", problems)}");
    }

    // ---- End to end ----

    [Fact]
    public async Task Contador_9999_stepped_175_cycles_shows_0003_with_persistence()
    {
        var (design, map) = Contador9999();
        var (host, boardEnd) = PipeEnd.Create();
        var board = new FakeBoard(boardEnd, "esp32-devkitc", Esp32.Pins.Where(p => p.Reserved is null).Select(p => p.Number))
        {
            Capabilities = BoardClockTests.Rev1,
        };
        board.InputLevels[0] = true; // BOOT released: reset = '0'
        var session = new BoardSession(host, "fake-port");
        // An oscillator on GPIO15 expected at 1 kHz with 1 s of lag allowed: a window of 1000, so 175 edges all issue.
        var clock = new MapClock { Port = "clk", Source = ClockKind.Pin, Pin = "GPIO15", Hz = 1000, MaxLagMs = 1000 };
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { Clock = clock });
        using var boardCts = new CancellationTokenSource();
        var boardTask = board.RunAsync(boardCts.Token);
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(session, cts.Token);

        await BridgeTests.WaitUntil(() => board.ClockStarts.Count == 1, run, "the board clock to start");
        for (int i = 0; i < 175; i++)
            Assert.True(await board.PulseClockPinAsync(), $"edge {i + 1} of 175 was lost with a window of 1000.");
        await BridgeTests.WaitUntil(() => board.ClockDones.LastOrDefault() == 175, run, "Kmila to apply the 175 cycles");
        await cts.CancelAsync();
        var summary = await run;

        // What a person would see: per digit, the segments it last showed while selected (the board's persistence).
        var latched = new byte[4];
        var feeds = board.FeedSnapshot(0);
        foreach (var (segments, selected) in feeds)
            for (int d = 0; d < 4; d++)
                if ((selected & (1 << d)) != 0)
                    latched[d] = segments;
        // 175 cycles at CLK_FREQ = 50: the count went up 3 times, so 0003 (digit 0 is the units).
        string shown = string.Join(" ", latched.Reverse().Select(b => $"{b:X2}"));
        Assert.True(shown == "3F 3F 3F 4F", $"after 175 cycles the display should read 0003 (3F 3F 3F 4F); it shows {shown}; {feeds.Count} states fed.");
        Assert.True(feeds.All(f => f.Selected is 1 or 2 or 4 or 8),
            $"Contador_9999 selects one digit at a time; some fed state selects {string.Join(",", feeds.Select(f => f.Selected).Distinct())}.");
        Assert.True(summary.Clock is { Issued: 175, Applied: 175, Lost: 0 }, $"175 edges should be 175 cycles applied, none lost: {summary.Clock}.");
        Assert.True(summary.DisplayStatesMerged == 0, $"no display state should be merged at this pace; merged {summary.DisplayStatesMerged}.");
        await session.DisposeAsync();
        await boardCts.CancelAsync();
        await boardTask;
    }
}
