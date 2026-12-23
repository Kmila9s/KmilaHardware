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

    /// <summary>The path of the board's <paramref name="name"/> .kbit (conformance/kvfpga/board/NAME-esp32.kbit: counter8, lfsr8…).</summary>
    public static string BoardKbit(string name) => Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "board", $"{name}-esp32.kbit");

    /// <summary>A netlist file (.json or .json.gz).</summary>
    public static NativeFpga OpenFile(string path, string top) => Open(FpgaFiles.ReadText(path), top, path);
}
