using System.Buffers.Binary;
using System.Text;

namespace Kmila.Hardware.Protocol;

/// <summary>Firmware variant a board announces in its hello (docs/ARQUITECTURA.md, «Variantes de firmware»).</summary>
public enum FirmwareVariant : byte
{
    /// <summary>No watchers: only the I/O loop.</summary>
    Raw = 0,
    /// <summary>Own debug bus: LOG and STATS messages.</summary>
    Debug = 1,
}

/// <summary>What a board can do beyond revision 0 (docs/PROTOCOLO.md, «Capacidades»).</summary>
[Flags]
public enum BoardFeatures : byte
{
    None = 0,
    /// <summary>The board generates the design's clock with a hardware timer.</summary>
    ClockTimer = 1 << 0,
    /// <summary>The board takes the design's clock from a pin (oscillator or button).</summary>
    ClockPin = 1 << 1,
    /// <summary>The board drives 7-segment displays and scans them itself.</summary>
    Display = 1 << 2,
    /// <summary>Debug variant: the board reads back a display's pads (DISPLAY_TRACE).</summary>
    DisplayTrace = 1 << 3,
    /// <summary>Revision 2: the board joins a Wi-Fi network and serves sessions over TCP.</summary>
    Wifi = 1 << 4,
    /// <summary>Revision 2: the board can create its own Wi-Fi network (access point).</summary>
    AccessPoint = 1 << 5,
    /// <summary>Revision 2: the serial link's baud rate can be switched with SET_BAUD.</summary>
    BaudSwitch = 1 << 6,
    /// <summary>Revision 3: the board keeps a bitstream and runs it itself (virtual FPGA).</summary>
    Fpga = 1 << 7,
}

/// <summary>How the board's session stands when it answers a hello (revision 2).</summary>
[Flags]
public enum BoardLinkState : byte
{
    None = 0,
    /// <summary>Another link has the session: this one gets BUSY.</summary>
    Busy = 1 << 0,
    /// <summary>With <see cref="Busy"/>: the session is over Wi-Fi (else over USB).</summary>
    OwnerOverWifi = 1 << 1,
    /// <summary>This link is TCP: the session opens only after AUTH; the hello carries the board's nonce.</summary>
    NeedsAuth = 1 << 2,
}

/// <summary>The capabilities of a revision-1 board: features, timer range in millihertz, display limits.</summary>
public static partial class Messages
{
    /// <summary>The replies that answer an order by carrying its seq (the others are an ACK, or come on their own).</summary>
    public static bool AnswersBySeq(MessageType type) =>
        type is MessageType.WifiScanReply or MessageType.WifiStatusReply or MessageType.FpgaStatusReply or MessageType.FpgaWatchReply
                or MessageType.FpgaRecordReply;
}

public sealed record BoardCapabilities(BoardFeatures Features, uint MinMilliHz, uint MaxMilliHz, byte MaxDisplays, byte MaxDigits)
{
    /// <summary>A firmware without capabilities (revision 0, firmware 0.1): only pins.</summary>
    public static BoardCapabilities None { get; } = new(BoardFeatures.None, 0, 0, 0, 0);

    public bool Has(BoardFeatures feature) => (Features & feature) == feature;
}

/// <summary>What a board says about itself. <see cref="Capabilities"/> is <see cref="BoardCapabilities.None"/> for a revision-0 firmware.</summary>
public sealed record BoardHello(byte ProtocolVersion, Version Firmware, FirmwareVariant Variant, string BoardId)
{
    public BoardCapabilities Capabilities { get; init; } = BoardCapabilities.None;
    /// <summary>Revision 2: the fastest baud rate SET_BAUD accepts (0: a board before revision 2).</summary>
    public uint MaxBaud { get; init; }
    /// <summary>Revision 2: whether another link has the session, and whether this one needs AUTH.</summary>
    public BoardLinkState LinkState { get; init; }
    /// <summary>Revision 2, over TCP: the board's challenge (16 bytes) for AUTH; null over USB.</summary>
    public byte[]? Nonce { get; init; }
}

