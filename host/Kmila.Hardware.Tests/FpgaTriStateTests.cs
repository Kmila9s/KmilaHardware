using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// 'Z' and inout ports in the virtual FPGA (HW-E10, D-HW38–D-HW40): the yosys script a design with a 'z' gets, the
/// reader, and the compiler's tri-state outputs and inouts (format 4), run on the native core. The netlists are what
/// yosys writes with <see cref="YosysScript.TriState"/> for the designs of conformance/kvfpga/tristate.
/// </summary>
public class FpgaTriStateTests
{
    // ---- The script (D-HW40) ----

    [Theory]
    [InlineData("  assign n13 = oe ? a : 1'bz;")]
    [InlineData("  assign n14 = oe_bus ? d : 4'bz;")]
    [InlineData("  assign n12 = oe ? r : 8'bz;")]
    [InlineData("  localparam n4 = 1'bZ;")]
    [InlineData("  assign n3 = {2'bZ, a};")]
    public void A_design_with_a_z_gets_the_tri_state_script(string line)
    {
        string verilog = $"module t(input a, output y);\n{line}\nendmodule\n";
        Assert.True(YosysScript.For(verilog) == YosysScript.TriState, $"GHDL's line \"{line.Trim()}\" has a 'z': expected the tri-state script.");
    }

    [Theory]
    [InlineData("    r = 8'b00000000;")]
    [InlineData("  assign n12 = n != 4'b1111;")]
    [InlineData("  assign y = sel ? 1'bx : a;")]
    [InlineData("  wire zz; assign zz = a;")]
    public void A_design_without_a_z_keeps_the_default_script(string line)
    {
        string verilog = $"module t(input a, output y);\n{line}\nendmodule\n";
        Assert.True(YosysScript.For(verilog) == YosysScript.Default,
            $"\"{line.Trim()}\" has no 'z' constant: expected the default script, so its netlist stays what it was.");
    }

    [Fact]
    public void The_tri_state_script_is_the_default_with_tribuf_after_flatten_and_without_setundef()
    {
        const string expected =
            "hierarchy -check -purge_lib -top {top}; proc; flatten; tribuf -merge -logic; opt; memory -nomap -nordff; opt -full; wreduce; " +
            "pmuxtree; dffunmap; opt_clean -purge; check";
        Assert.True(YosysScript.TriState == expected, $"expected \"{expected}\"; it is \"{YosysScript.TriState}\".");
    }

    // ---- Reading ----

    [Fact]
    public void A_z_bit_and_an_inout_port_are_read_as_they_are()
    {
        const string json = """
            {"modules": {"t": {"ports": {"a": {"direction": "input", "bits": [2]}, "y": {"direction": "output", "bits": [2, "z"]},
                                         "io": {"direction": "inout", "bits": [3]}}, "cells": {}, "netnames": {}}}}
            """;
        var netlist = new YosysJsonSource(json, "t.json").Read("t");
        var y = netlist.Ports.Single(p => p.Name == "y");
        Assert.True(y.Bits[1] == NetBit.Z, $"y's bit 1 is \"z\" in the JSON: expected NetBit.Z, got {y.Bits[1]}.");
        var io = netlist.Ports.Single(p => p.Name == "io");
        Assert.True(io.Direction == PortDirection.Inout, $"io is \"inout\" in the JSON: expected Inout, got {io.Direction}.");
    }

    // ---- Compiling and running ----

    /// <summary>tri_buffer, one bit: y &lt;= a when oe = '1' else 'Z'.</summary>
    private const string TriBuffer = """
        {"modules": {"t": {"ports": {"a": {"direction": "input", "bits": [2]}, "oe": {"direction": "input", "bits": [3]},
                                     "y": {"direction": "output", "bits": [4]}},
          "cells": {"$tribuf$t.vhdl:9$1": {"type": "$tribuf", "attributes": {"src": "t.vhdl:9.3-9.40"},
                      "parameters": {"WIDTH": "00000000000000000000000000000001"}, "connections": {"A": [2], "EN": [3], "Y": [4]}}},
          "netnames": {}}}}
        """;

