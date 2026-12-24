using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kmila.Hardware.Boards;

/// <summary>A document the numbers of a board file come from (boards/schema.json, <c>sources</c>).</summary>
public sealed record BoardSource
{
    public required string Id { get; init; }
    public required string Publisher { get; init; }
    public required string Title { get; init; }
    /// <summary>Its revision, date or document number.</summary>
    public string? Document { get; init; }
    public string? Url { get; init; }
}

/// <summary>A number read from a board file: <see cref="Si"/> in the SI unit <see cref="Unit"/> (4.7 kΩ is 4700, Ω).</summary>
public readonly record struct BoardQuantity(double Si, string Unit)
{
    // A subset of KmilaCircuits' Quantity, so the circuits simulator reads every value of the catalog: a number with a
    // decimal point, an optional space, an optional SI prefix and the unit.
    private static readonly Regex Form = new(@"^(-?\d+(?:\.\d+)?) ?(p|n|µ|u|m|k|M)?(V|A|Ω)$", RegexOptions.CultureInvariant);

    /// <summary>The value of <paramref name="text"/> ("2.475 V", "40 mA", "45 kΩ"), or null when it is not one.</summary>
    public static BoardQuantity? Parse(string? text)
    {
        if (text is null || Form.Match(text.Replace('\u2126', 'Ω')) is not { Success: true } m)
            return null;
        double factor = m.Groups[2].Value switch
        {
            "p" => 1e-12, "n" => 1e-9, "µ" or "u" => 1e-6, "m" => 1e-3, "k" => 1e3, "M" => 1e6, _ => 1,
        };
        return new BoardQuantity(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * factor, m.Groups[3].Value);
    }
}

/// <summary>
/// A number of a board file with where it comes from: a text with its unit (<c>"40 mA"</c>) or
/// <c>{"value", "at", "vcc", "source", "where"}</c>, or a range <c>{"min", "typ", "max", …}</c>, or, when no document
/// prints it, <c>{"value", "derived"}</c> with the method. The origin rule is KmilaCircuits' (docs/CATALOG.md): a
/// value's own <c>source</c> replaces the file's; its <c>where</c> says the table, section or page.
/// </summary>
[JsonConverter(typeof(BoardValueConverter))]
public sealed record BoardValue
{
    /// <summary>The value as printed, with its unit; null for a range.</summary>
    public string? Text { get; init; }
    public string? Min { get; init; }
    public string? Typ { get; init; }
    public string? Max { get; init; }
    /// <summary>The test condition: the current of a VOH or VOL (<c>"-20 mA"</c>).</summary>
    public string? At { get; init; }
    /// <summary>The supply of that measurement (<c>"5 V"</c>), when the document gives it.</summary>
    public string? Vcc { get; init; }
    /// <summary>The id of its document, when not the file's (<see cref="BoardElectrical.Source"/>).</summary>
    public string? Source { get; init; }
    /// <summary>Its table, section or page in the document.</summary>
    public string? Where { get; init; }
    /// <summary>How it was computed, when no document prints it.</summary>
    public string? Derived { get; init; }

    /// <summary>The value (<see cref="Text"/>), or for a range its typical, else its maximum, else its minimum.</summary>
    public BoardQuantity? Value => BoardQuantity.Parse(Text ?? Typ ?? Max ?? Min);
    public BoardQuantity? MinValue => BoardQuantity.Parse(Min);
    public BoardQuantity? MaxValue => BoardQuantity.Parse(Max);

    /// <summary>The value's texts with their role, as the checks name them.</summary>
    internal IEnumerable<(string Role, string Text)> Texts()
    {
        foreach (var (role, text) in new[] { ("value", Text), ("min", Min), ("typ", Typ), ("max", Max) })
            if (text is not null)
                yield return (role, text);
    }
}

/// <summary>A yes or no of a board file with where it comes from (<c>fiveVoltTolerant</c>).</summary>
public sealed record BoardFlag
{
    public required bool Value { get; init; }
    public string? Source { get; init; }
    public string? Where { get; init; }
    public string? Derived { get; init; }
}

