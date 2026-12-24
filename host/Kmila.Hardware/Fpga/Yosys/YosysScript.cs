using System.Text.RegularExpressions;

namespace Kmila.Hardware.Fpga.Yosys;

/// <summary>
/// The yosys scripts of the virtual FPGA's reference netlist (docs/KVFPGA.md «Red de referencia»), run on GHDL's
/// Verilog by the oracle (development and CI only, D-HW6): word-level cells, hierarchy flattened, memories kept as
/// <c>$mem_v2</c> with asynchronous read ports (their registers stay <c>$dff</c> cells: <c>-nordff</c>), <c>$pmux</c>
/// turned into <c>$mux</c> trees, enables and synchronous resets of flip-flops as plain logic (<c>dffunmap</c>) and
/// every undefined bit set to 0 (D-HW24). <see cref="For"/> picks <see cref="TriState"/> for a design with a 'z'.
/// </summary>
public static partial class YosysScript
{
    /// <summary>The script, before <c>write_json</c>; <c>{top}</c> is the design's module.</summary>
    public const string Default =
        "hierarchy -check -purge_lib -top {top}; proc; flatten; opt; memory -nomap -nordff; opt -full; wreduce; pmuxtree; dffunmap; " +
        "setundef -undriven -zero; opt_clean -purge; check";

    /// <summary>
    /// The script for a design with a 'z' (D-HW40), <see cref="Default"/> with two changes: <c>tribuf -merge -logic</c>
    /// right after <c>flatten</c>, before <c>opt -full</c> (whose <c>mux_undef</c> drops a mux's 'z' branch), makes a
    /// tri-state buffer of each mux with a branch all 'z' on a port, one per net, and logic of an inner one; and no
    /// <c>setundef</c>, which turns every 'z' into 0 (<c>assign y = 1'bz</c> too). An 'x' and a bit without a driver are 0
    /// anyway: <see cref="YosysJsonSource"/> reads 'x' as 0, and the compiler an undriven net, with a warning.
    /// </summary>
    public static string TriState { get; } = Default
        .Replace("flatten; ", "flatten; tribuf -merge -logic; ", StringComparison.Ordinal)
        .Replace("setundef -undriven -zero; ", "", StringComparison.Ordinal);

    /// <summary>
    /// The script for <paramref name="verilog"/> (GHDL's): <see cref="TriState"/> when it has a constant with a 'z'
    /// (<c>4'bz</c>, <c>{2'bZ, a}</c>), otherwise <see cref="Default"/>, so every other netlist stays what it was.
    /// </summary>
    public static string For(string verilog) => ZConstant().IsMatch(verilog) ? TriState : Default;

    // A sized or unsized Verilog constant with a 'z' (or '?', its other spelling) among its digits.
    [GeneratedRegex(@"'[sS]?[bBoOdDhH][0-9a-fA-F_xXzZ?]*[zZ?]")]
    private static partial Regex ZConstant();
}
