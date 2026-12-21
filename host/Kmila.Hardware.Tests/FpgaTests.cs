using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The virtual FPGA on the PC (HW-E4): the .kbit writer against the native core, the yosys JSON source and the
/// compiler (cells, registers, memories, order, and the errors that name what and where).
/// </summary>
public class FpgaTests
{
    // ---- Writer and core agree ----

    [Fact]
    public void The_writers_crc_is_zlibs_like_the_cores()
    {
        uint got = Crc32.Compute("123456789"u8);
        Assert.True(got == 0xCBF43926, $"CRC32 of \"123456789\": expected 0xCBF43926, got 0x{got:X8}.");
    }

    [Fact]
    public void A_hand_written_bitstream_runs_with_its_port_names()
    {
        var k = new Bitstream();
        int a = k.AddVector(40), b = k.AddVector(40), y = k.AddVector(40);
        k.Emit(FpgaOp.Add, y, a, b);
        k.Ports.Add(new FpgaSignal("a", a, 0));
        k.Ports.Add(new FpgaSignal("b", b, 0));
        k.Ports.Add(new FpgaSignal("suma", y, 1));
        using var f = NativeFpga.Open(k.ToBytes(), "hand-written");
        Assert.Equal(["a", "b", "suma"], f.Ports.Select(p => p.Name));
        f.Set(f.Port("a"), [0xFFFFFFFF, 0x7F]);
        f.Set(f.Port("b"), [1]);
        f.Settle();
        uint[] got = f.Read(f.Port("suma"));
        Assert.True(got.SequenceEqual(new uint[] { 0, 0x80 }), $"0x7F_FFFFFFFF + 1 at 40 bits: expected 0x80_00000000, got {Hex(got)}.");
    }

    [Fact]
    public void A_damaged_bitstream_is_refused_with_the_cores_sentence_and_where()
    {
        var k = new Bitstream();
        int a = k.AddVector(1), y = k.AddVector(1);
        k.Emit(FpgaOp.Not, y, a);
        k.Ports.Add(new FpgaSignal("a", a, 0));
        k.Ports.Add(new FpgaSignal("y", y, 1));
        byte[] image = k.ToBytes();
        image[^1] ^= 0xFF;
        var e = Assert.Throws<KvfpgaException>(() => NativeFpga.Open(image, "contador.kbit"));
        Assert.True(e.Message.StartsWith("contador.kbit: the bitstream is damaged: its CRC32 is 0x", StringComparison.Ordinal),
            $"the message names the file and the cause: {e.Message}");
    }

    // ---- Compiling yosys's JSON ----

    /// <summary>A 4-bit counter as yosys writes it with the script of docs/KVFPGA.md: $add, $adff with init.</summary>
    private const string Counter = """
        {"modules": {"contador": {
          "ports": {"clk": {"direction": "input", "bits": [2]}, "rst": {"direction": "input", "bits": [3]},
                    "q": {"direction": "output", "bits": [4, 5, 6, 7]}},
          "cells": {
            "$add$c.vhdl:12$1": {"type": "$add", "attributes": {"src": "c.vhdl:12.10-12.19"},
              "parameters": {"A_SIGNED": "00000000000000000000000000000000", "A_WIDTH": "00000000000000000000000000000100",
                             "B_SIGNED": "00000000000000000000000000000000", "B_WIDTH": "00000000000000000000000000000001",
                             "Y_WIDTH": "00000000000000000000000000000100"},
              "connections": {"A": [4, 5, 6, 7], "B": ["1"], "Y": [8, 9, 10, 11]}},
            "$procdff$3": {"type": "$adff", "attributes": {"src": "c.vhdl:10.5-14.14"},
              "parameters": {"ARST_POLARITY": "1", "ARST_VALUE": "0000", "CLK_POLARITY": "1", "WIDTH": "00000000000000000000000000000100"},
              "connections": {"ARST": [3], "CLK": [2], "D": [8, 9, 10, 11], "Q": [4, 5, 6, 7]}}
          },
          "netnames": {"clk": {"hide_name": 0, "bits": [2]}, "rst": {"hide_name": 0, "bits": [3]},
                       "cuenta": {"hide_name": 0, "bits": [4, 5, 6, 7], "attributes": {"init": "0101"}},
                       "$add$c.vhdl:12$1_Y": {"hide_name": 1, "bits": [8, 9, 10, 11]}}
        }}}
        """;