/// <summary>Limits of a pin: the absolute maximum ratings (damage) or the recommended conditions (a warning).</summary>
public sealed record PinLimits
{
    public BoardValue? MaxPinVoltage { get; init; }
    public BoardValue? MinPinVoltage { get; init; }
    /// <summary>The current the pin may give driving high.</summary>
    public BoardValue? SourceCurrent { get; init; }
    /// <summary>The current the pin may take driving low.</summary>
    public BoardValue? SinkCurrent { get; init; }

    /// <summary>These limits with what <paramref name="pin"/> gives instead.</summary>
    public PinLimits Over(PinLimits? pin) => pin is null ? this : new()
    {
        MaxPinVoltage = pin.MaxPinVoltage ?? MaxPinVoltage,
        MinPinVoltage = pin.MinPinVoltage ?? MinPinVoltage,
        SourceCurrent = pin.SourceCurrent ?? SourceCurrent,
        SinkCurrent = pin.SinkCurrent ?? SinkCurrent,
    };
}

/// <summary>The electrical side of a pin: levels, pulls, tolerance and limits (<c>electrical.io</c> or a pin's own).</summary>
public sealed record PinElectrical
{
    public BoardValue? Vih { get; init; }
    public BoardValue? Vil { get; init; }
    /// <summary>The lowest high output, at the current <see cref="BoardValue.At"/>.</summary>
    public BoardValue? Voh { get; init; }
    /// <summary>The highest low output, at the current <see cref="BoardValue.At"/>.</summary>
    public BoardValue? Vol { get; init; }
    public BoardValue? Leakage { get; init; }
    public BoardValue? PullUp { get; init; }
    public BoardValue? PullDown { get; init; }
    public BoardFlag? FiveVoltTolerant { get; init; }
    /// <summary>The absolute maximum ratings: past them the pin is damaged.</summary>
    public PinLimits? Absolute { get; init; }
    /// <summary>The recommended conditions: past them the pin is out of its specification.</summary>
    public PinLimits? Recommended { get; init; }

    /// <summary>The board's values with what <paramref name="pin"/> gives instead; the one rule of inheritance.</summary>
    public PinElectrical Over(PinElectrical? pin) => pin is null ? this : new()
    {
        Vih = pin.Vih ?? Vih,
        Vil = pin.Vil ?? Vil,
        Voh = pin.Voh ?? Voh,
        Vol = pin.Vol ?? Vol,
        Leakage = pin.Leakage ?? Leakage,
        PullUp = pin.PullUp ?? PullUp,
        PullDown = pin.PullDown ?? PullDown,
        FiveVoltTolerant = pin.FiveVoltTolerant ?? FiveVoltTolerant,
        Absolute = Absolute is null ? pin.Absolute : Absolute.Over(pin.Absolute),
        Recommended = Recommended is null ? pin.Recommended : Recommended.Over(pin.Recommended),
    };
}

/// <summary>A current limit of a group of pins or of the package, as damage and as a warning.</summary>
public sealed record CurrentLimit
{
    public BoardValue? Absolute { get; init; }
    public BoardValue? Recommended { get; init; }
}

/// <summary>A group of pins with a shared supply or a shared current limit (a port, a bank).</summary>
public sealed record PinBank
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> Pins { get; init; }
    public BoardValue? Vccio { get; init; }
    public CurrentLimit? MaxCurrent { get; init; }
}

/// <summary>The board's regulator: its part, what it gives and how much.</summary>
public sealed record BoardRegulator
{
    public required string Part { get; init; }
    public BoardValue? Output { get; init; }
    public BoardValue? MaxCurrent { get; init; }
}

/// <summary>What a power pin of the header does.</summary>
public enum PowerRole
{
    /// <summary>The board takes its supply there (VIN, VCC of a chip).</summary>
    [JsonStringEnumMemberName("in")] In,
    /// <summary>The board gives a supply there (3V3 from its regulator).</summary>
    [JsonStringEnumMemberName("out")] Out,
    [JsonStringEnumMemberName("ground")] Ground,
}

/// <summary>A power pin of the header (3V3, 5V, VIN, GND, VCC); signals are in <see cref="BoardModel.Pins"/>.</summary>
public sealed record PowerPin
{
    public required string Name { get; init; }
    public required PowerRole Role { get; init; }
    public BoardValue? Voltage { get; init; }
    public BoardValue? MinVoltage { get; init; }
    public BoardValue? MaxVoltage { get; init; }
    /// <summary>For an output, the current it can give (past it, overload); for an input, its limit.</summary>
    public BoardValue? MaxCurrent { get; init; }
    public string? Note { get; init; }
}

