using System.Globalization;
using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// kvfpga-oracle: the virtual FPGA's reference side over the bench (HW-E4), for development and CI only (D-HW6).
///   census --cases DIR [--only TEXT] [--out FILE] [--timeout S] [--parallel N]
///   cells [--out FILE] [--seed N] [--per-type N] [--check]
///   regen --cases DIR [--only TEXT] [--out DIR] [--timeout S] [--parallel N] [--check]
///   hw6 --cases DIR [--only TEXT] [--out FILE] [--parallel N]   (Kmila's own netlist: what it lacks to run exactly; no GHDL or yosys)
///   blocks [--cases DIR] [--check]   (the designs with the board's blocks, conformance/kvfpga/blocks: netlists and traces)
///   tristate [--cases DIR] [--check]   (tri-state outputs and inouts, conformance/kvfpga/tristate: netlists and traces)
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            string? command = args.FirstOrDefault();
            var options = Options(args.Skip(1).ToArray());
            return command switch
            {
                "census" => await Census.RunAsync(Require(options, "--cases"), options.GetValueOrDefault("--only"),
                    options.GetValueOrDefault("--out") ?? "census.tsv", TimeSpan.FromSeconds(Int(options, "--timeout") ?? 300), Int(options, "--parallel") ?? 2),
                "cells" => await CellVectors.RunAsync(options.GetValueOrDefault("--out") ?? "conformance/kvfpga/cells.txt",
                    Int(options, "--seed") ?? 2026, Int(options, "--per-type") ?? 40, options.ContainsKey("--check")),
                "regen" => await Regen.RunAsync(Require(options, "--cases"), options.GetValueOrDefault("--only"),
                    options.GetValueOrDefault("--out") ?? "conformance/kvfpga/bench", TimeSpan.FromSeconds(Int(options, "--timeout") ?? 300),
                    Int(options, "--parallel") ?? 2, options.ContainsKey("--check")),
                "hw6" => await Hw6Readiness.RunAsync(Require(options, "--cases"), options.GetValueOrDefault("--only"),
                    options.GetValueOrDefault("--out") ?? "hw6.tsv", Int(options, "--parallel") ?? 2),
                "blocks" => await OwnCases.Blocks(options.GetValueOrDefault("--cases") ?? OwnCases.BlocksFolder,
                    TimeSpan.FromSeconds(Int(options, "--timeout") ?? 300), options.ContainsKey("--check")),
                "tristate" => await OwnCases.TriState(options.GetValueOrDefault("--cases") ?? OwnCases.TriStateFolder,
                    TimeSpan.FromSeconds(Int(options, "--timeout") ?? 300), options.ContainsKey("--check")),
                null => Fail("a command is needed: census, cells, regen, hw6, blocks or tristate."),
                _ => Fail($"unknown command '{command}' (census, cells, regen, hw6, blocks, tristate)."),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or InvalidDataException or FpgaCompileException)
        {
            return Fail(ex.Message);
        }
    }

    public static int Fail(string message)
    {
        Console.Error.WriteLine($"kvfpga-oracle: {message}");
        return 2;
    }

    /// <summary>--name value pairs; a --name followed by another option or by nothing is a flag.</summary>
    private static Dictionary<string, string> Options(string[] args)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"'{args[i]}': expected an option (--name value or --flag).");
            bool flag = i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal);
            o[args[i]] = flag ? "true" : args[++i];
        }
        return o;
    }

    private static string Require(Dictionary<string, string> o, string name) =>
        o.GetValueOrDefault(name) ?? throw new ArgumentException($"{name} is needed.");

    private static int? Int(Dictionary<string, string> o, string name) =>
        o.GetValueOrDefault(name) is not { } text ? null
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v > 0 ? v
        : throw new ArgumentException($"{name} {text}: expected a positive whole number.");
}
