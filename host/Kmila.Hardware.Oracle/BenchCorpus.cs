using System.Text.RegularExpressions;
using Kmila.Frontend;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Kmila.TestKit.Cases;
using Kmila.TestKit.Reference;

namespace Kmila.Hardware.Oracle;

/// <summary>One bench case's design under test, as the author wrote it (principle rector: never rewritten).</summary>
public sealed partial record BenchDesign(string CaseId, CaseSpec Spec, CaseVariant Vhdl)
{
    /// <summary>GHDL names the Verilog module after the entity, in lower case.</summary>
    public string Top => Vhdl.Entity.ToLowerInvariant();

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
public static class BenchCorpus
{
    /// <summary>Every case under <paramref name="casesDir"/> (only <paramref name="only"/>'s when given), with its VHDL variant or why it has none.</summary>
    public static IEnumerable<(string CaseId, BenchDesign? Design, string? Skip)> Load(string casesDir, string? only)
    {
        if (!Directory.Exists(casesDir))
            throw new DirectoryNotFoundException($"--cases {casesDir}: no such folder (the bench's cases/, e.g. ../SimulatorBench/cases).");
        foreach (var c in CaseLoader.LoadAll(casesDir))
        {
            if (only is not null && !c.Spec.Id.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            if (c.Spec.SkipReason is { } skip) { yield return (c.Spec.Id, null, $"skip: {skip}"); continue; }
            var vhdl = c.Variants.For(HdlLanguages.Vhdl);
            yield return vhdl is null ? (c.Spec.Id, null, "no VHDL variant") : (c.Spec.Id, new BenchDesign(c.Spec.Id, c.Spec, vhdl), null);
        }
    }

    /// <summary>GHDL's synthesis of the design under test to Verilog, then yosys with the fixed script.</summary>
    public static async Task<BenchNetlist> SynthesizeAsync(BenchDesign d, GhdlReferenceSimulator ghdl, YosysRunner yosys, TimeSpan timeout, CancellationToken ct)
    {
        var (verilog, ghdlLog) = await ghdl.SynthVerilogAsync(d.Vhdl.SourcePaths, d.Vhdl.Entity, ct);
        if (verilog is null)
            return new BenchNetlist(d, null, null, "n/a:ghdl", OneLine(ghdlLog), 0);
        var (json, log) = await yosys.NetlistAsync(verilog, d.Top, timeout, ct);
        if (json is null)
            return new BenchNetlist(d, null, null, "n/a:yosys", OneLine(log), 0);
        try
        {
            var netlist = new YosysJsonSource(json, $"{d.CaseId} ({d.Vhdl.Entity})").Read(d.Top);
            return new BenchNetlist(d, json, netlist, "ok", "", YosysRunner.CheckProblems(log).Count);
        }
        catch (FormatException ex)
        {
            return new BenchNetlist(d, json, null, "n/a:netlist", OneLine(ex.Message), 0);
        }
    }

    /// <summary>The last 300 characters of a log on one line, for a table cell.</summary>
    public static string OneLine(string log)
    {
        string flat = string.Join(' ', log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Replace('\t', ' ');
        return flat.Length <= 300 ? flat : "…" + flat[^300..];
    }
}
