using System.IO.Compression;
using System.Text;

namespace Kmila.Hardware.Fpga;

/// <summary>The virtual FPGA's text files (netlists, traces), read the same way everywhere.</summary>
public static class FpgaFiles
{
    /// <summary>A file as UTF-8 text; a <c>.gz</c> one (the bench's data, conformance/kvfpga/bench) is unpacked.</summary>
    public static string ReadText(string path)
    {
        if (!path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) return File.ReadAllText(path);
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
