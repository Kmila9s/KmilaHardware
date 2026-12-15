namespace Kmila.Hardware.Protocol;

/// <summary>
/// Splits a byte stream into frames at each 0x00. Bytes that do not decode (a board's boot banner, line noise) are
/// reported, not thrown: the next 0x00 resynchronises (docs/PROTOCOLO.md). <see cref="Guard"/> decides how each
/// frame is read (plain, or signed over Wi-Fi) and may change between two frames, from inside the frame callback.
/// </summary>
public sealed class FrameReader
{
    private readonly List<byte> _pending = new(MaxEncoded + 16);

    /// <summary>Largest plain encoded block accepted before the reader drops it as noise.</summary>
    public const int MaxEncoded = 260;

    /// <summary>How frames are decoded; plain unless the session switched to a signed one.</summary>
    public IFrameGuard Guard { get; set; } = PlainFrames.Instance;

    /// <summary>Feeds <paramref name="bytes"/>; returns the frames completed and the reasons of the blocks dropped.</summary>
    public (IReadOnlyList<Frame> Frames, IReadOnlyList<string> Dropped) Feed(ReadOnlySpan<byte> bytes)
    {
        List<Frame>? frames = null;
        List<string>? dropped = null;
        Feed(bytes, f => (frames ??= []).Add(f), d => (dropped ??= []).Add(d));
        return ((IReadOnlyList<Frame>?)frames ?? [], (IReadOnlyList<string>?)dropped ?? []);
    }

    /// <summary>
    /// Feeds <paramref name="bytes"/>, calling <paramref name="onFrame"/> for each frame as soon as it completes, so a
    /// frame that switches <see cref="Guard"/> (AUTH_OK) takes effect for the very next one in the same bytes.
    /// </summary>
    public void Feed(ReadOnlySpan<byte> bytes, Action<Frame> onFrame, Action<string> onDropped)
    {
        foreach (byte b in bytes)
        {
            if (b != 0)
            {
                int max = Guard.MaxEncoded;
                if (_pending.Count >= max)
                {
                    onDropped($"{max} bytes without a 0x00 delimiter (not protocol traffic); dropped");
                    _pending.Clear();
                }
                _pending.Add(b);
                continue;
            }
            if (_pending.Count == 0)
                continue;
            var block = _pending.ToArray();
            _pending.Clear();
            if (Guard.TryDecode(block, out var frame, out var error))
                onFrame(frame!);
            else
                onDropped(error!);
        }
    }
}
