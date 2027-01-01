namespace Kmila.Hardware.Fpga;

/// <summary>Which way a block's port goes, seen from the block: into it (the design drives it) or out of it.</summary>
public enum BlockPortDirection { In, Out }

/// <summary>A block's data port: its name in the VHDL component, its direction and its width (fixed, or a generic's value).</summary>
public sealed record BlockPort(string Name, BlockPortDirection Direction, int Width, string? WidthGeneric = null)
{
    /// <summary>The width with these generics: <see cref="WidthGeneric"/>'s value when it has one.</summary>
    public int WidthWith(IReadOnlyDictionary<string, long> generics) =>
        WidthGeneric is null ? Width : (int)generics[WidthGeneric];
}

/// <summary>
/// A block's generic: a whole number within [<see cref="Min"/>, <see cref="Max"/>] and none of <see cref="Reserved"/>
/// (what Kmila keeps, D-HW34), or a text of at most <see cref="Max"/> bytes.
/// </summary>
public sealed record BlockGeneric(string Name, bool IsText, long Default, long Min, long Max, string? TextDefault = null,
                                  IReadOnlyDictionary<long, string>? Reserved = null);

/// <summary>A board pin a block uses, chosen in the map (<c>"blocks": {"u_uart": {"tx": "GPIO4"}}</c>), never in the VHDL.</summary>
public sealed record BlockPin(string Role, bool Output);

/// <summary>A block of the board (docs/BLOQUES.md): a peripheral the design instantiates as a VHDL component.</summary>
public sealed record HardBlock(string Type, string Summary, IReadOnlyList<BlockGeneric> Generics, IReadOnlyList<BlockPort> Ports,
                               IReadOnlyList<BlockPin> Pins)
{
    /// <summary>Every block has this clock input: the design's clock port (D-HW31).</summary>
    public const string Clock = "clk";
}

/// <summary>
/// The library of the board's blocks, <c>kmila_hw</c> (HW-E6, D-HW30–D-HW32): the one description of each block's
/// generics, ports and pins. The compiler checks a design against it; the VHDL package, the Verilog stubs for yosys and
/// the C++ edge logic must say the same (a test reads them and compares).
/// </summary>
public static class HardBlocks
{
    private const BlockPortDirection In = BlockPortDirection.In, Out = BlockPortDirection.Out;

    // The ports Kmila's own link uses (D-HW34): a block may not take them.
    private static readonly Dictionary<long, string> KmilaPorts = new()
    {
        [7269] = "Kmila's link to the PC (TCP 7269)",
        [5353] = "mDNS, how the PC finds the board (UDP 5353)",
    };

    // A byte stream with valid/ready (and last for a packet): prefix_data, _last and _valid go one way, _ready the other.
    private static BlockPort[] TxStream(bool last) => Stream("tx", In, Out, last);
    private static BlockPort[] RxStream(bool last) => Stream("rx", Out, In, last);

    private static BlockPort[] Stream(string prefix, BlockPortDirection data, BlockPortDirection ready, bool last) =>
        [new(prefix + "_data", data, 8), .. last ? new[] { new BlockPort(prefix + "_last", data, 1) } : [],
         new(prefix + "_valid", data, 1), new(prefix + "_ready", ready, 1)];

    public static IReadOnlyList<HardBlock> All { get; } =
    [
        new("kmila_pwm", "a PWM output on a pin (LEDC): duty/2^RES_BITS of each period at FREQ_HZ",
            [new("FREQ_HZ", false, 1000, 1, 40_000_000), new("RES_BITS", false, 8, 1, 16)],
            [new("duty", In, 0, "RES_BITS"), new("enable", In, 1)],
            [new("out", true)]),
        new("kmila_uart", "a hardware UART on two pins: bytes out on tx, bytes in from rx",
            [new("BAUD", false, 115_200, 300, 5_000_000)],
            [.. TxStream(last: false), .. RxStream(last: false), new("rx_overrun", Out, 1)],
            [new("tx", true), new("rx", false)]),
        new("kmila_udp", "UDP datagrams over the board's Wi-Fi, on LOCAL_PORT",
            [new("LOCAL_PORT", false, 4210, 1, 65_535, Reserved: KmilaPorts), new("REMOTE_PORT", false, 0, 0, 65_535)],
            [.. TxStream(last: true), .. RxStream(last: true), new("link_up", Out, 1)],
            []),
        new("kmila_espnow", "ESP-NOW packets to and from other boards, on the Wi-Fi channel the board is on",
            [],
            [new("tx_dest", In, 48), .. TxStream(last: true), new("tx_done", Out, 1), new("tx_ok", Out, 1),
             new("rx_src", Out, 48), .. RxStream(last: true)],
            []),
        new("kmila_ble", "a BLE peripheral named NAME: what a central writes comes in, notifications go out",
            [new("NAME", true, 0, 0, 29, "kmila")],
            [new("connected", Out, 1), .. RxStream(last: true), .. TxStream(last: true)],
            []),
    ];

    public static HardBlock? Find(string type) => All.FirstOrDefault(b => b.Type == type);

    public static string Names => string.Join(", ", All.Select(b => b.Type));
}
