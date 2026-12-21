using System.Globalization;
using System.Text;
using Interpreter.Synthesis;
using Kmila.Frontend;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// HW6 readiness (D-HW28, docs/KVFPGA.md «HW6»): how far Kmila's own synthesizer is from a netlist the virtual FPGA can
/// run exactly. For each bench case it asks the engine's public netlist (DesignHierarchy.NetlistOf, read only) and lists
/// what the netlist does not say and the FPGA would have to guess, by kind. Guessing would hide errors (rule 33), so the
/// FPGA only runs Kmila's netlist once the engine says these things; the report is what the engine queue asks for.
/// </summary>
internal static class Hw6Readiness
{
    /// <summary>A case's gaps: per kind, how many and the first one found (cell, line or value), to find it.</summary>
    private sealed record Row(string Case, string Entity, string Status, string Detail, int Cells, Dictionary<string, (int Count, string Example)> Gaps)
    {
        public string Text => Status != "ok" ? $"{Status}: {Detail}"
            : Gaps.Count == 0 ? "nothing missing"
            : string.Join("; ", Gaps.Select(g => $"{g.Key} ×{g.Value.Count} (first: {g.Value.Example})"));
    }

    public static async Task<int> RunAsync(string casesDir, string? only, string output, int parallel)
    {
        var designs = new List<BenchDesign>();
        foreach (var (caseId, design, skip) in BenchCorpus.Load(casesDir, only))
        {
            if (design is null) Console.Error.WriteLine($"[hw6] {caseId}: skip ({skip})");
            else designs.Add(design);
        }
        // Each load has its own context (v3.2.7), so cases run side by side.
        var rows = await BenchCorpus.ForEachAsync(designs, parallel, "hw6", d => Task.Run(() => Analyze(d)), r => r.Text);

        var s = new StringBuilder("# kvfpga-oracle hw6: what Kmila's synthesizer netlist (Interpreter.Synthesis.Netlist) does not say for the virtual FPGA to run it exactly (docs/KVFPGA.md «HW6»)\n")
            .Append("case\tentity\tstatus\tcells\tgaps\tdetail\n");
        foreach (var r in rows)
            s.Append(CultureInfo.InvariantCulture, $"{r.Case}\t{r.Entity}\t{r.Status}\t{r.Cells}\t{r.Gaps.Values.Sum(g => g.Count)}\t{r.Text}\n");
        await File.WriteAllTextAsync(output, s.ToString());

        var synthesized = rows.Where(r => r.Status == "ok").ToList();
        Console.WriteLine($"[hw6] {rows.Length} cases: {synthesized.Count} synthesized by Kmila, {synthesized.Count(r => r.Gaps.Count == 0)} with nothing missing" +
                          string.Concat(rows.Where(r => r.Status != "ok").GroupBy(r => r.Status).Select(g => $", {g.Count()} {g.Key}")));
        foreach (var kind in synthesized.SelectMany(r => r.Gaps.Keys).Distinct().OrderByDescending(k => synthesized.Count(r => r.Gaps.ContainsKey(k))))
            Console.WriteLine($"[hw6]   {kind}: {synthesized.Count(r => r.Gaps.ContainsKey(kind))} cases, {synthesized.Sum(r => r.Gaps.GetValueOrDefault(kind).Count)} places");
        Console.WriteLine($"[hw6] written to {output}");
        return 0;
    }

    private static Row Analyze(BenchDesign d)
    {
        Netlist netlist;
        try
        {
            var hierarchy = DesignHierarchy.Load(d.Vhdl.SourcePaths);
            if (hierarchy.Find(d.Vhdl.Entity) is not { } design)
                return new Row(d.CaseId, d.Vhdl.Entity, "n/a:frontend", $"Kmila's front-end has no entity {d.Vhdl.Entity}: " +
                    string.Join(" | ", hierarchy.Diagnostics.Take(3).Select(x => x.Message)), 0, []);
            netlist = hierarchy.NetlistOf(design);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Reported, not hidden: the case's row says the engine could not synthesize it, and why.
            return new Row(d.CaseId, d.Vhdl.Entity, "n/a:synthesis", $"{ex.GetType().Name}: {BenchCorpus.OneLine(ex.Message)}", 0, []);
        }

        var gaps = new Dictionary<string, (int Count, string Example)>(StringComparer.Ordinal);
        void Count(string kind, string example) =>
            gaps[kind] = gaps.TryGetValue(kind, out var g) ? (g.Count + 1, g.Example) : (1, example);
        foreach (var x in netlist.Diagnostics)
            Count("synthesizer diagnostics", BenchCorpus.OneLine(x.Message));
        var widths = netlist.Nets.ToDictionary(n => n.Id, n => n.Width, StringComparer.Ordinal);
        foreach (var net in netlist.Nets.Where(n => n.Origin == NetOrigin.Constant))
            if (ConstantGap(net) is { } gap)
                Count(gap, $"{net.Name} = {net.ConstValue ?? "(no value)"}, {net.Width} bits");
        foreach (var cell in netlist.Cells)
            if (Gap(cell, widths) is { } gap)
                Count(gap, $"{cell.Kind} {cell.Id}{(cell.SourceLine is { Length: > 0 } line ? $" at {line}" : "")}");
        return new Row(d.CaseId, d.Vhdl.Entity, "ok", "", netlist.Cells.Count, gaps);
    }

