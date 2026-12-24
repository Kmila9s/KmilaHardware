using System.Globalization;
using System.Text;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// The ports of a <see cref="NativeFpga"/> as a VCD (IEEE 1364 §18), for Surfer or Kmila's waveform: the values after each
/// step, only those that changed. Times are integers in <c>timescale</c> units; a step at the time of the one before
/// adds its changes to that instant. A port with an enable shows what the design drives, 'z' where it releases a bit;
/// an inout also has <c>&lt;name&gt;_outside</c>, the value from outside that it reads where released (D-HW38).
/// </summary>
public sealed class VcdWriter : IDisposable
{
    private readonly TextWriter _out;
    private readonly NativeFpga _fpga;
    private readonly FpgaSignal[] _signals;
    private readonly FpgaSignal?[] _enables;  // per signal, the enable of a port with one
    private readonly string[] _names, _ids;
    private readonly uint[][] _words, _last, _enableWords, _lastEnable;
    private readonly int[] _widths;
    private readonly char[] _bits;  // a vector's text, reused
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
        var columns = new List<(string Name, FpgaSignal Signal, FpgaSignal? Enable)>();
        foreach (var port in fpga.Ports)
        {
            if (fpga.DriverOf(port) is not var (data, enable)) { columns.Add((port.Name, port, null)); continue; }
            columns.Add((port.Name, data, enable));
            if (port.Direction == FpgaDirection.Inout) columns.Add(($"{port.Name}_outside", port, null));
        }
        _names = [.. columns.Select(c => c.Name)];
        _signals = [.. columns.Select(c => c.Signal)];
        _enables = [.. columns.Select(c => c.Enable)];
        _ids = [.. _signals.Select((_, i) => Id(i))];
        _widths = [.. _signals.Select(fpga.Width)];
        _bits = new char[Math.Max(1, _widths.DefaultIfEmpty(1).Max())];
        _words = [.. _widths.Select(w => new uint[Bitstream.WordsOf(w)])];
        _last = [.. _words.Select(w => new uint[w.Length])];
        _enableWords = [.. _enables.Select((e, i) => e is null ? [] : new uint[_words[i].Length])];
        _lastEnable = [.. _enableWords.Select(w => new uint[w.Length])];
        _known = new bool[_signals.Length];
        _out.WriteLine("$date " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) + " $end");
        _out.WriteLine("$version Kmila (kmila-board fpga replay) $end");
        if (comment is not null) _out.WriteLine($"$comment {comment} $end");
        _out.WriteLine($"$timescale {timescale} $end");
        _out.WriteLine($"$scope module {Name(scope)} $end");
        for (int i = 0; i < _signals.Length; i++)
            _out.WriteLine($"$var wire {_widths[i]} {_ids[i]} {Name(_names[i])} $end");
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
            if (_enables[i] is { } enable) _fpga.Read(enable, _enableWords[i]);
            if (_known[i] && _words[i].AsSpan().SequenceEqual(_last[i]) && _enableWords[i].AsSpan().SequenceEqual(_lastEnable[i])) continue;
            if (!stamped)
            {
                _out.WriteLine("#" + time.ToString(CultureInfo.InvariantCulture));
                stamped = true;
                _time = time;
            }
            _words[i].CopyTo(_last[i], 0);
            _enableWords[i].CopyTo(_lastEnable[i], 0);
            _known[i] = true;
            if (_enables[i] is null) WriteValue(_words[i], _widths[i]);
            else WriteValue(_words[i], _enableWords[i], _widths[i]);
            _out.WriteLine(_ids[i]);
        }
    }

    // A scalar as 0 or 1 before its id; a vector as b, its bits without the leading zeros (VCD extends to the left with 0)
    // and a space. Written into the output as is: a busy design changes signals millions of times.
    private void WriteValue(uint[] words, int width)
    {
        if (width == 1)
        {
            _out.Write((words[0] & 1) != 0 ? '1' : '0');
            return;
        }
        int n = 0;
        for (int bit = width - 1; bit >= 0; bit--)
        {
            bool one = (words[bit / 32] >> (bit % 32) & 1) != 0;
            if (one || n > 0) _bits[n++] = one ? '1' : '0';
        }
        _out.Write('b');
        if (n == 0) _out.Write('0');
        else _out.Write(_bits, 0, n);
        _out.Write(' ');
    }

    // A port with an enable: every bit, 'z' where released (no leading zeros dropped: VCD would extend a 'z' to the left).
    private void WriteValue(uint[] words, uint[] enable, int width)
    {
        for (int bit = width - 1, n = 0; bit >= 0; bit--, n++)
            _bits[n] = (enable[bit / 32] >> (bit % 32) & 1) == 0 ? 'z' : (words[bit / 32] >> (bit % 32) & 1) != 0 ? '1' : '0';
        if (width == 1)
        {
            _out.Write(_bits[0]);
            return;
        }
        _out.Write('b');
        _out.Write(_bits, 0, width);
        _out.Write(' ');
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
}

/// <summary>
/// A replay's steps (<see cref="FpgaReplay.Run"/>) into a VCD file: a board's timer gives each half period its time (in
/// ps); without one (as fast as it went, free, or recorded on the PC) a unit is half a cycle, and the file says so.
/// </summary>
public sealed class ReplayVcd : IDisposable
{
    private readonly StreamWriter _file;
    private readonly VcdWriter _vcd;
    private readonly ulong _half;
    private readonly bool _clocked;
    private ulong _halves;

    public ReplayVcd(string path, NativeFpga fpga, RecordingInfo info)
    {
        Path = path;
        _file = new StreamWriter(path);
        string scope = System.IO.Path.GetFileNameWithoutExtension(fpga.Origin);
        if (info.BoardRun is { Mode: Protocol.FpgaRunMode.Timer, MilliHz: > 0 } run)
        {
            _vcd = new VcdWriter(_file, fpga, scope, "1 ps", string.Create(CultureInfo.InvariantCulture, $"the board's timer at {run.MilliHz / 1000.0:0.###} Hz"));
            _half = 500_000_000_000_000UL / run.MilliHz;  // half a period in ps
        }
        else
        {
            _vcd = new VcdWriter(_file, fpga, scope, "1 ns", "no real-time clock (as fast as it went, free, or recorded on the PC): one unit is half a cycle");
            _half = 1;
        }
        _clocked = info.ClockPort is not null;
    }

    public string Path { get; }

    /// <summary>For <see cref="FpgaReplay.Run"/>'s onStep: the ports after the step, at its time.</summary>
    public void Step(ulong cycles, FpgaStep step)
    {
        if (step is FpgaStep.Rise or FpgaStep.Fall || step == FpgaStep.Settle && !_clocked) _halves++;
        _vcd.Sample(_halves * _half);
    }

    public void Dispose()
    {
        _vcd.Dispose();
        _file.Dispose();
    }
}
