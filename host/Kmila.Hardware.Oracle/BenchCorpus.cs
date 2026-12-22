using System.Text.RegularExpressions;
using Kmila.Frontend;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Kmila.TestKit.Cases;
using Kmila.TestKit.Reference;

namespace Kmila.Hardware.Oracle;

/// <summary>One bench case's design under test, as the author wrote it (principle rector: never rewritten).</summary>
public sealed partial record BenchDesign(CaseSpec Spec, CaseVariant Vhdl)
{
    public string CaseId => Spec.Id;

    /// <summary>
    /// Whether a source maps generics in an instantiation (<c>generic map</c>). The census only counts these: GHDL
    /// synthesizes with the entity's defaults, so such a case is compared only once the testbench's values reach
    /// <c>ghdl synth</c> (docs/KVFPGA.md «Genéricos»).
    /// </summary>
    public bool TestbenchMapsGenerics => Vhdl.SourcePaths.Any(p => GenericMap().IsMatch(File.ReadAllText(p)));

    [GeneratedRegex(@"\bgeneric\s+map\b", RegexOptions.IgnoreCase)]
    private static partial Regex GenericMap();
}

/// <summary>What GHDL and yosys made of one design: the netlist, or the step that failed and why.</summary>
public sealed record BenchNetlist(BenchDesign Design, string? Json, Netlist? Netlist, string Status, string Detail, int CheckWarnings);

/// <summary>The bench's cases with a VHDL variant, and their synthesis by GHDL and yosys.</summary>
public static partial class BenchCorpus
{
    /// <summary>Every case under <paramref name="casesDir"/> (only <paramref name="only"/>'s when given), with its VHDL variant or why it has none.</summary>
    public static IEnumerable<(string CaseId, BenchDesign? Design, string? Skip)> Load(string casesDir, string? only)
    {
        if (!Directory.Exists(casesDir))
            throw new DirectoryNotFoundException($"--cases {casesDir}: no such folder (the bench's cases/, e.g. ../SimulatorBench/Cases).");
        foreach (var c in CaseLoader.LoadAll(casesDir))
        {
            if (only is not null && !c.Spec.Id.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            if (c.Spec.SkipReason is { } skip) { yield return (c.Spec.Id, null, $"skip: {skip}"); continue; }
            var vhdl = c.Variants.For(HdlLanguages.Vhdl);
            yield return vhdl is null ? (c.Spec.Id, null, "no VHDL variant") : (c.Spec.Id, new BenchDesign(c.Spec, vhdl), null);
        }
    }

    /// <summary>GHDL and yosys, with their versions on one line, or null after saying which is missing.</summary>
    public static async Task<(GhdlReferenceSimulator Ghdl, YosysRunner Yosys, string Versions)?> ToolsAsync(string command)
    {
        var ghdl = new GhdlReferenceSimulator();
        var yosys = new YosysRunner();
        string where = $"{command} runs where GHDL 6 and yosys are (tools/oracle.sh or the CI's kvfpga-oracle job)";
        var (ghdlOk, ghdlVersion) = await ghdl.VersionAsync();
        if (!ghdlOk)
        {
            Program.Fail($"ghdl is not on the PATH: {where}.");
            return null;
        }
        var (yosysOk, yosysVersion) = await yosys.VersionAsync();
        if (!yosysOk)
        {
            Program.Fail($"yosys cannot run ({yosysVersion}): {where}.");
            return null;
        }
        return (ghdl, yosys, $"{ghdlVersion}; {yosysVersion}");
    }

    /// <summary>Runs <paramref name="work"/> on each design, <paramref name="parallel"/> at a time; the results keep the designs' order.</summary>
    public static async Task<T[]> ForEachAsync<T>(IReadOnlyList<BenchDesign> designs, int parallel, string tag, Func<BenchDesign, Task<T>> work, Func<T, string> status)
    {
        var results = new T[designs.Count];
        using var gate = new SemaphoreSlim(parallel);
        await Task.WhenAll(designs.Select(async (d, i) =>
        {
            await gate.WaitAsync();
            try
            {
                results[i] = await work(d);
                Console.Error.WriteLine($"[{tag}] {d.CaseId}: {status(results[i])}");
            }
            finally
            {
                gate.Release();
            }
        }));
        return results;
    }

    /// <summary>GHDL's synthesis of the design under test to Verilog, then yosys with the fixed script.</summary>
    public static async Task<BenchNetlist> SynthesizeAsync(BenchDesign d, GhdlReferenceSimulator ghdl, YosysRunner yosys, TimeSpan timeout)
    {
        var r = await SynthesizeAsync(d.Vhdl.SourcePaths, d.Vhdl.Entity, $"{d.CaseId} ({d.Vhdl.Entity})", ghdl, yosys, timeout);
        return new BenchNetlist(d, r.Json, r.Netlist, r.Status, r.Detail, r.CheckWarnings);
    }

    /// <summary>
    /// GHDL's synthesis of <paramref name="entity"/> in <paramref name="sources"/> (analyzed in that order) to Verilog,
    /// then yosys with the fixed script; <paramref name="origin"/> names it in errors. Status "ok" with the JSON and its
    /// netlist, or "n/a:ghdl", "n/a:yosys" or "n/a:netlist" with why.
    /// </summary>
    public static async Task<(string? Json, Netlist? Netlist, string Status, string Detail, int CheckWarnings)> SynthesizeAsync(
        IReadOnlyList<string> sources, string entity, string origin, GhdlReferenceSimulator ghdl, YosysRunner yosys, TimeSpan timeout)
    {
        var (verilog, ghdlLog) = await ghdl.SynthVerilogAsync(sources, entity, CancellationToken.None);
        if (verilog is null)
            return (null, null, "n/a:ghdl", OneLine(ghdlLog), 0);
        // GHDL names the module after the entity as the source writes it (DFF, Contador): VHDL ignores case, yosys does not.
        string? top = ModuleDeclaration().Matches(verilog).Select(m => m.Groups[1].Value)
            .FirstOrDefault(m => string.Equals(m, entity, StringComparison.OrdinalIgnoreCase));
        if (top is null)
            return (null, null, "n/a:yosys", $"GHDL's Verilog has no module named like the entity {entity}", 0);
        var (adjusted, left) = GhdlVerilog.InitialValuesOnRegisters(verilog);
        var (json, log) = await yosys.NetlistAsync(adjusted, top, timeout);
        if (json is null)
            return (null, null, "n/a:yosys", OneLine(log), 0);
        // An initial value GHDL wrote on a signal whose driver is not a plain name is lost in yosys: said, not hidden.
        string note = left > 0 ? $"{left} initial values of GHDL's isignals stay off their registers (docs/KVFPGA.md «Red de referencia»)" : "";
        try
        {
            return (json, new YosysJsonSource(json, origin).Read(top), "ok", note, YosysRunner.CheckProblems(log));
        }
        catch (FormatException ex)
        {
            return (json, null, "n/a:netlist", OneLine(ex.Message), 0);
        }
    }

    [GeneratedRegex(@"^\s*module\s+\\?([A-Za-z_][\w$]*)", RegexOptions.Multiline)]
    private static partial Regex ModuleDeclaration();

    /// <summary>The last 300 characters of a log on one line, for a table cell.</summary>
    public static string OneLine(string log)
    {
        string flat = string.Join(' ', log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Replace('\t', ' ');
        return flat.Length <= 300 ? flat : "…" + flat[^300..];
    }
}
