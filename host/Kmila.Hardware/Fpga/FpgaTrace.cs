using System.Globalization;
using System.Text;

namespace Kmila.Hardware.Fpga;

public sealed record TracePort(string Name, PortDirection Direction, int Width);

/// <summary>A port's new value: its bits, most significant first, as the reference wrote them (0, 1, U, X, Z, …).</summary>
public readonly record struct TraceChange(int Port, string Bits);

/// <summary>The ports that changed in one delta cycle of the reference: <paramref name="Delta"/> counts from 0 within the instant.</summary>
public sealed record TraceStep(long TimeFs, int Delta, IReadOnlyList<TraceChange> Changes);

/// <summary>
/// The ports of a design under test along a run of its testbench (docs/KVFPGA.md «Comparación con GHDL»): every port at
/// elaboration, before the deltas of time 0, then every delta cycle where some port changes, with the new values.
/// Text, one item per line (<c>+&lt;delta&gt;</c> only after delta 0):
/// <code>
/// # comments
/// port &lt;name&gt; in|out &lt;width&gt;
/// inout &lt;name&gt; &lt;width&gt;
/// i &lt;port index&gt; &lt;bits&gt;
/// t &lt;femtoseconds&gt; [+&lt;delta&gt;]
/// &lt;port index&gt; &lt;bits&gt;
/// </code>
/// </summary>
public sealed class FpgaTrace(IReadOnlyList<string> comments, IReadOnlyList<TracePort> ports, IReadOnlyList<TraceChange> initial, IReadOnlyList<TraceStep> steps)
{
    public IReadOnlyList<string> Comments { get; } = comments;
    public IReadOnlyList<TracePort> Ports { get; } = ports;

    /// <summary>The ports at elaboration (empty when unknown): the inputs the FPGA powers up with, the outputs expected until they change.</summary>
    public IReadOnlyList<TraceChange> Initial { get; } = initial;

    public IReadOnlyList<TraceStep> Steps { get; } = steps;

    public string ToText()
    {
        var s = new StringBuilder();
        foreach (var c in Comments) s.Append("# ").Append(c).Append('\n');
        foreach (var p in Ports)
            if (p.Direction == PortDirection.Inout) s.Append(CultureInfo.InvariantCulture, $"inout {p.Name} {p.Width}\n");
            else s.Append(CultureInfo.InvariantCulture, $"port {p.Name} {Text(p.Direction)} {p.Width}\n");
        foreach (var c in Initial) s.Append(CultureInfo.InvariantCulture, $"i {c.Port} {c.Bits}\n");
        foreach (var step in Steps)
        {
            if (step.Delta == 0) s.Append(CultureInfo.InvariantCulture, $"t {step.TimeFs}\n");
            else s.Append(CultureInfo.InvariantCulture, $"t {step.TimeFs} +{step.Delta}\n");
            foreach (var c in step.Changes) s.Append(CultureInfo.InvariantCulture, $"{c.Port} {c.Bits}\n");
        }
        return s.ToString();
    }

    public static FpgaTrace Parse(string text, string origin)
    {
        var comments = new List<string>();
        var ports = new List<TracePort>();
        var initial = new List<TraceChange>();
        var steps = new List<TraceStep>();
        List<TraceChange>? changes = null;
        (long Fs, int Delta) time = (-1, 0);
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (line.Length == 0) continue;
            string where = $"{origin}:{i + 1}";
            if (line.StartsWith("# ", StringComparison.Ordinal)) { comments.Add(line[2..]); continue; }
            var f = line.Split(' ');
            if (f[0] == "port" && f.Length == 4 && steps.Count == 0 && changes is null)
            {
                var dir = f[2] switch
                {
                    "in" => PortDirection.Input,
                    "out" => PortDirection.Output,
                    _ => throw new FormatException($"{where}: port {f[1]}: expected in or out, got \"{f[2]}\"."),
                };
                ports.Add(new TracePort(f[1], dir, Number(f[3], where)));
            }
            else if (f[0] == "inout" && f.Length == 3 && steps.Count == 0 && changes is null)
                ports.Add(new TracePort(f[1], PortDirection.Inout, Number(f[2], where)));
            else if (f[0] == "i" && f.Length == 3 && changes is null)
            {
                int port = int.Parse(f[1], NumberStyles.None, CultureInfo.InvariantCulture);
                if (port >= ports.Count)
                    throw new FormatException($"{where}: port {port} does not exist; the trace declares {ports.Count}.");
                initial.Add(new TraceChange(port, f[2]));
            }
            else if (f[0] == "t" && (f.Length == 2 || f.Length == 3 && f[2].StartsWith('+')))
            {
                (long Fs, int Delta) t = (long.Parse(f[1], NumberStyles.None, CultureInfo.InvariantCulture),
                    f.Length == 3 ? int.Parse(f[2][1..], NumberStyles.None, CultureInfo.InvariantCulture) : 0);
                if (t.CompareTo(time) <= 0)
                    throw new FormatException($"{where}: cycle {Cycle(t)} is not after {Cycle(time)}.");
                if (changes is not null) steps.Add(new TraceStep(time.Fs, time.Delta, changes));
                time = t;
                changes = [];
            }
            else if (f.Length == 2 && changes is not null && int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            {
                if (port >= ports.Count)
                    throw new FormatException($"{where}: port {port} does not exist; the trace declares {ports.Count}.");
                changes.Add(new TraceChange(port, f[1]));
            }
            else
                throw new FormatException($"{where}: expected 'port <name> in|out <width>', 'inout <name> <width>', 'i <port> <bits>', 't <fs> [+<delta>]' or '<port> <bits>'; got \"{line}\".");
        }
        if (changes is not null) steps.Add(new TraceStep(time.Fs, time.Delta, changes));
        return new FpgaTrace(comments, ports, initial, steps);
    }

