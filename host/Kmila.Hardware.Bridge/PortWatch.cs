using Kmila.Hardware.Boards;

namespace Kmila.Hardware.Bridge;

/// <summary>
/// The design ports a sampler reads, remembered between ticks so it can skip a tick in which none of them changed.
/// Used on the engine's loop only.
/// </summary>
public sealed class PortWatch
{
    private readonly Func<string, string> _readPort;
    private readonly string[] _ports;
    private readonly string?[] _last;

    /// <param name="bindings">The bindings read (<c>count[3]</c>, <c>seg</c>); each whole port is watched once.</param>
    /// <param name="readPort">A whole port's current value (VisualRunCoordinator.LatestPortValue).</param>
    public PortWatch(IEnumerable<string> bindings, Func<string, string> readPort)
    {
        _readPort = readPort;
        _ports = [.. bindings.Select(b => PinMap.SplitPort(b).Name).Distinct(StringComparer.OrdinalIgnoreCase)];
        _last = new string?[_ports.Length];
    }

    /// <summary>True when any watched port has a different value than at the last call.</summary>
    public bool Changed()
    {
        bool changed = false;
        for (int i = 0; i < _ports.Length; i++)
        {
            string value = _readPort(_ports[i]);
            if (!string.Equals(value, _last[i], StringComparison.Ordinal))
            {
                _last[i] = value;
                changed = true;
            }
        }
        return changed;
    }
}
