using System.Globalization;
using System.Text.Json;

namespace Kmila.Hardware.Fpga.Yosys;

/// <summary>One bit of a yosys connection: a net bit (<see cref="Net"/> ≥ 0) or a constant <c>0</c>, <c>1</c>, <c>x</c> or <c>z</c>.</summary>
public readonly record struct YosysBit(int Net, char Constant)
{
    public bool IsConstant => Net < 0;

    public static YosysBit Of(int net) => new(net, '\0');
    public static YosysBit Const(char c) => new(-1, c);

    public override string ToString() => IsConstant ? $"'{Constant}'" : Net.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A cell parameter as yosys writes it: a binary string (<c>"00000000000000000000000000001000"</c>), or text with a
/// trailing space when it is a string parameter.
/// </summary>
public sealed record YosysParam(string Raw)
{
    public bool IsText => Raw.EndsWith(' ') || Raw.Any(c => c is not ('0' or '1' or 'x' or 'z'));

    /// <summary>The value as an unsigned number (bits beyond 64 must be zero); x and z count as 0 (D-HW24).</summary>
    public ulong AsUnsigned(string where)
    {
        if (IsText)
            throw new FormatException($"{where}: expected a binary parameter, got the text \"{Raw.TrimEnd()}\".");
        ulong v = 0;
        for (int i = 0; i < Raw.Length; i++)
        {
            int bit = Raw.Length - 1 - i;
            if (Raw[i] != '1') continue;
            if (bit >= 64)
                throw new FormatException($"{where}: the parameter has a 1 at bit {bit}, more than 64 bits ({Raw.Length} written).");
            v |= 1UL << bit;
        }
        return v;
    }

    public int AsInt(string where)
    {
        ulong v = AsUnsigned(where);
        // yosys writes integer parameters as 32 bits; a negative one is its two's complement.
        return Raw.Length == 32 ? unchecked((int)(uint)v) : checked((int)v);
    }

    public override string ToString() => Raw;
}

public enum YosysDirection { Input, Output, Inout }

public sealed record YosysPort(string Name, YosysDirection Direction, IReadOnlyList<YosysBit> Bits);

public sealed record YosysCell(
    string Name,
    string Type,
    IReadOnlyDictionary<string, YosysParam> Parameters,
    IReadOnlyDictionary<string, IReadOnlyList<YosysBit>> Connections,
    string? Source);

/// <summary>
/// A named net of the design (a VHDL signal or port after synthesis); <see cref="Hidden"/> for yosys's own names.
/// <see cref="Init"/>: its initial value (the <c>init</c> attribute: a register's power-up value), when it has one.
/// </summary>
public sealed record YosysNetName(string Name, IReadOnlyList<YosysBit> Bits, bool Hidden, string? Source, YosysParam? Init);

public sealed record YosysModule(string Name, IReadOnlyList<YosysPort> Ports, IReadOnlyList<YosysCell> Cells, IReadOnlyList<YosysNetName> NetNames);

/// <summary>
/// Reads yosys's <c>write_json</c> output (https://yosyshq.readthedocs.io, «write_json») as it is: modules, ports,
/// cells with their type, parameters and connections, and named nets. Running yosys is not this class's business
/// (D-HW6: only development and CI do); turning cells into the virtual FPGA's netlist is <c>YosysJsonSource</c>'s.
/// Every malformed element is named by its path in the document.
/// </summary>
public static class YosysJson
{
    public static IReadOnlyDictionary<string, YosysModule> Parse(string json, string origin)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"{origin}: not yosys JSON (line {ex.LineNumber + 1}, position {ex.BytePositionInLine + 1}): {ex.Message}", ex);
        }
        using (doc)
        {
            var modules = Object(doc.RootElement, "modules", origin);
            var result = new Dictionary<string, YosysModule>(StringComparer.Ordinal);
            foreach (var m in modules.EnumerateObject())
                result[m.Name] = Module(m.Name, m.Value, $"{origin}: modules.{m.Name}");
            return result;
        }
    }

    private static YosysModule Module(string name, JsonElement e, string where)
    {
        var ports = new List<YosysPort>();
        if (e.TryGetProperty("ports", out var ps))
            foreach (var p in ps.EnumerateObject())
                ports.Add(new YosysPort(p.Name, Direction(Text(p.Value, "direction", $"{where}.ports.{p.Name}"), $"{where}.ports.{p.Name}.direction"),
                    Bits(p.Value, $"{where}.ports.{p.Name}")));
        var cells = new List<YosysCell>();
        if (e.TryGetProperty("cells", out var cs))
            foreach (var c in cs.EnumerateObject())
                cells.Add(Cell(c.Name, c.Value, $"{where}.cells.{c.Name}"));
        var nets = new List<YosysNetName>();
        if (e.TryGetProperty("netnames", out var ns))
            foreach (var n in ns.EnumerateObject())
                nets.Add(new YosysNetName(n.Name, Bits(n.Value, $"{where}.netnames.{n.Name}"),
                    n.Value.TryGetProperty("hide_name", out var h) && h.ValueKind == JsonValueKind.Number && h.GetInt32() != 0, Src(n.Value),
                    Attribute(n.Value, "init") is { } init ? new YosysParam(init) : null));
        return new YosysModule(name, ports, cells, nets);
    }

    private static YosysCell Cell(string name, JsonElement e, string where)
    {
        var parameters = new Dictionary<string, YosysParam>(StringComparer.Ordinal);
        if (e.TryGetProperty("parameters", out var ps))
            foreach (var p in ps.EnumerateObject())
                parameters[p.Name] = new YosysParam(p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString()!,
                    // Some yosys versions write small integers as numbers: kept as 32 binary digits, like the others.
                    JsonValueKind.Number => Convert.ToString(p.Value.GetInt32(), 2).PadLeft(32, '0'),
                    _ => throw new FormatException($"{where}.parameters.{p.Name}: expected a string or a number, got {p.Value.ValueKind}."),
                });
        var connections = new Dictionary<string, IReadOnlyList<YosysBit>>(StringComparer.Ordinal);
        foreach (var c in Object(e, "connections", where).EnumerateObject())
            connections[c.Name] = BitList(c.Value, $"{where}.connections.{c.Name}");
        return new YosysCell(name, Text(e, "type", where), parameters, connections, Src(e));
    }

    private static IReadOnlyList<YosysBit> Bits(JsonElement e, string where) =>
        e.TryGetProperty("bits", out var b) ? BitList(b, $"{where}.bits") : throw new FormatException($"{where}: no \"bits\".");

    private static IReadOnlyList<YosysBit> BitList(JsonElement e, string where)
    {
        if (e.ValueKind != JsonValueKind.Array)
            throw new FormatException($"{where}: expected a list of bits, got {e.ValueKind}.");
        var bits = new List<YosysBit>(e.GetArrayLength());
        int i = 0;
        foreach (var b in e.EnumerateArray())
        {
            bits.Add(b.ValueKind switch
            {
                JsonValueKind.Number when b.GetInt32() >= 0 => YosysBit.Of(b.GetInt32()),
                JsonValueKind.String when b.GetString() is "0" or "1" or "x" or "z" => YosysBit.Const(b.GetString()![0]),
                _ => throw new FormatException($"{where}[{i}]: expected a net number or \"0\", \"1\", \"x\", \"z\"; got {b}."),
            });
            i++;
        }
        return bits;
    }

    private static YosysDirection Direction(string text, string where) => text switch
    {
        "input" => YosysDirection.Input,
        "output" => YosysDirection.Output,
        "inout" => YosysDirection.Inout,
        _ => throw new FormatException($"{where}: expected input, output or inout; got \"{text}\"."),
    };

    private static string? Src(JsonElement e) => Attribute(e, "src");

    private static string? Attribute(JsonElement e, string name) =>
        e.TryGetProperty("attributes", out var a) && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static JsonElement Object(JsonElement e, string name, string where) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
            ? v
            : throw new FormatException($"{where}: no \"{name}\" object.");

    private static string Text(JsonElement e, string name, string where) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()!
            : throw new FormatException($"{where}: no \"{name}\" text.");
}
