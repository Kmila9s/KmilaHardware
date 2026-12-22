using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;

namespace Kmila.Hardware.Tests;

/// <summary>A design's netlist (yosys JSON) compiled and opened on the virtual FPGA, as the PC runs it.</summary>
internal static class TestDesigns
{
    /// <param name="json">The netlist's text.</param>
    /// <param name="top">Its top module.</param>
    /// <param name="origin">Where it came from, for messages.</param>
    public static NativeFpga Open(string json, string top, string origin) =>
        NativeFpga.Open(BitstreamCompiler.Compile(new YosysJsonSource(json, origin).Read(top)).Bitstream.ToBytes(), origin);

    /// <summary>A netlist file (.json or .json.gz).</summary>
    public static NativeFpga OpenFile(string path, string top) => Open(FpgaFiles.ReadText(path), top, path);
}
