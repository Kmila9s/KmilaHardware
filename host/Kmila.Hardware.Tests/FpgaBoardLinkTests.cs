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
