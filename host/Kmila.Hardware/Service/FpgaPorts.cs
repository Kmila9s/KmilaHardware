using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Service;

/// <summary>
/// The design's ports and signals by name, as every head asks for them (kmila-board, the App, kmila-mcp): an input, the
/// input that clocks the design, the signals to watch. Names match in any case, as <see cref="NativeFpga.FindPort"/>.
/// </summary>
public static class FpgaPorts
{
    /// <summary>The input <paramref name="name"/> of the design read from <paramref name="origin"/>.</summary>
    public static FpgaSignal Input(NativeFpga fpga, string name, string origin, BoardRequestPart part = BoardRequestPart.Input) =>
        fpga.FindPort(name) is { Direction: FpgaDirection.Input } port
            ? port
            : throw new BoardRequestException(part, $"{origin}: the design has no input '{name}'; its inputs are " +
                                                    $"{Names(fpga.Ports.Where(p => p.Direction == FpgaDirection.Input).Select(p => p.Name))}.");

    /// <summary>
    /// The input that clocks the design: <paramref name="name"/>, else the first one-bit input whose name reads like a
    /// clock by <paramref name="isClockName"/> (Kmila's rule, ClockPortPolicy: clk, clock, sys_clk, clk_i, aclk…), the
    /// same port the editor clocks.
    /// </summary>
    public static FpgaSignal Clock(NativeFpga fpga, string? name, string origin, Func<string, bool> isClockName)
    {
        if (name is not null)
            return Input(fpga, name, origin, BoardRequestPart.Clock);
        return FindClock(fpga, isClockName)
            ?? throw new BoardRequestException(BoardRequestPart.Clock,
                $"{origin}: the design has no one-bit input named like a clock (clk, clock, sys_clk, clk_i…); say which input " +
                $"clocks it (its one-bit inputs: {Names(OneBitInputs(fpga).Select(p => p.Name))}).");
    }

    /// <summary>The first one-bit input whose name reads like a clock, or null (a design with no clock).</summary>
    public static FpgaSignal? FindClock(NativeFpga fpga, Func<string, bool> isClockName) =>
        OneBitInputs(fpga).FirstOrDefault(p => isClockName(p.Name));

    private static IEnumerable<FpgaSignal> OneBitInputs(NativeFpga fpga) =>
        fpga.Ports.Where(p => p.Direction == FpgaDirection.Input && fpga.Width(p) == 1);

    /// <summary>
    /// The signals a watch reads: <paramref name="names"/> (ports, watches, and GPIOn for the pad of one of the design's
    /// pins), or every output when null.
    /// </summary>
    public static IReadOnlyList<FpgaWatchSignal> Watched(NativeFpga fpga, IReadOnlyList<string>? names, string origin)
    {
        var all = fpga.WatchSignals;
        if (names is null)
            return [.. all.Where(s => fpga.Ports.Any(p => p.Direction == FpgaDirection.Output && p.Name == s.Name))];
        return [.. names.Select(n => all.FirstOrDefault(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase))
            ?? throw new BoardRequestException(BoardRequestPart.Signal,
                $"{origin} has no port, watch or pin '{n}'; it has {Names(all.Select(s => s.Name))}."))];
    }

    private static string Names(IEnumerable<string> names) => string.Join(", ", names) is { Length: > 0 } list ? list : "none";
}
