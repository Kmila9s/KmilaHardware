using System.Diagnostics;
using System.Globalization;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Kmila.Shared.Services;

namespace Kmila.Hardware.Cli;

/// <summary>
/// <c>kmila-board fpga …</c>: the virtual FPGA in the PC (M-FPGA-Kmila, V3; docs/KVFPGA.md). <c>build</c> compiles a
/// netlist into a «bitstream Kmila» (<c>.kbit</c>; with --map, for a board); <c>sim</c> runs one in the native core,
/// replaying a trace of the author's testbench or clocking it a number of cycles. The board's FPGA is
/// <see cref="FpgaBoardCommands"/>.
/// </summary>
internal static class FpgaCommands
{
    public static async Task<int> RunAsync(string? sub, Options o, CancellationToken ct) => sub switch
    {
        "build" => Build(o),
        "sim" => Sim(o),
        "library" => Library(o),
        _ when FpgaBoardCommands.Names.Contains(sub) => await FpgaBoardCommands.RunAsync(sub!, o, ct),
        null => throw new UsageException($"fpga needs what to do: build, sim, library, {string.Join(", ", FpgaBoardCommands.Names)}."),
        _ => throw new UsageException($"unknown fpga command '{sub}' (build, sim, library, {string.Join(", ", FpgaBoardCommands.Names)})."),
    };

