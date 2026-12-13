using System.Collections.Concurrent;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Protocol;
using Kmila.Shared.Services.VisualRun;

namespace Kmila.Hardware.Bridge;

/// <summary>
/// Feeds one physical 7-segment display from the design's outputs, read the way Visual mode's widgets read them
/// (<c>seven-seg</c>, <c>seven-seg-bank</c>: same pins, modes, bit order and polarity), so the board shows what the
/// widget would. The board scans the display itself (docs/PROTOCOLO.md, «Displays»):
/// <list type="bullet">
/// <item>mux: every change of (segments, selected digits) is queued in order and sent as DISPLAY_FEED; the board keeps
/// each digit's last segments (persistence) like the widget does. If the link cannot keep up, the oldest states are
/// merged away and counted.</item>
/// <item>raw, hex, dec: the digits' segments are sent as DISPLAY_DIGITS, only the latest when they change.</item>
/// </list>
/// <see cref="Sample"/> runs on the engine's loop; <see cref="TakeFeed"/> and <see cref="TakeDigits"/> on the sender.
/// </summary>
public sealed class DisplayFeeder
{
    /// <summary>States of a multiplexed display waiting for the link before the oldest are merged away.</summary>
    public const int MaxPendingStates = 4096;

    private static readonly string[] SegmentNames = ["a", "b", "c", "d", "e", "f", "g"];

    private readonly MapDisplay _display;
    private readonly Func<string, string> _readBinding;
    private readonly Func<string, string> _readPort;
    private readonly string[] _watched;
    private readonly string?[] _lastWatched;
    private readonly ConcurrentQueue<(byte Segments, byte Selected)> _feed = new();
    private (byte Segments, byte Selected)? _lastState;
    private byte[]? _lastDigits;
    private byte[]? _pendingDigits;
    private long _merged;
    private long _states;

    /// <param name="id">The display's number on the board.</param>
    /// <param name="display">The map's display (already validated).</param>
    /// <param name="readBinding">A binding's current value (VisualRunCoordinator.LatestSlicedValue).</param>
    /// <param name="readPort">A whole port's current value (VisualRunCoordinator.LatestPortValue), to skip unchanged frames.</param>
    public DisplayFeeder(byte id, MapDisplay display, Func<string, string> readBinding, Func<string, string> readPort)
    {
        Id = id;
        _display = display;
        _readBinding = readBinding;
        _readPort = readPort;
        _watched = [.. display.Bindings.Values.Select(b => PinMap.SplitPort(b).Name).Distinct(StringComparer.OrdinalIgnoreCase)];
        _lastWatched = new string?[_watched.Length];
    }

    public byte Id { get; }

    /// <summary>States of a multiplexed display merged away because the link could not keep up.</summary>
    public long Merged => Interlocked.Read(ref _merged);

    /// <summary>Changes the design made to the display (states of a mux display, digit sets of the others).</summary>
    public long Changes => Interlocked.Read(ref _states);

    /// <summary>What the board must be told to drive this display.</summary>
    public static DisplayConfig ConfigFor(byte id, MapDisplay d, BoardModel board)
    {
        byte Number(string pin) => (byte)board.Pin(pin)!.Number;
        var segments = new byte[8];
        for (int i = 0; i < 8; i++)
            segments[i] = i < d.SegmentPins.Count ? Number(d.SegmentPins[i]) : Messages.NoPin;
        byte[] digits = d.DigitPins.Count == 0 ? [Messages.NoPin] : [.. d.DigitPins.Select(Number)];
        bool segmentsLow = d.SegmentsActiveLow ?? d.DesignSegmentsActiveLow;
        // A mux design was written for its board's digit drivers; otherwise an anode display takes a PNP (selected low).
        bool digitsLow = d.DigitsActiveLow ?? (d.IsMux ? d.Config.SelectActiveLow : d.DesignSegmentsActiveLow);
        var flags = (segmentsLow ? DisplayFlags.SegmentsActiveLow : 0)
                    | (digitsLow ? DisplayFlags.DigitsActiveLow : 0)
                    | (d.IsMux && d.Config.Persistence ? DisplayFlags.Persistence : 0)
                    | (d.Trace ? DisplayFlags.Trace : 0);
        return new DisplayConfig(id, flags, (ushort)d.RefreshHz, segments, digits);
    }

    /// <summary>
    /// Reads the design's outputs (the engine's loop, after a tick) and queues what changed. Returns true when there is
    /// something to send.
    /// </summary>
    public bool Sample()
    {
        bool changed = false;
        for (int i = 0; i < _watched.Length; i++)
        {
            string value = _readPort(_watched[i]);
            if (!string.Equals(value, _lastWatched[i], StringComparison.Ordinal))
            {
                _lastWatched[i] = value;
                changed = true;
            }
        }
        if (!changed)
            return false;

        if (_display.IsMux)
        {
            var state = (MuxSegments(), MuxSelected());
            if (state == _lastState)
                return false;
            _lastState = state;
            _feed.Enqueue(state);
            Interlocked.Increment(ref _states);
            while (_feed.Count > MaxPendingStates && _feed.TryDequeue(out _))
                Interlocked.Increment(ref _merged);
            return true;
        }

        var digits = Digits();
        if (_lastDigits is not null && digits.AsSpan().SequenceEqual(_lastDigits))
            return false;
        _lastDigits = digits;
        Interlocked.Increment(ref _states);
        Volatile.Write(ref _pendingDigits, digits);
        return true;
    }