    private static string Cycle((long Fs, int Delta) t) => $"{t.Fs} fs +{t.Delta}";

    /// <summary>A direction as the trace writes it: in, out or inout.</summary>
    internal static string Text(PortDirection direction) => direction switch
    {
        PortDirection.Input => "in",
        PortDirection.Inout => "inout",
        _ => "out",
    };

    private static int Number(string text, string where) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v > 0
            ? v
            : throw new FormatException($"{where}: expected a positive width, got \"{text}\".");
}

/// <summary>One output that differs from the reference at the end of an interval between input changes.</summary>
public sealed record TraceMismatch(string Port, long TimeFs, int Interval, string Expected, string Got);

/// <summary>
/// The result of replaying a trace: intervals run, output values compared, reference values that were not 0/1 (not
/// compared, D-HW25), input bits that were not 0/1 (fed as 0), every mismatch, and how many of the values compared had
/// a bit the design had to release ('Z', or a weak H/L: D-HW38).
/// </summary>
public sealed record TraceReport(int Intervals, int Compared, int Unknown, int UnknownInputs, IReadOnlyList<TraceMismatch> Mismatches, int Released = 0)
{
    public bool Matches => Mismatches.Count == 0;

    /// <summary>The report in words: counts, the first <paramref name="limit"/> mismatches and the usual causes.</summary>
    public string Describe(int limit = 20)
    {
        var s = new StringBuilder().Append(CultureInfo.InvariantCulture,
            $"{Intervals} intervals, {Compared} output values compared, {Unknown} reference values not 0/1 (not compared), " +
            $"{UnknownInputs} input values not 0/1 (fed as 0); {Mismatches.Count} differ");
        if (Released > 0)
            s.Append(CultureInfo.InvariantCulture, $"; {Released} of the values compared have a bit released (Z)");
        foreach (var m in Mismatches.Take(limit))
            s.Append(CultureInfo.InvariantCulture, $"\n  {m.Port} at {m.TimeFs / 1_000_000.0:0.###} ns (interval {m.Interval}): expected {m.Expected}, got {m.Got}");
        if (Mismatches.Count > limit)
            s.Append(CultureInfo.InvariantCulture, $"\n  … and {Mismatches.Count - limit} more");
        if (!Matches)
            s.Append("\n  Usual causes of simulation ≠ synthesis: an incomplete sensitivity list, an initial value the synthesis drops, " +
                     "an 'after' longer than the interval, an unintended latch, generics the testbench sets.");
        return s.ToString();
    }
}

