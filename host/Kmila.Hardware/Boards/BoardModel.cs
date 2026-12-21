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

    /// <summary>
    /// The pin named <paramref name="name"/> (case-insensitive), or the pin of the on-board part of that name (LED,
    /// BOOT: a map may name the part instead of its GPIO, D-HW29), or null.
    /// </summary>
    public BoardPin? Pin(string name) =>
        Pins.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? (Part(name) is { } part ? Pins.FirstOrDefault(p => string.Equals(p.Name, part.Pin, StringComparison.OrdinalIgnoreCase)) : null);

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
    public static BoardModel Load(string path)
    {
        BoardModel? board;
        try
        {
            board = JsonSerializer.Deserialize<BoardModel>(File.ReadAllText(path), Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path}: not a valid board file at line {ex.LineNumber + 1}: {ex.Message}", ex);
        }
        if (board is null)
            throw new InvalidDataException($"{path}: empty board file.");
        var problems = board.Check();
        if (problems.Count > 0)
            throw new InvalidDataException($"{path}: board '{board.Id}' is inconsistent:\n  - " + string.Join("\n  - ", problems));
        return board;
    }

    /// <summary>Internal consistency of the board file: unique names and numbers, parts on existing pins.</summary>
    public IReadOnlyList<string> Check()
    {
        var problems = new List<string>();
        foreach (var g in Pins.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"pin name '{g.Key}' appears {g.Count()} times");
        foreach (var g in Pins.GroupBy(p => p.Number).Where(g => g.Count() > 1))
            problems.Add($"pin number {g.Key} appears {g.Count()} times ({string.Join(", ", g.Select(p => p.Name))})");
        foreach (var p in Pins.Where(p => p.Number is < 0 or > 255))
            problems.Add($"pin '{p.Name}' has number {p.Number}; protocol v0 carries 0..255");
        foreach (var part in Onboard.Where(part => !Pins.Any(p => string.Equals(p.Name, part.Pin, StringComparison.OrdinalIgnoreCase))))
            problems.Add($"on-board {part.Kind} '{part.Name}' is on pin '{part.Pin}', which the board does not list");
        foreach (var part in Onboard.Where(part => Pins.Any(p => string.Equals(p.Name, part.Name, StringComparison.OrdinalIgnoreCase))))
            problems.Add($"on-board {part.Kind} '{part.Name}' has the name of a pin; a map could not tell them apart");
        return problems;
    }
}

/// <summary>The boards of a folder (boards/*.json, except schema.json).</summary>
public sealed class BoardCatalog
{
    private readonly Dictionary<string, BoardModel> _boards;

    private BoardCatalog(Dictionary<string, BoardModel> boards) => _boards = boards;

    public IReadOnlyCollection<BoardModel> All => _boards.Values;

    public static BoardCatalog Load(string directory)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"board catalog folder not found: {directory} (expected the repo's boards/ folder; pass --boards).");
        var boards = new Dictionary<string, BoardModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(file).Equals("schema.json", StringComparison.OrdinalIgnoreCase))
                continue;
            var board = BoardModel.Load(file);
            if (!boards.TryAdd(board.Id, board))
                throw new InvalidDataException($"{file}: board id '{board.Id}' is already used by another file of {directory}.");
        }
        return new BoardCatalog(boards);
    }

    /// <summary>The board <paramref name="id"/>; the exception lists the ids that exist.</summary>
    public BoardModel Get(string id) =>
        _boards.TryGetValue(id, out var b)
            ? b
            : throw new KeyNotFoundException($"no board '{id}' in the catalog; known: {string.Join(", ", _boards.Keys.Order(StringComparer.Ordinal))}.");
}
