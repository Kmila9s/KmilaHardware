using System.Collections.Concurrent;
using Kmila.Hardware.Boards;

namespace Kmila.Hardware.Bridge;

/// <summary>
/// The mapped outputs of the design, sampled on the engine's loop after each tick, so every WRITE carries a state the
/// design really had (all its bits from the same tick, never half of one cycle and half of the next). Changes are
/// queued in order; when the link falls behind by more than <see cref="MaxPendingWrites"/>, the backlog is merged into
/// one WRITE with the latest levels and the merged states are counted.
/// <see cref="Sample"/> runs on the engine's loop; <see cref="Take"/> on the sender.
/// </summary>
public sealed class OutputSampler
{
    /// <summary>States waiting for the link before the backlog is merged into one write.</summary>
    public const int MaxPendingWrites = 64;

    private readonly IReadOnlyList<(PinBinding Binding, byte Pin)> _outputs;
    private readonly Func<string, string> _readBinding;
    private readonly Func<string, string> _readPort;
    private readonly string[] _watched;
    private readonly string?[] _lastWatched;
    private readonly bool[] _levels;
    private readonly ConcurrentQueue<(byte Pin, bool High)[]> _pending = new();
    private long _merged;

    /// <param name="outputs">The output bindings and their pins.</param>
    /// <param name="readBinding">A binding's current value (VisualRunCoordinator.LatestSlicedValue).</param>
    /// <param name="readPort">A whole port's current value (VisualRunCoordinator.LatestPortValue), to skip unchanged ticks.</param>
    public OutputSampler(IReadOnlyList<(PinBinding Binding, byte Pin)> outputs, Func<string, string> readBinding, Func<string, string> readPort)
    {
        _outputs = outputs;
        _readBinding = readBinding;
        _readPort = readPort;
        _watched = [.. outputs.Select(o => PinMap.SplitPort(o.Binding.Port).Name).Distinct(StringComparer.OrdinalIgnoreCase)];
        _lastWatched = new string?[_watched.Length];
        // Logical 0 at start: an active-low output starts electrically high (as the pins were configured).
        _levels = [.. outputs.Select(o => o.Binding.ActiveLow)];
    }

    /// <summary>Output states merged away because the link fell behind.</summary>
    public long Merged => Interlocked.Read(ref _merged);

    /// <summary>Reads the outputs (the engine's loop) and queues the pins that changed. True when it queued a write.</summary>
    public bool Sample()
    {
        bool changed = false;
        for (int i = 0; i < _watched.Length; i++)
        {
            string value = _readPort(_watched[i]);
            if (!string.Equals(value, _lastWatched[i], StringComparison.Ordinal))
            {
                _lastWatched[i] = value;
                changed = true;
            }
        }
        if (!changed)
            return false;
        List<(byte Pin, bool High)>? changes = null;
        for (int i = 0; i < _outputs.Count; i++)
        {
            var (b, pin) = _outputs[i];
            bool high = BridgeRunner.IsLogicHigh(_readBinding(b.Port)) ^ b.ActiveLow;
            if (_levels[i] != high)
            {
                _levels[i] = high;
                (changes ??= []).Add((pin, high));
            }
        }
        if (changes is null)
            return false;
        _pending.Enqueue([.. changes]);
        return true;
    }

    /// <summary>
    /// The next write to send (sender thread), or null. With a backlog beyond <see cref="MaxPendingWrites"/> the whole
    /// backlog comes as one write with each pin's latest level.
    /// </summary>
    public IReadOnlyList<(byte Pin, bool High)>? Take()
    {
        if (_pending.Count <= MaxPendingWrites)
            return _pending.TryDequeue(out var next) ? next : null;
        var net = new Dictionary<byte, bool>();
        int states = 0;
        while (_pending.TryDequeue(out var write))
        {
            states++;
            foreach (var (pin, high) in write)
                net[pin] = high;
        }
        Interlocked.Add(ref _merged, Math.Max(0, states - 1));
        return [.. net.Select(kv => (kv.Key, kv.Value))];
    }
}