/// <summary>
/// An edge of an input pin, stamped with the board's microsecond clock; from revision 1 also with the board clock's
/// cycle count when the board saw it, and the bounces its debouncer filtered (debug variant).
/// </summary>
public sealed record InputEvent(byte Pin, bool High, uint TimestampMicros)
{
    /// <summary>Cycles the board clock had issued when the board saw this edge (0 without a board clock).</summary>
    public uint Cycle { get; init; }
    /// <summary>Extra transitions the debouncer filtered before accepting the level (debug variant; 0 in raw).</summary>
    public byte Bounces { get; init; }
}

/// <summary>A log line of a debug-variant board.</summary>
public sealed record BoardLog(byte Level, string Text);

/// <summary>Counters of a debug-variant board.</summary>
public sealed record BoardStats(uint FramesOk, uint FramesBadCrc, uint Writes, uint Edges)
{
    /// <summary>Revision 2: frames over Wi-Fi whose tag did not check (each one ends its session).</summary>
    public uint FramesBadTag { get; init; }
    /// <summary>Revision 2: times the board joined its Wi-Fi network again after losing it.</summary>
    public uint WifiReconnects { get; init; }
}

/// <summary>Where the board clock comes from.</summary>
public enum ClockSource : byte
{
    /// <summary>A hardware timer of the board.</summary>
    Timer = 0,
    /// <summary>Edges on a pin: an external oscillator, or a button to step cycle by cycle.</summary>
    Pin = 1,
}

/// <summary>The body of CLOCK_START (docs/PROTOCOLO.md, «Reloj de la placa»).</summary>
/// <param name="Source">Timer or pin.</param>
/// <param name="MilliHz">Timer frequency in millihertz (0 with a pin).</param>
/// <param name="Pin">Pin of a pin source (<see cref="Messages.NoPin"/> with the timer).</param>
/// <param name="FallingEdge">A pin source counts falling edges (a button to ground) instead of rising ones.</param>
/// <param name="Pull">Pull of a pin source: <see cref="PinMode.Input"/>, <see cref="PinMode.InputPullUp"/> or <see cref="PinMode.InputPullDown"/>.</param>
/// <param name="DebounceMicros">How long a pin level must hold to count (0: every edge, an oscillator).</param>
/// <param name="Window">How many cycles the board may run ahead of the host (≥ 1).</param>
/// <param name="EchoPin">An output pin that copies the clock (<see cref="Messages.NoPin"/>: none).</param>
public sealed record ClockStart(ClockSource Source, uint MilliHz, byte Pin, bool FallingEdge, PinMode Pull,
    uint DebounceMicros, uint Window, byte EchoPin);

/// <summary>The board clock's counters (all cumulative since CLOCK_START).</summary>
/// <param name="Issued">Cycles the board issued.</param>
/// <param name="TimestampMicros">The board's microsecond clock when it sent this (wraps every 71 min).</param>
/// <param name="Waits">Times the timer waited for the host.</param>
/// <param name="WaitedMicros">Total time it waited (wraps every 71 min).</param>
/// <param name="Lost">Pin edges that came with the window full and were not issued.</param>
/// <param name="HalfPeriodMicros">The timer's half period as programmed (0 with a pin source).</param>
public sealed record ClockReport(uint Issued, uint TimestampMicros, uint Waits, uint WaitedMicros, uint Lost, uint HalfPeriodMicros);

/// <summary>DISPLAY_CONFIG flags.</summary>
[Flags]
public enum DisplayFlags : byte
{
    None = 0,
    /// <summary>A segment is lit by driving its pin low (common anode without an inverting driver).</summary>
    SegmentsActiveLow = 1 << 0,
    /// <summary>A digit is selected by driving its pin low.</summary>
    DigitsActiveLow = 1 << 1,
    /// <summary>Each selected digit keeps the segments it last showed (multiplexed designs look steady).</summary>
    Persistence = 1 << 2,
    /// <summary>Debug variant: send DISPLAY_TRACE (the pads read back).</summary>
    Trace = 1 << 3,
}

