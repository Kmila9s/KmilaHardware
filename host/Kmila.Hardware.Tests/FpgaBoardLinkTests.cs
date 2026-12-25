using System.Buffers.Binary;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// E5.1: the pins of a .kbit for a board (docs/KVFPGA.md «Pines»). The map's bindings, checked as the bridge checks
/// them, become the bitstream's pin section; on-board parts are named as on the board (LED, BOOT) with their polarity
/// (D-HW29); what the board's FPGA cannot do (displays scanned by the bridge, the clock's echo) is said with what to do.
/// </summary>
public class FpgaBoardLinkTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);
    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");

    // 003-counter-8bit of the bench: counter(clk, n_rst : in; cout : out 8 bits).
    private static Bitstream Counter()
    {
        string path = Path.Combine(Dir("conformance"), "kvfpga", "bench", "003-counter-8bit.json.gz");
        var netlist = new YosysJsonSource(FpgaFiles.ReadText(path), path).Read("counter");
        return BitstreamCompiler.Compile(netlist).Bitstream;
    }

    private static PinBinding Out(string port, string pin) => new() { Port = port, Pin = pin, Dir = BindingDirection.Out };

    private static PinMap Map(params PinBinding[] bindings) =>
        new() { Board = "esp32-devkitc", Bindings = bindings, Source = "test-map.json" };

    [Fact]
    public void Bindings_become_the_pin_section_with_parts_by_name_and_their_polarity()
    {
        var b = Counter();
        var map = Map(Out("cout[0]", "LED"), Out("cout[1]", "GPIO4"),
            new PinBinding { Port = "n_rst", Pin = "BOOT", Dir = BindingDirection.In, Pull = Pull.Up }) with
        {
            Clock = new MapClock { Port = "clk", Source = ClockKind.Timer, Hz = 2 },
        };
        var problems = BoardLink.Apply(b, map, Esp32);
        int cout = b.Ports.FindIndex(p => p.Name == "cout"), nRst = b.Ports.FindIndex(p => p.Name == "n_rst");
        FpgaPin[] expected = [new(cout, 0, 2, false), new(cout, 1, 4, false), new(nRst, 0, 0, true, Pull.Up)];
        Assert.True(problems.Count == 0 && b.Pins.SequenceEqual(expected),
            $"problems: {string.Join(" | ", problems)}; pins {string.Join(", ", b.Pins)}; expected LED = GPIO2 active high, GPIO4, " +
            "and BOOT = GPIO0 active low (the button pulls to ground) with its pull-up.");

        byte[] image = b.ToBytes();
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(image.Length - 4));
        using var fpga = NativeFpga.Open(image, "counter with pins");
        Assert.True(flags == 3u,
            $"BOOT's flags in the .kbit are {flags}; expected 3 (bit 0 active low, bit 1 pull-up), and the core opened the image.");
    }

    // The .kbit files the board's tests run: firmware/test/test_fpga (the counter) and the HIL tests on the real board
    // (Esp32FpgaHardwareTests: the counter and the LFSR). The PC's compiler and linker, read by the board's code.
    [Theory]
    [InlineData("counter8-esp32.kbit", "003-counter-8bit", "counter", "counter8-fpga-esp32.json")]
    [InlineData("lfsr8-esp32.kbit", "139-lfsr-through-fn", "lfsr_fn", "lfsr8-fpga-esp32.json")]
    public void The_board_kbits_the_board_tests_run_are_current(string kbit, string bench, string top, string map) =>
        AssertBoardKbitCurrent(kbit, $"bench/{bench}.json.gz", top, map);

    // The designs with the board's blocks (conformance/kvfpga/blocks, HW-E6): the board's tests run their .kbit files
    // (firmware/test/test_fpga, Esp32BlocksHardwareTests).
    [Theory]
    [InlineData("uart_probe", "uart-probe-fpga-esp32.json")]
    [InlineData("uart_probe_fast", "uart-probe-fast-fpga-esp32.json")]
    [InlineData("pwm_probe", "pwm-probe-fpga-esp32.json")]
    [InlineData("pwm_probe_slow", "pwm-probe-slow-fpga-esp32.json")]
    [InlineData("espnow_probe", "espnow-probe-fpga-esp32.json")]
    [InlineData("espnow_probe_nobody", "espnow-probe-fpga-esp32.json")]
    [InlineData("udp_echo", "net-echo-fpga-esp32.json")]
    [InlineData("ble_echo", "net-echo-fpga-esp32.json")]
    public void The_board_kbits_with_blocks_are_current(string top, string map) =>
        AssertBoardKbitCurrent($"{top}-esp32.kbit", $"blocks/{top}.json.gz", top, map);

    // A design with ports that have an enable (conformance/kvfpga/tristate, HW-E10): the board's tests run its .kbit
    // (firmware/test/test_fpga, Esp32FpgaHardwareTests.TriState).
    [Theory]
    [InlineData("open_drain", "open-drain-fpga-esp32.json")]
    [InlineData("tri_buffer", "tri-buffer-fpga-esp32.json")]
    public void The_board_kbits_with_an_enable_are_current(string top, string map) =>
        AssertBoardKbitCurrent($"{top}-esp32.kbit", $"tristate/{top}.json.gz", top, map);

    // conformance/kvfpga/tristate: open_drain (clk, pull_low : in; sda : inout; level : out; held : out 4 bits) and
    // tri_buffer (y : a tri-state output, among others).
    private static Bitstream TriStateCase(string top)
    {
        string path = Path.Combine(Dir("conformance"), "kvfpga", "tristate", top + ".json.gz");
        return BitstreamCompiler.Compile(new YosysJsonSource(FpgaFiles.ReadText(path), path).Read(top)).Bitstream;
    }

    private static PinBinding Bind(string port, string pin, BindingDirection dir, Pull pull = Pull.None) =>
        new() { Port = port, Pin = pin, Dir = dir, Pull = pull };

    [Fact]
    public void An_inout_is_bound_inout_with_its_pull_and_a_tri_state_output_may_take_a_pull()
    {
        var b = TriStateCase("open_drain");
        var problems = BoardLink.Apply(b, Map(Bind("sda", "GPIO13", BindingDirection.Inout, Pull.Up), Out("level", "LED")), Esp32);
        int sda = b.Ports.FindIndex(p => p.Name == "sda"), level = b.Ports.FindIndex(p => p.Name == "level");
        FpgaPin[] expected = [new(sda, 0, 13, false, Pull.Up), new(level, 0, 2, false)];
        Assert.True(problems.Count == 0 && b.Pins.SequenceEqual(expected),
            $"problems: {string.Join(" | ", problems)}; pins {string.Join(", ", b.Pins)}; expected sda on GPIO13 with its pull-up " +
            "(read while the design releases it) and level on the LED.");
        using (NativeFpga.Open(b.ToBytes(), "open_drain with pins")) { }  // the core takes a pin on an inout

        var tri = TriStateCase("tri_buffer");
        problems = BoardLink.Apply(tri, Map(Bind("y", "GPIO13", BindingDirection.Out, Pull.Down)), Esp32);
        int y = tri.Ports.FindIndex(p => p.Name == "y");
        Assert.True(problems.Count == 0 && tri.Pins.SequenceEqual([new FpgaPin(y, 0, 13, false, Pull.Down)]),
            $"a tri-state output's pin is an input while released, so it may take a pull; problems: {string.Join(" | ", problems)}; " +
            $"pins {string.Join(", ", tri.Pins)}.");
    }

    [Fact]
    public void An_inout_bound_one_way_on_a_pin_that_cannot_drive_or_with_a_pull_on_a_plain_output_is_refused_saying_why()
    {
        var problems = BoardLink.Apply(TriStateCase("open_drain"),
            Map(Bind("sda", "GPIO13", BindingDirection.In), Bind("held[0]", "GPIO4", BindingDirection.Inout),
                Bind("level", "LED", BindingDirection.Out, Pull.Up)), Esp32);
        string all = string.Join(" | ", problems);
        string[] expected =
        [
            "binding #1 (sda → GPIO13): 'sda' is an inout of the design: on the board's FPGA its pin is driven while the design enables it and read always (D-HW38); use \"dir\": \"inout\".",
            "binding #2 (held[0] → GPIO4): 'inout' drives a board pin while the design enables it and reads it always, which only an inout port of the board's FPGA does (kmila-board fpga build --map); 'held' is an output of the design; use \"dir\": \"out\".",
            "binding #3 (level → LED): \"pull\" applies to inputs, and to a pin the design releases (a tri-state output or an inout of the board's FPGA); 'level' always drives its pin.",
        ];
        Assert.True(problems.Count == expected.Length && expected.All(e => problems.Any(p => p.EndsWith(e, StringComparison.Ordinal))),
            $"expected exactly these {expected.Length} problems: {string.Join(" | ", expected)}; got {problems.Count}: {all}");

        problems = BoardLink.Apply(TriStateCase("open_drain"), Map(Bind("sda", "GPIO34", BindingDirection.Inout)), Esp32);
        Assert.True(problems.Count == 1 && problems[0].Contains("pin GPIO34 of", StringComparison.Ordinal) &&
                    problems[0].Contains("cannot be both an input and an output, as an inout needs", StringComparison.Ordinal),
            $"GPIO34 only reads: an inout there must be refused saying so; got {problems.Count}: {string.Join(" | ", problems)}");
    }

    [Fact]
    public void A_new_map_binds_an_inout_inout_and_the_bridge_refuses_it_saying_what_to_do()
    {
        string path = Path.Combine(Dir("conformance"), "kvfpga", "tristate", "open_drain.json.gz");
        var (ports, blocks) = BoardLink.Of(new YosysJsonSource(FpgaFiles.ReadText(path), path).Read("open_drain"));
        var map = PinMapDocument.New("esp32-devkitc", ports, blocks, "clk");
        string dirs = string.Join(", ", map.Bindings.Select(b => $"{b.Port} {b.Dir}"));
        Assert.True(dirs == "pull_low in, sda inout, level out, held[0] out, held[1] out, held[2] out, held[3] out",
            $"a new map of open_drain must bind sda as inout and the rest by their direction; got {dirs}.");

        // The bridge's ports (the RTL simulator's) have no enable: an inout there is not the board FPGA's.
        DesignPort[] bridgePorts = [new("sda", true, true, 1)];
        var problems = Map(Bind("sda", "GPIO13", BindingDirection.Inout)).Validate(Esp32, bridgePorts);
        Assert.True(problems.Count == 1 && problems[0].Contains("an inout of a design the bridge runs, which does not handle 'Z' yet: bind it as \"in\" or \"out\", or run it on the board's FPGA", StringComparison.Ordinal),
            $"the bridge must refuse an inout binding saying what to do; got {problems.Count}: {string.Join(" | ", problems)}");
    }

    private static void AssertBoardKbitCurrent(string kbit, string netlistUnderKvfpga, string top, string map)
    {
        string committed = Path.Combine(Dir("conformance"), "kvfpga", "board", kbit);
        string netlist = Path.Combine(Dir("conformance"), "kvfpga", netlistUnderKvfpga);
        var b = BitstreamCompiler.Compile(new YosysJsonSource(FpgaFiles.ReadText(netlist), netlist).Read(top)).Bitstream;
        var problems = BoardLink.Apply(b, PinMap.Load(Path.Combine(Dir("maps"), map)), Esp32);
        byte[] now = b.ToBytes();
        Assert.True(problems.Count == 0 && File.Exists(committed) && File.ReadAllBytes(committed).AsSpan().SequenceEqual(now),
            $"conformance/kvfpga/board/{kbit} is not what the compiler makes now ({now.Length} bytes; problems: " +
            $"{string.Join(" | ", problems)}). Rebuild it with 'kmila-board fpga build --netlist conformance/kvfpga/" +
            $"{netlistUnderKvfpga} --top {top} --map maps/{map} --out conformance/kvfpga/board/{kbit}', then run the firmware's " +
            "test_fpga and the board's tests.");
    }

    [Fact]
    public void A_clock_from_a_pin_is_one_more_input_pin_with_its_edge()
    {
        var b = Counter();
        var map = Map(Out("cout[0]", "GPIO2")) with
        {
            Clock = new MapClock { Port = "clk", Source = ClockKind.Pin, Pin = "GPIO13", Edge = ClockEdge.Falling, Pull = Pull.Up },
        };
        var problems = BoardLink.Apply(b, map, Esp32);
        int clk = b.Ports.FindIndex(p => p.Name == "clk");
        Assert.True(problems.Count == 0 && b.Pins.Contains(new FpgaPin(clk, 0, 13, true, Pull.Up)),
            $"problems: {string.Join(" | ", problems)}; pins {string.Join(", ", b.Pins)}; expected clk on GPIO13, falling edge as active low, pull-up.");
    }

    [Fact]
    public void What_the_board_fpga_cannot_do_is_refused_saying_what_to_do()
    {
        var b = Counter();
        var map = Map(Out("cout[0]", "GPIO6"), Out("cout[1]", "LEDX")) with
        {
            Clock = new MapClock { Port = "clk", Source = ClockKind.Timer, Hz = 2, EchoPin = "GPIO4" },
            Displays = [new MapDisplay { Type = "seven-seg" }],
        };
        var problems = BoardLink.Apply(b, map, Esp32);
        string all = string.Join(" | ", problems);
        Assert.True(all.Contains("GPIO6 is reserved", StringComparison.Ordinal)
                && all.Contains("no pin 'LEDX' nor a part named so (its parts: BOOT on GPIO0, LED on GPIO2)", StringComparison.Ordinal)
                && all.Contains("bind them as outputs", StringComparison.Ordinal) && all.Contains("remove \"echoPin\"", StringComparison.Ordinal)
                && b.Pins.Count == 0,
            $"problems: {all}; expected the reserved GPIO6, the unknown LEDX with the board's parts, the displays and the echo, " +
            $"each with what to do, and no pins set (got {b.Pins.Count}).");
    }

    [Fact]
    public void Inputs_without_a_pin_are_named()
    {
        var b = Counter();
        Assert.True(BoardLink.Apply(b, Map(Out("cout[0]", "GPIO2")), Esp32).Count == 0, "a one-binding map must apply.");
        var unbound = BoardLink.UnboundInputs(b);
        Assert.True(unbound.SequenceEqual(["clk", "n_rst"]), $"unbound inputs {string.Join(", ", unbound)}; expected clk and n_rst.");
    }

    [Fact]
    public void The_bridge_sees_a_part_with_its_polarity_too()
    {
        var map = Map(Out("q[0]", "led"), new PinBinding { Port = "rst", Pin = "BOOT", Dir = BindingDirection.In, ActiveLow = true }).ForBoard(Esp32);
        Assert.True(map.Bindings is [{ ActiveLow: false, Pin: "led" }, { ActiveLow: false, Pin: "BOOT" }] && Esp32.Pin("led")?.Number == 2,
            $"bindings {string.Join(", ", map.Bindings)}; expected the LED active high, and BOOT's activeLow inverting the button's own " +
            "polarity (pressed = 0), with the names kept as written and LED found case-insensitively on GPIO2.");
    }
}
