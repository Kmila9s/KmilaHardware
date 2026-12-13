using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kmila.Hardware.Boards;

/// <summary>Direction of a binding, seen from the design: <c>out</c> drives a board pin, <c>in</c> reads one.</summary>
public enum BindingDirection
{
    [JsonStringEnumMemberName("out")] Out,
    [JsonStringEnumMemberName("in")] In,
}

/// <summary>Pull resistor of an input pin.</summary>
public enum Pull
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("up")] Up,
    [JsonStringEnumMemberName("down")] Down,
}

/// <summary>One binding of a map: a port (or one bit of it) of the design to a pin of the board.</summary>
public sealed record PinBinding
{
    /// <summary>The design's port, optionally one bit: <c>q[0]</c>, <c>rst</c> (the Visual Run binding syntax).</summary>
    public required string Port { get; init; }
    /// <summary>The board's pin name (boards/&lt;id&gt;.json).</summary>
    public required string Pin { get; init; }
    public required BindingDirection Dir { get; init; }
    /// <summary>The pin's electrical 0 is the logical '1' (a button to ground, an LED to VCC).</summary>
    public bool ActiveLow { get; init; }
    public Pull Pull { get; init; } = Pull.None;
}

/// <summary>A port of the design as the map validation sees it.</summary>
/// <param name="Name">Port name.</param>
/// <param name="IsInput">True for <c>in</c> ports (inout counts as both).</param>
/// <param name="IsOutput">True for <c>out</c>/<c>buffer</c> ports.</param>
/// <param name="Width">Bits of the port.</param>
/// <param name="Low">Lowest index of a vector port (0 for a scalar).</param>
/// <param name="High">Highest index of a vector port (0 for a scalar).</param>
public sealed record DesignPort(string Name, bool IsInput, bool IsOutput, int Width, int Low = 0, int High = 0)
{
    /// <summary>The indices a binding may select, as written in messages.</summary>
    public string IndexRange => Width == 1 && Low == High ? "a single bit" : $"bits {Low}…{High}";
}

/// <summary>A map file (maps/*.json): which board, and the bindings.</summary>
public sealed record PinMap
{
    public required string Board { get; init; }
    public required IReadOnlyList<PinBinding> Bindings { get; init; }

    /// <summary>The file it was read from (for messages).</summary>
    [JsonIgnore] public string Source { get; init; } = "<map>";

    public static PinMap Load(string path)
    {
        PinMap? map;
        try
        {
            map = JsonSerializer.Deserialize<PinMap>(File.ReadAllText(path), BoardModel.Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path}: not a valid map file at line {ex.LineNumber + 1}: {ex.Message}", ex);
        }
        return (map ?? throw new InvalidDataException($"{path}: empty map file.")) with { Source = path };
    }

    /// <summary>
    /// Every reason this map cannot drive <paramref name="board"/> with <paramref name="ports"/>, one line each, naming
    /// the map file, the binding, the port, the pin and why (rule 25). Empty when the map is usable.
    /// </summary>
    public IReadOnlyList<string> Validate(BoardModel board, IReadOnlyList<DesignPort> ports)
    {
        var problems = new List<string>();
        if (!string.Equals(Board, board.Id, StringComparison.OrdinalIgnoreCase))
            problems.Add($"{Source}: the map is for board '{Board}' but the session uses '{board.Id}'.");
        var usedPins = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var drivenPorts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < Bindings.Count; i++)
        {
            var b = Bindings[i];
            string at = $"{Source}: binding #{i + 1} ({b.Port} → {b.Pin})";
            var (portName, bit) = SplitPort(b.Port);
            var port = ports.FirstOrDefault(p => string.Equals(p.Name, portName, StringComparison.OrdinalIgnoreCase));
            if (port is null)
                problems.Add($"{at}: the design has no port '{portName}'; its ports are {string.Join(", ", ports.Select(p => p.Name))}.");
            else
            {
                if (bit == -1)
                    problems.Add($"{at}: '{b.Port}' does not select one bit; a pin carries one, so write {port.Name}[n] with n in {port.IndexRange}.");
                else if (bit is { } k && (k < port.Low || k > port.High || port.Width == 1))
                    problems.Add($"{at}: port '{port.Name}' has {port.IndexRange}; bit {k} does not exist.");
                if (bit is null && port.Width != 1)
                    problems.Add($"{at}: port '{port.Name}' has {port.Width} bits; a pin carries one, so name the bit ({port.Name}[{port.Low}]…{port.Name}[{port.High}]).");
                if (b.Dir == BindingDirection.Out && !port.IsOutput)
                    problems.Add($"{at}: 'out' drives a board pin from the design, but '{port.Name}' is an input of the design; use \"dir\": \"in\".");
                if (b.Dir == BindingDirection.In && !port.IsInput)
                    problems.Add($"{at}: 'in' feeds the design from a board pin, but '{port.Name}' is an output of the design; use \"dir\": \"out\".");
                if (b.Dir == BindingDirection.In && drivenPorts.TryGetValue(b.Port, out int first))
                    problems.Add($"{at}: '{b.Port}' is already fed by binding #{first}; one input bit has one source.");
                else if (b.Dir == BindingDirection.In)
                    drivenPorts[b.Port] = i + 1;
            }

            var pin = board.Pin(b.Pin);
            if (pin is null)
            {
                problems.Add($"{at}: board '{board.Id}' has no pin '{b.Pin}' (boards/{board.Id}.json).");
                continue;
            }
            if (pin.Reserved is { } why)
                problems.Add($"{at}: pin {pin.Name} is reserved on {board.Name}: {why}.");
            else if (b.Dir == BindingDirection.Out && !pin.Can(PinCapability.Out))
                problems.Add($"{at}: pin {pin.Name} of {board.Name} cannot be an output ({DescribeCaps(pin)}).");
            else if (b.Dir == BindingDirection.In && !pin.Can(PinCapability.In))
                problems.Add($"{at}: pin {pin.Name} of {board.Name} cannot be an input ({DescribeCaps(pin)}).");
            if (b.Dir == BindingDirection.In && b.Pull == Pull.Up && !pin.Can(PinCapability.PullUp))
                problems.Add($"{at}: pin {pin.Name} has no internal pull-up; use an external resistor and \"pull\": \"none\".");
            if (b.Dir == BindingDirection.In && b.Pull == Pull.Down && !pin.Can(PinCapability.PullDown))
                problems.Add($"{at}: pin {pin.Name} has no internal pull-down; use an external resistor and \"pull\": \"none\".");
            if (b.Dir == BindingDirection.Out && b.Pull != Pull.None)
                problems.Add($"{at}: \"pull\" applies to inputs only.");
            if (usedPins.TryGetValue(pin.Name, out int other))
                problems.Add($"{at}: pin {pin.Name} is already used by binding #{other}; one pin, one binding.");
            else
                usedPins[pin.Name] = i + 1;
        }
        return problems;
    }

    /// <summary>Port name and bit of a binding (<c>q[3]</c> → q, 3; <c>rst</c> → rst, null).</summary>
    public static (string Name, int? Bit) SplitPort(string binding)
    {
        int open = binding.IndexOf('[', StringComparison.Ordinal);
        if (open < 0)
            return (binding.Trim(), null);
        string name = binding[..open].Trim();
        string inside = binding[(open + 1)..].TrimEnd(']', ' ');
        return int.TryParse(inside, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int bit)
            ? (name, bit)
            : (name, -1);
    }

    private static string DescribeCaps(BoardPin pin) =>
        pin.Caps.Count == 0 ? "no capabilities listed" : "it can: " + string.Join(", ", pin.Caps).ToLowerInvariant();
}
