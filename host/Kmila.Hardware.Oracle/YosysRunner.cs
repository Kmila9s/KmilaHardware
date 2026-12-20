using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// yosys over GHDL's Verilog, with the virtual FPGA's fixed script (docs/KVFPGA.md «Red de referencia»): word-level
/// cells, hierarchy flattened, memories kept as <c>$mem_v2</c> with asynchronous read ports (their registers stay
/// <c>$dff</c> cells: <c>-nordff</c>), <c>$pmux</c> turned into <c>$mux</c> trees, enables and synchronous resets of
/// flip-flops as plain logic (<c>dffunmap</c>) and every undefined bit set to 0 (D-HW24). Development and CI only (D-HW6).
/// </summary>
public sealed class YosysRunner(string yosys = "yosys")
{
    /// <summary>The script, before <c>write_json</c>; <c>{top}</c> is the design's module.</summary>
    public const string Script =
        "hierarchy -check -top {top}; proc; flatten; opt; memory -nomap -nordff; opt -full; wreduce; pmuxtree; dffunmap; " +
        "setundef -undriven -zero; opt_clean -purge; check";

    /// <summary>yosys's version line, or why it cannot run.</summary>
    public async Task<(bool Installed, string Version)> VersionAsync(CancellationToken ct = default)
    {
        try
        {
            var (rc, output) = await RunAsync(["-V"], Path.GetTempPath(), TimeSpan.FromSeconds(30), ct);
            return (rc == 0, output.Trim());
        }
        catch (Win32Exception ex)
        {
            return (false, $"{yosys} could not run ({ex.Message})");
        }
    }

    /// <summary>
    /// The JSON netlist of module <paramref name="top"/> in <paramref name="verilog"/>, or null with the log when yosys
    /// fails or takes longer than <paramref name="timeout"/>. The log also holds <c>check</c>'s warnings.
    /// </summary>
    public async Task<(string? Json, string Log)> NetlistAsync(string verilog, string top, TimeSpan timeout, CancellationToken ct = default)
    {
        string work = Path.Combine(Path.GetTempPath(), "kvfpga-oracle", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "design.v"), verilog);
            string script = $"read_verilog design.v; {Script.Replace("{top}", top, StringComparison.Ordinal)}; write_json design.json";
            var (rc, log) = await RunAsync(["-p", script], work, timeout, ct);
            string json = Path.Combine(work, "design.json");
            return rc == 0 && File.Exists(json) ? (File.ReadAllText(json), log) : (null, $"yosys exit {rc}: {Tail(log)}");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (IOException ex) { Console.Error.WriteLine($"[oracle] could not delete {work}: {ex.Message} (left in the temporary folder)"); }
        }
    }

    /// <summary>The number of problems <c>check</c> reported in a log, and their lines.</summary>
    public static (int Count, IReadOnlyList<string> Lines) CheckProblems(string log)
    {
        var lines = log.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Warning:", StringComparison.Ordinal)).ToList();
        return (lines.Count, lines);
    }

    private static string Tail(string log) => log.Length <= 600 ? log.Trim() : "…" + log[^600..].Trim();

    private async Task<(int ExitCode, string Output)> RunAsync(string[] args, string work, TimeSpan timeout, CancellationToken ct)
    {
        var start = new ProcessStartInfo(yosys)
        {
            WorkingDirectory = work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{yosys} did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            return (-1, $"gave up after {timeout.TotalSeconds:0} s (--timeout)");
        }
        var text = new StringBuilder(await output).Append(await errors).ToString();
        return (process.ExitCode, text);
    }
}