/// <summary>
/// Replays a trace's inputs on the virtual FPGA and compares its outputs with the trace's at the end of each interval
/// between instants with input changes (docs/KVFPGA.md «Comparación con GHDL»): the values within an instant, and an
/// 'after' shorter than the interval, do not count. The inputs of each delta cycle are applied in order, each settled
/// before the next: a data change one delta after a clock edge comes after the edge, as in the reference. The FPGA
/// powers up with the inputs at elaboration. A bit that leaves a value other than 0/1 (U, X) is never an edge, since
/// rising_edge needs a known value before: such bits take their new value first, without edges, and the rest after.
/// A port with an enable (D-HW38) is compared bit by bit: an expected 'Z', 'H', 'L' or 'W' (no strong driver) wants the
/// bit released; an expected 0 or 1 wants a tri-state output to drive it, and an inout's pad (enable ? data : outside)
/// to read it. An inout's value in the trace is also its outside value, fed as an input.
/// </summary>
public static class TraceReplay
{
    /// <summary>
    /// Replays <paramref name="trace"/>'s inputs on <paramref name="fpga"/> and compares its outputs at the end of each
    /// interval. With <paramref name="blocks"/>, each rising edge of the input <paramref name="clock"/> is the blocks'
    /// edge (<see cref="NativeBlocks.RisingEdge"/>, D-HW31): they sample the design as it was before the step, as a
    /// simulator's process does at the edge's delta.
    /// </summary>
    public static TraceReport Run(NativeFpga fpga, FpgaTrace trace, string origin, NativeBlocks? blocks = null, string? clock = null)
    {
        var map = trace.Ports.Select(p => fpga.FindPort(p.Name)
            ?? throw new KvfpgaException($"{origin}: the trace has port {p.Name}, the design does not (it has {string.Join(", ", fpga.Ports.Select(q => q.Name))}).")).ToList();
        int clockPort = -1;
        if (blocks is not null)
        {
            clockPort = trace.Ports.ToList().FindIndex(p => p.Name == clock && p.Direction == PortDirection.Input && p.Width == 1);
            if (clockPort < 0)
                throw new KvfpgaException($"{origin}: the blocks take their edge with the clock, and the trace has no 1-bit input '{clock}' " +
                                          $"(its inputs are {string.Join(", ", trace.Ports.Where(p => p.Direction == PortDirection.Input).Select(p => p.Name))}).");
        }
        for (int i = 0; i < map.Count; i++)
            if (!Fits(trace.Ports[i].Direction, map[i].Direction))
                throw new KvfpgaException($"{origin}: the trace has {trace.Ports[i].Name} as {FpgaTrace.Text(trace.Ports[i].Direction)}; in the design it is " +
                                          $"{FpgaDirectionText(map[i].Direction)}: trace and design come from different sources.");
        var outputs = Enumerable.Range(0, trace.Ports.Count).Where(i => trace.Ports[i].Direction != PortDirection.Input).ToList();
        // Per output: the reference as words, or null when it is not 0/1 (or not known yet), and as text (for a port with
        // an enable); buffers to read into; the data and enable of a port with one.
        var expected = new uint[]?[trace.Ports.Count];
        var expectedText = new string?[trace.Ports.Count];
        var notBinary = new bool[trace.Ports.Count];
        var got = trace.Ports.Select(p => new uint[Bitstream.WordsOf(p.Width)]).ToArray();
        var drivers = map.Select(fpga.DriverOf).ToArray();
        var gotEnable = trace.Ports.Select((p, i) => drivers[i] is null ? [] : new uint[Bitstream.WordsOf(p.Width)]).ToArray();
        // An inout's own vector is its outside value (what Feed set), read back for its pad.
        var outside = trace.Ports.Select(p => p.Direction == PortDirection.Inout ? new uint[Bitstream.WordsOf(p.Width)] : []).ToArray();
        var last = new string?[trace.Ports.Count];  // each input's last value in the trace (null: none yet, as U)
        var mismatches = new List<TraceMismatch>();
        int intervals = 0, compared = 0, unknown = 0, unknownInputs = 0, released = 0;
        bool started = false;

        // A port with an enable is compared by its text (CompareDriven); the others as words.
        void Expect(int port, string bits)
        {
            expectedText[port] = bits;
            if (drivers[port] is null) expected[port] = FpgaBits.FromText(bits, trace.Ports[port].Width, out notBinary[port]);
        }

        // A value from outside: an input's, or an inout's outside value.
        void Feed(int port, string bits, bool count)
        {
            var words = FpgaBits.FromText(bits, trace.Ports[port].Width, out bool unknownInput);
            fpga.Set(map[port], words);
            if (unknownInput && count) unknownInputs++;
        }

        // A port with an enable, bit by bit (see the class).
        void CompareDriven(int o, long time)
        {
            string bits = expectedText[o]!;
            int width = trace.Ports[o].Width;
            var (data, enable) = drivers[o]!.Value;
            fpga.Read(data, got[o]);
            fpga.Read(enable, gotEnable[o]);
            bool any = false, differs = false, releases = false, inout = trace.Ports[o].Direction == PortDirection.Inout;
            if (inout) fpga.Read(map[o], outside[o]);
            for (int i = 0; i < width && i < bits.Length; i++)
            {
                char e = bits[bits.Length - 1 - i];
                bool on = FpgaBits.Bit(gotEnable[o], i), d = FpgaBits.Bit(got[o], i);
                if (e is 'Z' or 'z' or 'H' or 'h' or 'L' or 'l' or 'W' or 'w') { any = releases = true; differs |= on; }
                else if (e is '0' or '1')
                {
                    any = true;
                    differs |= inout ? (on ? d : FpgaBits.Bit(outside[o], i)) != (e == '1') : !on || d != (e == '1');
                }
            }
            if (!any) { unknown++; return; }
            compared++;
            if (releases) released++;
            if (differs) mismatches.Add(new TraceMismatch(trace.Ports[o].Name, time, intervals, bits, FpgaBits.ToText(got[o], gotEnable[o], width)));
        }

        void Compare(long time)
        {
            foreach (int o in outputs)
            {
                if (drivers[o] is not null)
                {
                    if (expectedText[o] is not null) CompareDriven(o, time);
                    continue;
                }
                if (expected[o] is not { } want) continue;
                if (notBinary[o]) { unknown++; continue; }
                compared++;
                fpga.Read(map[o], got[o]);
                if (!want.AsSpan().SequenceEqual(got[o]))
                {
                    int width = trace.Ports[o].Width;
                    mismatches.Add(new TraceMismatch(trace.Ports[o].Name, time, intervals, FpgaBits.ToText(want, width), FpgaBits.ToText(got[o], width)));
                }
            }
        }

        if (trace.Initial.Count > 0)
        {
            foreach (var c in trace.Initial)
            {
                if (trace.Ports[c.Port].Direction != PortDirection.Input) Expect(c.Port, c.Bits);
                if (trace.Ports[c.Port].Direction == PortDirection.Output) continue;
                Feed(c.Port, c.Bits, count: false);
                last[c.Port] = c.Bits;
            }
            fpga.PowerUp();
        }
        long instant = -1;
        foreach (var step in trace.Steps)
        {
            bool inputs = false;
            foreach (var c in step.Changes) inputs |= trace.Ports[c.Port].Direction != PortDirection.Output;
            bool next = inputs && step.TimeFs != instant;
            if (next && started) Compare(step.TimeFs);  // the end of the interval before this instant
            bool waking = false;
            foreach (var c in step.Changes)
            {
                var port = trace.Ports[c.Port];
                if (port.Direction != PortDirection.Input) Expect(c.Port, c.Bits);
                if (port.Direction == PortDirection.Output) continue;
                if (Waking(last[c.Port], c.Bits) is { } woken)
                {
                    Feed(c.Port, woken, count: false);
                    waking = true;
                }
            }
            if (waking) fpga.PowerUp();
            bool rising = false;
            foreach (var c in step.Changes)
            {
                var port = trace.Ports[c.Port];
                if (port.Direction == PortDirection.Output) continue;
                if (c.Port == clockPort && c.Bits == "1" && last[c.Port] != "1")
                {
                    rising = true;  // set below, by the blocks' edge
                    last[c.Port] = c.Bits;
                    continue;
                }
                Feed(c.Port, c.Bits, count: true);
                last[c.Port] = c.Bits;
            }
            if (inputs)
            {
                if (rising) blocks!.RisingEdge(map[clockPort]);
                else fpga.Settle();
                started = true;
                if (next) intervals++;
                instant = step.TimeFs;
            }
        }
        if (started) Compare(trace.Steps.Count > 0 ? trace.Steps[^1].TimeFs : 0);
        return new TraceReport(intervals, compared, unknown, unknownInputs, mismatches, released);
    }

