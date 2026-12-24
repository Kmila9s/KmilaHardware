using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The board's blocks in the virtual FPGA (HW-E6, D-HW31/D-HW32): a <c>kmila_*</c> cell left as a black box becomes a
/// block of a format-2 .kbit, whose ports the host writes and reads; what the compiler refuses names the cell and why.
/// </summary>
public class FpgaBlockTests
{
    /// <summary>
    /// A UART in loopback as GHDL + yosys leave it (the component without its entity): what comes in goes back out
    /// (tx_* = rx_*, rx_ready = tx_ready), and <c>eco</c> is rx_valid. CELL is the cell's own text.
    /// </summary>
    private const string Loop = """
        {"modules": {"eco": {
          "ports": {"clk": {"direction": "input", "bits": [2]}, "eco": {"direction": "output", "bits": [18]}},
          "cells": {"u_uart": {"type": "kmila_uart", "attributes": {"src": "eco.vhdl:12.3-16.40"}, CELL}},
          "netnames": {}
        }}}
        """;

    private const string LoopCell = """
        "parameters": {"BAUD": "00000000000000011100001000000000"},
        "connections": {"clk": [2], "tx_data": [10, 11, 12, 13, 14, 15, 16, 17], "tx_valid": [18], "tx_ready": [19],
                        "rx_data": [10, 11, 12, 13, 14, 15, 16, 17], "rx_valid": [18], "rx_ready": [19], "rx_overrun": [20]}
        """;

    private static FpgaCompileResult Compile(string cell) =>
        BitstreamCompiler.Compile(new YosysJsonSource(Loop.Replace("CELL", cell, StringComparison.Ordinal), "eco.json").Read("eco"));

    private static FpgaCompileException Refused(string cell) => Assert.Throws<FpgaCompileException>(() => Compile(cell));

    private static void Says(Exception e, params string[] words)
    {
        foreach (var w in words)
            Assert.True(e.Message.Contains(w, StringComparison.Ordinal), $"the message should say \"{w}\": {e.Message}");
    }

    [Fact]
    public void A_block_becomes_its_ports_and_parameters_and_the_host_runs_it()
    {
        var k = Compile(LoopCell).Bitstream;
        byte[] image = k.ToBytes();
        Assert.True(image[4] == Bitstream.BlocksFormatVersion, $"a design with a block is written as format 2; it says {image[4]}.");
        using var f = NativeFpga.Open(image, "eco.kbit");
        var block = Assert.Single(f.Blocks);
        string[] ports = ["tx_data", "tx_valid", "tx_ready", "rx_data", "rx_valid", "rx_ready", "rx_overrun"];
        Assert.True(block.Type == "kmila_uart" && block.Name == "u_uart" && block.PortCount == ports.Length,
            $"expected kmila_uart u_uart over {ports.Length} ports, got {block}.");
        var got = f.Ports.Skip(block.FirstPort).Take(block.PortCount).Select(p => (p.Name, p.Direction)).ToList();
        var expected = ports.Select(p => ($"u_uart.{p}", p is "tx_ready" or "rx_data" or "rx_valid" or "rx_overrun"
            ? FpgaDirection.FromBlock : FpgaDirection.ToBlock)).ToList();
        Assert.True(expected.SequenceEqual(got), $"the block's ports, in the library's order: expected {string.Join(", ", expected)}, got {string.Join(", ", got)}.");
        Assert.True(block.Params.Select(p => p.ToString()).SequenceEqual(["BAUD=115200", "clk=0"]),
            $"the generic as given and the clock as the port it is (clk, port 0): got {string.Join(", ", block.Params)}.");

        // What the UART receives (the host writes rx_*) goes back to it (tx_*) and to the design's output.
        f.Set(f.Port("u_uart.rx_data"), [0x4B]);
        f.Set(f.Port("u_uart.rx_valid"), [1]);
        f.Settle();
        uint data = f.Read(f.Port("u_uart.tx_data"))[0], valid = f.Read(f.Port("u_uart.tx_valid"))[0], eco = f.Read(f.Port("eco"))[0];
        Assert.True(data == 0x4B && valid == 1 && eco == 1, $"rx 0x4B valid: expected tx_data 0x4B, tx_valid 1, eco 1; got 0x{data:X2}, {valid}, {eco}.");
    }

