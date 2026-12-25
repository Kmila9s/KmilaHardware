using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Service;

/// <summary>
/// The design's ports and signals by name, as every head asks for them (kmila-board, the App, kmila-mcp): an input, the
/// input that clocks the design, the signals to watch. Names match in any case, as <see cref="NativeFpga.FindPort"/>;
/// messages name the design by <see cref="NativeFpga.Origin"/>.
/// </summary>
public static class FpgaPorts
{
    /// <summary>The input <paramref name="name"/> of the design, or an inout, whose value set is its outside value (D-HW38).</summary>
    public static FpgaSignal Input(NativeFpga fpga, string name, BoardRequestPart part = BoardRequestPart.Input) =>
        Port(fpga, name, FpgaDirection.TakesValue, part);

    /// <summary>
    /// The input that clocks the design: <paramref name="name"/>, else the first one-bit input whose name reads like a
    /// clock by <paramref name="isClockName"/> (Kmila's rule, ClockPortPolicy: clk, clock, sys_clk, clk_i, aclk…), the
    /// same port the editor clocks.
    /// </summary>
    public static FpgaSignal Clock(NativeFpga fpga, string? name, Func<string, bool> isClockName)
    {
        if (name is not null)
            return Port(fpga, name, d => d == FpgaDirection.Input, BoardRequestPart.Clock);
        var oneBit = fpga.Ports.Where(p => p.Direction == FpgaDirection.Input && fpga.Width(p) == 1).ToList();
        return oneBit.FirstOrDefault(p => isClockName(p.Name))
            ?? throw new BoardRequestException(BoardRequestPart.Clock,
                $"{fpga.Origin}: the design has no one-bit input named like a clock (clk, clock, sys_clk, clk_i…); say which input " +
                $"clocks it (its one-bit inputs: {Names(oneBit.Select(p => p.Name))}).");
    }

    /// <summary>
    /// The clock among a design's ports before it has a .kbit (a new pin map): <paramref name="name"/>, else the first
    /// one-bit input named like a clock, else null (a design with no clock). The same rule as <see cref="Clock(NativeFpga, string?, Func{string, bool})"/>.
    /// </summary>
    public static DesignPort? Clock(IReadOnlyList<DesignPort> ports, string? name, string origin, Func<string, bool> isClockName)
    {
        var inputs = ports.Where(p => p.IsInput && !p.IsOutput).ToList();
        if (name is null)
            return inputs.FirstOrDefault(p => p.Width == 1 && isClockName(p.Name));
        return inputs.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw NoInput(origin, name, inputs.Select(p => p.Name), BoardRequestPart.Clock);
    }

    /// <summary>
    /// The signals a watch reads: <paramref name="names"/> (ports, watches, and GPIOn for the pad of one of the design's
    /// pins), or every port the design drives when null (outputs, tri-state outputs and inouts).
    /// </summary>
    public static IReadOnlyList<FpgaWatchSignal> Watched(NativeFpga fpga, IReadOnlyList<string>? names)
    {
        if (names is null)
            return [.. fpga.WatchSignals.Where(s => fpga.Ports.Any(p => FpgaDirection.DesignDrives(p.Direction) && p.Name == s.Name))];
        return [.. names.Select(n => fpga.FindWatchSignal(n)
            ?? throw new BoardRequestException(BoardRequestPart.Signal,
                $"{fpga.Origin} has no port, watch or pin '{n}'; it has {Names(fpga.WatchSignals.Select(s => s.Name))}."))];
    }

    // The port <paramref name="name"/> if its direction is one <paramref name="accepts"/>; else an error with the ones that are.
    private static FpgaSignal Port(NativeFpga fpga, string name, Func<int, bool> accepts, BoardRequestPart part) =>
        fpga.FindPort(name) is { } port && accepts(port.Direction)
            ? port
            : throw NoInput(fpga.Origin, name, fpga.Ports.Where(p => accepts(p.Direction)).Select(p => p.Name), part);

    private static BoardRequestException NoInput(string origin, string name, IEnumerable<string> inputs, BoardRequestPart part) =>
        new(part, $"{origin}: the design has no input '{name}'; its inputs are {Names(inputs)}.");

    private static string Names(IEnumerable<string> names) => string.Join(", ", names) is { Length: > 0 } list ? list : "none";
}
