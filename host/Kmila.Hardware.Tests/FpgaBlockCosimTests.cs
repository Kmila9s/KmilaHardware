using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;
using Xunit.Abstractions;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The blocks' cosimulation (HW-E6 E6.2): each case of conformance/kvfpga/blocks as GHDL runs it under its testbench
/// with the blocks' models (hdl/kmila_hw/kmila_hw_models.vhd; CASE.trace.gz, written by tools/oracle.sh blocks), replayed
/// on the virtual FPGA with the same blocks on loop transports: the models and the shared edge logic
/// (core/src/kvfpga_blocks.cpp) must give the same ports at every interval.
/// </summary>
public class FpgaBlockCosimTests(ITestOutputHelper output)
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "blocks");

    [Theory]
    [InlineData("uart_probe")]
    [InlineData("uart_probe_fast")]
    [InlineData("pwm_probe")]
    [InlineData("pwm_probe_slow")]
    [InlineData("udp_echo")]
    [InlineData("espnow_burst")]
    [InlineData("espnow_probe")]
    [InlineData("espnow_probe_nobody")]
    [InlineData("ble_echo")]
    public void The_virtual_FPGA_with_loop_blocks_gives_what_GHDL_gives_with_the_models(string top)
    {
        string origin = $"blocks/{top}", netlistPath = Path.Combine(Folder, top + ".json.gz"), tracePath = Path.Combine(Folder, top + ".trace.gz");
        Assert.True(File.Exists(tracePath), $"{tracePath} is missing: run 'tools/oracle.sh blocks' (GHDL with the models) and commit it.");
        var netlist = new YosysJsonSource(FpgaFiles.ReadText(netlistPath), netlistPath).Read(top);
        var bitstream = BitstreamCompiler.Compile(netlist).Bitstream;
        var trace = FpgaTrace.Parse(FpgaFiles.ReadText(tracePath), tracePath);
        using var fpga = NativeFpga.Open(bitstream.ToBytes(), origin);
        var transports = bitstream.Blocks.ToDictionary(b => b.Name, IBlockTransport (_) => new LoopTransport());
        using var blocks = new NativeBlocks(fpga, transports);
        var report = TraceReplay.Run(fpga, trace, origin, blocks, "clk");
        output.WriteLine($"{origin}: {report.Intervals} intervals, {report.Compared} values compared, {report.Unknown} not 0/1");
        Assert.True(report.Matches && report.Compared > 0, $"{origin} with loop transports ({string.Join(", ", transports.Keys)}): {report.Describe()}");
        foreach (var t in transports.Values) t.Dispose();
    }
}
