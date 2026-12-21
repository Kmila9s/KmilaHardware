using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;

namespace Kmila.Hardware.Cli;

/// <summary>
/// <c>kmila-board fpga …</c>: the virtual FPGA in the PC (M-FPGA-Kmila, V3; docs/KVFPGA.md). <c>build</c> compiles a
/// netlist into a «bitstream Kmila» (<c>.kbit</c>); <c>sim</c> runs one in the native core, replaying a trace of the
/// author's testbench or clocking it a number of cycles.
/// </summary>
internal static class FpgaCommands
{
    public static int Run(string? sub, Options o) => sub switch
    {
        "build" => Build(o),
        "sim" => Sim(o),
        null => throw new UsageException("fpga needs what to do: build or sim."),
        _ => throw new UsageException($"unknown fpga command '{sub}' (build or sim)."),
    };

    private static int Build(Options o)
    {
        string output = o.Require("--out");
        var (netlist, compiled) = Compile(o.Require("--netlist"), o.Get("--top"), o.Flag("--watches"));
        byte[] image = compiled.Bitstream.ToBytes();
        File.WriteAllBytes(output, image);
        var b = compiled.Bitstream;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{output}: {image.Length} bytes, {netlist.Top}: {b.Ports.Count} ports, {b.Registers.Count} registers, " +
            $"{b.Memories.Count} memories, {b.Code.Count} instructions, {b.Watches.Count} watches"));
        return 0;
    }

    private static int Sim(Options o)
    {
        using var fpga = Open(o);
        if (o.Get("--trace") is { } tracePath)
        {
            if (o.Get("--cycles") is not null || o.Get("--set") is not null)
                throw new UsageException("--trace replays the testbench's inputs: it does not go with --cycles or --set.");
            var report = TraceReplay.Run(fpga, FpgaTrace.Parse(ReadText(tracePath), tracePath), tracePath);
            Console.WriteLine($"{tracePath}: {report.Describe()}");
            return report.Matches ? 0 : 1;
        }
        return Clocked(fpga, o);
    }

    // The design with its inputs held (--set) and the clock toggled for --cycles cycles: the outputs after each rising
    // edge (every --every cycles), and the native core's speed.
    private static int Clocked(NativeFpga fpga, Options o)
    {
        int cycles = o.Int("--cycles") ?? 10;
        int every = o.Int("--every") ?? 1;
        var clock = o.Get("--clock") is { } name ? Input(fpga, name, "--clock") : DefaultClock(fpga);
        foreach (var set in o.Get("--set") is null ? Array.Empty<string>() : o.All("--set"))
        {
            int eq = set.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) throw new UsageException($"--set expects PORT=VALUE (bits, or 0x and hex digits), got '{set}'.");
            var port = Input(fpga, set[..eq], "--set");
            fpga.Set(port, Value(set[(eq + 1)..], fpga.Width(port), set));
        }
        fpga.Set(clock, [0]);
        fpga.PowerUp();

        var outputs = fpga.Ports.Where(p => p.Direction == 1).ToList();
        if (every > 0) Console.WriteLine("cycle\t" + string.Join('\t', outputs.Select(p => p.Name)));
        var watch = Stopwatch.StartNew();
        for (long c = 1; c <= cycles; c++)
        {
            fpga.Set(clock, [1]);
            fpga.Settle();
            if (every > 0 && c % every == 0)
                Console.WriteLine(c.ToString(CultureInfo.InvariantCulture) + "\t" + string.Join('\t', outputs.Select(p => FpgaBits.ToText(fpga.Read(p), fpga.Width(p)))));
            fpga.Set(clock, [0]);
            fpga.Settle();
        }
        watch.Stop();
        double seconds = Math.Max(watch.Elapsed.TotalSeconds, 1e-9);
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{cycles} cycles of {clock.Name} in {watch.Elapsed.TotalMilliseconds:0.###} ms: {cycles / seconds:0} cycles/s in the native core"));
        return 0;
    }

    private static NativeFpga Open(Options o)
    {
        if (o.Get("--kbit") is { } kbit)
        {
            if (o.Get("--netlist") is not null) throw new UsageException("give --kbit or --netlist, not both.");
            return NativeFpga.Open(File.ReadAllBytes(kbit), kbit);
        }
        string netlist = o.Get("--netlist") ?? throw new UsageException("missing --kbit (a compiled design) or --netlist (yosys JSON).");
        return NativeFpga.Open(Compile(netlist, o.Get("--top"), o.Flag("--watches")).Compiled.Bitstream.ToBytes(), netlist);
    }

    private static (Netlist Netlist, FpgaCompileResult Compiled) Compile(string path, string? top, bool watches)
    {
        var netlist = new YosysJsonSource(ReadText(path), path).Read(top);
        var compiled = BitstreamCompiler.Compile(netlist, new FpgaCompileOptions(Watches: watches));
        foreach (var w in compiled.Warnings) Console.Error.WriteLine($"kmila-board: warning: {w}");
        return (netlist, compiled);
    }

    // A file as text; .gz files (the bench's data) unpacked.
    private static string ReadText(string path)
    {
        if (!path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) return File.ReadAllText(path);
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static FpgaSignal Input(NativeFpga fpga, string name, string option)
    {
        var port = fpga.Ports.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        return port is { Direction: 0 }
            ? port
            : throw new UsageException($"{option}: the design has no input '{name}'; its inputs are {string.Join(", ", fpga.Ports.Where(p => p.Direction == 0).Select(p => p.Name))}.");
    }

    // The input that clocks the design: the only one-bit input named like a clock (clk, clock, …).
    private static FpgaSignal DefaultClock(NativeFpga fpga)
    {
        var inputs = fpga.Ports.Where(p => p.Direction == 0 && fpga.Width(p) == 1).ToList();
        var clocks = inputs.Where(p => p.Name.Contains("clk", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("clock", StringComparison.OrdinalIgnoreCase)).ToList();
        return clocks.Count == 1
            ? clocks[0]
            : throw new UsageException(clocks.Count == 0
                ? $"the design has no one-bit input named like a clock (clk, clock); say which with --clock (inputs: {string.Join(", ", inputs.Select(p => p.Name))})."
                : $"the inputs {string.Join(" and ", clocks.Select(p => p.Name))} are named like a clock: say which with --clock.");
    }

    // Bits, most significant first (shorter than the port: zero-extended), or 0x and hex digits.
    private static uint[] Value(string text, int width, string option)
    {
        var words = new uint[Bitstream.WordsOf(width)];
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        string digits = hex ? text[2..] : text;
        int bitsPerDigit = hex ? 4 : 1;
        if (digits.Length == 0 || digits.Any(c => !Uri.IsHexDigit(c) || !hex && c is not ('0' or '1')))
            throw new UsageException($"--set {option}: the value is bits (0 and 1) or 0x and hex digits.");
        for (int i = 0; i < digits.Length; i++)
        {
            int digit = Convert.ToInt32(digits[digits.Length - 1 - i].ToString(), 16);
            for (int k = 0; k < bitsPerDigit; k++)
            {
                if ((digit >> k & 1) == 0) continue;
                int bit = i * bitsPerDigit + k;
                if (bit >= width) throw new UsageException($"--set {option}: the value has more than the port's {width} bits.");
                words[bit / 32] |= 1u << (bit % 32);
            }
        }
        return words;
    }
}
