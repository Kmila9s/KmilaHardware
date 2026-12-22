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
        "replay" => Replay(o),
        "library" => Library(o),
        _ when FpgaBoardCommands.Names.Contains(sub) => await FpgaBoardCommands.RunAsync(sub!, o, ct),
        null => throw new UsageException($"fpga needs what to do: build, sim, replay, library, {string.Join(", ", FpgaBoardCommands.Names)}."),
        _ => throw new UsageException($"unknown fpga command '{sub}' (build, sim, replay, library, {string.Join(", ", FpgaBoardCommands.Names)})."),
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
        var (fpga, crc) = Open(o);
        using var _ = fpga;
        if (o.Get("--trace") is { } tracePath)
        {
            if (o.Get("--cycles") is not null || o.Get("--set") is not null || o.Get("--record") is not null)
                throw new UsageException("--trace replays the testbench's inputs: it does not go with --cycles, --set or --record.");
            var report = TraceReplay.Run(fpga, FpgaTrace.Parse(FpgaFiles.ReadText(tracePath), tracePath), tracePath);
            Console.WriteLine($"{tracePath}: {report.Describe()}");
            return report.Matches ? 0 : 1;
        }
        return Clocked(fpga, crc, o);
    }

    // The buffer of a recording on the PC: drained every DrainEvery cycles, so it never fills.
    private const int RecordBuffer = 1 << 20, DrainEvery = 1024;

    // The design with its inputs held (--set) and the clock toggled for --cycles cycles, driven as the board drives it
    // (FpgaDriver): the outputs after each rising edge (every --every cycles), and the native core's speed. With
    // --record F.krec, the run recorded as the board records one (docs/GRABACION.md).
    private static int Clocked(NativeFpga fpga, uint kbitCrc, Options o)
    {
        int cycles = o.Int("--cycles") ?? 10;
        int every = o.Int("--every") ?? 1;
        var clock = o.Get("--clock") is { } name ? Input(fpga, name, "--clock") : DefaultClock(fpga);
        var inputs = new List<(FpgaSignal, uint[])>();
        foreach (var set in o.Get("--set") is null ? Array.Empty<string>() : o.All("--set"))
        {
            int eq = set.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) throw new UsageException($"--set expects PORT=VALUE (bits, or 0x and hex digits), got '{set}'.");
            var port = Input(fpga, set[..eq], "--set");
            inputs.Add((port, Value(set[(eq + 1)..], fpga.Width(port), set)));
        }
        using var blocks = Blocks(fpga, o);
        string? recordPath = o.Get("--record");
        using var recorder = recordPath is null ? null : new FpgaRecorder(fpga, kbitCrc, clock, o.Int("--check-every") ?? 1024, RecordBuffer);
        using var file = recordPath is null ? null : new KrecFile.Writer(recordPath);
        var drive = new FpgaDriver(fpga, clock, blocks, recorder);
        drive.PowerUp(inputs);

        var outputs = fpga.Ports.Where(p => p.Direction == 1).ToList();
        var words = outputs.Select(p => new uint[Bitstream.WordsOf(fpga.Width(p))]).ToArray();
        using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = false };
        if (every > 0) output.WriteLine("cycle\t" + string.Join('\t', outputs.Select(p => p.Name)));
        var watch = Stopwatch.StartNew();
        for (long c = 1; c <= cycles; c++)
        {
            drive.Rise();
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
            drive.Fall();
            if (file is not null && c % DrainEvery == 0) recorder!.Drain(file.Append);
        }
        watch.Stop();
        output.Flush();
        double seconds = Math.Max(watch.Elapsed.TotalSeconds, 1e-9);
        string what = every > 0 ? $"with the outputs printed every {every}" : "in the native core";
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{cycles} cycles of {clock.Name} in {watch.Elapsed.TotalMilliseconds:0.###} ms: {cycles / seconds:0} cycles/s {what}"));
        if (file is not null)
        {
            recorder!.End();
            recorder.Drain(file.Append);
            Console.Error.WriteLine($"{file.Path}: {file.Bytes} bytes recorded; kmila-board fpga replay --rec {file.Path} replays them.");
        }
        return 0;
    }

    // --rec F.krec replayed on --kbit F.kbit (docs/GRABACION.md): the same as recorded or where it differs; with --vcd,
    // its ports as a VCD. Exit 0 only when everything replayed matched.
    private static int Replay(Options o)
    {
        string kbit = o.Require("--kbit"), recPath = o.Require("--rec");
        byte[] image = File.ReadAllBytes(kbit);
        var contents = KrecFile.Read(recPath);
        if (contents.Damage is { } damage)
            Console.Error.WriteLine($"aviso: {damage}; se reproduce lo que hay antes.");
        using var fpga = NativeFpga.Open(image, kbit);
        var info = FpgaReplay.Info(contents.Stream, recPath);
        if (info.BoardRun is { } run)
            Console.WriteLine($"{recPath}: grabada en la placa (firmware {info.BoardFirmware}), corrida en modo {run.Mode}" +
                              (run.Mode == Protocol.FpgaRunMode.Timer ? string.Create(CultureInfo.InvariantCulture, $" a {run.MilliHz / 1000.0:0.###} Hz") : ""));
        VcdSteps? vcd = o.Get("--vcd") is { } vcdPath ? VcdSteps.Create(vcdPath, fpga, info) : null;
        ReplayReport report;
        using (vcd)
            report = FpgaReplay.Run(fpga, Crc32.Compute(image), contents.Stream, vcd is null ? null : vcd.Step);
        Console.WriteLine($"{recPath}: {report.Describe()}");
        if (vcd is not null) Console.WriteLine($"{vcd.Path}: los puertos de la reproducción, paso a paso.");
        return report.Matches ? 0 : 1;
    }

    // The replay's steps into a VCD: a board's timer gives each half period its time (in ps); without one (fastest,
    // free, or recorded on the PC) a unit is half a cycle, and the file says so.
    private sealed class VcdSteps : IDisposable
    {
        private readonly StreamWriter _file;
        private readonly VcdWriter _vcd;
        private readonly ulong _half;
        private readonly bool _clocked;
        private ulong _halves;

        private VcdSteps(string path, StreamWriter file, VcdWriter vcd, ulong half, bool clocked)
        {
            Path = path;
            _file = file;
            _vcd = vcd;
            _half = half;
            _clocked = clocked;
        }

        public string Path { get; }

        public static VcdSteps Create(string path, NativeFpga fpga, RecordingInfo info)
        {
            var file = new StreamWriter(path);
            string scope = System.IO.Path.GetFileNameWithoutExtension(fpga.Origin);
            VcdWriter vcd = info.BoardRun is { Mode: Protocol.FpgaRunMode.Timer, MilliHz: > 0 } run
                ? new VcdWriter(file, fpga, scope, "1 ps", string.Create(CultureInfo.InvariantCulture, $"the board's timer at {run.MilliHz / 1000.0:0.###} Hz"))
                : new VcdWriter(file, fpga, scope, "1 ns", "no real-time clock (as fast as it went, free, or recorded on the PC): one unit is half a cycle");
            ulong half = info.BoardRun is { Mode: Protocol.FpgaRunMode.Timer, MilliHz: > 0 } r ? 500_000_000_000_000UL / r.MilliHz : 1;
            return new VcdSteps(path, file, vcd, half, info.ClockPort is not null);
        }

        public void Step(ulong cycles, FpgaStep step)
        {
            if (step is FpgaStep.Rise or FpgaStep.Fall || step == FpgaStep.Settle && !_clocked) _halves++;
            _vcd.Sample(_halves * _half);
        }

        public void Dispose()
        {
            _vcd.Dispose();
            _file.Dispose();
        }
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

    // The design of --kbit or --netlist, and the CRC32 of its .kbit (what a recording of it keeps).
    private static (NativeFpga Fpga, uint Crc) Open(Options o)
    {
        string origin;
        byte[] image;
        if (o.Get("--kbit") is { } kbit)
        {
            if (o.Get("--netlist") is not null) throw new UsageException("give --kbit or --netlist, not both.");
            (origin, image) = (kbit, File.ReadAllBytes(kbit));
        }
        else
        {
            origin = o.Get("--netlist") ?? throw new UsageException("missing --kbit (a compiled design) or --netlist (yosys JSON).");
            image = Compile(origin, o.Get("--top"), o.Flag("--watches")).Compiled.Bitstream.ToBytes();
        }
        return (NativeFpga.Open(image, origin), Crc32.Compute(image));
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
