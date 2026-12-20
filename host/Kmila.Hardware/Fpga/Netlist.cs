using System.Globalization;
using System.Text;

namespace Kmila.Hardware.Fpga;

/// <summary>One bit of a connection: a net (<see cref="Value"/> ≥ 0) or the constant 0 or 1.</summary>
public readonly record struct NetBit
{
    private NetBit(int value) => Value = value;

    /// <summary>The net number, or -1 for the constant 0 and -2 for the constant 1.</summary>
    public int Value { get; }

    public static NetBit Zero { get; } = new(-1);
    public static NetBit One { get; } = new(-2);

    public static NetBit Net(int net) =>
        net >= 0 ? new NetBit(net) : throw new ArgumentOutOfRangeException(nameof(net), net, "a net number is 0 or more");

    public static NetBit Constant(bool one) => one ? One : Zero;

    public bool IsConstant => Value < 0;

    public override string ToString() => Value switch
    {
        -1 => "0",
        -2 => "1",
        _ => "n" + Value.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// A cell parameter: a number of <see cref="Width"/> bits (bit 0 in bit 0 of <c>Words[0]</c>), or a text
/// (<see cref="Text"/>, e.g. a memory's name).
/// </summary>
public sealed record CellParam(string? Text, int Width, uint[] Words)
{
    public static CellParam FromText(string text) => new(text, 0, []);

    /// <summary>From bits written most significant first, as yosys does; <c>x</c> and <c>z</c> are 0 (D-HW24).</summary>
    public static CellParam FromBits(string msbFirst)
    {
        var words = new uint[(msbFirst.Length + 31) / 32];
        for (int i = 0; i < msbFirst.Length; i++)
            if (msbFirst[msbFirst.Length - 1 - i] == '1')
                words[i / 32] |= 1u << (i % 32);
        return new CellParam(null, msbFirst.Length, words);
    }

    public static CellParam FromInt(int value) => new(null, 32, [unchecked((uint)value)]);

    public bool Bit(int i) => i < Width && (Words[i / 32] >> (i % 32) & 1) != 0;

    /// <summary>
    /// As a whole number: a 32-bit parameter is two's complement (yosys writes integers so); a shorter or longer one is
    /// unsigned and must fit in 31 bits. <paramref name="where"/> names it in errors.
    /// </summary>
    public int AsInt(string where)
    {
        if (Text is not null)
            throw new FormatException($"{where}: expected a number, got the text \"{Text}\".");
        if (Width == 32)
            return unchecked((int)Words[0]);
        for (int i = 31; i < Width; i++)
            if (Bit(i))
                throw new FormatException($"{where}: {this} does not fit in 31 bits.");
        return Words.Length > 0 ? (int)Words[0] : 0;
    }

    public bool AsBool(string where) => AsInt(where) != 0;

    public override string ToString()
    {
        if (Text is not null) return '"' + Text + '"';
        var s = new StringBuilder(Width);
        for (int i = Width - 1; i >= 0; i--) s.Append(Bit(i) ? '1' : '0');
        return s.ToString();
    }
}

public enum PortDirection { Input, Output }

public sealed record NetPort(string Name, PortDirection Direction, IReadOnlyList<NetBit> Bits);

/// <summary>A word-level cell of yosys's internal library (RTLIL: <c>$add</c>, <c>$dff</c>, <c>$mem_v2</c>…).</summary>
public sealed record NetCell(
    string Name,
    string Type,
    IReadOnlyDictionary<string, CellParam> Parameters,
    IReadOnlyDictionary<string, IReadOnlyList<NetBit>> Connections,
    string? Source)
{
    /// <summary>The cell in an error: its type, name and source position.</summary>
    public string Where => Source is { Length: > 0 } ? $"{Type} {Name} ({Source})" : $"{Type} {Name}";

    public CellParam Param(string name) =>
        Parameters.GetValueOrDefault(name) ?? throw new FormatException($"{Where}: it has no parameter {name}.");

    public int Int(string name) => Param(name).AsInt($"{Where}, parameter {name}");

    public bool Flag(string name) => Param(name).AsBool($"{Where}, parameter {name}");

    public IReadOnlyList<NetBit> Pin(string name) =>
        Connections.GetValueOrDefault(name) ?? throw new FormatException($"{Where}: it has no connection {name}.");
}

/// <summary>
/// A named net: a signal or port of the source design after synthesis (<see cref="Hidden"/> for the synthesizer's own
/// names), with its initial value (<see cref="Init"/>) when the design gives one: a register's power-up value.
/// </summary>
public sealed record NetName(string Name, IReadOnlyList<NetBit> Bits, bool Hidden, string? Source, CellParam? Init);

/// <summary>
/// A synthesized design, flattened, as word-level cells over bit nets: what the virtual FPGA compiles
/// (<see cref="BitstreamCompiler"/>). It comes from an <see cref="INetlistSource"/>: yosys's JSON in development and
/// CI (D-HW6), Kmila's synthesizer later (HW6). <see cref="Origin"/> names where it came from in every error.
/// </summary>
public sealed record Netlist(string Top, string Origin, IReadOnlyList<NetPort> Ports, IReadOnlyList<NetCell> Cells, IReadOnlyList<NetName> Names);

/// <summary>Where a <see cref="Netlist"/> comes from (D-HW28): yosys's JSON today, Kmila's synthesizer later.</summary>
public interface INetlistSource
{
    /// <summary>The netlist of <paramref name="top"/>, the design's top module or entity; a clear error otherwise.</summary>
    Netlist Read(string top);
}