    /// <summary>
    /// What a constant leaves to guess: nothing when it is bits of its width or a whole number (two's complement in its
    /// width is the only reading); an enumeration literal (a state name) does not say its encoding.
    /// </summary>
    private static string? ConstantGap(Net net)
    {
        string? text = net.ConstValue?.Trim('\'', '"');
        if (text is null) return "constant without a value";
        if (text.Length == net.Width && text.All(c => "01UXZWLH-uxzwlh".Contains(c))) return null;
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) return null;
        return text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(c => char.IsLetterOrDigit(c) || c == '_')
            ? "enumeration literal without its encoding"
            : "constant in a form that is neither bits nor a number";
    }

    /// <summary>
    /// What this cell leaves the FPGA to guess, or null when nothing. Every kind is listed: one that is not yet mapped
    /// counts as a gap of its own, so «nothing missing» never hides a kind this report does not know.
    /// </summary>
    private static string? Gap(Cell cell, IReadOnlyDictionary<string, int> widths)
    {
        const string Signedness = "signedness of arithmetic, comparison or extension not in the netlist";
        const string Widths = "operand widths differ (extension not in the netlist)";
        var attrs = cell.Attrs ?? new Dictionary<string, string>();
        int? Width(Pin p) => p.BusBit is not null ? 1 : widths.TryGetValue(p.NetId, out int w) ? w : null;
        var inputs = cell.Inputs.Where(p => p.Name is not ("S" or "CLK")).Select(Width).ToList();
        int? y = cell.Outputs.Count > 0 ? Width(cell.Outputs[0]) : null;
        if (y is null || inputs.Contains(null)) return "pin on a net the netlist does not declare";
        bool same = inputs.All(w => w == y);
        bool signedKnown = attrs.ContainsKey("Signed");
        return cell.Kind switch
        {
            CellKind.BLACKBOX_PROCESS => "process kept as a black box",
            CellKind.BLACKBOX_COMPONENT => "instance not inlined (no public flattened netlist)",
            CellKind.LAST_VALUE or CellKind.STABLE or CellKind.EDGE_DETECT => "signal attribute or edge outside a clocked if",
            CellKind.RAM_READ or CellKind.RAM_WRITE or CellKind.ROM_LOOKUP => "run-time index or memory (element order and timing not described)",
            CellKind.POW => "power (the FPGA has no such cell; yosys leaves none with the script of docs/KVFPGA.md)",
            CellKind.DFF when attrs.GetValueOrDefault("Memory") == "true" => "run-time index or memory (element order and timing not described)",
            CellKind.DFF when attrs.ContainsKey("AsyncControls") => "asynchronous control folded into D",
            CellKind.DFF when attrs.GetValueOrDefault("Init") == "true" => "register initial value not in the netlist",
            CellKind.DFF => null,
            CellKind.BUF when attrs.GetValueOrDefault("Op") == "slice" && !attrs.ContainsKey("Bits") => "slice in VHDL indices (bit positions depend on the declared range)",
            CellKind.BUF when cell.Inputs.Count > 1 => "partial assignment (how the part merges is not described)",
            CellKind.LT or CellKind.LTE or CellKind.GT or CellKind.GTE or CellKind.DIV or CellKind.MOD or CellKind.SHR
                => signedKnown ? null : Signedness,
            CellKind.RESIZE or CellKind.TO_INTEGER or CellKind.TO_VECTOR => same || signedKnown ? null : Signedness,
            CellKind.ADD or CellKind.SUB or CellKind.MUL or CellKind.SHL or CellKind.ROL or CellKind.ROR
                => same || signedKnown ? null : Signedness,
            CellKind.EQ or CellKind.NEQ => inputs.Distinct().Count() <= 1 ? null : Widths,
            CellKind.AND or CellKind.NAND or CellKind.OR or CellKind.NOR or CellKind.XOR or CellKind.XNOR or CellKind.NOT
                or CellKind.MUX or CellKind.BUF => same ? null : Widths,
            CellKind.CONST or CellKind.CONCAT => null,
            _ => $"cell kind {cell.Kind} not mapped to the FPGA yet",
        };
    }
}
