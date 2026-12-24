using System.Text.Json;
using System.Text.Json.Serialization;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Boards;

/// <summary>
/// Direction of a binding, seen from the design: <c>out</c> drives a board pin, <c>in</c> reads one, and <c>inout</c>
/// (an inout port on the board's FPGA, D-HW38) drives it while enabled and reads it always.
/// </summary>
public enum BindingDirection
{
    [JsonStringEnumMemberName("out")] Out,
    [JsonStringEnumMemberName("in")] In,
    [JsonStringEnumMemberName("inout")] Inout,
}

/// <summary>Pull resistor of an input pin, or of a pin the design releases (a tri-state output or an inout).</summary>
public enum Pull
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("up")] Up,
    [JsonStringEnumMemberName("down")] Down,
}

/// <summary>The pull of an input as the protocol's pin mode.</summary>
public static class PullExtensions
{
    public static PinMode ToPinMode(this Pull pull) => pull switch
    {
        Pull.Up => PinMode.InputPullUp,
        Pull.Down => PinMode.InputPullDown,
        _ => PinMode.Input,
    };
}

/// <summary>One binding of a map: a port (or one bit of it) of the design to a pin of the board.</summary>
public sealed record PinBinding
{
    /// <summary>The design's port, optionally one bit: <c>q[0]</c>, <c>rst</c> (the Visual Run binding syntax).</summary>
    public required string Port { get; init; }
    /// <summary>The board's pin name (boards/&lt;id&gt;.json).</summary>
    public required string Pin { get; init; }
    public required BindingDirection Dir { get; init; }
    /// <summary>
    /// The pin's electrical 0 is the logical '1' (a button to ground, an LED to VCC). On an on-board part (LED, BOOT),
    /// the part's own polarity already applies (<see cref="PinMap.ForBoard"/>): '1' is the LED lit or the button
    /// pressed, and this inverts it.
    /// </summary>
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
    /// <summary>
    /// The port can release its pins ('Z'): a tri-state output or an inout of the board's FPGA (D-HW38), as the .kbit
    /// has it (an inout also as the netlist has it). The bridge's ports never have it.
    /// </summary>
    public bool HasEnable { get; init; }

    /// <summary>An inout of the board's FPGA: its pins go both ways, so a map binds them with <c>"dir": "inout"</c>.</summary>
    public bool IsFpgaInout => HasEnable && IsInput && IsOutput;

    /// <summary>The indices a binding may select, as written in messages.</summary>
    public string IndexRange => Width == 1 && Low == High ? "a single bit" : $"bits {Low}…{High}";
}

/// <summary>Where the board clock comes from (map <c>clock.source</c>).</summary>
public enum ClockKind
{
    /// <summary>The board's hardware timer at <see cref="MapClock.Hz"/>.</summary>
    [JsonStringEnumMemberName("timer")] Timer,
    /// <summary>Edges on <see cref="MapClock.Pin"/>: an oscillator, or a button to go cycle by cycle.</summary>
    [JsonStringEnumMemberName("pin")] Pin,
}

/// <summary>Which edge of a clock pin counts as a cycle.</summary>
public enum ClockEdge
{
    [JsonStringEnumMemberName("rising")] Rising,
    [JsonStringEnumMemberName("falling")] Falling,
}

/// <summary>
/// The board clock of a map (<c>"clock": {…}</c>): the board issues the design's cycles and Kmila runs one per cycle
/// (decision D-HW12). The design is simulated as written: <see cref="DesignHz"/> only says how much slower than its
/// original board it runs here.
/// </summary>
public sealed record MapClock
{
    /// <summary>The board clock's frequency when nobody chooses one: Visual mode's normal speed (D-HW13).</summary>
    public const double DefaultHz = 4;
    /// <summary>How far behind the board the host may fall before the board waits (timer) or loses edges (pin).</summary>
    public const double DefaultMaxLagMs = 100;

    /// <summary>The design's clock input (one bit).</summary>
    public required string Port { get; init; }
    public ClockKind Source { get; init; } = ClockKind.Timer;
    /// <summary>Timer: its frequency (default <see cref="DefaultHz"/>). Pin: the expected frequency, which sizes the window.</summary>
    public double? Hz { get; init; }
    /// <summary>Pin source: the board pin.</summary>
    public string? Pin { get; init; }
    public ClockEdge Edge { get; init; } = ClockEdge.Rising;
    public Pull Pull { get; init; } = Pull.None;
    /// <summary>Pin source: how long a level must hold to count (a button bounces; an oscillator needs 0).</summary>
    public double DebounceMs { get; init; }
    public double MaxLagMs { get; init; } = DefaultMaxLagMs;
    /// <summary>An output pin that copies the clock (an LED to see it, or a probe).</summary>
    public string? EchoPin { get; init; }
    /// <summary>The frequency the design was written for (its original board), for the honest scale in the summary.</summary>
    public double? DesignHz { get; init; }

