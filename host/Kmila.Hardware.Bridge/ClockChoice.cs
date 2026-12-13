using System.Globalization;
using Interpreter.Ir;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Protocol;
using Kmila.Shared.Services;

namespace Kmila.Hardware.Bridge;

/// <summary>
/// Which clock a run uses (decisions D-HW12 and D-HW13). In order:
/// <list type="number">
/// <item><c>--clock pc | timer:HZ | pin:NAME[:falling][:up|:down][:MSms]</c>, which takes the rest (port, echo,
/// designHz, maxLagMs) from the map's clock;</item>
/// <item>the map's <c>clock</c> section;</item>
/// <item>with neither, the board's timer at <see cref="MapClock.DefaultHz"/> on the design's clock port (the one
/// <see cref="ClockPortPolicy.Suggest"/> finds, as Visual mode's auto-clock), when the board has a timer clock and no
/// binding feeds that port; otherwise the PC clock, saying why.</item>
/// </list>
/// Null is the PC clock. Each choice the person did not write is told through <c>note</c>.
/// </summary>
public static class ClockChoice
{
    public static MapClock? Resolve(string? option, PinMap map, LoadedDesign design, BoardHello hello, Action<string> note)
    {
        if (option is not null)
            return FromOption(option.Trim(), map, design);
        if (map.Clock is { } declared)
            return declared;

        if (SuggestedPort(design) is not { } portName)
            return null;
        int fed = map.InputBindingFor(portName);
        if (fed >= 0)
        {
            note($"clock: '{portName}' is fed by binding #{fed + 1} of {map.Source}; the board does not generate it.");
            return null;
        }
        if (!hello.Capabilities.Has(BoardFeatures.ClockTimer))
        {
            note($"clock: the PC drives '{portName}' (Visual mode's auto-clock): the board's firmware {hello.Firmware} has no " +
                 "board clock. Flash this KmilaHardware version's firmware (firmware/, `pio run -e esp32dev_debug -t upload`) " +
                 "so the board sets the pace.");
            return null;
        }
        note($"clock: the board generates '{portName}' at {MapClock.DefaultHz:0.###} Hz (Visual mode's normal speed). " +
             "Change it with --clock timer:HZ, or --clock pc for the PC's clock.");
        return new MapClock { Port = portName, Source = ClockKind.Timer, Hz = MapClock.DefaultHz };
    }

    /// <summary>The input port Kmila recognizes as the design's clock (<see cref="ClockPortPolicy.Suggest"/>), or null.</summary>
    public static string? SuggestedPort(LoadedDesign design) =>
        ClockPortPolicy.Suggest(design.Ir) is { PortMode: IrPortMode.In or IrPortMode.InOut } port ? port.Name : null;

    private static MapClock? FromOption(string option, PinMap map, LoadedDesign design)
    {
        if (option == "pc")
            return null;
        string[] parts = option.Split(':');
        string port = map.Clock?.Port
            ?? SuggestedPort(design)
            ?? throw new BridgeException(
                $"--clock {option}: design '{design.Top}' has no clock port Kmila recognizes (clk, clock, sys_clk…) and the map " +
                $"{map.Source} has no \"clock\" section naming one. Add \"clock\": {{ \"port\": \"…\" }} to the map.");
        var basis = map.Clock ?? new MapClock { Port = port };
        switch (parts[0])
        {
            case "timer" when parts.Length == 2:
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hz) || !(hz > 0) || !double.IsFinite(hz))
                    throw new BridgeException($"--clock {option}: '{parts[1]}' is not a frequency in Hz above 0 (e.g. timer:50 or timer:0.5).");
                return basis with { Port = port, Source = ClockKind.Timer, Hz = hz, Pin = null };
            case "pin" when parts.Length >= 2:
                var clock = basis with { Port = port, Source = ClockKind.Pin, Pin = parts[1], Hz = basis.Source == ClockKind.Pin ? basis.Hz : null };
                foreach (string token in parts.Skip(2))
                {
                    clock = token switch
                    {
                        "falling" => clock with { Edge = ClockEdge.Falling },
                        "rising" => clock with { Edge = ClockEdge.Rising },
                        "up" => clock with { Pull = Pull.Up },
                        "down" => clock with { Pull = Pull.Down },
                        _ when token.EndsWith("ms", StringComparison.Ordinal) &&
                               double.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) && ms >= 0
                            => clock with { DebounceMs = ms },
                        _ => throw new BridgeException(
                            $"--clock {option}: '{token}' is not falling, rising, up, down or a debounce such as 20ms."),
                    };
                }
                return clock;
            default:
                throw new BridgeException(
                    $"--clock {option}: write pc, timer:HZ (the board's timer, e.g. timer:50) or pin:NAME[:falling][:up|:down][:20ms] " +
                    "(edges on a board pin, e.g. pin:GPIO0:falling:up:20ms for the BOOT button).");
        }
    }
}