/// <summary>The body of DISPLAY_CONFIG.</summary>
/// <param name="Id">Display number on the board.</param>
/// <param name="Flags">Polarity, persistence, trace.</param>
/// <param name="RefreshHz">Full scans per second.</param>
/// <param name="SegmentPins">Pins of a..g and dp (8 entries; <see cref="Messages.NoPin"/> = not wired).</param>
/// <param name="DigitPins">Pin of each digit's common (one entry per digit).</param>
public sealed record DisplayConfig(byte Id, DisplayFlags Flags, ushort RefreshHz, IReadOnlyList<byte> SegmentPins, IReadOnlyList<byte> DigitPins);

/// <summary>One scan round read from a display's pads (debug variant).</summary>
/// <param name="Id">Display number.</param>
/// <param name="TimestampMicros">Board time of the first sample.</param>
/// <param name="SlotMicros">Time each digit is on.</param>
/// <param name="Samples">Per slot: digit pin levels (bit d) and segment pin levels (bit s), electrical.</param>
public sealed record DisplayTrace(byte Id, uint TimestampMicros, uint SlotMicros, IReadOnlyList<(byte DigitPads, byte SegmentPads)> Samples);

/// <summary>Builds and reads the bodies of protocol v0, revisions 0, 1 and 2 (docs/PROTOCOLO.md). Every parse names what was wrong.</summary>
public static partial class Messages
{
    /// <summary>A pin byte that means «no pin».</summary>
    public const byte NoPin = 0xFF;

    /// <summary>Most entries one DISPLAY_FEED carries.</summary>
    public const int MaxFeedEntries = (Frame.MaxBody - 2) / 2;

    public static Frame Hello(byte seq) => new(MessageType.Hello, seq, [Frame.ProtocolVersion]);

    public static Frame ConfigPin(byte seq, byte pin, PinMode mode, bool initialHigh) =>
        new(MessageType.ConfigPin, seq, [pin, (byte)mode, initialHigh ? (byte)1 : (byte)0]);

    public static Frame Write(byte seq, IReadOnlyList<(byte Pin, bool High)> levels)
    {
        if (levels.Count > (Frame.MaxBody - 1) / 2)
            throw new ArgumentException($"{levels.Count} pins in one WRITE; protocol v0 carries at most {(Frame.MaxBody - 1) / 2}.", nameof(levels));
        var body = new byte[1 + 2 * levels.Count];
        body[0] = (byte)levels.Count;
        for (int i = 0; i < levels.Count; i++)
        {
            body[1 + 2 * i] = levels[i].Pin;
            body[2 + 2 * i] = levels[i].High ? (byte)1 : (byte)0;
        }
        return new Frame(MessageType.Write, seq, body);
    }

    public static Frame Reset(byte seq) => new(MessageType.Reset, seq, []);

    public static Frame Ping(byte seq) => new(MessageType.Ping, seq, []);