    private static NativeFpga Run(string json, string top = "contador", FpgaCompileOptions? options = null)
    {
        var compiled = BitstreamCompiler.Compile(new YosysJsonSource(json, "test.json").Read(top), options);
        Assert.True(compiled.Warnings.Count == 0, "no warnings expected: " + string.Join("; ", compiled.Warnings));
        return NativeFpga.Open(compiled.Bitstream.ToBytes(), "test.json");
    }

    private static void Clock(NativeFpga f, string clk = "clk")
    {
        f.Set(f.Port(clk), [1]);
        f.Settle();
        f.Set(f.Port(clk), [0]);
        f.Settle();
    }

    [Fact]
    public void A_counter_starts_at_its_initial_value_counts_and_resets()
    {
        using var f = Run(Counter, options: new FpgaCompileOptions(Watches: true));
        Assert.True(f.Read(f.Port("q"))[0] == 5, $"the init attribute (0101) is the power-up value; got {f.Read(f.Port("q"))[0]}.");
        for (int i = 0; i < 14; i++) Clock(f);
        Assert.True(f.Read(f.Port("q"))[0] == 3, $"5 + 14 wraps at 4 bits to 3; got {f.Read(f.Port("q"))[0]}.");
        f.Set(f.Port("rst"), [1]);
        f.Settle();
        Assert.True(f.Read(f.Port("q"))[0] == 0, "the asynchronous reset loads ARST_VALUE at once");
        var watch = f.Watches.Single(w => w.Name == "cuenta");
        Assert.True(f.Read(watch)[0] == 0, "the named signal is readable as a watch");
    }