    /// <summary>The timer's frequency, or the pin's expected one (null when a pin source gives none).</summary>
    [JsonIgnore] public double? EffectiveHz => Source == ClockKind.Timer ? Hz ?? DefaultHz : Hz;

    /// <summary>Cycles the board may run ahead of the host: max(1, f × maxLag); 1 for a pin without an expected frequency.</summary>
    [JsonIgnore] public uint Window => EffectiveHz is { } f && f > 0 && MaxLagMs > 0
        ? (uint)Math.Clamp(Math.Ceiling(f * MaxLagMs / 1000.0), 1, uint.MaxValue)
        : 1;
}

/// <summary>
/// A 7-segment display of a map (<c>"displays": [{…}]</c>). <see cref="Type"/>, <see cref="Config"/> and
/// <see cref="Bindings"/> are those of Visual mode's widgets (<c>seven-seg</c>, <c>seven-seg-bank</c> in a .kviz file),
/// so a component can be copied as is; the rest says where the physical display is wired.
/// </summary>
public sealed record MapDisplay
{
    /// <summary>The widgets' segment pin names, a…g (bit 0 = a on the board).</summary>
    public static readonly IReadOnlyList<string> SegmentNames = ["a", "b", "c", "d", "e", "f", "g"];

    public required string Type { get; init; }
    public DisplayWidgetConfig Config { get; init; } = new();
    /// <summary>Widget pin (a…g, dp, an0…, seg, sel, value, d0_a…) → the design's port or bits.</summary>
    public IReadOnlyDictionary<string, string> Bindings { get; init; } = new Dictionary<string, string>();
    /// <summary>Board pins of segments a…g, and optionally dp (7 or 8 names).</summary>
    public IReadOnlyList<string> SegmentPins { get; init; } = [];
    /// <summary>Board pin of each digit's common, digit 0 first (none for a single digit with its common tied).</summary>
    public IReadOnlyList<string> DigitPins { get; init; } = [];
    /// <summary>The physical display lights a segment with a low pin; default: as the design's <c>polarity</c>.</summary>
    public bool? SegmentsActiveLow { get; init; }
    /// <summary>The physical display selects a digit with a low pin; default: as the design's <c>selectActiveLow</c>.</summary>
    public bool? DigitsActiveLow { get; init; }
    /// <summary>Full scans per second of the board.</summary>
    public int RefreshHz { get; init; } = 100;
    /// <summary>Debug variant: the board reads its pads back and reports the scan (DISPLAY_TRACE).</summary>
    public bool Trace { get; init; }

    [JsonIgnore] public bool IsBank => string.Equals(Type, "seven-seg-bank", StringComparison.Ordinal);
    [JsonIgnore] public int Digits => IsBank ? Config.Digits : 1;
    [JsonIgnore] public bool IsMux => IsBank && Config.Mode == "mux";
    [JsonIgnore] public bool DesignSegmentsActiveLow => Config.Polarity == "anode";
}

/// <summary>The widget's <c>config</c> keys that matter to a board (same names and defaults as Visual mode's).</summary>
public sealed record DisplayWidgetConfig
{
    public int Digits { get; init; } = 4;
    /// <summary>raw | hex | dec | mux.</summary>
    public string Mode { get; init; } = "raw";
    /// <summary>mux only: packed (seg + sel) | explicit (a…g + an0…).</summary>
    public string Wiring { get; init; } = "packed";
    /// <summary>cathode: a segment is lit by '1'; anode: by '0' (raw and mux).</summary>
    public string Polarity { get; init; } = "cathode";
    /// <summary>mux only: a digit is selected by '0'.</summary>
    public bool SelectActiveLow { get; init; } = true;
    /// <summary>mux only: a digit keeps what it last showed while the design selects the others.</summary>
    public bool Persistence { get; init; } = true;
}

