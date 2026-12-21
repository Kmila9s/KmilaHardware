using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>The trace format and its replay on the native core (docs/KVFPGA.md «Comparación con GHDL»).</summary>
public class FpgaTraceTests
{
    private const string FlipFlop = """
        {"modules": {"ffd": {
          "ports": {"clk": {"direction": "input", "bits": [2]}, "d": {"direction": "input", "bits": [3]},
                    "q": {"direction": "output", "bits": [4]}},
          "cells": {
            "$dff$1": {"type": "$dff", "attributes": {"src": "ffd.vhdl:9.7-11.13"},
              "parameters": {"CLK_POLARITY": "1", "WIDTH": "00000000000000000000000000000001"},
              "connections": {"CLK": [2], "D": [3], "Q": [4]}}
          },
          "netnames": {"q": {"hide_name": 0, "bits": [4]}}
        }}}
        """;

    private static TraceReport Replay(string trace)
    {
        var netlist = new YosysJsonSource(FlipFlop, "ffd.json").Read("ffd");
        using var fpga = NativeFpga.Open(BitstreamCompiler.Compile(netlist).Bitstream.ToBytes(), "ffd.json");
        return TraceReplay.Run(fpga, FpgaTrace.Parse(trace, "ffd.trace"), "ffd.trace");
    }

    [Fact]
    public void A_clock_declared_0_that_rises_at_time_0_is_an_edge()
    {
        // Elaboration: clk = '0', d = '0'; at time 0 both go to 1 in the same delta, so the flip-flop takes d = 1.
        var report = Replay("""
            # clk := '0' in the testbench, then clk <= '1' and d <= '1' at time 0
            port clk in 1
            port d in 1
            port q out 1
            i 0 0
            i 1 0
            t 0
            0 1
            1 1
            2 1
            t 10000000
            0 0
            t 20000000
            0 1
            1 0
            2 0
            t 30000000
            0 0
            """);
        Assert.True(report.Matches && report.Compared == 4, $"the edge at time 0 captures d = 1, then the edge at 20 ns d = 0: {report.Describe()}");
    }

    [Fact]
    public void A_clock_that_is_U_at_elaboration_has_not_risen_at_time_0()
    {
        // rising_edge needs a known value before: U -> 1 is no edge, so q keeps its power-up 0. The trace claims q = 1
        // after time 0 on purpose, to see the replay disagree, and say where and how.
        var report = Replay("""
            port clk in 1
            port d in 1
            port q out 1
            i 0 U
            i 1 1
            t 0
            0 1
            1 1
            2 1
            t 10000000
            0 0
            2 0
            """);
        Assert.True(report.Mismatches is [{ Port: "q", TimeFs: 10_000_000, Interval: 1, Expected: "1", Got: "0" }],
            $"U -> 1 at time 0 is not an edge, so q is 0 at the end of the first interval: {report.Describe()}");
        Assert.Contains("q at 10 ns (interval 1): expected 1, got 0", report.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void Data_that_changes_one_delta_after_the_clock_edge_is_not_captured_by_it_data_in_the_edge_delta_is()
    {
        // At 10 ns: the edge and d = 1 in delta 0 (the flip-flop takes 1); at 20 ns: the edge in delta 0 and d = 0 one
        // delta later, as after "wait until rising_edge(clk); d <= '0';" (it keeps 1 until the next edge, at 30 ns).
        var report = Replay("""
            port clk in 1
            port d in 1
            port q out 1
            i 0 0
            i 1 0
            i 2 0
            t 10000000
            0 1
            1 1
            t 10000000 +1
            2 1
            t 15000000
            0 0
            t 20000000
            0 1
            t 20000000 +1
            1 0
            t 25000000
            0 0
            t 30000000
            0 1
            t 30000000 +1
            2 0
            t 35000000
            0 0
            """);
        Assert.True(report.Matches && report.Compared == 6 && report.Intervals == 6,
            $"q is 1 from the edge at 10 ns until the one at 30 ns, in 6 intervals: {report.Describe()}");
    }

    [Fact]
    public void The_text_form_reads_back_as_it_was_written()
    {
        var trace = new FpgaTrace(["two ports"], [new TracePort("a", PortDirection.Input, 3), new TracePort("y", PortDirection.Output, 1)],
            [new TraceChange(0, "0U1"), new TraceChange(1, "U")],
            [new TraceStep(0, 0, [new TraceChange(0, "101")]), new TraceStep(0, 2, [new TraceChange(1, "1")]), new TraceStep(5_000_000, 0, [new TraceChange(1, "0")])]);
        string text = trace.ToText();
        var back = FpgaTrace.Parse(text, "t.trace");
        Assert.True(back.ToText() == text, $"written:\n{text}\nread back and written again:\n{back.ToText()}");
    }

    [Theory]
    [InlineData("port a in 1\nport y out 1\ni 2 0\n", "t.trace:3: port 2 does not exist; the trace declares 2.")]
    [InlineData("port a in 1\nt 5 +1\nt 5\n", "t.trace:3: cycle 5 fs +0 is not after 5 fs +1.")]
    [InlineData("port a in 1\nt 0\n3 1\n", "t.trace:3: port 3 does not exist; the trace declares 1.")]
    [InlineData("port a sideways 1\n", "t.trace:1: port a: expected in or out, got \"sideways\".")]
    public void A_malformed_trace_is_refused_with_its_line_and_what_was_expected(string text, string message)
    {
        var e = Assert.Throws<FormatException>(() => FpgaTrace.Parse(text, "t.trace"));
        Assert.True(e.Message == message, $"expected \"{message}\", got \"{e.Message}\"");
    }
}
