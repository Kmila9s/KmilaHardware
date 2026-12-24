using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Boards;

/// <summary>
/// A pin map's text as an editor changes it (HW-E8; before, the App's PinMapDocument): the one writer of the format
/// <see cref="PinMap"/> reads (<c>board</c>, <c>bindings</c> with <c>name[i]</c> and <c>dir</c>, <c>clock</c>,
/// <c>blocks</c>). It edits the JSON in place, so what it does not show (displays, pulls, a clock's pin, active low…) stays
/// as written (its comments do not: JSON keeps none). It reads what <see cref="PinMap"/> reads (comments, a trailing
/// comma, keys in any case); <see cref="ToMap"/> reads the result as the board does, and <see cref="PinMap.Validate"/> checks it.
/// </summary>
public sealed class PinMapDocument
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly JsonNodeOptions Keys = new() { PropertyNameCaseInsensitive = BoardModel.Json.PropertyNameCaseInsensitive };
    private static readonly JsonDocumentOptions Reading = new()
    {
        CommentHandling = BoardModel.Json.ReadCommentHandling,
        AllowTrailingCommas = BoardModel.Json.AllowTrailingCommas,
    };

    private readonly JsonObject _root;

    private PinMapDocument(JsonObject root, string source)
    {
        _root = root;
        Source = source;
    }

    /// <summary>Where the map comes from, for messages.</summary>
    public string Source { get; }

    /// <summary>
    /// The map in <paramref name="text"/>; throws <see cref="InvalidDataException"/> saying where it is not one (the
    /// line and position of bad JSON, or a missing <c>board</c>).
    /// </summary>
    public static PinMapDocument Parse(string text, string source)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text, Keys, Reading);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{source}: not valid JSON at line {e.LineNumber + 1}, position {e.BytePositionInLine + 1}: {e.Message}", e);
        }
        return root is JsonObject o && o["board"] is JsonValue board && board.TryGetValue(out string? _)
            ? new PinMapDocument(o, source)
            : throw new InvalidDataException($"{source}: not a pin map: it has no \"board\" (a map starts {{\"board\": \"esp32-devkitc\", \"bindings\": [...]}}).");
    }

    /// <summary>
    /// A new map of a design on <paramref name="board"/>: a binding per bit of every port but <paramref name="clock"/>
    /// (pins to choose, <c>name[i]</c> from the least significant bit), the clock on the board's timer at
    /// <paramref name="hz"/> (<see cref="MapClock.DefaultHz"/>), and every block with its pins to choose.
    /// </summary>
    public static PinMapDocument New(string board, IReadOnlyList<DesignPort> ports, IReadOnlyList<DesignBlock> blocks,
                                     string? clock, double? hz = null, string source = "<new map>")
    {
        var bindings = new JsonArray();
        foreach (var p in ports.Where(p => !string.Equals(p.Name, clock, StringComparison.OrdinalIgnoreCase)))
            foreach (string port in p.Width == 1 ? [p.Name] : Enumerable.Range(p.Low, p.High - p.Low + 1).Select(i => $"{p.Name}[{i}]"))
                bindings.Add(new JsonObject { ["port"] = port, ["pin"] = "", ["dir"] = Spelled(
                    p.IsFpgaInout ? BindingDirection.Inout : p.IsOutput && !p.IsInput ? BindingDirection.Out : BindingDirection.In) });
        var root = new JsonObject(Keys) { ["board"] = board, ["bindings"] = bindings };
        if (clock is not null)
            root["clock"] = new JsonObject { ["port"] = clock, ["source"] = Spelled(ClockKind.Timer), ["hz"] = hz ?? MapClock.DefaultHz };
        var blockPins = new JsonObject();
        foreach (var block in blocks)
            if (HardBlocks.Find(block.Type) is { } type)
                blockPins[block.Name] = new JsonObject(type.Pins.Select(p => KeyValuePair.Create(p.Role, (JsonNode?)JsonValue.Create(""))));
        if (blockPins.Count > 0)
            root["blocks"] = blockPins;
        return new PinMapDocument(root, source);
    }

    /// <summary>The board's id.</summary>
    public string Board => Text(_root["board"]);

    /// <summary>The bindings, in the map's order: the design's port (or one bit of it), the board pin and the direction.</summary>
    public IReadOnlyList<MapBinding> Bindings =>
        [.. (_root["bindings"] as JsonArray ?? []).OfType<JsonObject>().Select((b, i) => new MapBinding(i, Text(b["port"]), Text(b["pin"]), Text(b["dir"])))];

    /// <summary>The clock: its port, its source and a timer's frequency in Hz; null when the map has none.</summary>
    public MapClockInfo? Clock => _root["clock"] is JsonObject c ? new MapClockInfo(Text(c["port"]), Text(c["source"]), Number(c["hz"])) : null;

    /// <summary>The blocks' pins: each instance's pins by role (<c>u_uart</c> → <c>tx</c> → <c>GPIO4</c>).</summary>
    public IReadOnlyList<MapBlockPin> BlockPins =>
        [.. (_root["blocks"] as JsonObject ?? []).Where(b => b.Value is JsonObject)
            .SelectMany(b => ((JsonObject)b.Value!).Select(p => new MapBlockPin(b.Key, p.Key, Text(p.Value))))];

    /// <summary>Puts <paramref name="pin"/> on binding <paramref name="index"/> (its position in <see cref="Bindings"/>).</summary>
    public void SetBindingPin(int index, string pin)
    {
        if (_root["bindings"] is not JsonArray a || index < 0 || index >= a.Count || a[index] is not JsonObject b)
            throw new ArgumentOutOfRangeException(nameof(index), index,
                $"{Source} has {(_root["bindings"] as JsonArray)?.Count ?? 0} bindings; there is no binding #{index} to give {pin}.");
        b["pin"] = pin;
    }

    /// <summary>Puts <paramref name="pin"/> on <paramref name="role"/> of block <paramref name="instance"/>.</summary>
    public void SetBlockPin(string instance, string role, string pin)
    {
        var blocks = _root["blocks"] as JsonObject ?? (JsonObject)(_root["blocks"] = new JsonObject());
        var block = blocks[instance] as JsonObject ?? (JsonObject)(blocks[instance] = new JsonObject());
        block[role] = pin;
    }

    /// <summary>The timer clock's frequency, in Hz; a map without a clock has none to set.</summary>
    public void SetClockHz(double hz)
    {
        if (_root["clock"] is not JsonObject c)
            throw new InvalidOperationException($"{Source} has no clock to give {hz.ToString(CultureInfo.InvariantCulture)} Hz: add the design's clock first.");
        c["hz"] = hz;
    }

    /// <summary>The map as text, indented, ending in a new line.</summary>
    public string ToText() => _root.ToJsonString(Indented) + "\n";

    /// <summary>The map as the board reads it (<see cref="PinMap.Parse"/>); throws as it does when something is not usable.</summary>
    public PinMap ToMap() => PinMap.Parse(ToText(), Source);

    // An enum as the reader spells it ("in", "out", "timer"…).
    private static JsonNode? Spelled<T>(T value) => JsonSerializer.SerializeToNode(value, BoardModel.Json);

    // A number as written in the file or as set here: a map written by hand or by Kmila reads hz as a double.
    private static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue(out double d) ? d : null;

    private static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : "";
}

/// <summary>A binding of a map: its position, the design's port (or bit), the board pin and its direction.</summary>
public sealed record MapBinding(int Index, string Port, string Pin, string Dir);

/// <summary>A map's clock: its port, its source (<c>timer</c>, <c>pin</c>) and a timer's frequency.</summary>
public sealed record MapClockInfo(string Port, string Source, double? Hz);

/// <summary>A pin of a block in a map: the instance, the pin's role and the board pin.</summary>
public sealed record MapBlockPin(string Instance, string Role, string Pin);
