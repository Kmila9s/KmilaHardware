using System.Globalization;
using Kmila.TestKit.Reference;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// E4.1: which yosys cells and which port types the bench's designs need, to fix the virtual FPGA's cell set from data
/// (docs/KVFPGA.md). One row per case: <c>case, entity, status, cells, ports, generics, check, detail</c>.
/// </summary>
public static class Census
{
    public static async Task<int> RunAsync(string casesDir, string? only, string output, TimeSpan timeout, int parallel)
    {
        var ghdl = new GhdlReferenceSimulator();
        var yosys = new YosysRunner();
        if (await ghdl.VersionAsync() is (false, _))
            return Program.Fail("ghdl is not on the PATH: the census runs where GHDL 6 and yosys are (tools/oracle.sh or the CI's kvfpga-oracle job).");
        if (await yosys.VersionAsync() is (false, var why))
            return Program.Fail($"yosys cannot run ({why}): the census runs where GHDL 6 and yosys are (tools/oracle.sh or the CI's kvfpga-oracle job).");

        var cases = BenchCorpus.Load(casesDir, only).ToList();
        var rows = new string?[cases.Count];
        var results = new BenchNetlist?[cases.Count];
        using var gate = new SemaphoreSlim(parallel);
        await Task.WhenAll(cases.Select(async (c, i) =>
        {
            if (c.Design is null)
            {
                rows[i] = $"{c.CaseId}\t\t{c.Skip}\t\t\t\t\t";
                return;
            }
            await gate.WaitAsync();
            try
            {
                var r = await BenchCorpus.SynthesizeAsync(c.Design, ghdl, yosys, timeout, CancellationToken.None);
                results[i] = r;
                rows[i] = Row(r);
                Console.Error.WriteLine($"[census] {c.CaseId}: {r.Status}");
            }
            finally
            {
                gate.Release();
            }
        }));
        File.WriteAllLines(output, ["case\tentity\tstatus\tcells\tports\tgenerics\tcheck\tdetail", .. rows!]);
        Summary(cases.Count, results.Where(r => r is not null).Select(r => r!).ToList());
        Console.WriteLine($"[census] {cases.Count} cases written to {output}");
        return 0;
    }

    private static string Row(BenchNetlist r)
    {
        var d = r.Design;
        string ports = string.Join(',', d.Spec.Ports.Select(p =>
            $"{p.Name}:{p.Dir}:{p.Width}:{d.Vhdl.PortTypes.GetValueOrDefault(p.Name, "?")}"));
        string cells = r.Modules?.GetValueOrDefault(d.Top) is { } m
            ? string.Join(',', m.Cells.GroupBy(c => c.Type).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}x{g.Count()}"))
            : "";
        string missingTop = r.Modules is not null && !r.Modules.ContainsKey(d.Top) ? $"no module {d.Top} in yosys's output ({string.Join(',', r.Modules.Keys)})" : "";
        return string.Join('\t', d.CaseId, d.Vhdl.Entity, r.Status, cells, ports, d.TestbenchMapsGenerics ? "tb" : "", r.CheckWarnings.ToString(CultureInfo.InvariantCulture),
            r.Detail.Length > 0 ? r.Detail : missingTop);
    }

    private static void Summary(int total, List<BenchNetlist> results)
    {
        Console.WriteLine($"[census] {total} cases; synthesized: {results.Count(r => r.Status == "ok")}; " +
                          string.Join(", ", results.Where(r => r.Status != "ok").GroupBy(r => r.Status).Select(g => $"{g.Key}: {g.Count()}")));
        var ok = results.Where(r => r.Modules?.GetValueOrDefault(r.Design.Top) is not null).ToList();
        Console.WriteLine("[census] cell types (cases using it, cells in all):");
        foreach (var g in ok.SelectMany(r => r.Modules![r.Design.Top].Cells.Select(c => (r.Design.CaseId, c.Type)))
                     .GroupBy(x => x.Type).OrderByDescending(g => g.Select(x => x.CaseId).Distinct().Count()))
            Console.WriteLine($"  {g.Key,-14} {g.Select(x => x.CaseId).Distinct().Count(),4} {g.Count(),7}");
        Console.WriteLine("[census] port types (ports):");
        foreach (var g in results.SelectMany(r => r.Design.Vhdl.PortTypes.Values).GroupBy(t => t.ToLowerInvariant()).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key,-28} {g.Count(),5}");
        Console.WriteLine($"[census] testbenches with a generic map: {results.Count(r => r.Design.TestbenchMapsGenerics)}; " +
                          $"designs with check warnings: {ok.Count(r => r.CheckWarnings > 0)}");
    }
}