/// <summary>The electrical data of a board (boards/schema.json, <c>electrical</c>).</summary>
public sealed record BoardElectrical
{
    /// <summary>The id of the document the file's numbers come from unless they name their own.</summary>
    public string? Source { get; init; }
    /// <summary>The I/O supply the levels refer to.</summary>
    public BoardValue? Supply { get; init; }
    public PinElectrical Io { get; init; } = new();
    /// <summary>The current of all the pins together (the package).</summary>
    public CurrentLimit? TotalCurrent { get; init; }
    public IReadOnlyList<PinBank> Banks { get; init; } = [];
    public BoardRegulator? Regulator { get; init; }
    /// <summary>What the documents leave ambiguous, and every number left out on purpose with why.</summary>
    public string? Note { get; init; }
}

/// <summary>The bridge firmware of a board (boards/schema.json, <c>firmware</c>).</summary>
public sealed record BoardFirmware
{
    /// <summary>PlatformIO board id of its bridge firmware.</summary>
    public string? Platformio { get; init; }
}

/// <summary>Reads a <see cref="BoardValue"/> as a text with its unit or as an object.</summary>
internal sealed class BoardValueConverter : JsonConverter<BoardValue>
{
    public override BoardValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new BoardValue { Text = reader.GetString() };
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"a value must be a text with its unit (\"40 mA\") or an object with \"value\" and \"where\"; found {reader.TokenType}.");
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string name = reader.GetString()!;
            reader.Read();
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException($"\"{name}\" of a value must be a text (a number goes with its unit: \"40 mA\"); found {reader.TokenType}.");
            fields[name] = reader.GetString()!;
        }
        string[] known = ["value", "min", "typ", "max", "at", "vcc", "source", "where", "derived"];
        if (fields.Keys.FirstOrDefault(k => !known.Contains(k, StringComparer.OrdinalIgnoreCase)) is { } unknown)
            throw new JsonException($"a value has no \"{unknown}\"; it takes {string.Join(", ", known)}.");
        string? F(string k) => fields.GetValueOrDefault(k);
        return new BoardValue
        {
            Text = F("value"), Min = F("min"), Typ = F("typ"), Max = F("max"), At = F("at"), Vcc = F("vcc"),
            Source = F("source"), Where = F("where"), Derived = F("derived"),
        };
    }

    public override void Write(Utf8JsonWriter writer, BoardValue value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (name, text) in new[]
                 {
                     ("value", value.Text), ("min", value.Min), ("typ", value.Typ), ("max", value.Max), ("at", value.At),
                     ("vcc", value.Vcc), ("source", value.Source), ("where", value.Where), ("derived", value.Derived),
                 })
            if (text is not null)
                writer.WriteString(name, text);
        writer.WriteEndObject();
    }
}

/// <summary>The checks of a board file's electrical data: every number with its unit and its origin, and coherent levels.</summary>
internal static class BoardElectricalCheck
{
    private const string Volt = "V", Ampere = "A", Ohm = "Ω";

