using System.Text.RegularExpressions;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// GHDL's Verilog as yosys must read it (docs/KVFPGA.md «Red de referencia»). The author's VHDL is never touched; this
/// adjusts what GHDL writes. A signal with an initial value whose register sits behind it comes out as
/// <code>
///   always @*
///     state = n63; // (isignal)
///   initial
///     state = 2'b10;
/// </code>
/// and yosys's <c>proc</c> drops an initial value on a signal driven by <c>always @*</c> ("Removing init bit … for
/// non-memory signal"), so the register would power up at 0 instead of the VHDL's value. When the driver is a register
/// of the same module (GHDL assigns it with <c>&lt;=</c> in a clocked <c>always</c>), the same initial value is given to
/// it (<c>initial n63 = 2'b10;</c>); the original lines stay. A driver that is a wire (an instance's output, logic) is
/// combinational: an initial value has no hardware meaning there, and yosys drops it as before.
/// </summary>
public static partial class GhdlVerilog
{
    /// <summary>The Verilog with each isignal's initial value also on its driver, and how many were moved and left (a driver that is not a plain name).</summary>
    public static (string Verilog, int Moved, int Left) InitialValuesOnRegisters(string verilog)
    {
        int moved = 0;
        // Module by module: GHDL's net names (n5, n63) repeat in every module.
        string result = Module().Replace(verilog, module => IsignalInit().Replace(module.Value, m =>
        {
            string driver = m.Groups["driver"].Value;
            if (!Regex.IsMatch(module.Value, $@"(?m)^\s*{Regex.Escape(driver)}\s*<=")) return m.Value;
            moved++;
            string indent = m.Groups["indent"].Value;
            return $"{m.Value}{indent}initial\n{indent}  {driver} = {m.Groups["value"].Value};\n";
        }));
        int left = IsignalWithInit().Count(verilog) - IsignalInit().Count(verilog);
        return (result, moved, left);
    }

    [GeneratedRegex(@"^module\b.*?^endmodule\b", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Module();

    [GeneratedRegex(@"^(?<indent>[ \t]*)always @\*\r?\n[ \t]*(?<name>\\?[\w$]+) = (?<driver>\\?[\w$]+); // \(isignal\)\r?\n[ \t]*initial\r?\n[ \t]*\k<name> = (?<value>[^;\n]+);\r?\n", RegexOptions.Multiline)]
    private static partial Regex IsignalInit();

    [GeneratedRegex(@"// \(isignal\)\r?\n[ \t]*initial\b")]
    private static partial Regex IsignalWithInit();
}