    private static int Build(Options o)
    {
        string output = o.Require("--out");
        var (netlist, compiled) = Compile(o.Require("--netlist"), o.Get("--top"), o.Flag("--watches"));
        var b = compiled.Bitstream;
        string board = "";
        if (o.Get("--map") is { } mapPath)
        {
            var map = PinMap.Load(mapPath);
            var model = BoardCatalog.Load(o.BoardsDir).Get(map.Board);
            var problems = BoardLink.Apply(b, map, model);
            if (problems.Count > 0)
                throw new InvalidDataException($"{mapPath} cannot bind {netlist.Top} on {model.Name}:\n  - " + string.Join("\n  - ", problems));
            int blockPins = b.Blocks.Sum(k => k.Params.Count(p => p.Kind == FpgaParamKind.Pin));
            board = $", {b.Pins.Count} pins{(blockPins > 0 ? $" and {blockPins} block pins" : "")} of {model.Id}";
            var unbound = BoardLink.UnboundInputs(b, map);
            if (unbound.Count > 0)
                Console.WriteLine($"aviso: on the board these inputs have no pin and stay at 0 (unless one is the clock fpga run drives): {string.Join(", ", unbound)}");
        }
        byte[] image = b.ToBytes();
        File.WriteAllBytes(output, image);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{output}: {image.Length} bytes, {netlist.Top}: {b.Ports.Count} ports, {b.Registers.Count} registers, " +
            $"{b.Memories.Count} memories, {b.Code.Count} instructions, {b.Watches.Count} watches{board}"));
        return 0;
    }

    /// <summary>Writes the board's blocks library, kmila_hw (VHDL package, yosys's Verilog stubs and the simulation models), into --out.</summary>
    private static int Library(Options o)
    {
        string folder = o.Require("--out");
        Directory.CreateDirectory(folder);
        foreach (var (name, text) in new[] { (HardBlockSources.VhdlFile, HardBlockSources.Vhdl), (HardBlockSources.VerilogFile, HardBlockSources.Verilog),
                                             (HardBlockSources.ModelsFile, HardBlockSources.Models) })
        {
            string path = Path.Combine(folder, name);
            File.WriteAllText(path, text);
            Console.WriteLine($"{path}: {string.Join(", ", HardBlocks.All.Select(b => b.Type))}");
        }
        return 0;
    }

    private static int Sim(Options o)
    {
        using var fpga = Open(o);
        if (o.Get("--trace") is { } tracePath)
        {
            if (o.Get("--cycles") is not null || o.Get("--set") is not null)
                throw new UsageException("--trace replays the testbench's inputs: it does not go with --cycles or --set.");
            var report = TraceReplay.Run(fpga, FpgaTrace.Parse(FpgaFiles.ReadText(tracePath), tracePath), tracePath);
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
        uint[] low = [0], high = [1];
        fpga.Set(clock, low);
        using var blocks = Blocks(fpga, o);
        fpga.PowerUp();

        var outputs = fpga.Ports.Where(p => p.Direction == 1).ToList();
        var words = outputs.Select(p => new uint[Bitstream.WordsOf(fpga.Width(p))]).ToArray();
        using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = false };
        if (every > 0) output.WriteLine("cycle\t" + string.Join('\t', outputs.Select(p => p.Name)));
        var watch = Stopwatch.StartNew();
        for (long c = 1; c <= cycles; c++)
        {
            if (blocks is null)
            {
                fpga.Set(clock, high);
                fpga.Settle();
            }
            else
                blocks.RisingEdge(clock, high);
            if (every > 0 && c % every == 0)
            {
                output.Write(c.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < outputs.Count; i++)
                {
                    fpga.Read(outputs[i], words[i]);
                    output.Write('\t');
                    output.Write(FpgaBits.ToText(words[i], fpga.Width(outputs[i])));
                }
                output.WriteLine();
            }
            fpga.Set(clock, low);
            fpga.Settle();
        }
        watch.Stop();
        output.Flush();
        double seconds = Math.Max(watch.Elapsed.TotalSeconds, 1e-9);
        string what = every > 0 ? $"with the outputs printed every {every}" : "in the native core";
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{cycles} cycles of {clock.Name} in {watch.Elapsed.TotalMilliseconds:0.###} ms: {cycles / seconds:0} cycles/s {what}"));
        return 0;
    }

    /// <summary>
    /// The design's board blocks with their transports (--block INSTANCE=TRANSPORT, docs/BLOQUES.md «En la PC»); null when
    /// it has none. A block without --block sends nowhere and receives nothing, and the run says so.
    /// </summary>
    private static NativeBlocks? Blocks(NativeFpga fpga, Options o)
    {
        var specs = o.Get("--block") is null ? [] : o.All("--block");
        if (fpga.Blocks.Count == 0)
            return specs.Count == 0 ? null : throw new UsageException($"--block: {fpga.Origin} has no board blocks.");
        var transports = new Dictionary<string, IBlockTransport>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var spec in specs)
            {
                int eq = spec.IndexOf('=', StringComparison.Ordinal);
                var block = eq <= 0 ? null : fpga.Blocks.FirstOrDefault(b => string.Equals(b.Name, spec[..eq], StringComparison.OrdinalIgnoreCase));
                if (block is null)
                    throw new UsageException($"--block expects INSTANCE=TRANSPORT with an instance of {string.Join(", ", fpga.Blocks.Select(b => $"{b.Name} ({b.Type})"))}, got '{spec}'.");
                transports[block.Name] = BlockTransports.Create(spec[(eq + 1)..], block);
            }
            var idle = fpga.Blocks.Where(b => !transports.ContainsKey(b.Name)).Select(b => b.Name).ToList();
            if (idle.Count > 0)
                Console.Error.WriteLine($"aviso: without --block, {string.Join(", ", idle)} send nowhere and receive nothing ({BlockTransports.Kinds}).");
            return new NativeBlocks(fpga, transports);
        }
        catch
        {
            // The transports opened so far (sockets) are closed before the error travels on.
            foreach (var t in transports.Values) t.Dispose();
            throw;
        }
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
        var netlist = new YosysJsonSource(FpgaFiles.ReadText(path), path).Read(top);
        var compiled = BitstreamCompiler.Compile(netlist, new FpgaCompileOptions(Watches: watches));
        foreach (var w in compiled.Warnings) Console.Error.WriteLine($"kmila-board: warning: {w}");
        return (netlist, compiled);
    }

    internal static FpgaSignal Input(NativeFpga fpga, string name, string option)
    {
        return fpga.FindPort(name) is { Direction: 0 } port
            ? port
            : throw new UsageException($"{option}: the design has no input '{name}'; its inputs are {string.Join(", ", fpga.Ports.Where(p => p.Direction == 0).Select(p => p.Name))}.");
    }

    // The input that clocks the design: the first one-bit input named like a clock, by the rule the editor and
    // 'kmila-board bench' use (ClockPortPolicy: clk, clock, sys_clk, clk_i, aclk…), so both clock the same port.
    internal static FpgaSignal DefaultClock(NativeFpga fpga)
    {
        var inputs = fpga.Ports.Where(p => p.Direction == 0 && fpga.Width(p) == 1).ToList();
        return inputs.FirstOrDefault(p => ClockPortPolicy.IsClockPortName(p.Name))
            ?? throw new UsageException($"the design has no one-bit input named like a clock (clk, clock, sys_clk, clk_i…); say which with --clock (inputs: {string.Join(", ", inputs.Select(p => p.Name))}).");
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
