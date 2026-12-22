using System.Globalization;

namespace Kmila.Hardware.Protocol;

/// <summary>Message types of protocol v0, revisions 0 to 3 (docs/PROTOCOLO.md).</summary>
public enum MessageType : byte
{
    Hello = 0x01,
    ConfigPin = 0x02,
    Write = 0x03,
    Reset = 0x04,
    Ping = 0x05,
    /// <summary>Revision 1: start the board clock.</summary>
    ClockStart = 0x06,
    /// <summary>Revision 1: the cycles the host has applied.</summary>
    ClockDone = 0x07,
    /// <summary>Revision 1: stop the board clock.</summary>
    ClockStop = 0x08,
    /// <summary>Revision 1: wire a 7-segment display.</summary>
    DisplayConfig = 0x09,
    /// <summary>Revision 1: segments of some digits.</summary>
    DisplayDigits = 0x0A,
    /// <summary>Revision 1: what a multiplexed design drives, cycle by cycle.</summary>
    DisplayFeed = 0x0B,
    /// <summary>Revision 2, USB only: the Wi-Fi networks the board sees.</summary>
    WifiScan = 0x0C,
    /// <summary>Revision 2, USB only: the board's Wi-Fi mode, network, own-network password and name.</summary>
    WifiConfig = 0x0D,
    /// <summary>Revision 2, USB only: the board's Wi-Fi state.</summary>
    WifiStatus = 0x0E,
    /// <summary>Revision 2, USB only: the board forgets its Wi-Fi settings (not its pairings).</summary>
    WifiForget = 0x0F,
    /// <summary>Revision 2, USB only: remember a PC's pairing key.</summary>
    Pair = 0x10,
    /// <summary>Revision 2, USB only: forget one PC's pairing key, or all.</summary>
    Unpair = 0x11,
    /// <summary>Revision 2, TCP only: the host's answer to the board's challenge.</summary>
    Auth = 0x12,
    /// <summary>Revision 2, USB only: switch the serial link's baud rate.</summary>
    SetBaud = 0x13,
    /// <summary>Revision 2, USB only, debug variant: drop the Wi-Fi for a while (tests without hands on the board).</summary>
    WifiDrop = 0x14,
    /// <summary>Revision 2: end this link's session now (pins back to input), instead of going quiet for 3 s.</summary>
    Bye = 0x15,
    /// <summary>Revision 3: a bitstream of this size and CRC32 follows in chunks.</summary>
    FpgaLoadBegin = 0x16,
    /// <summary>Revision 3: one chunk of the bitstream, at its offset (in order).</summary>
    FpgaLoad = 0x17,
    /// <summary>Revision 3: the bitstream is complete; the board checks it and keeps it.</summary>
    FpgaLoadEnd = 0x18,
    /// <summary>Revision 3: run the kept bitstream on the board.</summary>
    FpgaRun = 0x19,
    /// <summary>Revision 3: stop the board's FPGA (its pins back to input).</summary>
    FpgaStop = 0x1A,
    /// <summary>Revision 3: ask for FPGA_STATUS_REPLY.</summary>
    FpgaStatus = 0x1B,
    /// <summary>Revision 3: run the kept bitstream at power-up, or not.</summary>
    FpgaAutorun = 0x1C,
    /// <summary>Revision 3: forget the bitstream and the autorun (the board is a bridge again).</summary>
    FpgaErase = 0x1D,
    /// <summary>Revision 3, debug variant: read ports and watches of the running design.</summary>
    FpgaWatch = 0x1E,
    /// <summary>Revision 5 (firmware 0.7.0): the next bytes of a recorded run's stream (docs/GRABACION.md).</summary>
    FpgaRecordRead = 0x1F,
    HelloReply = 0x81,
    Ack = 0x82,
    Input = 0x83,
    Log = 0x84,
    Stats = 0x85,
    Pong = 0x86,
    /// <summary>Revision 1: the board clock's counters.</summary>
    Clock = 0x87,
    /// <summary>Revision 1, debug variant: one scan round read from the display's pads.</summary>
    DisplayTrace = 0x88,
    /// <summary>Revision 2: answer to WIFI_SCAN.</summary>
    WifiScanReply = 0x89,
    /// <summary>Revision 2: answer to WIFI_STATUS.</summary>
    WifiStatusReply = 0x8A,
    /// <summary>Revision 2: the board accepted AUTH and proves it knows the key too.</summary>
    AuthOk = 0x8B,
    /// <summary>Revision 3: answer to FPGA_STATUS.</summary>
    FpgaStatusReply = 0x8C,
    /// <summary>Revision 3, debug variant: answer to FPGA_WATCH.</summary>
    FpgaWatchReply = 0x8D,
    /// <summary>Revision 5: answer to FPGA_RECORD_READ.</summary>
    FpgaRecordReply = 0x8E,
}

