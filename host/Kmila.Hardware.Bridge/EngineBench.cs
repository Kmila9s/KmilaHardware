using Kmila.Shared.Services;
using Kmila.Shared.Services.VisualRun;

namespace Kmila.Hardware.Bridge;

/// <summary>What the engine gives in real time on this machine: the ceiling of M-Puente (HW0, docs/MEDICIONES.md).</summary>
/// <param name="Design">The design measured.</param>
/// <param name="ClockPort">The clock the auto-clock drove, or null when the design has none.</param>
/// <param name="Elapsed">Wall time measured.</param>
/// <param name="Ticks">Engine ticks run (one tick = <see cref="VisualRunCoordinator.FrameStepFs"/> of simulated time).</param>
/// <param name="RisingEdges">Rising edges of the clock seen in the frames.</param>
public sealed record BenchResult(string Design, string? ClockPort, TimeSpan Elapsed, ulong Ticks, long RisingEdges)
{
    public double TicksPerSecond => Ticks / Elapsed.TotalSeconds;
    public double ClockHz => RisingEdges / Elapsed.TotalSeconds;
}

/// <summary>Runs a design at Visual mode's Free speed, without a board, and counts what the engine did.</summary>
public static class EngineBench
{
    /// <param name="design">The design.</param>
    /// <param name="duration">How long to measure.</param>
    /// <param name="boardClockGate">
    /// Drive the clock through <see cref="BoardClockGate"/> with an in-memory board that is always ahead: the ceiling
    /// of the board clock on this machine (E2.1). False: Visual mode's auto-clock.
    /// </param>
    /// <param name="ct">Stops the measurement.</param>
    public static async Task<BenchResult> RunAsync(LoadedDesign design, TimeSpan duration, bool boardClockGate = false, CancellationToken ct = default)
    {
        // The auto-clock toggles input ports named like a clock; the one Kmila suggests is the one counted.
        var clock = ClockPortPolicy.Suggest(design.Ir) is { PortMode: Interpreter.Ir.IrPortMode.In or Interpreter.Ir.IrPortMode.InOut } c ? c.Name : null;
        bool gated = boardClockGate && clock is not null;
        using var coordinator = new VisualRunCoordinator(design.Ir, ringCapacity: 64, userDrivenPorts: gated ? [clock!] : null)
        {
            SourceName = design.Path,
            Speed = VisualSpeed.Free,
        };
        BoardClockGate? gate = null;
        if (gated)
        {
            gate = new BoardClockGate(clock!, coordinator.WriteInput);
            gate.Announce(new Protocol.ClockReport(uint.MaxValue, 0, 0, 0, 0, 0)); // a board always ahead
            coordinator.CustomTickDelayMs = 0;
        }
        long rising = 0;
        bool wasHigh = false;
        string? error = null;
        coordinator.OnFrame += tick =>
        {
            if (gate is not null)
                coordinator.CustomTickDelayMs = gate.OnFrame(tick);
            if (clock is null)
                return;
            bool high = BridgeRunner.IsLogicHigh(coordinator.LatestPortValue(clock));
            if (high && !wasHigh)
                rising++;
            wasHigh = high;
        };
        coordinator.OnError += message => error = message;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await coordinator.StartAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAny(coordinator.WaitForStopAsync(), Task.Delay(duration, ct)).ConfigureAwait(false);
        }
        finally
        {
            coordinator.Stop();
            await coordinator.WaitForStopAsync().ConfigureAwait(false);
        }
        watch.Stop();
        if (error is not null)
            throw new BridgeException($"{design.Path}: the simulation stopped during the measurement: {error}");
        return new BenchResult(design.Path, clock, watch.Elapsed, coordinator.CurrentTick, rising);
    }
}
