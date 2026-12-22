using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// The designs with the board's blocks (HW-E6, conformance/kvfpga/blocks/CASE.vhd, entity CASE): each synthesized
/// with the package kmila_hw first, then every file of the folder by name (a design that wraps another is named after
/// it, uart_probe_fast after uart_probe), and never a block's entity, so GHDL leaves every block unbound and yosys keeps
/// it as a black box (docs/BLOQUES.md). Their netlists are CASE.json.gz.
/// Each case also runs in GHDL under its testbench (tb/CASE_tb.vhd) with the blocks' models (hdl/kmila_hw/
/// kmila_hw_models.vhd, the PC's loop transport), and its ports' trace is CASE.trace.gz: FpgaBlockCosimTests replays it
/// on the virtual FPGA with loop transports, cycle by cycle. --check compares both with what is committed.
/// </summary>
public static class BlockCases
{

    public static async Task<int> RunAsync(string folder, TimeSpan timeout, bool check)
    {
        if (await BenchCorpus.ToolsAsync("blocks") is not (var ghdl, var yosys, _)) return 2;
        string package = Path.Combine("hdl", "kmila_hw", HardBlockSources.VhdlFile);
        string models = Path.Combine("hdl", "kmila_hw", HardBlockSources.ModelsFile);
        if (!File.Exists(package) || !File.Exists(models))
            return Program.Fail($"{package} or {models} is missing: run from KmilaHardware (kmila-board fpga library --out hdl/kmila_hw writes the " +
                                "first; the second is written by hand).");
        var sources = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.vhd").Order(StringComparer.Ordinal).ToList() : [];
        if (sources.Count == 0) return Program.Fail($"{folder} has no designs (*.vhd).");
        var differences = new List<string>();
        foreach (var file in sources)
        {
            string id = Path.GetFileNameWithoutExtension(file);
            var r = await BenchCorpus.SynthesizeAsync([package, .. sources], id, $"{id} (conformance/kvfpga/blocks)", ghdl, yosys, timeout);
            if (r.Netlist is null)
                return Program.Fail($"{id}: {r.Status}: {r.Detail}");
            var compiled = BitstreamCompiler.Compile(r.Netlist);  // a case must compile: FpgaCompileException says why
            string path = Path.Combine(folder, id + ".json.gz");
            Console.WriteLine($"[blocks] {id}: {compiled.Bitstream.Blocks.Count} blocks ({string.Join(", ", compiled.Bitstream.Blocks.Select(b => $"{b.Name} {b.Type}"))})");
            if (!check)
                Regen.WriteGz(path, r.Json!);
            else if (Regen.ReadGz(path) != r.Json)
                differences.Add($"{id}: {path} is not what GHDL and yosys give now");

            string bench = Path.Combine(folder, "tb", id + "_tb.vhd");
            if (!File.Exists(bench))
                return Program.Fail($"{id}: {bench} is missing: each block case runs under its testbench for the cosimulation.");
            var (trace, status, problem) = await GhdlTrace.RunAsync([package, models, .. sources, bench], id + "_tb", "08", null, r.Netlist,
                [$"blocks/{id}: the ports of {id} under {id}_tb in GHDL, the blocks as {HardBlockSources.ModelsFile} simulates them (--trace-signals)"],
                timeout, (rc, log) => rc == 0 ? null : $"exit {rc}: {BenchCorpus.OneLine(log)}");
            if (trace is null)
                return Program.Fail($"{id}: {status}: {problem}");
            string tracePath = Path.Combine(folder, id + ".trace.gz"), text = trace.ToText();
            Console.WriteLine($"[blocks] {id}: trace of {trace.Steps.Count} delta cycles");
            if (!check)
                Regen.WriteGz(tracePath, text);
            else if (Regen.ReadGz(tracePath) != text)
                differences.Add($"{id}: {tracePath} is not what GHDL gives now with the models");
        }
        if (differences.Count == 0) return 0;
        foreach (var d in differences) Console.WriteLine("  " + d);
        Console.WriteLine("Review them, then run 'tools/oracle.sh blocks' and commit conformance/kvfpga/blocks/.");
        return 1;
    }
}