    [Theory]
    [InlineData("00000000000000000001110001100101", "LOCAL_PORT = 7269 is Kmila's: Kmila's link to the PC (TCP 7269) (D-HW34)")]
    [InlineData("00000000000000000001010011101001", "LOCAL_PORT = 5353 is Kmila's: mDNS")]
    public void A_block_may_not_take_what_kmila_keeps(string port, string cause)
    {
        string udp = """
            {"modules": {"u": {
              "ports": {"clk": {"direction": "input", "bits": [2]}},
              "cells": {"u_udp": {"type": "kmila_udp", "parameters": {"LOCAL_PORT": "NUMBER"},
                        "connections": {"clk": [2], "rx_ready": ["1"], "tx_data": ["0", "0", "0", "0", "0", "0", "0", "0"],
                                        "tx_last": ["0"], "tx_valid": ["0"]}}},
              "netnames": {}
            }}}
            """.Replace("NUMBER", port, StringComparison.Ordinal);
        Says(Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(new YosysJsonSource(udp, "u.json").Read("u"))), cause);
    }

    [Fact]
    public void An_open_output_of_a_block_is_left_unread()
    {
        // GHDL writes `rx_overrun => open` as a connection of no bits.
        var k = Compile(LoopCell.Replace("\"rx_overrun\": [20]", "\"rx_overrun\": []", StringComparison.Ordinal)).Bitstream;
        Assert.True(k.Blocks.Count == 1 && k.Ports.Any(p => p.Name == "u_uart.rx_overrun"),
            $"the block keeps all its ports, rx_overrun included: {string.Join(", ", k.Ports.Select(p => p.Name))}.");
    }

    private static readonly BoardModel Esp32 = BoardCatalog.Load(Path.Combine(AppContext.BaseDirectory, "boards")).Get("esp32-devkitc");

    private static PinMap MapWith(Dictionary<string, string> uart, params PinBinding[] bindings) => new()
    {
        Board = "esp32-devkitc",
        Bindings = bindings,
        Blocks = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["u_uart"] = uart },
        Source = "eco.json",
    };

    [Fact]
    public void The_maps_block_pins_become_the_blocks_pin_parameters_and_a_uart_may_loop_on_one_pin()
    {
        var k = Compile(LoopCell).Bitstream;
        var problems = BoardLink.Apply(k, MapWith(new() { ["tx"] = "GPIO4", ["rx"] = "GPIO4" }), Esp32);
        Assert.True(problems.Count == 0, $"tx and rx of a UART on one pin is its loopback: {string.Join(" | ", problems)}");
        using var f = NativeFpga.Open(k.ToBytes(), "eco.kbit");
        var block = Assert.Single(f.Blocks);
        Assert.True(block.Params.Select(p => p.ToString()).SequenceEqual(["BAUD=115200", "clk=0", "tx=GPIO4", "rx=GPIO4"]),
            $"the generics, the clock, then the pins in the library's order: got {string.Join(", ", block.Params)}.");
        Assert.Empty(f.Pins);  // a block's pins are its own, not the ports' pin section
    }

    [Fact]
    public void A_block_pin_the_map_misses_names_or_takes_twice_is_refused_naming_it()
    {
        var k = Compile(LoopCell).Bitstream;
        var missing = BoardLink.Apply(k, MapWith(new() { ["tx"] = "GPIO4" }), Esp32);
        Assert.True(missing.Any(p => p.Contains("blocks: u_uart (kmila_uart): its pin 'rx' is missing", StringComparison.Ordinal)),
            $"rx missing: {string.Join(" | ", missing)}");
        var unknown = BoardLink.Apply(k, MapWith(new() { ["tx"] = "GPIO4", ["rx"] = "GPIO5", ["cts"] = "GPIO18" }), Esp32);
        Assert.True(unknown.Any(p => p.Contains("kmila_uart has no pin 'cts'; its pins are tx, rx.", StringComparison.Ordinal)),
            $"a role the block does not have: {string.Join(" | ", unknown)}");
        var taken = BoardLink.Apply(k, MapWith(new() { ["tx"] = "GPIO4", ["rx"] = "GPIO5" },
            new PinBinding { Port = "eco", Pin = "GPIO5", Dir = BindingDirection.Out }), Esp32);
        Assert.True(taken.Any(p => p.Contains("pin GPIO5 is already used by binding #1", StringComparison.Ordinal)),
            $"a pin a binding has: {string.Join(" | ", taken)}");
        var other = BoardLink.Apply(k, MapWith(new() { ["tx"] = "GPIO4", ["rx"] = "GPIO5" }) with
        {
            Blocks = new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["u_uart"] = new Dictionary<string, string> { ["tx"] = "GPIO4", ["rx"] = "GPIO5" },
                ["u_pwm"] = new Dictionary<string, string> { ["out"] = "LED" },
            },
        }, Esp32);
        Assert.True(other.Any(p => p.Contains("the design has no block 'u_pwm'; its blocks are u_uart.", StringComparison.Ordinal)),
            $"a block the design does not have: {string.Join(" | ", other)}");
    }

    [Fact]
    public void An_input_may_read_the_pin_its_block_drives_and_an_output_may_not_take_it()
    {
        // conformance/kvfpga/blocks/pwm_probe: its PWM drives `out`, and its input `pad` reads that pin back.
        string path = Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "blocks", "pwm_probe.json.gz");
        Bitstream Probe() => BitstreamCompiler.Compile(new YosysJsonSource(FpgaFiles.ReadText(path), path).Read("pwm_probe")).Bitstream;
        PinMap Map(params PinBinding[] bindings) => new()
        {
            Board = "esp32-devkitc",
            Bindings = bindings,
            Blocks = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["u_pwm"] = new Dictionary<string, string> { ["out"] = "GPIO16" } },
            Source = "pwm.json",
        };
        var reads = BoardLink.Apply(Probe(), Map(new PinBinding { Port = "pad", Pin = "GPIO16", Dir = BindingDirection.In }), Esp32);
        Assert.True(reads.Count == 0, $"the input pad reads GPIO16, which u_pwm drives: {string.Join(" | ", reads)}");
        var drives = BoardLink.Apply(Probe(), Map(new PinBinding { Port = "samples[0]", Pin = "GPIO16", Dir = BindingDirection.Out }), Esp32);
        Assert.True(drives.Any(p => p.Contains("blocks: u_pwm (kmila_pwm): pin GPIO16 is already used by binding #1", StringComparison.Ordinal)),
            $"an output binding and the PWM cannot both drive GPIO16: {string.Join(" | ", drives)}");
    }

    [Fact]
    public void The_native_cores_block_types_have_the_ports_of_the_catalogue()
    {
        static string Shape(HardBlock b) =>
            $"{b.Type}({string.Join(", ", b.Ports.Select(p => $"{p.Name} {p.Direction} {(p.WidthGeneric ?? p.Width.ToString(System.Globalization.CultureInfo.InvariantCulture))}"))})";
        var native = NativeFpga.NativeBlockTypes().Select(Shape).ToList();
        var catalogue = HardBlocks.All.Select(Shape).ToList();
        Assert.True(native.SequenceEqual(catalogue),
            "core/src/kvfpga_blocks.cpp (kTypes) and HardBlocks.cs must list the same blocks and ports, in the same order:\n" +
            $"  core:      {string.Join("\n             ", native)}\n  catalogue: {string.Join("\n             ", catalogue)}");
    }

    [Theory]
    [InlineData(HardBlockSources.VhdlFile)]
    [InlineData(HardBlockSources.VerilogFile)]
    public void The_library_in_hdl_kmila_hw_is_what_the_catalogue_writes(string file)
    {
        string committed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "hdl", "kmila_hw", file));
        string now = file == HardBlockSources.VhdlFile ? HardBlockSources.Vhdl : HardBlockSources.Verilog;
        Assert.True(committed == now, $"hdl/kmila_hw/{file} is not what HardBlocks describes now ({committed.Length} vs {now.Length} " +
                                      "characters): write it again with 'kmila-board fpga library --out hdl/kmila_hw' and review the difference.");
    }

    [Fact]
    public void The_simulation_models_declare_every_block_as_the_package_does()
    {
        // kmila_hw_models.vhd is written by hand: each block's entity must have the generics and ports of its component,
        // or a design that simulates with the models would not synthesize with the package, or the reverse.
        static Dictionary<string, string> Units(string vhdl, string kind) =>
            System.Text.RegularExpressions.Regex.Matches(System.Text.RegularExpressions.Regex.Replace(vhdl, "--[^\n]*", ""),
                    $@"\b{kind}\s+(\w+)\s+is\b(.*?)\bend\s+{kind}\b", System.Text.RegularExpressions.RegexOptions.Singleline)
                .ToDictionary(m => m.Groups[1].Value, m => string.Join(" ", m.Groups[2].Value.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)));
        var components = Units(HardBlockSources.Vhdl, "component");
        var entities = Units(HardBlockSources.Models, "entity");
        var wrong = HardBlocks.All.Select(b => b.Type).Where(t => !entities.TryGetValue(t, out var e) || e != components[t])
            .Select(t => entities.TryGetValue(t, out var e) ? $"{t}:\n  package: {components[t]}\n  models:  {e}" : $"{t}: no entity in the models").ToList();
        Assert.True(wrong.Count == 0, $"hdl/kmila_hw/{HardBlockSources.ModelsFile} must declare each block as {HardBlockSources.VhdlFile} does " +
                                      $"(generics and ports; layout and comments aside):\n{string.Join("\n", wrong)}");
    }

    [Fact]
    public void A_design_without_blocks_is_still_written_as_format_1()
    {
        var k = new Bitstream();
        int a = k.AddVector(1), y = k.AddVector(1);
        k.Emit(FpgaOp.Not, y, a);
        k.Ports.Add(new FpgaSignal("a", a, FpgaDirection.Input));
        k.Ports.Add(new FpgaSignal("y", y, FpgaDirection.Output));
        byte[] image = k.ToBytes();
        Assert.True(image[4] == Bitstream.FormatVersion, $"no blocks: format 1, what boards with 0.5.0 run; it says {image[4]}.");
        using var f = NativeFpga.Open(image, "not.kbit");
        Assert.Empty(f.Blocks);
    }

    [Fact]
    public void A_text_generic_and_defaults_reach_the_bitstream()
    {
        const string ble = """
            {"modules": {"b": {
              "ports": {"clk": {"direction": "input", "bits": [2]}},
              "cells": {"u_ble": {"type": "kmila_ble", "parameters": {"NAME": "sensor "},
                        "connections": {"clk": [2], "rx_ready": ["1"], "tx_data": ["0", "0", "0", "0", "0", "0", "0", "0"],
                                        "tx_last": ["0"], "tx_valid": ["0"]}}},
              "netnames": {}
            }}}
            """;
        var k = BitstreamCompiler.Compile(new YosysJsonSource(ble, "b.json").Read("b")).Bitstream;
        using var f = NativeFpga.Open(k.ToBytes(), "b.kbit");
        var block = Assert.Single(f.Blocks);
        Assert.True(block.Params.Select(p => p.ToString()).SequenceEqual(["NAME=\"sensor\"", "clk=0"]),
            $"NAME as text, then the clock: got {string.Join(", ", block.Params)}.");
    }

    [Fact]
    public void A_block_whose_clock_is_not_the_designs_clock_input_is_refused()
    {
        Says(Refused(LoopCell.Replace("\"clk\": [2]", "\"clk\": [\"1\"]", StringComparison.Ordinal)),
            "kmila_uart u_uart (eco.vhdl:12.3-16.40): its clk is a constant", "D-HW31");
        Says(Refused(LoopCell.Replace("\"clk\": [2]", "\"clk\": [18]", StringComparison.Ordinal)),
            "its clk is u_uart.rx_valid, not one of the design's 1-bit inputs", "connect clk to the design's clock input");
        Says(Refused(LoopCell.Replace("\"clk\": [2], ", "", StringComparison.Ordinal)), "kmila_uart needs its clk, one bit");
    }

    [Fact]
    public void A_block_with_a_generic_port_or_width_the_library_does_not_give_is_refused()
    {
        Says(Refused(LoopCell.Replace("\"BAUD\"", "\"BAUDS\"", StringComparison.Ordinal)),
            "kmila_uart has no generic BAUDS; its generics are BAUD", "docs/BLOQUES.md");
        Says(Refused(LoopCell.Replace("00000000000000011100001000000000", "00000000000000000000000000000001", StringComparison.Ordinal)),
            "generic BAUD = 1 is outside 300..5000000");
        Says(Refused(LoopCell.Replace("\"rx_overrun\"", "\"rx_error\"", StringComparison.Ordinal)),
            "kmila_uart has no port rx_error; its ports are clk, tx_data");
        Says(Refused(LoopCell.Replace("\"tx_data\": [10, 11, 12, 13, 14, 15, 16, 17]", "\"tx_data\": [10, 11]", StringComparison.Ordinal)),
            "port tx_data has 2 bits; kmila_uart gives it 8");
        Says(Refused(LoopCell.Replace("\"rx_ready\": [19], ", "", StringComparison.Ordinal)),
            "port rx_ready of kmila_uart is not connected", "to '0'");
    }

    [Fact]
    public void An_unbound_component_that_is_not_a_block_is_refused_with_what_to_do()
    {
        var e = Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(new YosysJsonSource(
            Loop.Replace("\"kmila_uart\"", "\"sumador\"", StringComparison.Ordinal).Replace("CELL", LoopCell, StringComparison.Ordinal), "eco.json").Read("eco")));
        Says(e, "the virtual FPGA has no sumador cell", "only the board's blocks may be one (kmila_pwm, kmila_uart",
            "analyze sumador's entity with the design");
    }

    [Fact]
    public void The_sources_say_which_KmilaHardware_version_they_come_from()
    {
        string v = HardBlockSources.Version;
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+\.\d+\.\d+$"),
            $"HardBlockSources.Version should be X.Y.Z (Directory.Build.props <Version>), without the commit; it is '{v}'.");
    }
}
