namespace Kmila.Hardware.Protocol;

/// <summary>
/// How a link writes and reads its frames: plain over USB, signed over Wi-Fi once AUTH succeeded (revision 2). One
/// implementation per kind; the session swaps them between two frames, never in the middle of one.
/// </summary>
public interface IFrameGuard
{
    /// <summary>Largest COBS block (without its 0x00) a frame of this kind takes.</summary>
    int MaxEncoded { get; }

    /// <summary>The next frame as sent. A signed guard counts it: call it once per frame, in the order they go out.</summary>
    byte[] Encode(Frame frame);

    /// <summary>The next frame received, or false with what was wrong.</summary>
    bool TryDecode(ReadOnlySpan<byte> encoded, out Frame? frame, out string? error);
}

/// <summary>Frames as revisions 0 and 1 send them: COBS(type seq body crc) 0x00.</summary>
public sealed class PlainFrames : IFrameGuard
{
    public static PlainFrames Instance { get; } = new();

    /// <summary>254 bytes of type..crc, plus the COBS code bytes, with margin.</summary>
    public int MaxEncoded => FrameReader.MaxEncoded;

    public byte[] Encode(Frame frame) => frame.Encode();

    public bool TryDecode(ReadOnlySpan<byte> encoded, out Frame? frame, out string? error) =>
        Frame.TryDecode(encoded, out frame, out error);
}

/// <summary>
/// Frames of a signed session (docs/PROTOCOLO.md, «Seguridad»): COBS(type seq body crc tag8) 0x00, where the tag is
/// <see cref="LinkAuth.FrameTag"/> with this side's direction and a counter of the frames sent. A frame whose tag does
/// not check (altered, injected, or repeated: the counter moved on) is refused, and the session must end.
/// </summary>
public sealed class SignedFrames : IFrameGuard
{
    private readonly byte[] _sessionKey;
    private readonly byte _sends;
    private readonly byte _receives;
    private uint _sent;
    private uint _received;

    private SignedFrames(byte[] sessionKey, byte sends, byte receives)
    {
        if (sessionKey.Length != LinkAuth.TagBytes)
            throw new ArgumentException($"a session key has {LinkAuth.TagBytes} bytes; got {sessionKey.Length}.", nameof(sessionKey));
        _sessionKey = sessionKey;
        _sends = sends;
        _receives = receives;
    }

    /// <summary>The host's side: it signs with 'H' and checks the board's 'B'.</summary>
    public static SignedFrames ForHost(byte[] sessionKey) => new(sessionKey, LinkAuth.HostToBoard, LinkAuth.BoardToHost);

    /// <summary>The board's side (the in-memory board of the tests).</summary>
    public static SignedFrames ForBoard(byte[] sessionKey) => new(sessionKey, LinkAuth.BoardToHost, LinkAuth.HostToBoard);

    public int MaxEncoded => FrameReader.MaxEncoded + LinkAuth.FrameTagBytes;

    /// <summary>Frames this side signed so far.</summary>
    public uint Sent => _sent;

    /// <summary>Frames of the other side checked so far.</summary>
    public uint Received => _received;

    public byte[] Encode(Frame frame)
    {
        var raw = frame.Raw();
        var tag = LinkAuth.FrameTag(_sessionKey, _sends, _sent++, raw);
        return Frame.Wire([.. raw, .. tag]);
    }

    public bool TryDecode(ReadOnlySpan<byte> encoded, out Frame? frame, out string? error)
    {
        frame = null;
        if (!Cobs.TryDecode(encoded, out var block, out error))
            return false;
        if (block.Length < 4 + LinkAuth.FrameTagBytes)
        {
            error = $"signed frame of {block.Length} bytes after COBS; the smallest is {4 + LinkAuth.FrameTagBytes} (type, seq, crc, tag)";
            return false;
        }
        var raw = block.AsSpan(0, block.Length - LinkAuth.FrameTagBytes);
        var expected = LinkAuth.FrameTag(_sessionKey, _receives, _received, raw);
        if (!LinkAuth.Same(expected, block.AsSpan(raw.Length)))
        {
            error = $"frame #{_received} of this session (type 0x{raw[0]:x2}, {raw.Length} bytes) does not carry the session's tag: " +
                    "it was altered, injected or repeated on the network";
            return false;
        }
        _received++;
        return Frame.TryFromRaw(raw, out frame, out error);
    }
}