    /// <summary>open_drain without its counter: sda &lt;= '0' when pull_low = '1' else 'Z'; level &lt;= sda.</summary>
    private const string OpenDrain = """
        {"modules": {"t": {"ports": {"pull_low": {"direction": "input", "bits": [2]}, "sda": {"direction": "inout", "bits": [3]},
                                     "level": {"direction": "output", "bits": [3]}},
          "cells": {"$tribuf$t.vhdl:9$1": {"type": "$tribuf", "attributes": {"src": "t.vhdl:9.3-9.40"},
                      "parameters": {"WIDTH": "00000000000000000000000000000001"}, "connections": {"A": ["0"], "EN": [2], "Y": [3]}}},
          "netnames": {}}}}
        """;

    [Fact]
    public void A_constant_z_on_an_output_is_a_released_bit_in_format_4()
    {
        // const_z: y <= "ZZ" & a; off <= 'Z'.
        const string json = """
            {"modules": {"const_z": {"ports": {"a": {"direction": "input", "bits": [2, 3]},
                                               "y": {"direction": "output", "bits": [2, 3, "z", "z"]},
                                               "off": {"direction": "output", "bits": ["z"]}}, "cells": {}, "netnames": {}}}}
            """;
        var (compiled, f) = Run(json, "const_z");
        using (f)
        {
            byte[] image = compiled.Bitstream.ToBytes();
            Assert.True(image[4] == Bitstream.TriStateFormatVersion, $"a port with an enable: format 4; it says {image[4]}.");
            Assert.Equal(["a:0", "y:5", "off:5"], f.Ports.Select(p => $"{p.Name}:{p.Direction}"));
            f.Set(f.Port("a"), [0b10]);
            f.Settle();
            Expect(f, "y", data: 0b0010, enable: 0b0011, "a on bits 0-1, bits 2-3 released");
            Expect(f, "off", data: 0, enable: 0, "always released");
        }
    }

    [Fact]
    public void A_tri_state_buffer_drives_its_output_only_while_enabled()
    {
        var (_, f) = Run(TriBuffer, "t");
        using (f)
        {
            f.Set(f.Port("a"), [1]);
            f.Set(f.Port("oe"), [0]);
            f.Settle();
            Expect(f, "y", data: 1, enable: 0, "oe = 0: released, its data still a");
            f.Set(f.Port("oe"), [1]);
            f.Settle();
            Expect(f, "y", data: 1, enable: 1, "oe = 1: driven with a");
        }
    }

    [Fact]
    public void An_inout_reads_what_it_drives_or_what_is_outside()
    {
        // bidir_bus, 2 bits and without the register: data <= a when oe = '1' else (others => 'Z'); seen <= data.
        const string json = """
            {"modules": {"t": {"ports": {"a": {"direction": "input", "bits": [2, 3]}, "oe": {"direction": "input", "bits": [4]},
                                         "data": {"direction": "inout", "bits": [5, 6]}, "seen": {"direction": "output", "bits": [5, 6]}},
              "cells": {"$tribuf$t.vhdl:9$1": {"type": "$tribuf", "attributes": {"src": "t.vhdl:9.3-9.40"},
                          "parameters": {"WIDTH": "00000000000000000000000000000010"}, "connections": {"A": [2, 3], "EN": [4], "Y": [5, 6]}}},
              "netnames": {"data": {"hide_name": 0, "bits": [5, 6]}}}}}
            """;
        var (_, f) = Run(json, "t");
        using (f)
        {
            Assert.Equal(["a:0", "oe:0", "data:6", "seen:1"], f.Ports.Select(p => $"{p.Name}:{p.Direction}"));
            f.Set(f.Port("a"), [0b01]);
            f.Set(f.Port("oe"), [1]);
            f.Set(f.Port("data"), [0b10]);  // the outside value
            f.Settle();
            Expect(f, "data", data: 0b01, enable: 0b11, "oe = 1: driven with a");
            ExpectRead(f, "seen", 0b01, "oe = 1: the design reads what it drives");
            f.Set(f.Port("oe"), [0]);
            f.Settle();
            Expect(f, "data", data: 0b01, enable: 0, "oe = 0: released");
            ExpectRead(f, "seen", 0b10, "oe = 0: the design reads what is outside");
        }
    }

