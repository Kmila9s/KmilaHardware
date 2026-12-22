using System.Globalization;
using System.Text.RegularExpressions;
using Interpreter.Vhdl.Models;
using Kmila.Hardware.Fpga;
using Kmila.TestKit.Cases;
using Kmila.TestKit.Reference;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// The design under test's ports along the author's testbench, as GHDL runs it (D-HW25, docs/KVFPGA.md «Comparación con
/// GHDL»): the same sources, options and stop time as the bench's reference run, with <c>--trace-signals</c>, which
/// prints every signal at elaboration and after each delta cycle. The VCD has neither: its time 0 is after the deltas
/// of time 0 (a clock declared '0' that rises then looks like one declared '1') and it puts every delta of an instant
/// together (a data change one delta after a clock edge looks like one in the edge's own delta). GHDL runs only here, in
/// development and CI (D-HW6).
/// </summary>
public static partial class GhdlTrace
{
    /// <summary>The trace, or why there is none: the run failed (<c>n/a:reference</c>) or the ports are not found as the netlist has them (<c>n/a:ports</c>).</summary>
    public static Task<(FpgaTrace? Trace, string Status, string Problem)> RunAsync(BenchDesign d, Netlist netlist, IReadOnlyList<string> comments, TimeSpan timeout)
    {
        var request = CaseSimulation.Reference(d.Spec, d.Vhdl);
        // Judged as the bench judges its golden: a clean run, or the failure the case expects. The trace stands for the
        // dump this run does not write ("").
        return RunAsync(request.Sources, request.Top, request.Standard ?? "08", request.DurationNs, netlist, comments, timeout,
            (rc, log) => CaseSimulation.Golden(d.Spec, new ReferenceRun(rc == 0, "", log, rc)).Problem);
    }

    /// <summary>
    /// The same for any sources (analyzed in their order) and testbench <paramref name="top"/>: GHDL runs until
    /// <paramref name="stopTimeNs"/>, or with null until the testbench ends; <paramref name="judge"/> says what is wrong
    /// with GHDL's run (its exit code and log), or null.
    /// </summary>
    public static async Task<(FpgaTrace? Trace, string Status, string Problem)> RunAsync(IReadOnlyList<string> sources, string top,
        string standard, long? stopTimeNs, Netlist netlist, IReadOnlyList<string> comments, TimeSpan timeout, Func<int, string, string?> judge)
    {
        string work = ToolRun.NewFolder();
        try
        {
            string[] common = [$"--std={standard}", "-fsynopsys", "-frelaxed"];
            var copies = new List<string>();
            string? architecture = null;
            foreach (var source in sources)
            {
                // The copy GhdlReferenceSimulator analyzes for the bench: time literals spaced, nothing else.
                string name = Path.GetFileName(source), text = await File.ReadAllTextAsync(source);
                await File.WriteAllTextAsync(Path.Combine(work, name), GhdlReferenceSimulator.SpaceTimeUnits(text));
                copies.Add(name);
                architecture = LastArchitecture(text, netlist.Top) ?? architecture;
            }
            var (rc, log) = await ToolRun.RunAsync("ghdl", ["-a", .. common, .. copies], work, timeout);
            if (rc != 0) return (null, "n/a:reference", $"ghdl -a failed (exit {rc}): {BenchCorpus.OneLine(log)}");

            var reader = new Reader(netlist, architecture);
            string[] stop = stopTimeNs is { } ns ? [$"--stop-time={ns}ns"] : [];
            (rc, log) = await ToolRun.RunAsync("ghdl", ["--elab-run", .. common, top, "--trace-signals", .. stop], work, timeout, reader.Line);
            if (judge(rc, log) is { } problem)
                return (null, "n/a:reference", $"ghdl --elab-run: {problem}");
            return (reader.Trace(comments), "ok", "");
        }
        catch (FormatException ex)
        {
            return (null, "n/a:ports", ex.Message);
        }
        finally
        {
            ToolRun.DeleteFolder(work);
        }
    }

