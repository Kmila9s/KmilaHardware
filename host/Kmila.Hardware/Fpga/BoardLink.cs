using Kmila.Hardware.Boards;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// The pins of a .kbit for a board (docs/KVFPGA.md «Pines», HW-E5): the map's bindings, checked by the same
/// <see cref="PinMap.Validate"/> as the bridge, become the bitstream's pin section. The board's FPGA then touches only
/// these pins (D-HW29). A clock that comes from a pin is one more input pin; a timer clock is not a pin (FPGA_RUN gives
/// it). The board scans no display for its FPGA: the design drives its segments and digits as outputs.
/// </summary>
public static class BoardLink
{
    /// <summary>
    /// Every reason <paramref name="map"/> cannot bind <paramref name="b"/>'s ports on <paramref name="board"/>, one line
    /// each (rule 25); empty when it can, and then <paramref name="b"/>'s pins are set. A bit of a port counts from its
    /// least significant bit, as in the netlist: <c>q[0]</c> is the rightmost bit of a VHDL vector.
    /// </summary>
    public static IReadOnlyList<string> Apply(Bitstream b, PinMap map, BoardModel board)
    {
        var problems = map.Validate(board, PortsOf(b), BlocksOf(b)).ToList();
        if (map.Displays.Count > 0)
            problems.Add($"{map.Source}: \"displays\" are scanned by the bridge; on the board's FPGA the design drives its segment and digit " +
                         "ports itself, so bind them as outputs in \"bindings\" and remove \"displays\".");
        if (map.Clock is { EchoPin: { } echo })
            problems.Add($"{map.Source}: clock: \"echoPin\" ({echo}) shows the bridge's clock; on the board's FPGA bind an output of the design " +
                         "to that pin instead, and remove \"echoPin\".");
        if (problems.Count > 0)
            return problems;

        var resolved = map.ForBoard(board);
        b.Pins.Clear();
        foreach (var binding in resolved.Bindings)
        {
            var (name, bit) = PinMap.SplitPort(binding.Port);
            // The validator allowed a pull only where the pin is an input some of the time (in, inout, a tri-state output).
            b.Pins.Add(new FpgaPin(PortIndex(b, name), bit ?? 0, board.Pin(binding.Pin)!.Number, binding.ActiveLow, binding.Pull));
        }
        if (resolved.Clock is { Source: ClockKind.Pin, Pin: { } clockPin } clock)
            b.Pins.Add(new FpgaPin(PortIndex(b, PinMap.SplitPort(clock.Port).Name), 0, board.Pin(clockPin)!.Number,
                clock.Edge == ClockEdge.Falling, clock.Pull));
        for (int i = 0; i < b.Blocks.Count; i++)
            b.Blocks[i] = WithPins(b.Blocks[i], map, board);
        return [];
    }

    /// <summary>
    /// The design's ports a map binds, as the netlist has them (a bit counts from 0, the least significant); a tri-state
    /// output or an inout has an enable (D-HW38). A block's ports are the host's, never a pin's: its pins are chosen in
    /// the map's "blocks" (HW-E6).
    /// </summary>
    public static IReadOnlyList<DesignPort> PortsOf(Bitstream b) =>
        [.. b.Ports.Where(p => FpgaDirection.TakesValue(p.Direction) || FpgaDirection.DesignDrives(p.Direction))
            .Select(p => new DesignPort(p.Name, FpgaDirection.TakesValue(p.Direction), FpgaDirection.DesignDrives(p.Direction), b.Width(p.Vector), 0, b.Width(p.Vector) - 1)
            {
                HasEnable = p.Direction is FpgaDirection.TriState or FpgaDirection.Inout,
            })];

    /// <summary>The board's blocks the design instantiates.</summary>
    public static IReadOnlyList<DesignBlock> BlocksOf(Bitstream b) => [.. b.Blocks.Select(k => new DesignBlock(k.Name, k.Type))];

    /// <summary>
    /// The same ports and blocks read from the synthesized netlist, before it is compiled (a new pin map): its ports bit
    /// by bit from 0, an inout with its enable, and its cells of a block type. Which outputs a tri-state buffer releases
    /// is the compiler's to say (<see cref="PortsOf"/>, as <c>fpga build --map</c> checks the map).
    /// </summary>
    public static (IReadOnlyList<DesignPort> Ports, IReadOnlyList<DesignBlock> Blocks) Of(Netlist n) =>
        ([.. n.Ports.Select(p => new DesignPort(p.Name, p.Direction != PortDirection.Output, p.Direction != PortDirection.Input, p.Bits.Count, 0, p.Bits.Count - 1)
            {
                HasEnable = p.Direction == PortDirection.Inout,
            })],
         DesignBlock.Among(n.Cells.Select(c => (c.Name, c.Type))));

    /// <summary>
    /// The block with its pins from the map as parameters (kind pin: the GPIO, and active low for a part that is, as
    /// in bindings), after its generics and clock; a pin parameter it had is replaced.
    /// </summary>
    private static FpgaBlock WithPins(FpgaBlock block, PinMap map, BoardModel board)
    {
        var pins = (HardBlocks.Find(block.Type)?.Pins ?? []).Select(role =>
        {
            string name = map.Blocks[block.Name][role.Role];  // the validator checked each pin is given
            var flags = new FpgaPin(0, 0, 0, board.Part(name) is { ActiveLow: true }).Flags | (role.Output ? 0u : FpgaBlockParam.PinInput);
            return FpgaBlockParam.OfPin(role.Role, board.Pin(name)!.Number, flags);
        });
        return block with { Params = [.. block.Params.Where(p => p.Kind != FpgaParamKind.Pin), .. pins] };
    }

    /// <summary>
    /// The design's input ports (and inouts) no pin feeds: they stay at their power-up value (0) on the board. The clock
    /// the board's timer drives (<paramref name="map"/>'s) is not one of them: FPGA_RUN drives it.
    /// </summary>
    public static IReadOnlyList<string> UnboundInputs(Bitstream b, PinMap? map = null) =>
    [
        .. b.Ports.Select((p, i) => (p, i))
            .Where(x => FpgaDirection.TakesValue(x.p.Direction) && !b.Pins.Any(pin => pin.Port == x.i) &&
                        !string.Equals(x.p.Name, map?.TimerClockPort, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.p.Name),
    ];

    private static int PortIndex(Bitstream b, string name) =>
        b.Ports.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
}
