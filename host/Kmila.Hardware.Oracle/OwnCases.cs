using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// The designs written for one feature of the virtual FPGA, a folder of conformance/kvfpga with one design per file
/// (CASE.vhd, entity CASE) and its testbench (tb/CASE_tb.vhd). Each design is synthesized with the folder's library
/// first, then every file of the folder by name (a design that wraps another is named after it, uart_probe_fast after
/// uart_probe); its netlist is CASE.json.gz. Each case also runs in GHDL under its testbench, and its ports' trace is
/// CASE.trace.gz, which the tests replay on the virtual FPGA. --check compares both with what is committed.
/// <list type="bullet">
/// <item><see cref="Blocks"/> (HW-E6): with the package kmila_hw and never a block's entity, so GHDL leaves every block
/// unbound and yosys keeps it as a black box (docs/BLOQUES.md); the testbench runs with the blocks' models
/// (hdl/kmila_hw/kmila_hw_models.vhd, the PC's loop transport), for FpgaBlockCosimTests.</item>
/// <item><see cref="TriState"/> (HW-E10): tri-state outputs and inouts, with the yosys script for a 'z' (D-HW40), for
/// FpgaTriStateTests.</item>
/// </list>
/// </summary>
public static class OwnCases
{
    /// <summary>A folder of cases: what its designs and testbenches need besides themselves, and what it says.</summary>
    private sealed record Kind(string Name, string Folder, IReadOnlyList<string> Library, IReadOnlyList<string> Models, string Purpose,
        string Simulated, Func<Bitstream, string> Describe);

    private static readonly string Package = Path.Combine("hdl", "kmila_hw", HardBlockSources.VhdlFile);
    private static readonly string ModelsFile = Path.Combine("hdl", "kmila_hw", HardBlockSources.ModelsFile);

    public static readonly string BlocksFolder = "conformance/kvfpga/blocks", TriStateFolder = "conformance/kvfpga/tristate";

    public static Task<int> Blocks(string folder, TimeSpan timeout, bool check) => RunAsync(new Kind("blocks", folder, [Package], [ModelsFile],
        "each block case runs under its testbench for the cosimulation", $", the blocks as {HardBlockSources.ModelsFile} simulates them",
        b => $"{b.Blocks.Count} blocks ({string.Join(", ", b.Blocks.Select(k => $"{k.Name} {k.Type}"))})"), timeout, check);

    public static Task<int> TriState(string folder, TimeSpan timeout, bool check) => RunAsync(new Kind("tristate", folder, [], [],
        "each tri-state case runs under its testbench, whose trace FpgaTriStateTests replays", "",
        b => $"format {b.Format}, {b.TriStates.Count} ports with an enable ({string.Join(", ", b.TriStates.Select(t => b.Ports[t.Port].Name))})"), timeout, check);

    private static async Task<int> RunAsync(Kind kind, TimeSpan timeout, bool check)
    {
        if (await BenchCorpus.ToolsAsync(kind.Name) is not (var ghdl, var yosys, _)) return 2;
        if (kind.Library.Concat(kind.Models).FirstOrDefault(f => !File.Exists(f)) is { } missing)
            return Program.Fail($"{missing} is missing: run from KmilaHardware (kmila-board fpga library --out hdl/kmila_hw writes " +
                                $"{HardBlockSources.VhdlFile}; {HardBlockSources.ModelsFile} is written by hand).");
        string folder = kind.Folder;
        var sources = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.vhd").Order(StringComparer.Ordinal).ToList() : [];
        if (sources.Count == 0) return Program.Fail($"{folder} has no designs (*.vhd).");
        var differences = new List<string>();
        foreach (var file in sources)
        {
            string id = Path.GetFileNameWithoutExtension(file);
            var r = await BenchCorpus.SynthesizeAsync([.. kind.Library, .. sources], id, $"{id} (conformance/kvfpga/{kind.Name})", ghdl, yosys, timeout);
            if (r.Netlist is null)
                return Program.Fail($"{id}: {r.Status}: {r.Detail}");
            var compiled = BitstreamCompiler.Compile(r.Netlist);  // a case must compile: FpgaCompileException says why
            string path = Path.Combine(folder, id + ".json.gz");
            Console.WriteLine($"[{kind.Name}] {id}: {kind.Describe(compiled.Bitstream)}");
            foreach (var w in compiled.Warnings) Console.WriteLine($"[{kind.Name}] {id}: warning: {w}");
            if (!check)
                Regen.WriteGz(path, r.Json!);
            else if (Regen.ReadGz(path) != r.Json)
                differences.Add($"{id}: {path} is not what GHDL and yosys give now");

            string bench = Path.Combine(folder, "tb", id + "_tb.vhd");
            if (!File.Exists(bench))
                return Program.Fail($"{id}: {bench} is missing: {kind.Purpose}.");
            var (trace, status, problem) = await GhdlTrace.RunAsync([.. kind.Library, .. kind.Models, .. sources, bench], id + "_tb", "08", null, r.Netlist,
                [$"{kind.Name}/{id}: the ports of {id} under {id}_tb in GHDL{kind.Simulated} (--trace-signals)"],
                timeout, (rc, log) => rc == 0 ? null : $"exit {rc}: {BenchCorpus.OneLine(log)}");
            if (trace is null)
                return Program.Fail($"{id}: {status}: {problem}");
            string tracePath = Path.Combine(folder, id + ".trace.gz"), text = trace.ToText();
            Console.WriteLine($"[{kind.Name}] {id}: trace of {trace.Steps.Count} delta cycles");
            if (!check)
                Regen.WriteGz(tracePath, text);
            else if (Regen.ReadGz(tracePath) != text)
                differences.Add($"{id}: {tracePath} is not what GHDL gives now{(kind.Models.Count > 0 ? " with the models" : "")}");
        }
        if (differences.Count == 0) return 0;
        foreach (var d in differences) Console.WriteLine("  " + d);
        Console.WriteLine($"Review them, then run 'tools/oracle.sh {kind.Name}' and commit {folder}/.");
        return 1;
    }
}
