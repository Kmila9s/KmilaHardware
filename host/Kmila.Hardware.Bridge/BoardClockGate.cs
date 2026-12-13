using System.Collections.Concurrent;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Bridge;

/// <summary>
/// The board clock seen from the engine's loop (decision D-HW12): the board decides <em>when</em> each cycle happens
/// and the engine decides <em>what</em> happens in it, so the outputs per cycle are those of the PC clock.
/// <para>
/// The engine keeps running between the board's cycles (inputs that act without the clock, an asynchronous reset or
/// combinational logic, react at once, as on a real FPGA). The gate drives the design's clock port itself: a rising
/// edge only when the board announced a cycle the host has not applied, with the auto-clock's spacing of
/// <see cref="HalfPeriodTicks"/> ticks per half period, so when the board is ahead the simulated timeline is exactly the
/// one Visual mode's own clock gives. Simulated time between cycles is not fixed: a design that uses <c>after</c> or
/// <c>wait for</c> notices; a synchronous design does not.
/// </para>
/// <para>
/// Inputs are stamped with the cycles the board had issued when it saw them: an input stamped c is applied after the
/// host applied cycle c and strictly before cycle c + 1, whatever the host's speed (the board sends it before the clock
/// announcement of cycle c + 1, and the gate reads the announcements before the inputs).
/// </para>
/// Thread use: <see cref="Announce"/> and <see cref="Enqueue"/> from the session's reader; <see cref="OnFrame"/> from
/// the engine's loop only. It never throws: the engine would report any exception as the design's runtime error.
/// </summary>
public sealed class BoardClockGate
{
    /// <summary>Engine ticks per half period: the auto-clock's (VisualRunCoordinator, CLOCK_HALF_PERIOD_TICKS).</summary>
    public const int HalfPeriodTicks = 8;

    /// <summary>The engine's delay per tick while the board has issued nothing new (it keeps reacting to inputs).</summary>
    public const int IdleTickDelayMs = 1;

    private readonly Action<string, string> _writeInput;
    private readonly ConcurrentQueue<(uint Cycle, string Port, string Value)> _inputs = new();
    private readonly Lock _reports = new();
    private long _issued;
    private uint _applied;
    private bool _high;
    private ulong _lastEdge;
    private ClockReport? _first;
    private ClockReport? _last;
    private long _inputsApplied;

    /// <param name="port">The design's clock input.</param>
    /// <param name="writeInput">Writes a port (VisualRunCoordinator.WriteInput): it reaches the design on the next tick.</param>
    public BoardClockGate(string port, Action<string, string> writeInput)
    {
        Port = port;
        _writeInput = writeInput;
    }

    /// <summary>The design's clock input.</summary>
    public string Port { get; }

    /// <summary>Cycles the board announced.</summary>
    public uint Issued => (uint)Interlocked.Read(ref _issued);

    /// <summary>Cycles the engine applied (rising edges written to the clock port).</summary>
    public uint Applied => Volatile.Read(ref _applied);

    /// <summary>Inputs applied through the gate.</summary>
    public long InputsApplied => Interlocked.Read(ref _inputsApplied);

    /// <summary>The first and the latest announcement of the board (null until it sends one).</summary>
    public (ClockReport? First, ClockReport? Last) Reports
    {
        get
        {
            lock (_reports)
                return (_first, _last);
        }
    }

    /// <summary>Called on the engine's loop each time a cycle is applied, with the new count; it must not throw.</summary>
    public Action<uint>? AppliedChanged { get; init; }

    /// <summary>The board's CLOCK (reader thread). Counts never go back: an older report changes nothing.</summary>
    public void Announce(ClockReport report)
    {
        lock (_reports)
        {
            _first ??= report;
            _last = report;
        }
        long issued = report.Issued;
        long seen;
        while (issued > (seen = Interlocked.Read(ref _issued)) &&
               Interlocked.CompareExchange(ref _issued, issued, seen) != seen)
        {
        }
    }

    /// <summary>An input the board saw after it had issued <paramref name="cycle"/> cycles (reader thread).</summary>
    public void Enqueue(uint cycle, string port, string value) => _inputs.Enqueue((cycle, port, value));

    /// <summary>
    /// The engine finished tick <paramref name="tick"/> (its loop, VisualRunCoordinator.OnFrame): applies the inputs due
    /// and the next clock edge, and returns the delay before the next tick (CustomTickDelayMs): 0 while there are cycles
    /// to apply, <see cref="IdleTickDelayMs"/> while waiting for the board.
    /// </summary>
    public int OnFrame(ulong tick)
    {
        ulong lands = tick + 1; // what is written now reaches the design on the next tick
        // The announcements first: an input stamped with a cycle the board issued before this count is already queued.
        uint issued = Issued;
        bool drained = false;
        while (_inputs.TryPeek(out var input) && input.Cycle <= _applied)
        {
            _inputs.TryDequeue(out _);
            _writeInput(input.Port, input.Value);
            Interlocked.Increment(ref _inputsApplied);
            drained = true;
        }
        if (_high)
        {
            if (lands - _lastEdge >= HalfPeriodTicks)
            {
                _writeInput(Port, "0");
                _high = false;
                _lastEdge = lands;
            }
            return 0;
        }
        bool pending = issued > _applied;
        // An input applied now must reach the design before the next edge, not with it: the edge waits one tick.
        if (pending && !drained && lands - _lastEdge >= HalfPeriodTicks)
        {
            _writeInput(Port, "1");
            _high = true;
            _lastEdge = lands;
            uint applied = _applied + 1;
            Volatile.Write(ref _applied, applied);
            AppliedChanged?.Invoke(applied);
        }
        return pending || drained ? 0 : IdleTickDelayMs;
    }
}
