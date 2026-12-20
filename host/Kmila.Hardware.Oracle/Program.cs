using System.Globalization;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// kvfpga-oracle: the virtual FPGA's reference side over the bench (HW-E4), for development and CI only (D-HW6).
///   census --cases DIR [--only TEXT] [--out FILE] [--timeout S] [--parallel N]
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
                null => Fail("a command is needed: census."),
                _ => Fail($"unknown command '{command}' (census)."),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or InvalidDataException)
        {
            return Fail(ex.Message);
        }
    }

    public static int Fail(string message)
    {
        Console.Error.WriteLine($"kvfpga-oracle: {message}");
        return 2;
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                throw new ArgumentException($"'{args[i]}': options go in pairs, --name value.");
            o[args[i]] = args[++i];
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