    /// <summary>The mux states waiting, oldest first, at most <paramref name="max"/> (sender thread).</summary>
    public List<(byte Segments, byte Selected)> TakeFeed(int max = Messages.MaxFeedEntries)
    {
        var states = new List<(byte, byte)>();
        while (states.Count < max && _feed.TryDequeue(out var s))
            states.Add(s);
        return states;
    }

    /// <summary>The latest digits not yet sent, or null (sender thread).</summary>
    public byte[]? TakeDigits() => Interlocked.Exchange(ref _pendingDigits, null);

    // ---- The widgets' reading of the design (SevenSegmentWidget, SevenSegmentBankWidget) ----

    /// <summary>A segment line as the widget reads it: its last character is '1', inverted for a common anode.</summary>
    public static bool Lit(string value, bool anode) => !string.IsNullOrEmpty(value) && (value[^1] == '1') != anode;

    /// <summary>Seven characters a…g (MSB = a) as segments lit (bit 0 = a).</summary>
    public static byte LitMask(string abcdefg, bool anode)
    {
        byte mask = 0;
        for (int s = 0; s < 7; s++)
            if (s < abcdefg.Length && (abcdefg[s] == '1') != anode)
                mask |= (byte)(1 << s);
        return mask;
    }

    /// <summary>A decoded digit (hex or dec) as segments lit; blank (0) when the widget would blank it.</summary>
    public static byte Decoded(string nibble, string mode)
    {
        int value = SevenSegPatterns.DecodeNibble(nibble, mode);
        return value < 0 ? (byte)0 : (byte)SevenSegPatterns.HexPatterns[value & 0xF];
    }

    private string Read(string widgetPin) =>
        _display.Bindings.TryGetValue(widgetPin, out string? binding) && !string.IsNullOrEmpty(binding) ? _readBinding(binding) : "";

    private bool Anode => _display.DesignSegmentsActiveLow;

    private byte MuxSegments()
    {
        if (_display.Config.Wiring == "packed")
        {
            string seg = Read("seg");
            return LitMask(seg.Length >= 7 ? seg[..7] : seg.PadLeft(7, '0'), Anode);
        }
        byte mask = 0;
        for (int s = 0; s < 7; s++)
            if (Lit(Read(SegmentNames[s]), Anode))
                mask |= (byte)(1 << s);
        return mask;
    }

    private byte MuxSelected()
    {
        int n = _display.Digits;
        char want = _display.Config.SelectActiveLow ? '0' : '1';
        byte mask = 0;
        if (_display.Config.Wiring == "explicit")
        {
            for (int d = 0; d < n; d++)
                if (Read($"an{d}") is { Length: > 0 } v && v[^1] == want)
                    mask |= (byte)(1 << d);
            return mask;
        }
        string sel = Read("sel");
        if (sel.Length == 0)
            return 0;
        string padded = sel.Length >= n ? sel : sel.PadLeft(n, '0');
        for (int d = 0; d < n; d++)
            if (padded[n - 1 - d] == want) // MSB first: character 0 is the leftmost digit, n - 1
                mask |= (byte)(1 << d);
        return mask;
    }

    private byte[] Digits()
    {
        int n = _display.Digits;
        var digits = new byte[n];
        string mode = _display.Config.Mode;
        if (!_display.IsBank)
        {
            if (mode == "raw")
            {
                for (int s = 0; s < 7; s++)
                    if (Lit(Read(SegmentNames[s]), Anode))
                        digits[0] |= (byte)(1 << s);
                if (Lit(Read("dp"), Anode))
                    digits[0] |= 0x80;
                return digits;
            }
            digits[0] = Decoded(Read("value"), mode);
            // A blank digit blanks dp too; otherwise the widget lights dp with '1', whatever the polarity.
            if (digits[0] != 0 && Read("dp") is { Length: > 0 } dp && dp[^1] == '1')
                digits[0] |= 0x80;
            return digits;
        }
        int width = mode == "raw" ? 7 : 4;
        string value = Read("value");
        string padded = value.Length >= n * width ? value[^(n * width)..] : value.PadLeft(n * width, '0');
        for (int d = 0; d < n; d++)
        {
            // MSB first: the leftmost slice is digit n - 1.
            string slice = padded.Substring((n - 1 - d) * width, width);
            digits[d] = mode == "raw" ? LitMask(slice, Anode) : Decoded(slice, mode);
        }
        return digits;
    }
}