    /// <summary>
    /// The architecture of <paramref name="entity"/> that <paramref name="vhdl"/> analyzes last, or null: the one an
    /// instance without a configuration gets, and the one <c>ghdl synth</c> synthesizes (the most recently analyzed).
    /// </summary>
    public static string? LastArchitecture(string vhdl, string entity) =>
        Architecture().Matches(Comment().Replace(vhdl, ""))
            .Where(m => string.Equals(m.Groups["entity"].Value, entity, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Groups["name"].Value.ToLowerInvariant()).LastOrDefault();

    /// <summary>
    /// Reads <c>--trace-signals</c> line by line: a block of every signal's element at elaboration, then one block per
    /// cycle after <c>Now is &lt;time&gt; +&lt;delta&gt;</c>. An element line is
    /// <c>.tb(arch).uut@entity(arch).port(3) &lt;address&gt; … val='1'; drv='1'</c>.
    /// </summary>
    /// <param name="architecture">The architecture the netlist comes from: among instances with the same ports, the one compared.</param>
    internal sealed class Reader(Netlist netlist, string? architecture)
    {
        private readonly List<string> _notes = [];
        private readonly List<(string Path, string Text)> _elaboration = [];
        private readonly List<TraceStep> _steps = [];
        private Dictionary<string, (int Port, int Bit)>? _elements;
        private string[] _now = [];
        private string[] _before = [];
        private List<TracePort> _ports = [];
        private List<TraceChange> _initial = [];
        private (long Fs, int Delta) _cycle = (-1, 0);
        private FormatException? _problem;

        // GHDL's output is read to its end even after a problem: a reader that stops would leave GHDL blocked on a full
        // pipe until the time limit. The problem is told by Trace.
        public void Line(string line)
        {
            if (_problem is not null) return;
            try
            {
                Read(line);
            }
            catch (FormatException ex)
            {
                _problem = ex;
            }
        }

        private void Read(string line)
        {
            if (TimeLine().Match(line) is { Success: true } time)
            {
                Close();
                _elements ??= Locate();
                _cycle = (Femtoseconds(time.Groups["t"].Value, time.Groups["u"].Value, line), int.Parse(time.Groups["d"].Value, CultureInfo.InvariantCulture));
                return;
            }
            if (ElementLine().Match(line) is not { Success: true } element) return;
            string path = element.Groups["path"].Value;
            if (_elements is null)
                _elaboration.Add((path, element.Groups["val"].Value));
            else if (_elements.TryGetValue(path, out var at))
            {
                var bits = _now[at.Port].ToCharArray();
                bits[at.Bit] = Value(path, element.Groups["val"].Value);
                _now[at.Port] = new string(bits);
            }
        }

        public FpgaTrace Trace(IReadOnlyList<string> comments)
        {
            if (_problem is not null) throw _problem;
            Close();
            _elements ??= Locate();
            return new FpgaTrace([.. comments, .. _notes], _ports, _initial, _steps);
        }

        // The end of a cycle: the ports that changed in it.
        private void Close()
        {
            if (_elements is null || _cycle.Fs < 0) return;
            var changes = new List<TraceChange>();
            for (int p = 0; p < _now.Length; p++)
                if (_now[p] != _before[p]) changes.Add(new TraceChange(p, _now[p]));
            if (changes.Count > 0) _steps.Add(new TraceStep(_cycle.Fs, _cycle.Delta, changes));
            _before = (string[])_now.Clone();
        }

        /// <summary>
        /// The instance whose ports are the netlist's, element for element: the shallowest one, as the design under test
        /// is the testbench's own instance and a wrapper's inner instance shares its port names.
        /// </summary>
        private Dictionary<string, (int Port, int Bit)> Locate()
        {
            var instances = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.Ordinal);
            foreach (var (path, _) in _elaboration)
            {
                int dot = LastDot(path);
                if (dot <= 0) continue;
                string element = path[(dot + 1)..];
                int paren = element.IndexOf('(', StringComparison.Ordinal);
                string name = paren < 0 ? element : element[..paren];
                if (!instances.TryGetValue(path[..dot], out var ports))
                    instances[path[..dot]] = ports = new(StringComparer.OrdinalIgnoreCase);
                if (!ports.TryGetValue(name, out var list)) ports[name] = list = [];
                list.Add(path);
            }
            string wanted = string.Join(", ", netlist.Ports.Select(p => $"{p.Name} ({p.Bits.Count})"));
            var named = instances.Where(i => netlist.Ports.All(p => i.Value.ContainsKey(p.Name))).ToList();
            if (named.Count == 0)
                throw new FormatException($"no instance in GHDL's hierarchy has the ports {wanted}: the testbench does not instantiate the design under these names.");
            var fits = named.Where(i => netlist.Ports.All(p => i.Value[p.Name].Count == p.Bits.Count)).ToList();
            if (fits.Count == 0)
                throw new FormatException(string.Join("; ", named.Select(i => $"{i.Key}: " + string.Join(", ",
                    netlist.Ports.Where(p => i.Value[p.Name].Count != p.Bits.Count).Select(p => $"{p.Name} has {i.Value[p.Name].Count} elements in GHDL and {p.Bits.Count} bits in the netlist"))))
                    + " (generics the testbench maps, docs/KVFPGA.md «Genéricos»).");
            int depth = fits.Min(i => i.Key.Count(c => c == '.'));
            var shallowest = fits.Where(i => i.Key.Count(c => c == '.') == depth).ToList();
            if (shallowest.Count > 1 && architecture is not null)
            {
                // A testbench that compares architectures of one entity: the netlist is one of them.
                string unit = $"@{netlist.Top}({architecture})";
                var synthesized = shallowest.Where(i => i.Key.EndsWith(unit, StringComparison.OrdinalIgnoreCase)).ToList();
                if (synthesized.Count == 1)
                {
                    _notes.Add($"the testbench has {shallowest.Count} instances with these ports ({string.Join(", ", shallowest.Select(i => i.Key))}); " +
                               $"compared: {synthesized[0].Key}, the architecture GHDL synthesizes ({architecture}, the last analyzed)");
                    shallowest = synthesized;
                }
            }
            if (shallowest.Count > 1)
                throw new FormatException($"the instances {string.Join(" and ", shallowest.Select(i => i.Key))} both have the ports {wanted}: the design under test is ambiguous.");

            var dut = shallowest[0].Value;
            var elements = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
            var values = _elaboration.ToDictionary(e => e.Path, e => e.Text, StringComparer.Ordinal);
            _ports = netlist.Ports.Select(p => new TracePort(p.Name, p.Direction, p.Bits.Count)).ToList();
            _now = new string[_ports.Count];
            for (int p = 0; p < _ports.Count; p++)
            {
                var paths = dut[_ports[p].Name];  // left to right: most significant first
                for (int b = 0; b < paths.Count; b++) elements[paths[b]] = (p, b);
                _now[p] = new string(paths.Select(x => Value(x, values[x])).ToArray());
                _initial.Add(new TraceChange(p, _now[p]));
            }
            _before = (string[])_now.Clone();
            return elements;
        }

        // The dot before the last path component: '.' inside parentheses (none in GHDL's names) never counts.
        private static int LastDot(string path)
        {
            int depth = 0;
            for (int i = path.Length - 1; i >= 0; i--)
            {
                if (path[i] == ')') depth++;
                else if (path[i] == '(') depth--;
                else if (path[i] == '.' && depth == 0) return i;
            }
            return -1;
        }

        // A port's element: a bit or std_logic as its character, a boolean as 0/1. Only the design's ports are read; the
        // testbench's own signals may be of any type.
        private static char Value(string path, string text) => text switch
        {
            ['\'', var c, '\''] => c,
            "true" => '1',
            "false" => '0',
            _ => throw new FormatException($"GHDL's trace gives the port element {path} the value {text}: only bit, std_logic and boolean elements are compared (docs/KVFPGA.md «Tipos de puerto»)."),
        };

        private static long Femtoseconds(string number, string unit, string line)
        {
            if (!PhysicalTime.UnitFs.TryGetValue(unit, out long scale))
                throw new FormatException($"GHDL's trace has the time unit \"{unit}\" in \"{line}\".");
            return checked(long.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture) * scale);
        }
    }

    [GeneratedRegex(@"\barchitecture\s+(?<name>\w+)\s+of\s+(?<entity>\w+)\s+is\b", RegexOptions.IgnoreCase)]
    private static partial Regex Architecture();

    [GeneratedRegex(@"--[^\n]*")]
    private static partial Regex Comment();

    [GeneratedRegex(@"^Now is (?<t>\d+)(?<u>[a-z]+) \+(?<d>\d+)$")]
    private static partial Regex TimeLine();

    [GeneratedRegex(@"^(?<path>\.\S+) [0-9A-Fa-f]+ .*\bval=(?<val>[^;]*);")]
    private static partial Regex ElementLine();
}
