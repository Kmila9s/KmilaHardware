using System.ComponentModel;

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
            var (rc, output) = await ToolRun.RunAsync(yosys, ["-V"], Path.GetTempPath(), TimeSpan.FromSeconds(30), ct);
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
        string script = $"read_verilog design.v; {Script.Replace("{top}", top, StringComparison.Ordinal)}; write_json design.json";
        var (rc, log, outputs) = await ScriptAsync(new Dictionary<string, string> { ["design.v"] = verilog }, script, ["design.json"], timeout, ct);
        return rc == 0 && outputs["design.json"] is { } json ? (json, log) : (null, $"yosys exit {rc}: {Tail(log)}");
    }

    /// <summary>
    /// Runs <paramref name="script"/> (yosys commands, separated by ';' or new lines) in a fresh folder holding
    /// <paramref name="files"/>; returns the exit code, the log and the text of each of <paramref name="outputs"/> the
    /// script wrote (null when it did not).
    /// </summary>
    public async Task<(int ExitCode, string Log, IReadOnlyDictionary<string, string?> Outputs)> ScriptAsync(
        IReadOnlyDictionary<string, string> files, string script, IReadOnlyList<string> outputs, TimeSpan timeout, CancellationToken ct = default)
    {
        string work = ToolRun.NewFolder();
        try
        {
            foreach (var (name, text) in files)
                File.WriteAllText(Path.Combine(work, name), text);
            File.WriteAllText(Path.Combine(work, "script.ys"), script);
            var (rc, log) = await ToolRun.RunAsync(yosys, ["-s", "script.ys"], work, timeout, ct);
            var texts = outputs.ToDictionary(o => o, o => File.Exists(Path.Combine(work, o)) ? File.ReadAllText(Path.Combine(work, o)) : null);
            return (rc, log, texts);
        }
        finally
        {
            ToolRun.DeleteFolder(work);
        }
    }

    /// <summary>The number of problems <c>check</c> reported in a log, and their lines.</summary>
    public static (int Count, IReadOnlyList<string> Lines) CheckProblems(string log)
    {
        var lines = log.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Warning:", StringComparison.Ordinal)).ToList();
        return (lines.Count, lines);
    }

    private static string Tail(string log) => log.Length <= 600 ? log.Trim() : "…" + log[^600..].Trim();
}