    [Fact]
    public void An_open_drain_pulls_low_or_reads_the_line()
    {
        var (_, f) = Run(OpenDrain, "t");
        using (f)
        {
            f.Set(f.Port("sda"), [1]);  // the pull-up
            f.Set(f.Port("pull_low"), [1]);
            f.Settle();
            Expect(f, "sda", data: 0, enable: 1, "pull_low = 1: driven low");
            ExpectRead(f, "level", 0, "pull_low = 1: the line reads low");
            f.Set(f.Port("pull_low"), [0]);
            f.Settle();
            Expect(f, "sda", data: 0, enable: 0, "pull_low = 0: released");
            ExpectRead(f, "level", 1, "pull_low = 0: the line is what the pull-up gives");
        }
    }

    [Fact]
    public void A_z_read_inside_the_design_is_0_with_a_warning()
    {
        const string json = """
            {"modules": {"t": {"ports": {"a": {"direction": "input", "bits": [2]}, "y": {"direction": "output", "bits": [3]}},
              "cells": {"$and$t.vhdl:7$1": {"type": "$and", "attributes": {"src": "t.vhdl:7.8-7.20"},
                          "parameters": {"A_SIGNED": "0", "A_WIDTH": "00000000000000000000000000000001", "B_SIGNED": "0",
                                         "B_WIDTH": "00000000000000000000000000000001", "Y_WIDTH": "00000000000000000000000000000001"},
                          "connections": {"A": [2], "B": ["z"], "Y": [3]}}},
              "netnames": {}}}}
            """;
        var compiled = BitstreamCompiler.Compile(new YosysJsonSource(json, "t.json").Read("t"));
        Assert.True(compiled.Warnings.Count == 1 && compiled.Warnings[0].Contains("$and $and$t.vhdl:7$1 (t.vhdl:7.8-7.20)", StringComparison.Ordinal)
                    && compiled.Warnings[0].Contains("reads a 'z' that no tri-state buffer carries to a pin: it reads as 0 (D-HW38)", StringComparison.Ordinal),
            $"expected one warning naming the cell, its source and why: {string.Join("; ", compiled.Warnings)}");
        byte[] image = compiled.Bitstream.ToBytes();
        Assert.True(image[4] == Bitstream.FormatVersion, $"no port with an enable: format 1, as before; it says {image[4]}.");
        using var f = NativeFpga.Open(image, "t.json");
        f.Set(f.Port("a"), [1]);
        f.Settle();
        ExpectRead(f, "y", 0, "a and 'z', with 'z' as 0");
    }

