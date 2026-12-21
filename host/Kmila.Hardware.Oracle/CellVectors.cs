using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// E4.2: the semantics of every combinational cell the virtual FPGA runs, as yosys itself evaluates it (<c>eval</c>):
/// cells of random widths and signedness with random and edge-case inputs, written to
/// <c>conformance/kvfpga/cells.txt</c>. Kmila.Hardware.Tests compiles each line's cell and runs it on the native core.
/// One line: <c>$type P=v … | A=bits B=bits … | Y=bits</c>, bits most significant first; an <c>x</c> in Y is 0 in
/// the virtual FPGA (D-HW24).
/// </summary>
public static partial class CellVectors
{
    private enum Shape { Unary, Binary, Shift, Mux, Bmux }

    private static readonly (string Type, Shape Shape)[] Types =
    [
        ("$not", Shape.Unary), ("$pos", Shape.Unary), ("$neg", Shape.Unary),
        ("$reduce_and", Shape.Unary), ("$reduce_or", Shape.Unary), ("$reduce_bool", Shape.Unary), ("$reduce_xor", Shape.Unary),
        ("$reduce_xnor", Shape.Unary), ("$logic_not", Shape.Unary),
        ("$and", Shape.Binary), ("$or", Shape.Binary), ("$xor", Shape.Binary), ("$xnor", Shape.Binary),
        ("$add", Shape.Binary), ("$sub", Shape.Binary), ("$mul", Shape.Binary),
        ("$div", Shape.Binary), ("$mod", Shape.Binary), ("$divfloor", Shape.Binary), ("$modfloor", Shape.Binary),
        ("$eq", Shape.Binary), ("$ne", Shape.Binary), ("$eqx", Shape.Binary), ("$nex", Shape.Binary),
        ("$lt", Shape.Binary), ("$le", Shape.Binary), ("$gt", Shape.Binary), ("$ge", Shape.Binary),
        ("$logic_and", Shape.Binary), ("$logic_or", Shape.Binary),
        ("$shl", Shape.Shift), ("$sshl", Shape.Shift), ("$shr", Shape.Shift), ("$sshr", Shape.Shift),
        ("$shift", Shape.Shift), ("$shiftx", Shape.Shift),
        ("$mux", Shape.Mux), ("$bmux", Shape.Bmux),
    ];

    private static readonly int[] Widths = [1, 2, 3, 5, 8, 13, 16, 31, 32, 33, 47, 64, 65, 70];

    private sealed record Case(string Type, List<(string Name, int Value)> Parameters, List<(string Pin, string Bits)> Inputs, int YWidth);