    public static Frame StartClock(byte seq, ClockStart c)
    {
        if (c.Window == 0)
            throw new ArgumentException("a clock window of 0 cycles would never let the board issue a cycle; it must be at least 1.", nameof(c));
        var body = new byte[17];
        body[0] = (byte)c.Source;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(1), c.MilliHz);
        body[5] = c.Pin;
        body[6] = c.FallingEdge ? (byte)1 : (byte)0;
        body[7] = (byte)c.Pull;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), c.DebounceMicros);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), c.Window);
        body[16] = c.EchoPin;
        return new Frame(MessageType.ClockStart, seq, body);
    }

    public static Frame ClockDone(byte seq, uint applied) => U32Frame(MessageType.ClockDone, seq, applied);

    // A frame whose body is one little-endian uint32.
    private static Frame U32Frame(MessageType type, byte seq, uint value)
    {
        var body = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, value);
        return new Frame(type, seq, body);
    }

    public static Frame StopClock(byte seq) => new(MessageType.ClockStop, seq, []);

    public static Frame ConfigureDisplay(byte seq, DisplayConfig d)
    {
        if (d.SegmentPins.Count != 8)
            throw new ArgumentException($"display {d.Id}: {d.SegmentPins.Count} segment pins; DISPLAY_CONFIG carries 8 (a..g, dp).", nameof(d));
        if (d.DigitPins.Count is < 1 or > 8)
            throw new ArgumentException($"display {d.Id}: {d.DigitPins.Count} digits; a display has 1 to 8.", nameof(d));
        var body = new byte[13 + d.DigitPins.Count];
        body[0] = d.Id;
        body[1] = (byte)d.DigitPins.Count;
        body[2] = (byte)d.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(3), d.RefreshHz);
        for (int i = 0; i < 8; i++)
            body[5 + i] = d.SegmentPins[i];
        for (int i = 0; i < d.DigitPins.Count; i++)
            body[13 + i] = d.DigitPins[i];
        return new Frame(MessageType.DisplayConfig, seq, body);
    }

    /// <summary>Segments of <paramref name="segments"/>.Count digits from <paramref name="first"/> (bit 0 = a … bit 7 = dp, 1 = lit).</summary>
    public static Frame DisplayDigits(byte seq, byte id, byte first, IReadOnlyList<byte> segments)
    {
        if (segments.Count is < 1 or > 8)
            throw new ArgumentException($"display {id}: {segments.Count} digits in one DISPLAY_DIGITS; it carries 1 to 8.", nameof(segments));
        return new Frame(MessageType.DisplayDigits, seq, [id, first, (byte)segments.Count, .. segments]);
    }

    /// <summary>What a multiplexed design drove, in order: segments and selected digits (bit d), logical.</summary>
    public static Frame DisplayFeed(byte seq, byte id, IReadOnlyList<(byte Segments, byte Selected)> states)
    {
        if (states.Count is < 1 or > MaxFeedEntries)
            throw new ArgumentException($"display {id}: {states.Count} states in one DISPLAY_FEED; it carries 1 to {MaxFeedEntries}.", nameof(states));
        var body = new byte[2 + 2 * states.Count];
        body[0] = id;
        body[1] = (byte)states.Count;
        for (int i = 0; i < states.Count; i++)
        {
            body[2 + 2 * i] = states[i].Segments;
            body[3 + 2 * i] = states[i].Selected;
        }
        return new Frame(MessageType.DisplayFeed, seq, body);
    }

    public static BoardHello ParseHelloReply(Frame f)
    {
        Expect(f, MessageType.HelloReply, minLength: 6);
        int n = f.Body[5];
        int rest = f.Body.Length - 6 - n;
        if (rest is not (0 or CapsBytes or CapsBytes + Rev2Bytes or CapsBytes + Rev2Bytes + NonceBytes))
            throw Bad(f, $"announces a board id of {n} bytes and carries {f.Body.Length - 6} after the header; " +
                         $"that is {n} (revision 0), {n + CapsBytes} (revision 1, with capabilities), {n + CapsBytes + Rev2Bytes} " +
                         $"(revision 2) or {n + CapsBytes + Rev2Bytes + NonceBytes} (revision 2 over Wi-Fi, with the challenge)");
        var hello = new BoardHello(f.Body[0], new Version(f.Body[1], f.Body[2], f.Body[3]),
            f.Body[4] switch
            {
                0 => FirmwareVariant.Raw,
                1 => FirmwareVariant.Debug,
                var v => throw Bad(f, $"variant {v} is neither 0 (raw) nor 1 (debug)"),
            },
            Encoding.ASCII.GetString(f.Body, 6, n));
        if (rest == 0)
            return hello;
        var caps = f.Body.AsSpan(6 + n);
        hello = hello with
        {
            Capabilities = new BoardCapabilities((BoardFeatures)caps[0],
                BinaryPrimitives.ReadUInt32LittleEndian(caps[1..]), BinaryPrimitives.ReadUInt32LittleEndian(caps[5..]), caps[9], caps[10]),
        };
        if (rest == CapsBytes)
            return hello;
        var rev2 = caps[CapsBytes..];
        var state = (BoardLinkState)rev2[4];
        bool hasNonce = rest == CapsBytes + Rev2Bytes + NonceBytes;
        if (state.HasFlag(BoardLinkState.NeedsAuth) != hasNonce)
            throw Bad(f, hasNonce
                ? "carries a challenge but does not say the link needs AUTH"
                : "says the link needs AUTH but carries no challenge (16 bytes)");
        return hello with
        {
            MaxBaud = BinaryPrimitives.ReadUInt32LittleEndian(rev2),
            LinkState = state,
            Nonce = hasNonce ? rev2.Slice(Rev2Bytes, NonceBytes).ToArray() : null,
        };
    }

    /// <summary>Bytes of the capabilities a revision-1 hello appends.</summary>
    private const int CapsBytes = 11;
    /// <summary>Bytes revision 2 appends after the capabilities: the fastest baud and the link state.</summary>
    private const int Rev2Bytes = 5;
    /// <summary>Bytes of the board's challenge in a hello over TCP.</summary>
    public const int NonceBytes = 16;

    public static (byte OrderSeq, AckStatus Status) ParseAck(Frame f)
    {
        Expect(f, MessageType.Ack, exactLength: 2);
        return (f.Body[0], (AckStatus)f.Body[1]);
    }

    public static InputEvent ParseInput(Frame f)
    {
        Expect(f, MessageType.Input, minLength: 6);
        if (f.Body.Length is not (6 or 11))
            throw Bad(f, $"has a body of {f.Body.Length} bytes; Input has 6 (revision 0) or 11 (revision 1, with cycle and bounces)");
        var input = new InputEvent(f.Body[0], f.Body[1] != 0, BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(2)));
        return f.Body.Length == 6
            ? input
            : input with { Cycle = BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(6)), Bounces = f.Body[10] };
    }

    public static BoardLog ParseLog(Frame f)
    {
        Expect(f, MessageType.Log, minLength: 2);
        int n = f.Body[1];
        if (f.Body.Length != 2 + n)
            throw Bad(f, $"announces {n} text bytes but carries {f.Body.Length - 2}");
        return new BoardLog(f.Body[0], Encoding.UTF8.GetString(f.Body, 2, n));
    }

    public static BoardStats ParseStats(Frame f)
    {
        Expect(f, MessageType.Stats, minLength: 16);
        if (f.Body.Length is not (16 or 24))
            throw Bad(f, $"has a body of {f.Body.Length} bytes; Stats has 16 (revisions 0 and 1) or 24 (revision 2, with bad tags and reconnections)");
        var b = f.Body.AsSpan();
        var stats = new BoardStats(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[8..]), BinaryPrimitives.ReadUInt32LittleEndian(b[12..]));
        return f.Body.Length == 16
            ? stats
            : stats with { FramesBadTag = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]), WifiReconnects = BinaryPrimitives.ReadUInt32LittleEndian(b[20..]) };
    }

    public static ClockReport ParseClock(Frame f)
    {
        Expect(f, MessageType.Clock, exactLength: 24);
        var b = f.Body.AsSpan();
        return new ClockReport(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[8..]), BinaryPrimitives.ReadUInt32LittleEndian(b[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[16..]), BinaryPrimitives.ReadUInt32LittleEndian(b[20..]));
    }

    public static DisplayTrace ParseDisplayTrace(Frame f)
    {
        Expect(f, MessageType.DisplayTrace, minLength: 10);
        int n = f.Body[9];
        if (f.Body.Length != 10 + 2 * n)
            throw Bad(f, $"announces {n} samples ({10 + 2 * n} bytes) but carries {f.Body.Length} bytes");
        var samples = new (byte, byte)[n];
        for (int i = 0; i < n; i++)
            samples[i] = (f.Body[10 + 2 * i], f.Body[11 + 2 * i]);
        return new DisplayTrace(f.Body[0], BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(1)),
            BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(5)), samples);
    }

    /// <summary>What an ack status means, for a person (rule 25: what, why, what to do).</summary>
    public static string Describe(AckStatus status) => status switch
    {
        AckStatus.Ok => "OK",
        AckStatus.BadCrc => "the board received a frame with a wrong CRC (noise on the cable, or a wrong baud rate)",
        AckStatus.UnknownType => "the board does not know that message type (its firmware is older than this host)",
        AckStatus.BadLength => "the board received a body of the wrong length for its type (host and firmware disagree on the protocol)",
        AckStatus.PinNotAllowed => "the board does not allow that pin (reserved, nonexistent, or input-only for an output)",
        AckStatus.PinNotOutput => "the board was told to drive a pin that is not configured as an output",
        AckStatus.VersionMismatch => "the board does not speak this protocol version: flash the firmware of this KmilaHardware version",
        AckStatus.BadArgument => "the board received an argument out of range (pin mode, level, display id or digits, clock window, or more applied cycles than it issued)",
        AckStatus.PinInUse => "the pin is already used on the board by the clock, a display or another pin binding",
        AckStatus.BadFrequency => "the board's timer cannot give that frequency (outside the range it announced in its hello)",
        AckStatus.ClockRunning => "the board clock is already running (stop it before starting it again)",
        AckStatus.NotSupported => "the board's firmware or variant does not have that function (see its capabilities in the hello)",
        AckStatus.NoSession => "the board has no session: it restarted (reset button, power, or the cable) or stopped hearing from this PC (3 s over USB, 15 s over Wi-Fi), " +
            "so every pin is an input again and its configuration is gone; start the run again",
        AckStatus.Busy => "the board already has a session over its other link (USB or Wi-Fi); end that run, or wait until it ends (at once after a clean stop; 3 s over USB, 15 s over Wi-Fi if that PC went silent)",
        AckStatus.AuthRequired => "over Wi-Fi the board answers only after AUTH: this PC must prove it is paired first",
        AckStatus.AuthFailed => "the board does not know this PC's key: pair it again over USB (kmila-board wifi pair --port …)",
        AckStatus.UsbOnly => "that order only travels over USB (Wi-Fi settings, pairing, baud): connect the board by USB and use --port",
        AckStatus.WifiBadConfig => "the board cannot use those Wi-Fi settings (network name 1–32 bytes, password empty or 8–63 characters, " +
            "own-network password 8–63, name of letters, digits and '-')",
        AckStatus.PairingFull => "the board already remembers 4 PCs: unpair one first (kmila-board wifi unpair --port … --name …)",
        AckStatus.FpgaRunning => "the board is running its FPGA: stop it first (kmila-board fpga stop), or wait until it ends; while it runs, the bridge's pin, clock and display orders are refused",
        AckStatus.BitstreamBad => "the board refused the bitstream (chunk order, CRC32, the core's checks or its pins); the board's FPGA status says which",
        AckStatus.BitstreamTooBig => "the bitstream does not fit in the board's flash, or its design in the board's RAM; the board's FPGA status says how much it needs and has",
        AckStatus.FpgaEmpty => "the board has no design to run or read: load one (kmila-board fpga load) and run it (kmila-board fpga run)",
        AckStatus.FpgaStorage => "the board's flash failed writing or reading the bitstream; the board's FPGA status says how many bytes went through (load it again; if it repeats, erase it with kmila-board fpga erase)",
        _ => $"unknown status {(byte)status} (firmware newer than this host?)",
    };

    private static void Expect(Frame f, MessageType type, int? exactLength = null, int? minLength = null)
    {
        if (f.Type != type)
            throw new FormatException($"expected a {type} message, got {f.Type} (0x{(byte)f.Type:x2}).");
        if (exactLength is { } e && f.Body.Length != e)
            throw Bad(f, $"has a body of {f.Body.Length} bytes; {type} has {e}");
        if (minLength is { } m && f.Body.Length < m)
            throw Bad(f, $"has a body of {f.Body.Length} bytes; {type} has at least {m}");
    }

    private static FormatException Bad(Frame f, string why) =>
        new($"{f.Type} message (seq {f.Seq}) {why} (docs/PROTOCOLO.md).");
}