/// <summary>The status a board answers in an <see cref="MessageType.Ack"/> (docs/PROTOCOLO.md, «Estados»).</summary>
public enum AckStatus : byte
{
    Ok = 0,
    BadCrc = 1,
    UnknownType = 2,
    BadLength = 3,
    PinNotAllowed = 4,
    PinNotOutput = 5,
    VersionMismatch = 6,
    BadArgument = 7,
    /// <summary>Revision 1: the pin is already used by the clock, a display or CONFIG_PIN.</summary>
    PinInUse = 8,
    /// <summary>Revision 1: the frequency is outside the range the board announced.</summary>
    BadFrequency = 9,
    /// <summary>Revision 1: CLOCK_START while the clock runs.</summary>
    ClockRunning = 10,
    /// <summary>Revision 1: the board or its variant does not have that function.</summary>
    NotSupported = 11,
    /// <summary>Revision 1: an order other than HELLO with no session open (the board restarted or timed out).</summary>
    NoSession = 12,
    /// <summary>Revision 2: another link (USB or Wi-Fi) has the board's session.</summary>
    Busy = 13,
    /// <summary>Revision 2: over Wi-Fi, an order before AUTH succeeded.</summary>
    AuthRequired = 14,
    /// <summary>Revision 2: AUTH with a key the board does not have.</summary>
    AuthFailed = 15,
    /// <summary>Revision 2: an order that only travels over USB (Wi-Fi settings, pairing, baud).</summary>
    UsbOnly = 16,
    /// <summary>Revision 2: Wi-Fi settings the board cannot use (lengths, characters, mode).</summary>
    WifiBadConfig = 17,
    /// <summary>Revision 2: the board already remembers 4 PCs.</summary>
    PairingFull = 18,
    /// <summary>Revision 3: the board's FPGA is running (stop it first, or the order is the bridge's).</summary>
    FpgaRunning = 19,
    /// <summary>Revision 3: the bitstream is wrong (order, CRC, core, pins); the detail is in FPGA_STATUS_REPLY.</summary>
    BitstreamBad = 20,
    /// <summary>Revision 3: the bitstream does not fit in the flash, or the design in the RAM.</summary>
    BitstreamTooBig = 21,
    /// <summary>Revision 3: no bitstream kept, or no design open for FPGA_WATCH.</summary>
    FpgaEmpty = 22,
    /// <summary>Revision 3: the flash failed writing or reading the bitstream.</summary>
    FpgaStorage = 23,
}

/// <summary>Pin modes of <see cref="MessageType.ConfigPin"/>.</summary>
public enum PinMode : byte
{
    Input = 0,
    InputPullUp = 1,
    InputPullDown = 2,
    Output = 3,
}

/// <summary>One protocol message: its type, sequence number and body (the CRC and COBS live only on the wire).</summary>
public sealed record Frame(MessageType Type, byte Seq, byte[] Body)
{
    /// <summary>Protocol version this host speaks.</summary>
    public const byte ProtocolVersion = 0;

    /// <summary>Largest body a frame carries (type + seq + body + crc = 254 bytes).</summary>
    public const int MaxBody = 250;

    /// <summary>The bytes the CRC covers: type, seq and body.</summary>
    public byte[] Payload()
    {
        var payload = new byte[2 + Body.Length];
        payload[0] = (byte)Type;
        payload[1] = Seq;
        Body.CopyTo(payload, 2);
        return payload;
    }

    /// <summary>The frame as sent: COBS(payload | crc little-endian) followed by 0x00.</summary>
    public byte[] Encode() => Wire(Raw());

    /// <summary>The bytes before COBS: type, seq, body and the CRC (little-endian).</summary>
    public byte[] Raw()
    {
        if (Body.Length > MaxBody)
            throw new ArgumentException(
                $"a {Type} frame carries {Body.Length} body bytes; protocol v0 allows at most {MaxBody}.", nameof(Body));
        var payload = Payload();
        ushort crc = Crc16.Compute(payload);
        var raw = new byte[payload.Length + 2];
        payload.CopyTo(raw, 0);
        raw[^2] = (byte)(crc & 0xFF);
        raw[^1] = (byte)(crc >> 8);
        return raw;
    }

    /// <summary>COBS(<paramref name="block"/>) followed by the 0x00 delimiter.</summary>
    public static byte[] Wire(ReadOnlySpan<byte> block)
    {
        var encoded = Cobs.Encode(block);
        var wire = new byte[encoded.Length + 1];
        encoded.CopyTo(wire, 0);
        return wire;
    }

    /// <summary>
    /// The frame in <paramref name="encoded"/> (one COBS block, without its 0x00 delimiter). False, with a reason
    /// that says what was wrong, when the bytes are not a valid frame (bad COBS, too short, CRC mismatch).
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> encoded, out Frame? frame, out string? error)
    {
        frame = null;
        if (!Cobs.TryDecode(encoded, out var raw, out error))
            return false;
        return TryFromRaw(raw, out frame, out error);
    }

    /// <summary>The frame in <paramref name="raw"/> (type, seq, body, CRC), checking its length and CRC.</summary>
    public static bool TryFromRaw(ReadOnlySpan<byte> raw, out Frame? frame, out string? error)
    {
        frame = null;
        if (raw.Length < 4)
        {
            error = $"frame of {raw.Length} bytes after COBS; the smallest is 4 (type, seq, crc)";
            return false;
        }
        ushort expected = Crc16.Compute(raw[..^2]);
        ushort received = (ushort)(raw[^2] | (raw[^1] << 8));
        if (expected != received)
        {
            error = string.Create(CultureInfo.InvariantCulture,
                $"CRC mismatch: frame says 0x{received:x4}, its bytes give 0x{expected:x4} (type 0x{raw[0]:x2}, {raw.Length} bytes)");
            return false;
        }
        frame = new Frame((MessageType)raw[0], raw[1], raw[2..^2].ToArray());
        error = null;
        return true;
    }
}
