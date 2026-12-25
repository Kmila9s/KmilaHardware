using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kmila.Hardware.Boards;

/// <summary>What a pin can do (boards/schema.json, <c>caps</c>).</summary>
public enum PinCapability
{
    [JsonStringEnumMemberName("in")] In,
    [JsonStringEnumMemberName("out")] Out,
    [JsonStringEnumMemberName("pullup")] PullUp,
    [JsonStringEnumMemberName("pulldown")] PullDown,
    [JsonStringEnumMemberName("adc")] Adc,
    [JsonStringEnumMemberName("pwm")] Pwm,
}

/// <summary>One pin of a board.</summary>
public sealed record BoardPin
{
    /// <summary>The name printed on the board or its pinout (GPIO2, D13, GP25…), as maps refer to it.</summary>
    public required string Name { get; init; }
    /// <summary>The number the firmware uses (the Arduino/SDK pin number).</summary>
    public required int Number { get; init; }
    public IReadOnlyList<PinCapability> Caps { get; init; } = [];
    /// <summary>Why the pin must never be driven (flash, USB serial…); null when usable.</summary>
    public string? Reserved { get; init; }
    /// <summary>A caution that does not forbid the pin (a boot strapping pin, a pin with an on-board part).</summary>
    public string? Note { get; init; }
    /// <summary>What this pin changes from the board's <see cref="BoardElectrical.Io"/>; null when nothing.</summary>
    public PinElectrical? Electrical { get; init; }

    public bool Can(PinCapability cap) => Reserved is null && Caps.Contains(cap);
}

/// <summary>A part mounted on the board (an LED, the BOOT button), with its polarity.</summary>
public sealed record OnboardPart
{
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public required string Pin { get; init; }
    public bool ActiveLow { get; init; }
    public string? Note { get; init; }
}

/// <summary>A board of the catalog (boards/schema.json).</summary>
public sealed record BoardModel
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Mcu { get; init; }
    /// <summary>Logic level in volts (3.3 or 5).</summary>
    public required double Voltage { get; init; }
    /// <summary>True once checked against a real board; the note says with what and when.</summary>
    public bool Verified { get; init; }
    public string? VerifiedNote { get; init; }
    public required IReadOnlyList<BoardPin> Pins { get; init; }
    public IReadOnlyList<OnboardPart> Onboard { get; init; } = [];
    /// <summary>Its bridge firmware; null for a board that is in the catalog only (its pins and electrical data).</summary>
    public BoardFirmware? Firmware { get; init; }
    /// <summary>The documents its numbers come from.</summary>
    public IReadOnlyList<BoardSource> Sources { get; init; } = [];
    /// <summary>The power pins of its header (3V3, 5V, VIN, GND, VCC).</summary>
    public IReadOnlyList<PowerPin> Power { get; init; } = [];
    /// <summary>Its electrical data; null when the file has none.</summary>
    public BoardElectrical? Electrical { get; init; }

    /// <summary>True when Kmila has a bridge firmware for it, so it can connect to the board and drive its pins.</summary>
    public bool HasBridge => Firmware?.Platformio is not null;

    /// <summary>Why Kmila cannot connect to this board, or null when it can (<see cref="HasBridge"/>).</summary>
    public string? WhyNoBridge => HasBridge ? null :
        $"'{Id}' ({Name}) is in the catalog for its pins and electrical data; it has no bridge firmware, so Kmila cannot " +
        "connect to it or drive its pins: map the design to a board with one (kmila-board boards says which have one)";

    /// <summary>
    /// The electrical data of the pin named <paramref name="pinName"/>: the board's, with what the pin changes; null when
    /// the file has no electrical data. The one rule of inheritance (<see cref="PinElectrical.Over"/>).
    /// </summary>
    public PinElectrical? ElectricalOf(string pinName)
    {
        var pin = PinNamed(pinName) ?? throw new KeyNotFoundException(
            $"board '{Id}' has no pin '{pinName}'; its pins: {string.Join(", ", Pins.Select(p => p.Name))}.");
        return Electrical?.Io.Over(pin.Electrical);
    }

    /// <summary>The document <paramref name="origin"/> comes from (its own source, else the file's), or null when derived or not listed.</summary>
    public BoardSource? SourceOf(IBoardOrigin origin) =>
        origin.Derived is not null ? null : Sources.FirstOrDefault(s => s.Id == SourceIdOf(origin, Electrical));

    // The one rule of the origin: a value's own source, else the file's (KmilaCircuits' docs/CATALOG.md).
    internal static string? SourceIdOf(IBoardOrigin origin, BoardElectrical? electrical) => origin.Source ?? electrical?.Source;

    /// <summary>
    /// The pin named <paramref name="name"/> (case-insensitive), or the pin of the on-board part of that name (LED,
    /// BOOT: a map may name the part instead of its GPIO, D-HW29), or null.
    /// </summary>
    public BoardPin? Pin(string name) => PinNamed(name) ?? (Part(name) is { } part ? PinNamed(part.Pin) : null);

    // The pin of that very name (case-insensitive), not a part's.
    private BoardPin? PinNamed(string name) => Pins.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The on-board part named <paramref name="name"/> (case-insensitive), or null.</summary>
    public OnboardPart? Part(string name) =>
        Onboard.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The pin with firmware number <paramref name="number"/>, or null.</summary>
    public BoardPin? PinByNumber(int number) => Pins.FirstOrDefault(p => p.Number == number);

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Reads a board file; the exception names the file and what is wrong.</summary>
    public static BoardModel Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>
    /// Reads a board from its JSON text (where there is no disk: the App in Wasm, <see cref="BoardCatalog.BuiltIn"/>);
    /// the exception names <paramref name="origin"/> (the file, or where the text came from) and what is wrong.
    /// </summary>
    public static BoardModel Parse(string json, string origin)
    {
        BoardModel? board;
        try
        {
            board = JsonSerializer.Deserialize<BoardModel>(json, Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{origin}: not a valid board file at line {ex.LineNumber + 1}: {ex.Message}", ex);
        }
        if (board is null)
            throw new InvalidDataException($"{origin}: empty board file.");
        var problems = board.Check();
        if (problems.Count > 0)
            throw new InvalidDataException($"{origin}: board '{board.Id}' is inconsistent:\n  - " + string.Join("\n  - ", problems));
        return board;
    }

    /// <summary>Internal consistency of the board file: unique names and numbers, parts on existing pins, and every electrical number with its unit and origin.</summary>
    public IReadOnlyList<string> Check()
    {
        var problems = new List<string>();
        foreach (var g in Pins.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"pin name '{g.Key}' appears {g.Count()} times");
        foreach (var g in Pins.GroupBy(p => p.Number).Where(g => g.Count() > 1))
            problems.Add($"pin number {g.Key} appears {g.Count()} times ({string.Join(", ", g.Select(p => p.Name))})");
        foreach (var p in Pins.Where(p => p.Number is < 0 or > 255))
            problems.Add($"pin '{p.Name}' has number {p.Number}; protocol v0 carries 0..255");
        foreach (var part in Onboard.Where(part => PinNamed(part.Pin) is null))
            problems.Add($"on-board {part.Kind} '{part.Name}' is on pin '{part.Pin}', which the board does not list");
        foreach (var part in Onboard.Where(part => PinNamed(part.Name) is not null))
            problems.Add($"on-board {part.Kind} '{part.Name}' has the name of a pin; a map could not tell them apart");
        foreach (var g in Power.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"power pin '{g.Key}' appears {g.Count()} times");
        foreach (var p in Power.Where(p => PinNamed(p.Name) is not null))
            problems.Add($"power pin '{p.Name}' has the name of a signal pin; a map could not tell them apart");
        foreach (var bank in Electrical?.Banks ?? [])
            foreach (var pin in bank.Pins.Where(p => PinNamed(p) is null))
                problems.Add($"electrical.banks[{bank.Name}] lists pin '{pin}', which the board does not list");
        problems.AddRange(BoardElectricalCheck.Problems(this));
        return problems;
    }
}

