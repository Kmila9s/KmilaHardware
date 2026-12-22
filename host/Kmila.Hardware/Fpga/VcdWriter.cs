using System.Globalization;
using System.Text;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// The ports of a <see cref="NativeFpga"/> as a VCD (IEEE 1364 §18), for Surfer or Kmila's waveform: the values after each
/// step, only those that changed. Times are integers in <c>timescale</c> units; a step at the time of the one before
/// adds its changes to that instant.
/// </summary>
public sealed class VcdWriter : IDisposable
{
    private readonly TextWriter _out;
    private readonly NativeFpga _fpga;
    private readonly FpgaSignal[] _signals;
    private readonly string[] _ids;
    private readonly uint[][] _words, _last;
    private readonly bool[] _known;
    private ulong? _time;

    /// <param name="output">Where the VCD goes (it is the caller's: not disposed here).</param>
    /// <param name="fpga">The design whose ports it writes.</param>
    /// <param name="scope">The scope's name (the design's top).</param>
    /// <param name="timescale">One unit of time, as VCD writes it (<c>1 ns</c>, <c>1 ps</c>...).</param>
    /// <param name="comment">A line for the header (what the times are).</param>
    public VcdWriter(TextWriter output, NativeFpga fpga, string scope, string timescale, string? comment = null)
    {
        _out = output;
        _fpga = fpga;
        _signals = [.. fpga.Ports];
        _ids = [.. _signals.Select((_, i) => Id(i))];
        _words = [.. _signals.Select(s => new uint[Bitstream.WordsOf(fpga.Width(s))])];
        _last = [.. _words.Select(w => new uint[w.Length])];
        _known = new bool[_signals.Length];
        _out.WriteLine("$date " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) + " $end");
        _out.WriteLine("$version Kmila (kmila-board fpga replay) $end");
        if (comment is not null) _out.WriteLine($"$comment {comment} $end");
        _out.WriteLine($"$timescale {timescale} $end");
        _out.WriteLine($"$scope module {Name(scope)} $end");
        for (int i = 0; i < _signals.Length; i++)
            _out.WriteLine($"$var wire {fpga.Width(_signals[i])} {_ids[i]} {Name(_signals[i].Name)} $end");
        _out.WriteLine("$upscope $end");
        _out.WriteLine("$enddefinitions $end");
    }

    /// <summary>The ports' values now, at <paramref name="time"/> (not before the last one written).</summary>
    public void Sample(ulong time)
    {
        if (_time is { } last && time < last)
            throw new ArgumentOutOfRangeException(nameof(time), time, $"a VCD goes forward in time; the last instant written is {last}");
        bool stamped = _time == time;
        for (int i = 0; i < _signals.Length; i++)
        {
            _fpga.Read(_signals[i], _words[i]);
            if (_known[i] && _words[i].AsSpan().SequenceEqual(_last[i])) continue;
            if (!stamped)
            {
                _out.WriteLine("#" + time.ToString(CultureInfo.InvariantCulture));
                stamped = true;
                _time = time;
            }
            _words[i].CopyTo(_last[i], 0);
            _known[i] = true;
            int width = _fpga.Width(_signals[i]);
            _out.WriteLine(width == 1 ? $"{_words[i][0] & 1}{_ids[i]}" : $"b{Trimmed(FpgaBits.ToText(_words[i], width))} {_ids[i]}");
        }
    }

    public void Dispose() => _out.Flush();

    // VCD identifiers: printable ASCII from '!' (33) to '~' (126), base 94.
    private static string Id(int index)
    {
        var s = new StringBuilder();
        do
        {
            s.Append((char)('!' + index % 94));
            index /= 94;
        } while (index > 0);
        return s.ToString();
    }

    // A reference without spaces (a block's port is u_now.tx_data: kept, the dot is a VCD character).
    private static string Name(string name) => name.Replace(' ', '_');

    // A vector without its leading zeros (VCD extends to the left with 0).
    private static string Trimmed(string bits)
    {
        string t = bits.TrimStart('0');
        return t.Length == 0 ? "0" : t;
    }
}
