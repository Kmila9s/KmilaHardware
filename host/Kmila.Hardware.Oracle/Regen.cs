using System.Globalization;
using System.IO.Compression;
using System.Text;
using Kmila.Hardware.Fpga;
using Kmila.TestKit.Cases;
using Kmila.TestKit.Reference;

namespace Kmila.Hardware.Oracle;

/// <summary>One case of the cosimulation data: yosys's netlist and the design's ports under the author's testbench, or why there are none.</summary>
public sealed record BenchEntry(string CaseId, string Top, string Status, string Detail, string? Json, string? Trace);

/// <summary>
/// E4.5 (D-HW26): the bench's designs as yosys netlists and their ports along the author's testbench under GHDL, saved in
/// <c>conformance/kvfpga/bench/</c> (<c>&lt;case&gt;.json.gz</c>, <c>&lt;case&gt;.trace.gz</c>, <c>index.tsv</c>) so the
/// cosimulation test runs without GHDL or yosys. <c>--check</c> regenerates in memory and lists every case whose data
/// changed, and how.
/// </summary>
public static class Regen
{
    public const string IndexFile = "index.tsv";
    private const string Header = "case\ttop\tstatus\tdetail";

    public static async Task<int> RunAsync(string casesDir, string? only, string folder, TimeSpan timeout, int parallel, bool check)
    {
        if (await BenchCorpus.ToolsAsync("regen") is not (var ghdl, var yosys, var versions)) return 2;
        var cases = BenchCorpus.Load(casesDir, only).ToList();
        var designs = cases.Where(c => c.Design is not null).Select(c => c.Design!).ToList();
        var built = await BenchCorpus.ForEachAsync(designs, parallel, "regen", d => EntryAsync(d, ghdl, yosys, timeout), e => e.Status);
        var byCase = built.ToDictionary(e => e.CaseId, StringComparer.Ordinal);
        var entries = cases.Select(c => byCase.GetValueOrDefault(c.CaseId) ?? new BenchEntry(c.CaseId, "", "skip", c.Skip ?? "", null, null)).ToList();
        string comment = $"# kvfpga-oracle regen: {versions}; yosys script: {YosysRunner.Script}";

        Console.WriteLine($"[regen] {entries.Count} cases: " +
                          string.Join(", ", entries.GroupBy(e => e.Status).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}")));
        return check ? Check(folder, comment, entries, only is not null) : Write(folder, comment, entries, only is not null);
    }

    private static async Task<BenchEntry> EntryAsync(BenchDesign d, GhdlReferenceSimulator ghdl, YosysRunner yosys, TimeSpan timeout)
    {
        var r = await BenchCorpus.SynthesizeAsync(d, ghdl, yosys, timeout, CancellationToken.None);
        if (r.Netlist is not { } netlist) return new BenchEntry(d.CaseId, "", r.Status, r.Detail, null, null);
        try
        {
            BitstreamCompiler.Compile(netlist);
        }
        catch (FpgaCompileException ex)
        {
            return new BenchEntry(d.CaseId, netlist.Top, "n/a:compile", BenchCorpus.OneLine(ex.Message), null, null);
        }
        string[] comments =
        [
            $"{d.CaseId}: ports of {d.Vhdl.Entity} under the testbench {d.Vhdl.Top}, {d.Spec.DurationNs} ns in GHDL (--trace-signals)",
            .. d.TestbenchMapsGenerics ? ["the testbench maps generics: the netlist has the entity's defaults (docs/KVFPGA.md «Genéricos»)"] : Array.Empty<string>(),
        ];
        var (trace, status, problem) = await GhdlTrace.RunAsync(d, netlist, comments, timeout, CancellationToken.None);
        return trace is null
            ? new BenchEntry(d.CaseId, netlist.Top, status, BenchCorpus.OneLine(problem), null, null)
            : new BenchEntry(d.CaseId, netlist.Top, "ok", r.Detail, r.Json, trace.ToText());
    }

    private static int Write(string folder, string comment, List<BenchEntry> entries, bool partial)
    {
        Directory.CreateDirectory(folder);
        var rows = partial ? Merge(ReadIndex(folder).Rows, entries) : entries.Select(Row).ToList();
        foreach (var e in entries.Where(e => e.Status == "ok"))
        {
            WriteGz(Path.Combine(folder, $"{e.CaseId}.json.gz"), e.Json!);
            WriteGz(Path.Combine(folder, $"{e.CaseId}.trace.gz"), e.Trace!);
        }
        // Data of a case that no longer has any, or no longer exists, goes away (only in a full run).
        if (!partial)
        {
            var keep = entries.Where(e => e.Status == "ok").Select(e => e.CaseId).ToHashSet(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(folder, "*.gz"))
                if (!keep.Contains(CaseOf(file))) File.Delete(file);
        }
        File.WriteAllText(Path.Combine(folder, IndexFile), string.Join('\n', [comment, Header, .. rows]) + "\n");
        long bytes = Directory.EnumerateFiles(folder).Sum(f => new FileInfo(f).Length);
        Console.WriteLine($"[regen] written to {folder}: {bytes / 1024.0:0.#} KB");
        return 0;
    }

    /// <summary>Regenerated data against the saved data, case by case; exit 1 with every difference.</summary>
    private static int Check(string folder, string comment, List<BenchEntry> entries, bool partial)
    {
        var (savedComment, savedRows) = ReadIndex(folder);
        var saved = savedRows.Select(r => r.Split('\t')).ToDictionary(f => f[0], StringComparer.Ordinal);
        var differences = new List<string>();
        if (savedComment != comment) differences.Add($"tools or script: saved \"{savedComment}\", now \"{comment}\"");
        foreach (var e in entries)
        {
            if (!saved.Remove(e.CaseId, out var f)) { differences.Add($"{e.CaseId}: new case ({e.Status})"); continue; }
            // A case that is not ok is compared by its status: its detail quotes tool logs.
            if (f[2] != e.Status) { differences.Add($"{e.CaseId}: status {f[2]} → {e.Status} {e.Detail}".TrimEnd()); continue; }
            if (f[1] != e.Top) differences.Add($"{e.CaseId}: top {f[1]} → {e.Top}");
            if (e.Status != "ok") continue;
            Compare(differences, e.CaseId, "netlist", ReadGz(Path.Combine(folder, $"{e.CaseId}.json.gz")), e.Json!);
            Compare(differences, e.CaseId, "trace", ReadGz(Path.Combine(folder, $"{e.CaseId}.trace.gz")), e.Trace!);
        }
        if (!partial) differences.AddRange(saved.Keys.Select(c => $"{c}: saved but no longer in the bench"));
        if (differences.Count == 0)
        {
            Console.WriteLine($"[regen] --check: {folder} is current ({entries.Count} cases)");
            return 0;
        }
        Console.Error.WriteLine($"[regen] --check: {differences.Count} differences with {folder}:");
        foreach (var d in differences) Console.Error.WriteLine($"  {d}");
        Console.Error.WriteLine("Review them, then run 'tools/oracle.sh regen' and commit conformance/kvfpga/bench/ (D-HW26).");
        return 1;
    }

    private static void Compare(List<string> differences, string caseId, string what, string? saved, string now)
    {
        if (saved is null) { differences.Add($"{caseId}: {what} missing from the saved data"); return; }
        if (saved == now) return;
        var a = saved.Split('\n');
        var b = now.Split('\n');
        int i = 0;
        while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
        string Line(string[] lines) => i < lines.Length ? $"\"{Cut(lines[i])}\"" : "(end)";
        differences.Add($"{caseId}: {what} differs from line {i + 1} ({a.Length} → {b.Length} lines): {Line(a)} → {Line(b)}");
    }

    private static string Cut(string s) => s.Length <= 120 ? s : s[..120] + "…";

    private static string Row(BenchEntry e) => string.Join('\t', e.CaseId, e.Top, e.Status, e.Detail.Replace('\t', ' '));

    private static List<string> Merge(IReadOnlyList<string> saved, List<BenchEntry> entries)
    {
        var fresh = entries.ToDictionary(e => e.CaseId, Row, StringComparer.Ordinal);
        var rows = saved.Select(r => fresh.Remove(r.Split('\t')[0], out var now) ? now : r).ToList();
        rows.AddRange(fresh.Values);
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static (string Comment, IReadOnlyList<string> Rows) ReadIndex(string folder)
    {
        string path = Path.Combine(folder, IndexFile);
        if (!File.Exists(path)) return ("(no index)", []);
        var lines = File.ReadAllLines(path);
        if (lines.Length < 2 || lines[1] != Header)
            throw new InvalidDataException($"{path}: expected a '# kvfpga-oracle regen' line and the header \"{Header}\"; run 'tools/oracle.sh regen' to rewrite it.");
        return (lines[0], lines[2..].Where(l => l.Length > 0).ToList());
    }

    private static string CaseOf(string file)
    {
        string name = Path.GetFileName(file);
        return name[..name.IndexOf('.', StringComparison.Ordinal)];
    }

    /// <summary>Writes <paramref name="text"/> gzipped, unless the file already holds it (gzip's bytes vary between zlib builds).</summary>
    private static void WriteGz(string path, string text)
    {
        if (ReadGz(path) == text) return;
        using var file = File.Create(path);
        using var gz = new GZipStream(file, CompressionLevel.SmallestSize);
        gz.Write(Encoding.UTF8.GetBytes(text));
    }

    private static string? ReadGz(string path)
    {
        if (!File.Exists(path)) return null;
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
