using System.Text.Json;

namespace Kmila.Hardware.Fpga.Yosys;

/// <summary>
/// A <see cref="Netlist"/> from yosys's <c>write_json</c> output (yosyshq.readthedocs.io, «write_json»), read as it
/// is: ports, cells with their type, parameters and connections, and named nets with their <c>init</c>. Running
/// yosys is not this class's business (D-HW6: only development and CI do). An <c>x</c> constant reads as 0 (D-HW24); a
/// <c>z</c> is a tri-state, which the virtual FPGA does not have, and is refused naming where it is. Every malformed
/// element is named by its path in the document.
/// </summary>
public sealed class YosysJsonSource(string json, string origin) : INetlistSource
{
    /// <summary>The netlist of <paramref name="top"/>; with null, of the only module (a flattened design has one).</summary>
    public Netlist Read(string? top)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"{origin}: not yosys JSON (line {ex.LineNumber + 1}, byte {ex.BytePositionInLine + 1}): {ex.Message}", ex);
        }
        using (doc)
        {
            var modules = Object(doc.RootElement, "modules", origin);
            var names = modules.EnumerateObject().Select(m => m.Name).ToList();
            if (top is null)
            {
                // The only module, else the one yosys marks as top (hierarchy -top writes attributes.top = 1).
                var marked = modules.EnumerateObject().Where(m => IsTop(m.Value)).Select(m => m.Name).ToList();
                top = names.Count == 1 ? names[0]
                    : marked.Count == 1 ? marked[0]
                    : throw new FormatException($"{origin}: it has {(names.Count == 0 ? "no modules" : $"the modules {string.Join(", ", names)}, none marked as top by yosys")}: say which is the top.");
            }
            if (!modules.TryGetProperty(top, out var module))
            {
                throw new FormatException($"{origin}: no module {top}; it has {(names.Count == 0 ? "none" : string.Join(", ", names))}. " +
                                          "The top is named as the entity is written in the source (GHDL keeps its case).");
            }
            return Module(top, module, $"{origin}: modules.{top}");
        }
    }

    private static bool IsTop(JsonElement module) =>
        module.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object &&
        a.TryGetProperty("top", out var t) && t.ValueKind == JsonValueKind.String && t.GetString()!.Contains('1');

    private Netlist Module(string name, JsonElement e, string where)
    {
        var ports = new List<NetPort>();
        if (e.TryGetProperty("ports", out var ps))
            foreach (var p in ps.EnumerateObject())
                ports.Add(new NetPort(p.Name, Direction(Text(p.Value, "direction", $"{where}.ports.{p.Name}"), $"{where}.ports.{p.Name}"),
                    Bits(p.Value, $"{where}.ports.{p.Name}")));
        var cells = new List<NetCell>();
        if (e.TryGetProperty("cells", out var cs))
            foreach (var c in cs.EnumerateObject())
                cells.Add(Cell(c.Name, c.Value, $"{where}.cells.{c.Name}"));
        var nets = new List<NetName>();
        if (e.TryGetProperty("netnames", out var ns))
            foreach (var n in ns.EnumerateObject())
                nets.Add(new NetName(n.Name, Bits(n.Value, $"{where}.netnames.{n.Name}"),
                    n.Value.TryGetProperty("hide_name", out var h) && h.ValueKind == JsonValueKind.Number && h.GetInt32() != 0, Attribute(n.Value, "src"),
                    Attribute(n.Value, "init") is { } init ? CellParam.FromBits(init) : null));
        return new Netlist(name, origin, ports, cells, nets);
    }

    private static NetCell Cell(string name, JsonElement e, string where)
    {
        var parameters = new Dictionary<string, CellParam>(StringComparer.Ordinal);
        if (e.TryGetProperty("parameters", out var ps))
            foreach (var p in ps.EnumerateObject())
                parameters[p.Name] = p.Value.ValueKind switch
                {
                    // yosys writes a text parameter with a trailing space; a number as its bits, most significant first.
                    JsonValueKind.String when p.Value.GetString() is { } s && (s.EndsWith(' ') || s.Any(ch => ch is not ('0' or '1' or 'x' or 'z')))
                        => CellParam.FromText(s.TrimEnd()),
                    JsonValueKind.String => CellParam.FromBits(p.Value.GetString()!),
                    JsonValueKind.Number => CellParam.FromInt(p.Value.GetInt32()),
                    _ => throw new FormatException($"{where}.parameters.{p.Name}: expected a string or a number, got {p.Value.ValueKind}."),
                };
        var connections = new Dictionary<string, IReadOnlyList<NetBit>>(StringComparer.Ordinal);
        foreach (var c in Object(e, "connections", where).EnumerateObject())
            connections[c.Name] = BitList(c.Value, $"{where}.connections.{c.Name}");
        return new NetCell(name, Text(e, "type", where), parameters, connections, Attribute(e, "src"));
    }

    private static IReadOnlyList<NetBit> Bits(JsonElement e, string where) =>
        e.TryGetProperty("bits", out var b) ? BitList(b, $"{where}.bits") : throw new FormatException($"{where}: no \"bits\".");

    private static IReadOnlyList<NetBit> BitList(JsonElement e, string where)
    {
        if (e.ValueKind != JsonValueKind.Array)
            throw new FormatException($"{where}: expected a list of bits, got {e.ValueKind}.");
        var bits = new List<NetBit>(e.GetArrayLength());
        int i = 0;
        foreach (var b in e.EnumerateArray())
        {
            bits.Add(b.ValueKind switch
            {
                JsonValueKind.Number when b.GetInt32() >= 0 => NetBit.Net(b.GetInt32()),
                JsonValueKind.String when b.GetString() is "0" or "x" => NetBit.Zero,
                JsonValueKind.String when b.GetString() is "1" => NetBit.One,
                JsonValueKind.String when b.GetString() is "z" => throw new FormatException(
                    $"{where}[{i}]: a 'z' (tri-state). The virtual FPGA has no tri-state buffers or inout ports (D-HW24): " +
                    "drive the signal with '0'/'1' inside the design, and leave 'Z' to the pins of a real board."),
                _ => throw new FormatException($"{where}[{i}]: expected a net number or \"0\", \"1\", \"x\", \"z\"; got {b}."),
            });
            i++;
        }
        return bits;
    }

    private static PortDirection Direction(string text, string where) => text switch
    {
        "input" => PortDirection.Input,
        "output" => PortDirection.Output,
        "inout" => throw new FormatException($"{where}: an inout port. The virtual FPGA has no tri-state (D-HW24): split it into an input and an output."),
        _ => throw new FormatException($"{where}.direction: expected input or output; got \"{text}\"."),
    };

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
