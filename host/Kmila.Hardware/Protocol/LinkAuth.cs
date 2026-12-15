using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Kmila.Hardware.Protocol;

/// <summary>
/// The arithmetic of a signed session over Wi-Fi (revision 2; docs/PROTOCOLO.md, «Seguridad»): HMAC-SHA256 over the
/// board's challenge and the host's nonce, the session key, and each frame's 8-byte tag. The same formulas are in
/// conformance/auth.txt, written by gen_frames.py with Python's hmac, and the firmware uses mbedTLS.
/// </summary>
public static class LinkAuth
{
    /// <summary>Bytes of an HMAC-SHA256 tag (AUTH and AUTH_OK).</summary>
    public const int TagBytes = 32;
    /// <summary>Bytes of the tag each signed frame carries.</summary>
    public const int FrameTagBytes = 8;
    /// <summary>Direction byte of the frames the host sends.</summary>
    public const byte HostToBoard = (byte)'H';
    /// <summary>Direction byte of the frames the board sends.</summary>
    public const byte BoardToHost = (byte)'B';

    private static readonly byte[] HostLabel = Encoding.ASCII.GetBytes("kmila-auth-h");
    private static readonly byte[] BoardLabel = Encoding.ASCII.GetBytes("kmila-auth-b");
    private static readonly byte[] SessionLabel = Encoding.ASCII.GetBytes("kmila-session");

    /// <summary>A new random pairing key.</summary>
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(Messages.PairingKeyBytes);

    /// <summary>A new random nonce for AUTH.</summary>
    public static byte[] NewNonce() => RandomNumberGenerator.GetBytes(Messages.NonceBytes);

    /// <summary>The host's proof: HMAC(key, "kmila-auth-h" | board nonce | host nonce).</summary>
    public static byte[] HostTag(ReadOnlySpan<byte> key, ReadOnlySpan<byte> boardNonce, ReadOnlySpan<byte> hostNonce) =>
        Hmac(key, HostLabel, boardNonce, hostNonce);

    /// <summary>The board's proof: HMAC(key, "kmila-auth-b" | host nonce | board nonce).</summary>
    public static byte[] BoardTag(ReadOnlySpan<byte> key, ReadOnlySpan<byte> boardNonce, ReadOnlySpan<byte> hostNonce) =>
        Hmac(key, BoardLabel, hostNonce, boardNonce);

    /// <summary>The session key: HMAC(key, "kmila-session" | board nonce | host nonce).</summary>
    public static byte[] SessionKey(ReadOnlySpan<byte> key, ReadOnlySpan<byte> boardNonce, ReadOnlySpan<byte> hostNonce) =>
        Hmac(key, SessionLabel, boardNonce, hostNonce);

    /// <summary>A frame's tag: the first 8 bytes of HMAC(session key, direction | n (u32 LE) | type seq body crc).</summary>
    public static byte[] FrameTag(ReadOnlySpan<byte> sessionKey, byte direction, uint n, ReadOnlySpan<byte> raw)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = direction;
        BinaryPrimitives.WriteUInt32LittleEndian(header[1..], n);
        return Hmac(sessionKey, header, raw, [])[..FrameTagBytes];
    }

    /// <summary>Compares two tags in constant time.</summary>
    public static bool Same(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => CryptographicOperations.FixedTimeEquals(a, b);

    private static byte[] Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        var data = new byte[a.Length + b.Length + c.Length];
        a.CopyTo(data);
        b.CopyTo(data.AsSpan(a.Length));
        c.CopyTo(data.AsSpan(a.Length + b.Length));
        return HMACSHA256.HashData(key, data);
    }
}
