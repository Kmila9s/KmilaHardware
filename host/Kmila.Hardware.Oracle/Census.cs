using System.Globalization;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// E4.1: which yosys cells and which port types the bench's designs need, to fix the virtual FPGA's cell set from data
/// (docs/KVFPGA.md). One row per case: <c>case, entity, status, cells, ports, generics, check, detail</c>.
/// </summary>
public static class Census
{
    public static async Task<int> RunAsync(string casesDir, string? only, string output, TimeSpan timeout, int parallel)
    {
        if (await BenchCorpus.ToolsAsync("the census") is not (var ghdl, var yosys, _)) return 2;
        var cases = BenchCorpus.Load(casesDir, only).ToList();
        var designs = cases.Where(c => c.Design is not null).Select(c => c.Design!).ToList();
        var results = await BenchCorpus.ForEachAsync(designs, parallel, "census",
            d => BenchCorpus.SynthesizeAsync(d, ghdl, yosys, timeout, CancellationToken.None), r => r.Status);
        var byCase = results.ToDictionary(r => r.Design.CaseId, StringComparer.Ordinal);
        File.WriteAllLines(output, ["case\tentity\tstatus\tcells\tports\tgenerics\tcheck\tdetail",
            .. cases.Select(c => byCase.TryGetValue(c.CaseId, out var r) ? Row(r) : $"{c.CaseId}\t\t{c.Skip}\t\t\t\t\t")]);
        Summary(cases.Count, results);
        Console.WriteLine($"[census] {cases.Count} cases written to {output}");
        return 0;
    }

    private static string Row(BenchNetlist r)
    {
        var d = r.Design;
        string ports = string.Join(',', d.Spec.Ports.Select(p =>
            $"{p.Name}:{p.Dir}:{p.Width}:{d.Vhdl.PortTypes.GetValueOrDefault(p.Name, "?")}"));
        string cells = r.Netlist is { } n
            ? string.Join(',', n.Cells.GroupBy(c => c.Type).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}x{g.Count()}"))
            : "";
        return string.Join('\t', d.CaseId, d.Vhdl.Entity, r.Status, cells, ports, d.TestbenchMapsGenerics ? "tb" : "",
            r.CheckWarnings.ToString(CultureInfo.InvariantCulture), r.Detail);
    }

    private static void Summary(int total, IReadOnlyList<BenchNetlist> results)
    {
        Console.WriteLine($"[census] {total} cases; synthesized: {results.Count(r => r.Status == "ok")}; " +
                          string.Join(", ", results.Where(r => r.Status != "ok").GroupBy(r => r.Status).Select(g => $"{g.Key}: {g.Count()}")));
        var ok = results.Where(r => r.Netlist is not null).ToList();
        Console.WriteLine("[census] cell types (cases using it, cells in all):");
        foreach (var g in ok.SelectMany(r => r.Netlist!.Cells.Select(c => (r.Design.CaseId, c.Type)))
                     .GroupBy(x => x.Type).OrderByDescending(g => g.Select(x => x.CaseId).Distinct().Count()))
            Console.WriteLine($"  {g.Key,-14} {g.Select(x => x.CaseId).Distinct().Count(),4} {g.Count(),7}");
        Console.WriteLine("[census] port types (ports):");
        foreach (var g in results.SelectMany(r => r.Design.Vhdl.PortTypes.Values).GroupBy(t => t.ToLowerInvariant()).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key,-28} {g.Count(),5}");
        Console.WriteLine($"[census] testbenches with a generic map: {results.Count(r => r.Design.TestbenchMapsGenerics)}; " +
                          $"designs with check warnings: {ok.Count(r => r.CheckWarnings > 0)}");
    }
}
