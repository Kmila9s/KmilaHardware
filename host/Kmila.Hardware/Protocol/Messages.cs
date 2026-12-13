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

/// <summary>What a board says about itself.</summary>
public sealed record BoardHello(byte ProtocolVersion, Version Firmware, FirmwareVariant Variant, string BoardId);

/// <summary>An edge of an input pin, stamped with the board's microsecond clock.</summary>
public sealed record InputEvent(byte Pin, bool High, uint TimestampMicros);

/// <summary>A log line of a debug-variant board.</summary>
public sealed record BoardLog(byte Level, string Text);

/// <summary>Counters of a debug-variant board.</summary>
public sealed record BoardStats(uint FramesOk, uint FramesBadCrc, uint Writes, uint Edges);

/// <summary>Builds and reads the bodies of protocol v0 (docs/PROTOCOLO.md). Every parse names what was wrong.</summary>
public static class Messages
{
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

    public static BoardHello ParseHelloReply(Frame f)
    {
        Expect(f, MessageType.HelloReply, minLength: 6);
        int n = f.Body[5];
        if (f.Body.Length != 6 + n)
            throw Bad(f, $"announces a board id of {n} bytes but carries {f.Body.Length - 6}");
        return new BoardHello(f.Body[0], new Version(f.Body[1], f.Body[2], f.Body[3]),
            f.Body[4] switch
            {
                0 => FirmwareVariant.Raw,
                1 => FirmwareVariant.Debug,
                var v => throw Bad(f, $"variant {v} is neither 0 (raw) nor 1 (debug)"),
            },
            Encoding.ASCII.GetString(f.Body, 6, n));
    }

    public static (byte OrderSeq, AckStatus Status) ParseAck(Frame f)
    {
        Expect(f, MessageType.Ack, exactLength: 2);
        return (f.Body[0], (AckStatus)f.Body[1]);
    }

    public static InputEvent ParseInput(Frame f)
    {
        Expect(f, MessageType.Input, exactLength: 6);
        return new InputEvent(f.Body[0], f.Body[1] != 0, BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(2)));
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
        Expect(f, MessageType.Stats, exactLength: 16);
        var b = f.Body.AsSpan();
        return new BoardStats(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[8..]), BinaryPrimitives.ReadUInt32LittleEndian(b[12..]));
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
        AckStatus.BadArgument => "the board received a pin mode or level out of range",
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