/// <summary>The boards of a folder (boards/*.json, except schema.json), of texts, or built in (<see cref="BuiltIn"/>).</summary>
public sealed class BoardCatalog
{
    private const string Schema = "schema.json";
    private const string ResourceFolder = "boards/";   // the LogicalName of each board file built in (Kmila.Hardware.Boards.csproj)

    private static readonly Lazy<BoardCatalog> BuiltInCatalog = new(ReadBuiltIn);

    private readonly Dictionary<string, BoardModel> _boards;

    private BoardCatalog(Dictionary<string, BoardModel> boards) => _boards = boards;

    public IReadOnlyCollection<BoardModel> All => _boards.Values;

    /// <summary>
    /// The repo's boards/*.json as this assembly was built with them: the catalog where there is no boards/ folder (the
    /// App in Wasm, KmilaCircuits). Editing a board file asks to build again; <see cref="Load"/> reads the folder as it is.
    /// </summary>
    public static BoardCatalog BuiltIn => BuiltInCatalog.Value;

    public static BoardCatalog Load(string directory)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"board catalog folder not found: {directory} (expected the repo's boards/ folder; pass --boards).");
        var files = Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)
            .Where(file => !Path.GetFileName(file).Equals(Schema, StringComparison.OrdinalIgnoreCase));
        return Of(files.Select(file => (file, File.ReadAllText(file))), directory);
    }

    /// <summary>
    /// The catalog of these board texts, each with its origin (a file, a resource); <paramref name="where"/> names them
    /// all in the message of an id used twice.
    /// </summary>
    public static BoardCatalog Of(IEnumerable<(string Origin, string Json)> files, string where)
    {
        var boards = new Dictionary<string, BoardModel>(StringComparer.OrdinalIgnoreCase);
        var origins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (origin, json) in files)
        {
            var board = BoardModel.Parse(json, origin);
            if (!boards.TryAdd(board.Id, board))
                throw new InvalidDataException($"{origin}: board id '{board.Id}' is already used by another file of {where} ({origins[board.Id]}).");
            origins[board.Id] = origin;
        }
        return new BoardCatalog(boards);
    }

    private static BoardCatalog ReadBuiltIn()
    {
        var assembly = typeof(BoardCatalog).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourceFolder, StringComparison.Ordinal) && !n.EndsWith(Schema, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
            throw new InvalidOperationException(
                $"{assembly.GetName().Name} was built without the board files (boards/*.json next to host/): build it from a full " +
                "KmilaHardware tree, or read a folder with BoardCatalog.Load.");
        return Of(names.Select(n => ($"{n} (built into {assembly.GetName().Name})", Read(assembly, n))), $"the catalog built into {assembly.GetName().Name}");
    }

    private static string Read(Assembly assembly, string name)
    {
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    /// <summary>The board <paramref name="id"/>; the exception lists the ids that exist.</summary>
    public BoardModel Get(string id) =>
        _boards.TryGetValue(id, out var b)
            ? b
            : throw new KeyNotFoundException($"no board '{id}' in the catalog; known: {string.Join(", ", _boards.Keys.Order(StringComparer.Ordinal))}.");
}
