using System.Globalization;

namespace Kmila.Hardware.Protocol;

/// <summary>Message types of protocol v0, revisions 0 and 1 (docs/PROTOCOLO.md).</summary>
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
    public byte[] Encode()
    {
        if (Body.Length > MaxBody)
            throw new ArgumentException(
                $"a {Type} frame carries {Body.Length} body bytes; protocol v0 allows at most {MaxBody}.", nameof(Body));
        var payload = Payload();
        ushort crc = Crc16.Compute(payload);
        var withCrc = new byte[payload.Length + 2];
        payload.CopyTo(withCrc, 0);
        withCrc[^2] = (byte)(crc & 0xFF);
        withCrc[^1] = (byte)(crc >> 8);
        var encoded = Cobs.Encode(withCrc);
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
        if (raw.Length < 4)
        {
            error = $"frame of {raw.Length} bytes after COBS; the smallest is 4 (type, seq, crc)";
            return false;
        }
        ushort expected = Crc16.Compute(raw.AsSpan(0, raw.Length - 2));
        ushort received = (ushort)(raw[^2] | (raw[^1] << 8));
        if (expected != received)
        {
            error = string.Create(CultureInfo.InvariantCulture,
                $"CRC mismatch: frame says 0x{received:x4}, its bytes give 0x{expected:x4} (type 0x{raw[0]:x2}, {raw.Length} bytes)");
            return false;
        }
        frame = new Frame((MessageType)raw[0], raw[1], raw[2..^2]);
        error = null;
        return true;
    }
}
