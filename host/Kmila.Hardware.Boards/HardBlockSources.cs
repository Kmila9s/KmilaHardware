using System.Globalization;
using System.Reflection;
using System.Text;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// The library <c>kmila_hw</c> as source, written from <see cref="HardBlocks"/> (its one description): the VHDL package
/// a design uses (<c>use work.kmila_hw.all;</c>, the recommended way; a design may declare the components itself, D-HW30)
/// and the Verilog stubs yosys reads as black boxes (<c>read_verilog -lib</c>), so synthesis keeps each block as a cell.
/// Beside them, the blocks' simulation models (<see cref="Models"/>), which are written by hand.
/// <c>kmila-board fpga library --out DIR</c> writes the three; <c>hdl/kmila_hw/</c> holds them.
/// </summary>
public static class HardBlockSources
{
    public const string VhdlFile = "kmila_hw.vhd", VerilogFile = "kmila_hw.v", ModelsFile = "kmila_hw_models.vhd";

    /// <summary>
    /// The KmilaHardware version these sources come from (X.Y.Z, its <c>vX.Y.Z</c>; Directory.Build.props), for a tool
    /// that embeds them to say where a message about them comes from.
    /// </summary>
    public static string Version =>
        typeof(HardBlockSources).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0]
        ?? typeof(HardBlockSources).Assembly.GetName().Version!.ToString(3);

    /// <summary>
    /// The blocks for a simulator (hdl/kmila_hw/kmila_hw_models.vhd, embedded in this assembly): an entity per block with
    /// the shared edge logic and the PC's loop transport, analyzed with the package so that a design with blocks simulates
    /// (Run, VCD) as the virtual FPGA runs it with <c>--block NAME=loop</c>. Not for synthesis.
    /// </summary>
    public static string Models => field ??= ReadModels();

    private static string ReadModels()
    {
        using var stream = typeof(HardBlockSources).Assembly.GetManifestResourceStream(ModelsFile)
            ?? throw new InvalidOperationException($"{typeof(HardBlockSources).Assembly.GetName().Name} was built without {ModelsFile} " +
                                                   "(hdl/kmila_hw/, an EmbeddedResource of Kmila.Hardware.Boards.csproj): build it again from the KmilaHardware checkout.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private const string Header = "kmila_hw: the board's blocks (docs/BLOQUES.md). Written by kmila-board fpga library: do not edit.";

    public static string Vhdl
    {
        get
        {
            var s = new StringBuilder();
            s.Append("-- ").Append(Header).Append('\n');
            s.Append("-- Each block is a synchronous peripheral on the design's clock (D-HW31): connect clk to the design's clock input.\n");
            s.Append("-- Its pins are chosen in the board map (\"blocks\"), not here.\n");
            s.Append("library ieee;\nuse ieee.std_logic_1164.all;\n\npackage kmila_hw is\n");
            foreach (var b in HardBlocks.All)
            {
                s.Append("\n  -- ").Append(b.Summary).Append('\n');
                s.Append("  component ").Append(b.Type).Append(" is\n");
                if (b.Generics.Count > 0)
                    s.Append("    generic (\n").AppendJoin(";\n", b.Generics.Select(g => "      " + VhdlGeneric(g))).Append(");\n");
                s.Append("    port (\n      ").Append(HardBlock.Clock).Append(" : in std_logic");
                foreach (var p in b.Ports)
                    s.Append(";\n      ").Append(p.Name).Append(p.Direction == BlockPortDirection.In ? " : in " : " : out ").Append(VhdlType(p));
                s.Append(");\n  end component;\n");
            }
            s.Append("\nend package kmila_hw;\n");
            return s.ToString();
        }
    }

    public static string Verilog
    {
        get
        {
            var s = new StringBuilder();
            s.Append("// ").Append(Header).Append('\n');
            s.Append("// Black boxes for yosys (read_verilog -lib): synthesis keeps each block as one cell. keep: a block with no outputs stays too.\n");
            foreach (var b in HardBlocks.All)
            {
                s.Append("\n(* blackbox, keep *) module ").Append(b.Type);
                if (b.Generics.Count > 0)
                    s.Append(" #(").AppendJoin(", ", b.Generics.Select(g => $"parameter {g.Name} = {VerilogDefault(g)}")).Append(')');
                s.Append("\n  (input ").Append(HardBlock.Clock);
                foreach (var p in b.Ports)
                    s.Append(", ").Append(p.Direction == BlockPortDirection.In ? "input " : "output ").Append(VerilogRange(p)).Append(p.Name);
                s.Append(");\nendmodule\n");
            }
            return s.ToString();
        }
    }

    private static string Number(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string VhdlGeneric(BlockGeneric g) => g.IsText
        ? $"{g.Name} : string := \"{g.TextDefault}\""
        : $"{g.Name} : integer range {Number(g.Min)} to {Number(g.Max)} := {Number(g.Default)}";

    private static string VhdlType(BlockPort p) => p is { WidthGeneric: null, Width: 1 }
        ? "std_logic"
        : $"std_logic_vector({(p.WidthGeneric is { } w ? w + " - 1" : Number(p.Width - 1))} downto 0)";

    private static string VerilogDefault(BlockGeneric g) => g.IsText ? $"\"{g.TextDefault}\"" : Number(g.Default);

    private static string VerilogRange(BlockPort p) => p is { WidthGeneric: null, Width: 1 }
        ? ""
        : $"[{(p.WidthGeneric is { } w ? w + "-1" : Number(p.Width - 1))}:0] ";
}