    // ---- Comparing with GHDL's trace ----

    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "tristate");

    /// <summary>
    /// Each case of conformance/kvfpga/tristate as GHDL runs it under its testbench (CASE.trace.gz, written by
    /// tools/oracle.sh tristate), replayed on what yosys's tri-state script and the compiler make of it: the same ports at
    /// every interval, 'Z' included. internal_bus has no 'Z' left at its ports (synthesis makes logic of it).
    /// </summary>
    [Theory]
    [InlineData("tri_buffer", true)]
    [InlineData("bidir_bus", true)]
    [InlineData("open_drain", true)]
    [InlineData("const_z", true)]
    [InlineData("internal_bus", false)]
    [InlineData("two_drivers_out", true)]
    public void The_virtual_FPGA_gives_what_GHDL_gives_Z_included(string top, bool releases)
    {
        string origin = $"tristate/{top}", netlistPath = Path.Combine(Folder, top + ".json.gz"), tracePath = Path.Combine(Folder, top + ".trace.gz");
        Assert.True(File.Exists(tracePath), $"{tracePath} is missing: run 'tools/oracle.sh tristate' (GHDL and yosys) and commit it.");
        var compiled = BitstreamCompiler.Compile(new YosysJsonSource(FpgaFiles.ReadText(netlistPath), netlistPath).Read(top));
        Assert.True(compiled.Warnings.Count == 0, $"{origin}: no warnings expected: {string.Join("; ", compiled.Warnings)}");
        using var fpga = NativeFpga.Open(compiled.Bitstream.ToBytes(), origin);
        var report = TraceReplay.Run(fpga, FpgaTrace.Parse(FpgaFiles.ReadText(tracePath), tracePath), origin);
        Assert.True(report.Matches && report.Compared > 0 && report.Released > 0 == releases,
            $"{origin}: expected every value to match{(releases ? ", some with a bit released" : ", none released")}: {report.Describe()}");
    }

    [Fact]
    public void A_trace_with_an_inout_writes_and_reads_back_the_same()
    {
        const string text = "port pull_low in 1\ninout sda 1\nport level out 1\ni 0 0\ni 1 H\nt 0\n1 H\n";
        var trace = FpgaTrace.Parse(text, "od.trace");
        Assert.True(trace.Ports[1].Direction == PortDirection.Inout, $"sda is declared inout; read as {trace.Ports[1].Direction}.");
        Assert.True(trace.ToText() == text, $"written back the same: expected\n{text}got\n{trace.ToText()}");
    }

    [Fact]
    public void A_released_output_matches_an_expected_z_and_a_driven_one_its_value()
    {
        // GHDL: y is 'Z' while oe = '0' and a while oe = '1'.
        var (_, f) = Run(TriBuffer, "t");
        using (f)
        {
            var report = TraceReplay.Run(f, FpgaTrace.Parse("""
                port a in 1
                port oe in 1
                port y out 1
                i 0 1
                i 1 0
                i 2 Z
                t 0
                0 1
                t 10000000
                1 1
                t 10000000 +1
                2 1
                t 20000000
                0 0
                t 20000000 +1
                2 0
                t 30000000
                1 0
                t 30000000 +1
                2 Z
                """, "tri.trace"), "tri.trace");
            Assert.True(report.Matches && report.Compared == 4 && report.Released == 2,
                $"y compared four times, twice released: {report.Describe()}");
        }
    }

    [Fact]
    public void A_driven_output_where_the_reference_has_z_differs_and_shows_what_it_drives()
    {
        var (_, f) = Run(TriBuffer, "t");
        using (f)
        {
            // oe = '1' all along, but the trace claims y = 'Z'.
            var report = TraceReplay.Run(f, FpgaTrace.Parse("port a in 1\nport oe in 1\nport y out 1\ni 0 1\ni 1 1\ni 2 Z\nt 0\n0 1\n", "tri.trace"), "tri.trace");
            Assert.True(report.Mismatches is [{ Port: "y", Expected: "Z", Got: "1" }],
                $"y expected Z, the design drives 1: {report.Describe()}");
            // And the other way: released where the trace has a value.
            var released = TraceReplay.Run(f, FpgaTrace.Parse("port a in 1\nport oe in 1\nport y out 1\ni 0 1\ni 1 0\ni 2 1\nt 0\n0 1\n", "tri.trace"), "tri.trace");
            Assert.True(released.Mismatches is [{ Port: "y", Expected: "1", Got: "Z" }],
                $"y expected 1, the design releases it: {released.Describe()}");
        }
    }

    [Fact]
    public void An_open_drain_compares_its_line_with_the_testbenchs_pull_up()
    {
        // GHDL with sda <= 'H' in the testbench: 'H' while released, '0' while pulled low; level reads it as 1 or 0.
        var (_, f) = Run(OpenDrain, "t");
        using (f)
        {
            var report = TraceReplay.Run(f, FpgaTrace.Parse("""
                port pull_low in 1
                inout sda 1
                port level out 1
                i 0 0
                i 1 H
                i 2 H
                t 10000000
                0 1
                t 10000000 +1
                1 0
                t 10000000 +2
                2 0
                t 20000000
                0 0
                t 20000000 +1
                1 H
                t 20000000 +2
                2 H
                t 30000000
                0 0
                """, "od.trace"), "od.trace");
            Assert.True(report.Matches && report.Released == 2 && report.Compared == 6,
                $"sda and level at the end of three intervals, sda released twice: {report.Describe()}");
        }
    }

    [Fact]
    public void A_trace_whose_port_is_not_the_designs_direction_is_refused_saying_both()
    {
        var (_, f) = Run(OpenDrain, "t");
        using (f)
        {
            var e = Assert.Throws<KvfpgaException>(() => TraceReplay.Run(f, FpgaTrace.Parse("port pull_low in 1\nport sda out 1\nt 0\n0 0\n", "od.trace"), "od.trace"));
            Assert.True(e.Message.Contains("the trace has sda as out; in the design it is an inout", StringComparison.Ordinal), e.Message);
        }
    }

    // ---- Printing, the VCD and a recording ----

    [Fact]
    public void A_released_bit_prints_and_dumps_as_z_and_an_inout_dumps_its_outside_value()
    {
        var (_, f) = Run(OpenDrain, "t");
        using (f)
        {
            var text = new StringWriter();
            using (var vcd = new VcdWriter(text, f, "t", "1 ns"))
            {
                f.Set(f.Port("sda"), [1]);
                f.Set(f.Port("pull_low"), [0]);
                f.PowerUp();
                Assert.True(f.Text(f.Port("sda")) == "Z", $"released: expected Z, got {f.Text(f.Port("sda"))}.");
                vcd.Sample(0);
                f.Set(f.Port("pull_low"), [1]);
                f.Settle();
                Assert.True(f.Text(f.Port("sda")) == "0", $"pulled low: expected 0, got {f.Text(f.Port("sda"))}.");
                vcd.Sample(1);
            }
            string vcdText = text.ToString();
            Assert.True(vcdText.Contains(" sda $end", StringComparison.Ordinal) && vcdText.Contains(" sda_outside $end", StringComparison.Ordinal),
                $"the VCD declares sda and sda_outside:\n{vcdText}");
            var lines = vcdText.Split('\n').SkipWhile(l => !l.StartsWith("#0", StringComparison.Ordinal)).ToList();
            Assert.True(lines.Count > 0 && lines.Any(l => l.StartsWith('z')) && lines.SkipWhile(l => l != "#1").Any(l => l.StartsWith('0')),
                $"sda is z at 0 and 0 at 1:\n{vcdText}");
        }
    }

    [Fact]
    public void A_run_with_an_inout_recorded_on_the_pc_replays_the_same()
    {
        var (compiled, f) = Run(OpenDrain, "t");
        byte[] image = compiled.Bitstream.ToBytes();
        uint crc = Crc32.Compute(image);
        var stream = new MemoryStream();
        using (f)
        using (var recorder = new FpgaRecorder(f, crc, null, 1, 1 << 16))
        {
            var drive = new FpgaDriver(f, null, null, recorder);
            drive.PowerUp([(f.Port("sda"), [1u]), (f.Port("pull_low"), [0u])]);
            drive.Set(f.Port("pull_low"), [1u]);
            drive.Settle();
            drive.Set(f.Port("pull_low"), [0u]);
            drive.Set(f.Port("sda"), [0u]);  // another device pulls the line low
            drive.Settle();
            ExpectRead(f, "level", 0, "released, and the line low from outside");
            recorder.Finish(b => stream.Write(b));
        }
        using var again = NativeFpga.Open(image, "t.json");
        var report = FpgaReplay.Run(again, crc, stream.ToArray());
        Assert.True(report.Matches, $"the replay is the run: {report.Describe()}");
        ExpectRead(again, "level", 0, "after the replay, as after the run");
        Assert.True(again.Read(again.Port("sda"))[0] == 0, "the outside value was recorded and replayed");
    }

    // ---- Errors ----

    [Fact]
    public void A_tri_state_buffer_inside_the_design_is_refused_with_what_to_do()
    {
        const string json = """
            {"modules": {"t": {"ports": {"a": {"direction": "input", "bits": [2]}, "oe": {"direction": "input", "bits": [3]},
                                         "y": {"direction": "output", "bits": [5]}},
              "cells": {"t1": {"type": "$tribuf", "attributes": {"src": "t.vhdl:9.3-9.40"},
                               "parameters": {"WIDTH": "00000000000000000000000000000001"}, "connections": {"A": [2], "EN": [3], "Y": [4]}},
                        "n1": {"type": "$not", "attributes": {}, "parameters": {"A_SIGNED": "0", "A_WIDTH": "00000000000000000000000000000001",
                                                                                "Y_WIDTH": "00000000000000000000000000000001"},
                               "connections": {"A": [4], "Y": [5]}}},
              "netnames": {"bus_i": {"hide_name": 0, "bits": [4]}}}}}
            """;
        var e = Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(new YosysJsonSource(json, "t.json").Read("t")));
        Assert.True(e.Message.Contains("$tribuf t1 (t.vhdl:9.3-9.40): a tri-state buffer drives bus_i, which is not an output or inout port", StringComparison.Ordinal)
                    && e.Message.Contains("tribuf -logic", StringComparison.Ordinal),
            $"expected the cell, the net, why and the fix: {e.Message}");
    }

    [Fact]
    public void Two_tri_state_buffers_on_one_net_are_refused_naming_both()
    {
        const string json = """
            {"modules": {"t": {"ports": {"a": {"direction": "input", "bits": [2]}, "b": {"direction": "input", "bits": [3]},
                                         "y": {"direction": "output", "bits": [4]}},
              "cells": {"t1": {"type": "$tribuf", "attributes": {"src": "t.vhdl:9.3-9.40"},
                               "parameters": {"WIDTH": "00000000000000000000000000000001"}, "connections": {"A": [2], "EN": [3], "Y": [4]}},
                        "t2": {"type": "$tribuf", "attributes": {"src": "t.vhdl:10.3-10.40"},
                               "parameters": {"WIDTH": "00000000000000000000000000000001"}, "connections": {"A": [3], "EN": [2], "Y": [4]}}},
              "netnames": {"y": {"hide_name": 0, "bits": [4]}}}}}
            """;
        var e = Assert.Throws<FpgaCompileException>(() => BitstreamCompiler.Compile(new YosysJsonSource(json, "t.json").Read("t")));
        Assert.True(e.Message.Contains("net y is driven by two tri-state buffers, $tribuf t1 (t.vhdl:9.3-9.40) and $tribuf t2 (t.vhdl:10.3-10.40)", StringComparison.Ordinal)
                    && e.Message.Contains("tribuf -merge", StringComparison.Ordinal),
            $"expected both cells and the fix: {e.Message}");
    }

    private static (FpgaCompileResult Compiled, NativeFpga Fpga) Run(string json, string top)
    {
        var compiled = BitstreamCompiler.Compile(new YosysJsonSource(json, "t.json").Read(top));
        Assert.True(compiled.Warnings.Count == 0, "no warnings expected: " + string.Join("; ", compiled.Warnings));
        return (compiled, NativeFpga.Open(compiled.Bitstream.ToBytes(), "t.json"));
    }

    private static void Expect(NativeFpga f, string port, uint data, uint enable, string why)
    {
        var driver = f.DriverOf(f.Port(port));
        Assert.True(driver is not null, $"{port} has an enable ({why}); the core gives it none.");
        uint gotData = f.Read(driver.Value.Data)[0], gotEnable = f.Read(driver.Value.Enable)[0];
        Assert.True(gotData == data && gotEnable == enable,
            $"{port}, {why}: expected data {Convert.ToString(data, 2)} enable {Convert.ToString(enable, 2)}, " +
            $"got data {Convert.ToString(gotData, 2)} enable {Convert.ToString(gotEnable, 2)}.");
    }

    private static void ExpectRead(NativeFpga f, string port, uint value, string why)
    {
        uint got = f.Read(f.Port(port))[0];
        Assert.True(got == value, $"{port}, {why}: expected {Convert.ToString(value, 2)}, got {Convert.ToString(got, 2)}.");
    }
}