    // The trace's direction and the design's port: an input is an input, an inout an inout, and an output an output with
    // or without an enable.
    private static bool Fits(PortDirection trace, int design) => trace switch
    {
        PortDirection.Input => design == FpgaDirection.Input,
        PortDirection.Inout => design == FpgaDirection.Inout,
        _ => FpgaDirection.DesignDrives(design) && design != FpgaDirection.Inout,
    };

    private static string FpgaDirectionText(int direction) => direction switch
    {
        FpgaDirection.Input => "an input",
        FpgaDirection.Output => "an output",
        FpgaDirection.TriState => "a tri-state output",
        FpgaDirection.Inout => "an inout",
        _ => $"a block's port (direction {direction})",
    };

    /// <summary>
    /// The value an input takes without edges before <paramref name="now"/>: its bits that were not 0/1 (or not known)
    /// get their new value and the others keep the old one; null when no such bit changes.
    /// </summary>
    private static string? Waking(string? before, string now)
    {
        var bits = now.ToCharArray();
        bool any = false;
        for (int i = 0; i < bits.Length; i++)
        {
            // Aligned from the right (least significant bit last), as FpgaBits reads them.
            int j = before is null ? -1 : before.Length - (bits.Length - i);
            char old = j >= 0 ? before![j] : 'U';
            if (FpgaBits.IsBinary(old)) bits[i] = old;
            else any |= old != bits[i];
        }
        return any ? new string(bits) : null;
    }
}