/// <summary>A board block of the design (HW-E6): its instance and its type in <see cref="Fpga.HardBlocks"/>.</summary>
public sealed record DesignBlock(string Name, string Type)
{
    /// <summary>The board blocks among a design's instances (label, unit): those whose unit is a block type.</summary>
    public static IReadOnlyList<DesignBlock> Among(IEnumerable<(string Label, string Unit)> instances) =>
        [.. instances.Where(i => Fpga.HardBlocks.Find(i.Unit) is not null).Select(i => new DesignBlock(i.Label, i.Unit))];
}

/// <summary>A map file (maps/*.json): which board, and the bindings.</summary>
public sealed record PinMap
{
    public required string Board { get; init; }
    public required IReadOnlyList<PinBinding> Bindings { get; init; }
    /// <summary>The board clock (D-HW12); null when the map does not choose one (kmila-board decides, D-HW13).</summary>
    public MapClock? Clock { get; init; }
    /// <summary>7-segment displays the board scans itself (docs/PROTOCOLO.md, «Displays»).</summary>
    public IReadOnlyList<MapDisplay> Displays { get; init; } = [];
    /// <summary>
    /// The pins of the design's board blocks, by instance and role (<c>"blocks": {"u_pwm": {"out": "LED"}}</c>; HW-E6,
    /// docs/BLOQUES.md). Only the board's FPGA runs blocks; the bridge has none. Instances and roles ignore case, as in
    /// VHDL.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Blocks
    {
        get;
        init => field = IgnoreCase(value, "blocks", inner => (IReadOnlyDictionary<string, string>)IgnoreCase(inner, "a block's pins", v => v));
    } = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

    // A copy whose keys ignore case; two keys that differ only in case are one name written twice.
    private static Dictionary<string, TOut> IgnoreCase<TIn, TOut>(IReadOnlyDictionary<string, TIn> given, string what, Func<TIn, TOut> copy)
    {
        var result = new Dictionary<string, TOut>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in given)
            if (!result.TryAdd(key, copy(value)))
                throw new InvalidDataException(
                    $"{what}: '{result.Keys.First(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))}' and '{key}' are the same name " +
                    "(case is ignored, as in VHDL): keep one.");
        return result;
    }

    /// <summary>The file it was read from (for messages).</summary>
    [JsonIgnore] public string Source { get; init; } = "<map>";

    /// <summary>The design's clock port when the board's timer drives it (no pin feeds it); null otherwise.</summary>
    [JsonIgnore] public string? TimerClockPort => Clock is { Source: ClockKind.Timer } c ? SplitPort(c.Port).Name : null;

    public static PinMap Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>The map in <paramref name="text"/> (read from <paramref name="source"/>, which messages name).</summary>
    public static PinMap Parse(string text, string source)
    {
        PinMap? map;
        try
        {
            map = JsonSerializer.Deserialize<PinMap>(text, BoardModel.Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{source}: not a valid map file at line {ex.LineNumber + 1}: {ex.Message}", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{source}: {ex.Message}", ex);
        }
        return (map ?? throw new InvalidDataException($"{source}: empty map file.")) with { Source = source };
    }

    /// <summary>
    /// Every reason this map cannot drive <paramref name="board"/> with <paramref name="ports"/>, one line each, naming
    /// the map file, the binding, the port, the pin and why (rule 25); a board with no bridge firmware is one of them
    /// (<see cref="BoardModel.WhyNoBridge"/>). Empty when the map is usable.
    /// </summary>
    public IReadOnlyList<string> Validate(BoardModel board, IReadOnlyList<DesignPort> ports, IReadOnlyList<DesignBlock>? blocks = null) =>
        new PinMapValidator(this, board, ports, blocks ?? []).Problems();

    /// <summary>
    /// The map as it acts on <paramref name="board"/>: a binding that names an on-board part (LED, BOOT) takes the
    /// part's polarity too, so its '1' is the LED lit or the button pressed. The pin names stay as written (the board
    /// resolves them, <see cref="BoardModel.Pin"/>), so messages keep the map's words.
    /// </summary>
    public PinMap ForBoard(BoardModel board) => this with
    {
        Bindings = [.. Bindings.Select(b => board.Part(b.Pin) is { } part ? b with { ActiveLow = b.ActiveLow ^ part.ActiveLow } : b)],
    };

    /// <summary>The 0-based index of the input binding that feeds design port <paramref name="port"/>, or -1.</summary>
    public int InputBindingFor(string port)
    {
        for (int i = 0; i < Bindings.Count; i++)
            if (Bindings[i].Dir == BindingDirection.In && string.Equals(SplitPort(Bindings[i].Port).Name, port, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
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
}
