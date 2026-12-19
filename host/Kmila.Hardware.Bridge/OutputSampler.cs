using System.Collections.Concurrent;
using Kmila.Hardware.Boards;

namespace Kmila.Hardware.Bridge;

/// <summary>
/// The mapped outputs of the design, sampled on the engine's loop after each tick, so every WRITE carries a state the
/// design really had (all its bits from the same tick, never half of one cycle and half of the next). Changes are
/// queued in order; when the link falls behind by more than the sampler's limit (<see cref="MaxPendingWrites"/> by
/// default), the backlog is merged into one WRITE with the latest levels and the merged states are counted.
/// <see cref="Sample"/> runs on the engine's loop; <see cref="Take"/> on the sender.
/// </summary>
public sealed class OutputSampler
{
    /// <summary>
    /// States waiting for the link before the backlog is merged into one write, when nothing bounds the engine's lead
    /// (the PC's clock): the LEDs stay close to the simulation instead of replaying a long backlog.
    /// </summary>
    public const int MaxPendingWrites = 64;

    private readonly IReadOnlyList<(PinBinding Binding, byte Pin)> _outputs;
    private readonly Func<string, string> _readBinding;
    private readonly PortWatch _watch;
    private readonly bool[] _levels;
    private readonly int _maxPending;
    private readonly ConcurrentQueue<(byte Pin, bool High)[]> _pending = new();
    private int _pendingCount; // ConcurrentQueue.Count walks its segments under a lock
    private long _merged;

    /// <param name="outputs">The output bindings and their pins.</param>
    /// <param name="readBinding">A binding's current value (VisualRunCoordinator.LatestSlicedValue).</param>
    /// <param name="readPort">A whole port's current value (VisualRunCoordinator.LatestPortValue), to skip unchanged ticks.</param>
    /// <param name="maxPending">States kept one by one before merging (<see cref="ForBoardClock"/> with a board clock).</param>
    public OutputSampler(IReadOnlyList<(PinBinding Binding, byte Pin)> outputs, Func<string, string> readBinding, Func<string, string> readPort,
        int maxPending = MaxPendingWrites)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPending, 1);
        _maxPending = maxPending;
        _outputs = outputs;
        _readBinding = readBinding;
        _watch = new PortWatch(outputs.Select(o => o.Binding.Port), readPort);
        // Logical 0 at start: an active-low output starts electrically high (as the pins were configured).
        _levels = [.. outputs.Select(o => o.Binding.ActiveLow)];
    }

    /// <summary>
    /// The limit with a board clock of <paramref name="window"/> cycles: the board never runs more than a window ahead,
    /// so the engine's catch-up after a late link (a Wi-Fi latency spike) brings at most a window of states at once; they
    /// all reach the board, in order. Twice the window: only a link slower than the clock for good merges.
    /// </summary>
    public static int ForBoardClock(uint window) => (int)Math.Clamp(2L * window, MaxPendingWrites, int.MaxValue);

    /// <summary>Output states merged away because the link fell behind.</summary>
    public long Merged => Interlocked.Read(ref _merged);

    /// <summary>Reads the outputs (the engine's loop) and queues the pins that changed. True when it queued a write.</summary>
    public bool Sample()
    {
        if (!_watch.Changed())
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
        Interlocked.Increment(ref _pendingCount);
        return true;
    }

    /// <summary>
    /// The next write to send (sender thread), or null. With a backlog beyond the sampler's limit the whole
    /// backlog comes as one write with each pin's latest level.
    /// </summary>
    public IReadOnlyList<(byte Pin, bool High)>? Take()
    {
        if (Volatile.Read(ref _pendingCount) <= _maxPending)
        {
            if (!_pending.TryDequeue(out var next))
                return null;
            Interlocked.Decrement(ref _pendingCount);
            return next;
        }
        var net = new Dictionary<byte, bool>();
        int states = 0;
        while (_pending.TryDequeue(out var write))
        {
            Interlocked.Decrement(ref _pendingCount);
            states++;
            foreach (var (pin, high) in write)
                net[pin] = high;
        }
        Interlocked.Add(ref _merged, Math.Max(0, states - 1));
        return [.. net.Select(kv => (kv.Key, kv.Value))];
    }
}
