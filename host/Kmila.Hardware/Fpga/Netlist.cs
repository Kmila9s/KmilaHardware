using System.Globalization;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// One bit of a connection: a net (<see cref="Value"/> ≥ 0), the constant 0 or 1, or <see cref="Z"/>: a bit yosys left as
/// 'z' (on a port, one nobody drives; D-HW38).
/// </summary>
public readonly record struct NetBit
{
    private NetBit(int value) => Value = value;

    /// <summary>The net number, or -1 for the constant 0, -2 for the constant 1 and -3 for 'z'.</summary>
    public int Value { get; }

    public static NetBit Zero { get; } = new(-1);
    public static NetBit One { get; } = new(-2);
    public static NetBit Z { get; } = new(-3);

    public static NetBit Net(int net) =>
        net >= 0 ? new NetBit(net) : throw new ArgumentOutOfRangeException(nameof(net), net, "a net number is 0 or more");

    public static NetBit Constant(bool one) => one ? One : Zero;

    public bool IsConstant => Value < 0;

    public override string ToString() => Value switch
    {
        -1 => "0",
        -2 => "1",
        -3 => "z",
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
    public static CellParam FromBits(string msbFirst) => new(null, msbFirst.Length, FpgaBits.FromText(msbFirst, msbFirst.Length, out _));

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

    public override string ToString() => Text is not null ? '"' + Text + '"' : FpgaBits.ToText(Words, Width);
}

/// <summary>A port's direction; an <see cref="Inout"/> port is read and, through a tri-state buffer, driven (D-HW38).</summary>
public enum PortDirection { Input, Output, Inout }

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
    /// <summary>The netlist of <paramref name="top"/>, the design's top module or entity (null: the only one); a clear error otherwise.</summary>
    Netlist Read(string? top);
}
