using System.Globalization;
using Kmila.Hardware.Fpga;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Every combinational cell the compiler lowers, run on the native core, against yosys's own evaluation of it
/// (conformance/kvfpga/cells.txt, written by the oracle's cells command; an x there is 0 here, D-HW24).
/// </summary>
public class FpgaCellTests
{
    private static readonly string Vectors = Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "cells.txt");

    [Fact]
    public void Every_cell_vector_gives_yosyss_result()
    {
        var lines = File.ReadAllLines(Vectors);
        var failures = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0 || lines[i].StartsWith('#')) continue;
            count++;
            string where = $"cells.txt:{i + 1}";
            var (type, parameters, inputs, expected) = Parse(lines[i], where);
            seen.Add(type);
            string got;
            try
            {
                got = Run(type, parameters, inputs, expected.Length, where);
            }
            catch (Exception ex) when (ex is FpgaCompileException or KvfpgaException or FormatException)
            {
                failures.Add($"{where}: {lines[i]}\n    refused: {ex.Message}");
                continue;
            }
            string want = expected.Replace('x', '0').Replace('z', '0');
            if (got != want)
                failures.Add($"{where}: {lines[i]}\n    expected Y={want}\n    got      Y={got}");
        }
        Assert.True(count > 0, $"{Vectors} has no vectors: regenerate it with the oracle (tools/oracle.sh cells).");
        var untested = BitstreamCompiler.CombinationalCells.Except(seen).ToList();
        Assert.True(untested.Count == 0, $"the compiler runs {string.Join(", ", untested)} but cells.txt has no vectors for them: regenerate it.");
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} cell vectors differ from yosys:\n{string.Join('\n', failures)}");
    }

    private static (string Type, Dictionary<string, int> Parameters, List<(string Pin, string Bits)> Inputs, string Y) Parse(string line, string where)
    {
        var parts = line.Split(" | ");
        if (parts.Length != 3)
            throw new FormatException($"{where}: expected '$type P=v … | A=bits … | Y=bits', got: {line}");
        var head = parts[0].Split(' ');
        var parameters = head.Skip(1).Select(p => p.Split('=')).ToDictionary(p => p[0], p => int.Parse(p[1], CultureInfo.InvariantCulture));
        var inputs = parts[1].Split(' ').Select(p => p.Split('=')).Select(p => (p[0], p[1])).ToList();
        return (head[0], parameters, inputs, parts[2]["Y=".Length..]);
    }

    /// <summary>One cell as a netlist of its own (inputs and Y as ports), compiled and run; Y most significant first.</summary>
    private static string Run(string type, Dictionary<string, int> parameters, List<(string Pin, string Bits)> inputs, int yWidth, string where)
    {
        int net = 2;
        var ports = new List<NetPort>();
        var connections = new Dictionary<string, IReadOnlyList<NetBit>>(StringComparer.Ordinal);
        foreach (var (pin, bits) in inputs.Append(("Y", new string('0', yWidth))))
        {
            var nets = Enumerable.Range(net, bits.Length).Select(NetBit.Net).ToList();
            net += bits.Length;
            ports.Add(new NetPort(pin, pin == "Y" ? PortDirection.Output : PortDirection.Input, nets));
            connections[pin] = nets;
        }
        var cell = new NetCell("c", type, parameters.ToDictionary(p => p.Key, p => CellParam.FromInt(p.Value)), connections, where);
        var compiled = BitstreamCompiler.Compile(new Netlist("cell", where, ports, [cell], []));
        using var f = NativeFpga.Open(compiled.Bitstream.ToBytes(), where);
        foreach (var (pin, bits) in inputs)
            f.Set(f.Port(pin), FpgaBits.FromText(bits, bits.Length, out _));
        f.Settle();
        return FpgaBits.ToText(f.Read(f.Port("Y")), yWidth);
    }
}
