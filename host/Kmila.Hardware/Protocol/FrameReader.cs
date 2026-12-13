namespace Kmila.Hardware.Protocol;

/// <summary>
/// Splits a byte stream into frames at each 0x00. Bytes that do not decode (a board's boot banner, line noise) are
/// reported, not thrown: the next 0x00 resynchronises (docs/PROTOCOLO.md).
/// </summary>
public sealed class FrameReader
{
    private readonly List<byte> _pending = new(260);

    /// <summary>Largest encoded block accepted before the reader drops it as noise.</summary>
    public const int MaxEncoded = 260;

    /// <summary>Feeds <paramref name="bytes"/>; returns the frames completed and the reasons of the blocks dropped.</summary>
    public (IReadOnlyList<Frame> Frames, IReadOnlyList<string> Dropped) Feed(ReadOnlySpan<byte> bytes)
    {
        List<Frame>? frames = null;
        List<string>? dropped = null;
        foreach (byte b in bytes)
        {
            if (b != 0)
            {
                if (_pending.Count == MaxEncoded)
                {
                    (dropped ??= []).Add($"{MaxEncoded} bytes without a 0x00 delimiter (not protocol traffic); dropped");
                    _pending.Clear();
                }
                _pending.Add(b);
                continue;
            }
            if (_pending.Count == 0)
                continue;
            if (Frame.TryDecode(_pending.ToArray(), out var frame, out var error))
                (frames ??= []).Add(frame!);
            else
                (dropped ??= []).Add(error!);
            _pending.Clear();
        }
        return ((IReadOnlyList<Frame>?)frames ?? [], (IReadOnlyList<string>?)dropped ?? []);
    }
}
