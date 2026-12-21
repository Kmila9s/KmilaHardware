using System.IO.Compression;
using System.Text;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;
using Xunit.Abstractions;

namespace Kmila.Hardware.Tests;

/// <summary>
/// E4.5: the bench's designs, synthesized by GHDL and yosys, run on the native core with the inputs of the author's
/// testbench, against GHDL's outputs (conformance/kvfpga/bench/, written by the oracle's regen command, D-HW25/D-HW26).
/// A case either matches or is in known-diffs.tsv with its cause; one listed there that matches fails too (ratchet).
/// </summary>
public class FpgaBenchTests(ITestOutputHelper output)
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga");
    private static readonly string Bench = Path.Combine(Folder, "bench");

    [Fact]
    public void Every_synthesized_bench_case_matches_ghdl_or_has_a_known_cause()
    {
        var index = Path.Combine(Bench, "index.tsv");
        Assert.True(File.Exists(index), $"{index} is missing: run 'tools/oracle.sh regen --cases ../SimulatorBench/Cases' and commit conformance/kvfpga/bench/.");
        var rows = File.ReadAllLines(index).Skip(2).Where(l => l.Length > 0).Select(l => l.Split('\t')).ToList();
        var known = KnownDiffs();
        var unexplained = new List<string>();
        var nowMatching = new List<string>();
        int matching = 0, listed = 0, compared = 0, unknown = 0;
        foreach (var row in rows.Where(r => r[2] == "ok"))
        {
            string id = row[0];
            TraceReport? report = null;
            string? refused = null;
            try
            {
                report = Run(id, row[1]);
                compared += report.Compared;
                unknown += report.Unknown;
            }
            catch (Exception ex) when (ex is FpgaCompileException or KvfpgaException or FormatException)
            {
                refused = ex.Message;  // compiled or ran with an error: a difference like any other, with the message
            }
            bool isKnown = known.Remove(id, out string? cause);
            if (report is { Matches: true })
            {
                matching++;
                if (isKnown) nowMatching.Add($"{id} (listed as: {cause})");
            }
            else if (isKnown) listed++;
            else unexplained.Add($"{id}: {refused ?? report!.Describe()}");
        }
        var stale = known.Keys.ToList();  // listed but not a case with data
        output.WriteLine($"{rows.Count} bench cases, {rows.Count(r => r[2] == "ok")} with data: {matching} match GHDL, {listed} differ with a known cause, " +
                         $"{unexplained.Count} differ without one; {compared} output values compared, {unknown} reference values not 0/1. " +
                         $"Without data: {string.Join(", ", rows.Where(r => r[2] != "ok").GroupBy(r => r[2]).Select(g => $"{g.Key} {g.Count()}"))}.");
        Assert.True(unexplained.Count == 0,
            $"{unexplained.Count} bench cases differ from GHDL without a cause in known-diffs.tsv. Fix the compiler or the core; list a case only " +
            $"when simulation and synthesis really differ, with that cause (rule 33):\n{string.Join("\n", unexplained)}");
        Assert.True(nowMatching.Count == 0,
            $"these cases match GHDL now: take them out of known-diffs.tsv (ratchet):\n{string.Join("\n", nowMatching)}");
        Assert.True(stale.Count == 0,
            $"known-diffs.tsv lists cases without cosimulation data (renamed, or no longer synthesized): {string.Join(", ", stale)}");
    }

    private static TraceReport Run(string id, string top)
    {
        string origin = $"bench/{id}";
        var netlist = new YosysJsonSource(ReadGz($"{id}.json.gz"), $"{origin}.json.gz").Read(top);
        var trace = FpgaTrace.Parse(ReadGz($"{id}.trace.gz"), $"{origin}.trace.gz");
        using var fpga = NativeFpga.Open(BitstreamCompiler.Compile(netlist).Bitstream.ToBytes(), origin);
        return TraceReplay.Run(fpga, trace, origin);
    }

    /// <summary>known-diffs.tsv: <c>case &lt;tab&gt; cause</c> per line, # for comments; every case needs its cause.</summary>
    private static Dictionary<string, string> KnownDiffs()
    {
        string path = Path.Combine(Folder, "known-diffs.tsv");
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0 || lines[i].StartsWith('#')) continue;
            var f = lines[i].Split('\t', 2);
            Assert.True(f.Length == 2 && f[1].Trim().Length > 0,
                $"known-diffs.tsv:{i + 1}: expected 'case<TAB>cause' with the cause explained, got \"{lines[i]}\".");
            Assert.True(known.TryAdd(f[0], f[1].Trim()), $"known-diffs.tsv:{i + 1}: {f[0]} is listed twice.");
        }
        return known;
    }

    private static string ReadGz(string name)
    {
        string path = Path.Combine(Bench, name);
        Assert.True(File.Exists(path), $"{path} is missing although index.tsv says the case has data: run 'tools/oracle.sh regen'.");
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