    public static async Task<int> RunAsync(string output, int seed, int perType, bool check)
    {
        var yosys = new YosysRunner();
        if (await yosys.VersionAsync() is (false, var why))
            return Program.Fail($"yosys cannot run ({why}): cells runs where yosys is (tools/oracle.sh or the CI's kvfpga-oracle job).");
        var missing = BitstreamCompiler.CombinationalCells.Except(Types.Select(t => t.Type)).ToList();
        if (missing.Count > 0)
            return Program.Fail($"the compiler runs {string.Join(", ", missing)} but cells has no generator for them: add them to CellVectors.Types.");

        var rng = new Random(seed);
        var cases = Types.SelectMany(t => Enumerable.Range(0, perType).Select(_ => Make(t.Type, t.Shape, rng))).ToList();
        var lines = new List<string>();
        foreach (var batch in cases.Chunk(300))
            lines.AddRange(await EvaluateAsync(yosys, batch));
        string version = (await yosys.VersionAsync()).Version;
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"# kvfpga cell vectors (host/Kmila.Hardware.Oracle cells --seed {seed} --per-type {perType}), evaluated by {version}.\n")
            .Append("# $type parameters | inputs | Y; bits most significant first; an x in Y is 0 in the virtual FPGA (D-HW24).\n");
        foreach (var l in lines) text.Append(l).Append('\n');
        return check ? Compare(output, text.ToString()) : Write(output, text.ToString(), lines.Count);
    }

    private static int Write(string output, string text, int count)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, text);
        Console.WriteLine($"[cells] {count} vectors written to {output}");
        return 0;
    }

    /// <summary>The committed file against a fresh one: every line that differs, with its number (comments aside).</summary>
    private static int Compare(string output, string fresh)
    {
        if (!File.Exists(output))
            return Program.Fail($"--check: {output} does not exist; run cells without --check to write it.");
        static List<string> Data(string t) => t.Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        var old = Data(File.ReadAllText(output));
        var now = Data(fresh);
        var diffs = new List<string>();
        for (int i = 0; i < Math.Max(old.Count, now.Count); i++)
        {
            string? a = i < old.Count ? old[i] : null, b = i < now.Count ? now[i] : null;
            if (a != b) diffs.Add($"  vector {i + 1}:\n    committed: {a ?? "(none)"}\n    yosys now: {b ?? "(none)"}");
        }
        if (diffs.Count == 0)
        {
            Console.WriteLine($"[cells] {output}: the {now.Count} vectors match yosys.");
            return 0;
        }
        Console.Error.WriteLine($"[cells] {output}: {diffs.Count} of {Math.Max(old.Count, now.Count)} vectors differ from yosys's evaluation now " +
                                "(a new yosys, or a changed generator): review each, then rewrite the file with cells (without --check).");
        foreach (var d in diffs) Console.Error.WriteLine(d);
        return 1;
    }

    private static Case Make(string type, Shape shape, Random rng)
    {
        int W() => Widths[rng.Next(Widths.Length)];
        var p = new List<(string, int)>();
        var inputs = new List<(string, string)>();
        int y;
        switch (shape)
        {
            case Shape.Unary:
            {
                int a = W();
                bool reduce = type.StartsWith("$reduce", StringComparison.Ordinal) || type == "$logic_not";
                y = reduce ? rng.Next(1, 4) : Around(a, rng);
                p.AddRange([("A_SIGNED", rng.Next(2)), ("A_WIDTH", a), ("Y_WIDTH", y)]);
                inputs.Add(("A", Value(a, rng)));
                break;
            }
            case Shape.Binary:
            {
                int a = W(), b = rng.Next(3) == 0 ? a : W();
                bool compare = type is "$eq" or "$ne" or "$eqx" or "$nex" or "$lt" or "$le" or "$gt" or "$ge" or "$logic_and" or "$logic_or";
                y = compare ? rng.Next(1, 4) : Around(Math.Max(a, b), rng);
                // Both operands share their signedness: a front-end never mixes them (in Verilog an expression is signed
                // only when all its operands are) and yosys's cell check refuses a $sub that does.
                int signed = rng.Next(2);
                p.AddRange([("A_SIGNED", signed), ("A_WIDTH", a), ("B_SIGNED", signed), ("B_WIDTH", b), ("Y_WIDTH", y)]);
                inputs.Add(("A", Value(a, rng)));
                bool divides = type is "$div" or "$mod" or "$divfloor" or "$modfloor";
                inputs.Add(("B", divides && rng.Next(8) == 0 ? new string('0', b) : Value(b, rng)));
                break;
            }
            case Shape.Shift:
            {
                int a = W(), b = rng.Next(6) == 0 ? W() : rng.Next(1, 8);
                y = Around(a, rng);
                // yosys's cell check: $shiftx reads A unsigned, and $shl, $shr, $sshl and $sshr read B unsigned; only
                // $shift takes a signed amount (a negative one shifts left).
                int aSigned = type == "$shiftx" ? 0 : rng.Next(2);
                int bSigned = type is "$shift" or "$shiftx" ? rng.Next(2) : 0;
                p.AddRange([("A_SIGNED", aSigned), ("A_WIDTH", a), ("B_SIGNED", bSigned), ("B_WIDTH", b), ("Y_WIDTH", y)]);
                inputs.Add(("A", Value(a, rng)));
                inputs.Add(("B", Value(b, rng)));
                break;
            }
            case Shape.Mux:
            {
                y = W();
                p.Add(("WIDTH", y));
                inputs.AddRange([("A", Value(y, rng)), ("B", Value(y, rng)), ("S", rng.Next(2).ToString(CultureInfo.InvariantCulture))]);
                break;
            }
            default:  // $bmux
            {
                y = rng.Next(1, 10);
                int s = rng.Next(1, 5);
                p.AddRange([("WIDTH", y), ("S_WIDTH", s)]);
                inputs.AddRange([("A", Value(y << s, rng)), ("S", Value(s, rng))]);
                break;
            }
        }
        return new Case(type, p, inputs, y);
    }

    /// <summary>A result width near <paramref name="w"/>: the same, narrower or wider.</summary>
    private static int Around(int w, Random rng) => rng.Next(4) switch
    {
        0 => Math.Max(1, w - rng.Next(1, 9)),
        1 => w + rng.Next(1, 9),
        _ => w,
    };

    /// <summary>Bits, most significant first: random, or an edge case (0, all ones, the sign bit alone, 1).</summary>
    private static string Value(int width, Random rng)
    {
        var bits = new char[width];
        int kind = rng.Next(10);
        for (int i = 0; i < width; i++)
            bits[i] = kind switch
            {
                0 => '0',
                1 => '1',
                2 => i == 0 ? '1' : '0',
                3 => i == width - 1 ? '1' : '0',
                _ => rng.Next(2) == 0 ? '0' : '1',
            };
        return new string(bits);
    }

    private static async Task<List<string>> EvaluateAsync(YosysRunner yosys, Case[] batch)
    {
        var il = new StringBuilder("module \\cells\n");
        var eval = new StringBuilder("eval");
        int port = 1;
        for (int i = 0; i < batch.Length; i++)
        {
            var c = batch[i];
            foreach (var (pin, bits) in c.Inputs)
            {
                il.Append(CultureInfo.InvariantCulture, $"  wire width {bits.Length} input {port++} \\c{i}_{pin}\n");
                eval.Append(CultureInfo.InvariantCulture, $" -set c{i}_{pin} {bits.Length}'b{bits}");
            }
            il.Append(CultureInfo.InvariantCulture, $"  wire width {c.YWidth} output {port++} \\c{i}_Y\n");
            eval.Append(CultureInfo.InvariantCulture, $" -show c{i}_Y");
        }
        for (int i = 0; i < batch.Length; i++)
        {
            var c = batch[i];
            il.Append(CultureInfo.InvariantCulture, $"  cell {c.Type} \\cell{i}\n");
            foreach (var (name, value) in c.Parameters)
                il.Append(CultureInfo.InvariantCulture, $"    parameter \\{name} {value}\n");
            foreach (var (pin, _) in c.Inputs)
                il.Append(CultureInfo.InvariantCulture, $"    connect \\{pin} \\c{i}_{pin}\n");
            il.Append(CultureInfo.InvariantCulture, $"    connect \\Y \\c{i}_Y\n  end\n");
        }
        il.Append("end\n");
        var (rc, log, _) = await yosys.ScriptAsync(new Dictionary<string, string> { ["cells.il"] = il.ToString() },
            "read_rtlil cells.il\n" + eval + "\n", [], TimeSpan.FromMinutes(5));
        if (rc != 0)
            throw new InvalidDataException($"yosys eval failed (exit {rc}) on a batch of {batch.Length} cells ({string.Join(", ", batch.Select(c => c.Type).Distinct())}): {BenchCorpus.OneLine(log)}");
        var results = new Dictionary<int, string>();
        foreach (Match m in EvalResult().Matches(log))
            results[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = m.Groups[3].Success
                ? Widen(m.Groups[3].Value, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
                // yosys prints a fully defined 32-bit value as a decimal integer (two's complement when negative).
                : Convert.ToString(unchecked((int)long.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture)), 2).PadLeft(32, '0');
        var lines = new List<string>(batch.Length);
        for (int i = 0; i < batch.Length; i++)
        {
            var c = batch[i];
            if (!results.TryGetValue(i, out string? y) || y.Length != c.YWidth)
            {
                var mine = log.Split('\n').Where(l => l.Contains($"\\c{i}_", StringComparison.Ordinal)).Select(l => l.Trim()).ToList();
                throw new InvalidDataException(
                    $"yosys eval gave no {c.YWidth}-bit result for cell {i} ({c.Type} {string.Join(' ', c.Parameters.Select(p => $"{p.Name}={p.Value}"))}); " +
                    $"the log's lines about it: {(mine.Count == 0 ? "none" : string.Join(" / ", mine))}");
            }
            lines.Add($"{c.Type} {string.Join(' ', c.Parameters.Select(p => $"{p.Name}={p.Value}"))} | " +
                      $"{string.Join(' ', c.Inputs.Select(x => $"{x.Pin}={x.Bits}"))} | Y={y}");
        }
        return lines;
    }

    /// <summary>yosys writes a value with fewer digits than its width (<c>64'x</c>): extended on the left with its x or z, or with 0 (Verilog's rule).</summary>
    private static string Widen(string bits, int width) =>
        bits.Length >= width ? bits : new string(bits[0] is 'x' or 'z' ? bits[0] : '0', width - bits.Length) + bits;

    [GeneratedRegex(@"Eval result: \\c(\d+)_Y = (?:(\d+)'([01xz]+)|(-?\d+))\.")]
    private static partial Regex EvalResult();
}