    [Fact]
    public void A_loop_without_a_register_is_refused_naming_its_signals()
    {
        const string loop = """
            {"modules": {"lazo": {
              "ports": {"a": {"direction": "input", "bits": [2]}, "y": {"direction": "output", "bits": [3]}},
              "cells": {
                "$and$1": {"type": "$and", "attributes": {"src": "lazo.vhdl:8.8-8.15"},
                  "parameters": {"A_SIGNED": "0", "A_WIDTH": "1", "B_SIGNED": "0", "B_WIDTH": "1", "Y_WIDTH": "1"},
                  "connections": {"A": [2], "B": [4], "Y": [3]}},
                "$not$2": {"type": "$not", "attributes": {"src": "lazo.vhdl:9.8-9.15"},
                  "parameters": {"A_SIGNED": "0", "A_WIDTH": "1", "Y_WIDTH": "1"},
                  "connections": {"A": [3], "Y": [4]}}
              },
              "netnames": {"y": {"hide_name": 0, "bits": [3]}, "realim": {"hide_name": 0, "bits": [4]}}
            }}}
            """;
        var netlist = new YosysJsonSource(loop, "lazo.json").Read("lazo");
        var e = Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(netlist));
        Assert.True(e.Message.Contains("a combinational loop: ", StringComparison.Ordinal)
                    && e.Message.Contains("y ($and $and$1 (lazo.vhdl:8.8-8.15))", StringComparison.Ordinal)
                    && e.Message.Contains("realim ($not $not$2 (lazo.vhdl:9.8-9.15))", StringComparison.Ordinal),
            $"the loop names both signals and their cells: {e.Message}");
    }

    [Fact]
    public void A_cell_feeding_other_bits_of_itself_is_not_a_loop_and_converts_gray_to_binary()
    {
        // GHDL + yosys for b(3) = g(3); b(i) = b(i+1) xor g(i): one 3-bit $xor whose A is {g3, its own Y[2:1]}.
        const string gray = """
            {"modules": {"gray2bin": {
              "ports": {"g": {"direction": "input", "bits": [2, 3, 4, 5]}, "b": {"direction": "output", "bits": [6, 7, 8, 5]}},
              "cells": {
                "$xor$1": {"type": "$xor", "attributes": {"src": "gray2bin.vhdl:12.10-12.30"},
                  "parameters": {"A_SIGNED": "0", "A_WIDTH": "3", "B_SIGNED": "0", "B_WIDTH": "3", "Y_WIDTH": "3"},
                  "connections": {"A": [7, 8, 5], "B": [2, 3, 4], "Y": [6, 7, 8]}}
              },
              "netnames": {"b": {"hide_name": 0, "bits": [6, 7, 8, 5]}}
            }}}
            """;
        using var f = Run(gray, "gray2bin");
        var failures = new List<string>();
        for (uint binary = 0; binary < 16; binary++)
        {
            uint g = binary ^ (binary >> 1);
            f.Set(f.Port("g"), [g]);
            f.Settle();
            uint got = f.Read(f.Port("b"))[0];
            if (got != binary) failures.Add($"g={g:X}: expected b={binary:X}, got {got:X}");
        }
        Assert.True(failures.Count == 0, $"Gray to binary through a word-level self loop:\n{string.Join("\n", failures)}");
    }

    [Fact]
    public void A_real_loop_through_a_wide_cell_is_still_refused_bit_by_bit()
    {
        // y = not y, 2 bits wide: split bit by bit, each bit still reads itself.
        const string loop = """
            {"modules": {"lazo2": {
              "ports": {"y": {"direction": "output", "bits": [2, 3]}},
              "cells": {
                "$not$1": {"type": "$not", "attributes": {"src": "lazo2.vhdl:7.3-7.14"},
                  "parameters": {"A_SIGNED": "0", "A_WIDTH": "2", "Y_WIDTH": "2"},
                  "connections": {"A": [2, 3], "Y": [2, 3]}}
              },
              "netnames": {"y": {"hide_name": 0, "bits": [2, 3]}}
            }}}
            """;
        var netlist = new YosysJsonSource(loop, "lazo2.json").Read("lazo2");
        var e = Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(netlist));
        Assert.True(e.Message.Contains("a combinational loop: ", StringComparison.Ordinal)
                    && e.Message.Contains("$not $not$1[", StringComparison.Ordinal)
                    && e.Message.Contains("(lazo2.vhdl:7.3-7.14)", StringComparison.Ordinal),
            $"the loop names the bit of the cell and its source: {e.Message}");
    }

    [Theory]
    [InlineData("$tribuf", "the virtual FPGA has no $tribuf cell")]
    [InlineData("$pow", "the virtual FPGA has no $pow cell")]
    public void A_cell_it_does_not_run_is_refused_naming_the_cell_and_its_source(string type, string cause)
    {
        string json = """
            {"modules": {"t": {
              "ports": {"a": {"direction": "input", "bits": [2]}, "y": {"direction": "output", "bits": [3]}},
              "cells": {"c1": {"type": "TYPE", "attributes": {"src": "t.vhdl:5.3-5.20"}, "parameters": {},
                               "connections": {"A": [2], "Y": [3]}}},
              "netnames": {}
            }}}
            """.Replace("TYPE", type, StringComparison.Ordinal);
        var e = Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(new YosysJsonSource(json, "t.json").Read("t")));
        Assert.True(e.Message.Contains($"{type} c1 (t.vhdl:5.3-5.20)", StringComparison.Ordinal) && e.Message.Contains(cause, StringComparison.Ordinal),
            $"expected the cell, its source and \"{cause}\": {e.Message}");
    }

    [Fact]
    public void A_tri_state_constant_is_refused_by_the_source_with_what_to_do()
    {
        const string json = """
            {"modules": {"t": {"ports": {"y": {"direction": "output", "bits": ["z"]}}, "cells": {}, "netnames": {}}}}
            """;
        var e = Assert.Throws<FormatException>(() => new YosysJsonSource(json, "t.json").Read("t"));
        Assert.True(e.Message.StartsWith("t.json: modules.t.ports.y.bits[0]: a 'z' (tri-state)", StringComparison.Ordinal), $"where and why: {e.Message}");
    }

    [Fact]
    public void A_missing_top_lists_the_modules_there_are()
    {
        var e = Assert.Throws<FormatException>(() => new YosysJsonSource(Counter, "c.json").Read("Contador"));
        Assert.True(e.Message.Contains("no module Contador; it has contador.", StringComparison.Ordinal), e.Message);
    }

    [Fact]
    public void A_memory_writes_on_the_clock_and_reads_at_once()
    {
        // 4 × 8 bits, one asynchronous read port and one write port, as yosys's memory -nomap -nordff leaves it.
        const string json = """
            {"modules": {"ram": {
              "ports": {"clk": {"direction": "input", "bits": [2]}, "we": {"direction": "input", "bits": [3]},
                        "addr": {"direction": "input", "bits": [4, 5]}, "din": {"direction": "input", "bits": [6, 7, 8, 9, 10, 11, 12, 13]},
                        "dout": {"direction": "output", "bits": [14, 15, 16, 17, 18, 19, 20, 21]}},
              "cells": {"mem": {"type": "$mem_v2", "attributes": {"src": "ram.vhdl:9.10-9.13"},
                "parameters": {"MEMID": "\\mem ", "SIZE": "00000000000000000000000000000100", "OFFSET": "00000000000000000000000000000000",
                  "ABITS": "00000000000000000000000000000010", "WIDTH": "00000000000000000000000000001000",
                  "INIT": "00000100000000110000001000000001",
                  "RD_PORTS": "00000000000000000000000000000001", "RD_CLK_ENABLE": "0", "RD_CLK_POLARITY": "1", "RD_TRANSPARENCY_MASK": "0",
                  "RD_COLLISION_X_MASK": "0", "RD_WIDE_CONTINUATION": "0", "RD_CE_OVER_SRST": "0", "RD_ARST_VALUE": "00000000",
                  "RD_SRST_VALUE": "00000000", "RD_INIT_VALUE": "00000000",
                  "WR_PORTS": "00000000000000000000000000000001", "WR_CLK_ENABLE": "1", "WR_CLK_POLARITY": "1", "WR_PRIORITY_MASK": "0",
                  "WR_WIDE_CONTINUATION": "0"},
                "connections": {"RD_CLK": ["x"], "RD_EN": ["1"], "RD_ARST": ["0"], "RD_SRST": ["0"], "RD_ADDR": [4, 5],
                  "RD_DATA": [14, 15, 16, 17, 18, 19, 20, 21],
                  "WR_CLK": [2], "WR_EN": [3, 3, 3, 3, 3, 3, 3, 3], "WR_ADDR": [4, 5], "WR_DATA": [6, 7, 8, 9, 10, 11, 12, 13]}}},
              "netnames": {}
            }}}
            """;
        using var f = Run(json, "ram");
        uint ReadAt(uint addr)
        {
            f.Set(f.Port("addr"), [addr]);
            f.Settle();
            return f.Read(f.Port("dout"))[0];
        }
        for (uint i = 0; i < 4; i++)
            Assert.True(ReadAt(i) == i + 1, $"row {i} from INIT: expected {i + 1}, got {ReadAt(i)}.");
        f.Set(f.Port("din"), [0xAB]);
        f.Set(f.Port("we"), [1]);
        f.Set(f.Port("addr"), [2]);
        f.Settle();
        Assert.True(ReadAt(2) == 3, "before the edge row 2 keeps 3");
        Clock(f);
        Assert.True(ReadAt(2) == 0xAB, $"after the edge row 2 holds 0xAB; got 0x{ReadAt(2):X}.");
    }

    [Fact]
    public void A_net_driven_twice_is_refused_naming_both_drivers()
    {
        const string json = """
            {"modules": {"t": {
              "ports": {"a": {"direction": "input", "bits": [2]}, "y": {"direction": "output", "bits": [3]}},
              "cells": {
                "n1": {"type": "$not", "parameters": {"A_SIGNED": "0", "A_WIDTH": "1", "Y_WIDTH": "1"}, "connections": {"A": [2], "Y": [3]}},
                "n2": {"type": "$not", "parameters": {"A_SIGNED": "0", "A_WIDTH": "1", "Y_WIDTH": "1"}, "connections": {"A": [2], "Y": [3]}}},
              "netnames": {"y": {"hide_name": 0, "bits": [3]}}
            }}}
            """;
        var e = Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(new YosysJsonSource(json, "t.json").Read("t")));
        Assert.True(e.Message == "t.json: net y is driven by both $not n1 and $not n2.", e.Message);
    }

    private static string Hex(uint[] words) => "0x" + string.Join("_", words.Reverse().Select(w => w.ToString("X8", System.Globalization.CultureInfo.InvariantCulture)));
}