    public static IEnumerable<string> Problems(BoardModel board)
    {
        var sources = board.Sources.Select(s => s.Id).ToList();
        foreach (var g in sources.GroupBy(s => s, StringComparer.Ordinal).Where(g => g.Count() > 1))
            yield return $"source '{g.Key}' appears {g.Count()} times";
        var e = board.Electrical;
        if (e?.Source is { } file && !sources.Contains(file, StringComparer.Ordinal))
            yield return $"electrical.source is '{file}', which is not among the file's sources ({Known(sources)})";

        foreach (var (path, value, unit) in Values(board))
            foreach (var problem in ValueProblems(path, value, unit, e?.Source, sources))
                yield return problem;
        foreach (var (path, flag) in Flags(board))
            foreach (var problem in OriginProblems(path, flag.Source, flag.Where, flag.Derived, e?.Source, sources))
                yield return problem;

        if (e is not null)
        {
            foreach (var problem in LevelProblems("electrical.io", e.Io, e.Supply))
                yield return problem;
            foreach (var bank in e.Banks)
                foreach (var pin in bank.Pins.Where(p => board.Pin(p) is null))
                    yield return $"electrical.banks[{bank.Name}] lists pin '{pin}', which the board does not list";
        }
        foreach (var pin in board.Pins.Where(p => p.Electrical is not null))
            foreach (var problem in LevelProblems($"pins[{pin.Name}].electrical", (e?.Io ?? new()).Over(pin.Electrical), e?.Supply))
                yield return problem;
        foreach (var g in board.Power.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            yield return $"power pin '{g.Key}' appears {g.Count()} times";
        foreach (var p in board.Power.Where(p => board.Pin(p.Name) is not null))
            yield return $"power pin '{p.Name}' has the name of a signal pin; a map could not tell them apart";
    }

    private static string Known(IReadOnlyCollection<string> sources) => sources.Count == 0 ? "the file has none" : string.Join(", ", sources);

    private static IEnumerable<string> ValueProblems(string path, BoardValue v, string unit, string? fileSource, List<string> sources)
    {
        var texts = v.Texts().ToList();
        if (texts.Count == 0)
            yield return $"{path} has no number: give \"value\" (or \"min\", \"typ\", \"max\" for a range)";
        if (v.Text is not null && (v.Min ?? v.Typ ?? v.Max) is not null)
            yield return $"{path} gives both \"value\" and a range; give one of them";
        foreach (var (role, text) in texts)
            if (BoardQuantity.Parse(text) is not { } q || q.Unit != unit)
                yield return $"{path}{(role == "value" ? "" : "." + role)} is \"{text}\"; expected a number in {unit} " +
                             $"with a decimal point and an optional prefix (\"{Example(unit)}\")";
        if (v.At is not null && BoardQuantity.Parse(v.At) is not { Unit: Ampere })
            yield return $"{path}.at is \"{v.At}\"; expected the test current in A (\"-20 mA\")";
        if (v.Vcc is not null && BoardQuantity.Parse(v.Vcc) is not { Unit: Volt })
            yield return $"{path}.vcc is \"{v.Vcc}\"; expected the supply of the measurement in V (\"3.3 V\")";
        foreach (var problem in OriginProblems(path, v.Source, v.Where, v.Derived, fileSource, sources))
            yield return problem;
    }

    private static IEnumerable<string> OriginProblems(string path, string? source, string? where, string? derived, string? fileSource,
        List<string> sources)
    {
        if (derived is not null)
            yield break;
        if (where is null)
            yield return $"{path} does not say where it comes from: give \"where\" (the table, section or page of its document), " +
                         "or \"derived\" with the method when no document prints it";
        if ((source ?? fileSource) is not { } id)
            yield return $"{path} has no document: give its \"source\", or electrical.source for the whole file";
        else if (!sources.Contains(id, StringComparer.Ordinal))
            yield return $"{path} cites source '{id}', which is not among the file's sources ({Known(sources)})";
    }

    private static IEnumerable<string> LevelProblems(string path, PinElectrical io, BoardValue? supply)
    {
        static double? Si(BoardValue? v, string unit) => v?.Value is { } q && q.Unit == unit ? q.Si : null;
        double? vdd = Si(supply, Volt), vih = Si(io.Vih, Volt), vil = Si(io.Vil, Volt), voh = Si(io.Voh, Volt), vol = Si(io.Vol, Volt);
        if (vil is { } l && vih is { } h && l >= h)
            yield return $"{path}: vil {io.Vil!.Text} is not below vih {io.Vih!.Text}";
        if (vol is { } ol && voh is { } oh && ol >= oh)
            yield return $"{path}: vol {io.Vol!.Text} is not below voh {io.Voh!.Text}";
        foreach (var (name, level) in new[] { ("vih", io.Vih), ("voh", io.Voh) })
            if (Si(level, Volt) is { } x && vdd is { } s && x > s)
                yield return $"{path}: {name} {level!.Text} is above the supply {supply!.Text}";
        if (io.Absolute is { } abs && io.Recommended is { } rec)
            foreach (var (name, a, r) in new[]
                     {
                         ("maxPinVoltage", abs.MaxPinVoltage, rec.MaxPinVoltage), ("sourceCurrent", abs.SourceCurrent, rec.SourceCurrent),
                         ("sinkCurrent", abs.SinkCurrent, rec.SinkCurrent),
                     })
                if (a?.Value is { } av && r?.Value is { } rv && av.Unit == rv.Unit && rv.Si > av.Si)
                    yield return $"{path}: recommended.{name} {r.Text} is above absolute.{name} {a.Text}";
    }

    private static string Example(string unit) => unit switch { Volt => "3.3 V", Ampere => "40 mA", _ => "45 kΩ" };

    /// <summary>Every number of the file with its path and its unit.</summary>
    private static IEnumerable<(string Path, BoardValue Value, string Unit)> Values(BoardModel board)
    {
        foreach (var p in board.Power)
            foreach (var (key, v, unit) in new[]
                     {
                         ("voltage", p.Voltage, Volt), ("minVoltage", p.MinVoltage, Volt), ("maxVoltage", p.MaxVoltage, Volt),
                         ("maxCurrent", p.MaxCurrent, Ampere),
                     })
                if (v is not null)
                    yield return ($"power[{p.Name}].{key}", v, unit);
        if (board.Electrical is { } e)
        {
            if (e.Supply is not null)
                yield return ("electrical.supply", e.Supply, Volt);
            foreach (var x in PinValues("electrical.io", e.Io))
                yield return x;
            foreach (var x in LimitValues("electrical.totalCurrent", e.TotalCurrent))
                yield return x;
            foreach (var b in e.Banks)
            {
                if (b.Vccio is not null)
                    yield return ($"electrical.banks[{b.Name}].vccio", b.Vccio, Volt);
                foreach (var x in LimitValues($"electrical.banks[{b.Name}].maxCurrent", b.MaxCurrent))
                    yield return x;
            }
            if (e.Regulator is { } r)
            {
                if (r.Output is not null)
                    yield return ("electrical.regulator.output", r.Output, Volt);
                if (r.MaxCurrent is not null)
                    yield return ("electrical.regulator.maxCurrent", r.MaxCurrent, Ampere);
            }
        }
        foreach (var pin in board.Pins.Where(p => p.Electrical is not null))
            foreach (var x in PinValues($"pins[{pin.Name}].electrical", pin.Electrical!))
                yield return x;
    }

    private static IEnumerable<(string, BoardValue, string)> PinValues(string path, PinElectrical io)
    {
        foreach (var (key, v, unit) in new[]
                 {
                     ("vih", io.Vih, Volt), ("vil", io.Vil, Volt), ("voh", io.Voh, Volt), ("vol", io.Vol, Volt),
                     ("leakage", io.Leakage, Ampere), ("pullUp", io.PullUp, Ohm), ("pullDown", io.PullDown, Ohm),
                 })
            if (v is not null)
                yield return ($"{path}.{key}", v, unit);
        foreach (var (block, limits) in new[] { ("absolute", io.Absolute), ("recommended", io.Recommended) })
            if (limits is not null)
                foreach (var (key, v, unit) in new[]
                         {
                             ("maxPinVoltage", limits.MaxPinVoltage, Volt), ("minPinVoltage", limits.MinPinVoltage, Volt),
                             ("sourceCurrent", limits.SourceCurrent, Ampere), ("sinkCurrent", limits.SinkCurrent, Ampere),
                         })
                    if (v is not null)
                        yield return ($"{path}.{block}.{key}", v, unit);
    }

    private static IEnumerable<(string, BoardValue, string)> LimitValues(string path, CurrentLimit? limit)
    {
        if (limit?.Absolute is { } a)
            yield return ($"{path}.absolute", a, Ampere);
        if (limit?.Recommended is { } r)
            yield return ($"{path}.recommended", r, Ampere);
    }

    private static IEnumerable<(string Path, BoardFlag Flag)> Flags(BoardModel board)
    {
        if (board.Electrical?.Io.FiveVoltTolerant is { } f)
            yield return ("electrical.io.fiveVoltTolerant", f);
        foreach (var pin in board.Pins)
            if (pin.Electrical?.FiveVoltTolerant is { } pf)
                yield return ($"pins[{pin.Name}].electrical.fiveVoltTolerant", pf);
    }
}
