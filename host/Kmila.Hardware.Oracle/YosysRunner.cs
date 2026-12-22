using System.ComponentModel;
using System.Text.RegularExpressions;
using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Oracle;

/// <summary>
/// yosys over GHDL's Verilog, with the virtual FPGA's fixed script (docs/KVFPGA.md «Red de referencia»): word-level
/// cells, hierarchy flattened, memories kept as <c>$mem_v2</c> with asynchronous read ports (their registers stay
/// <c>$dff</c> cells: <c>-nordff</c>), <c>$pmux</c> turned into <c>$mux</c> trees, enables and synchronous resets of
/// flip-flops as plain logic (<c>dffunmap</c>) and every undefined bit set to 0 (D-HW24). The board's blocks
/// (<see cref="HardBlockSources.Verilog"/>) are read first as black boxes when the design uses one, so a block stays one
/// cell (HW-E6). Development
/// and CI only (D-HW6).
/// </summary>
public sealed class YosysRunner
{
    /// <summary>The script, before <c>write_json</c>; <c>{top}</c> is the design's module.</summary>
    private const string Tool = "yosys";

    public const string Script =
        "hierarchy -check -purge_lib -top {top}; proc; flatten; opt; memory -nomap -nordff; opt -full; wreduce; pmuxtree; dffunmap; " +
        "setundef -undriven -zero; opt_clean -purge; check";

    /// <summary>yosys's version line, or why it cannot run.</summary>
    public async Task<(bool Installed, string Version)> VersionAsync()
    {
        try
        {
            var (rc, output) = await ToolRun.RunAsync(Tool, ["-V"], Path.GetTempPath(), TimeSpan.FromSeconds(30));
            return (rc == 0, output.Trim());
        }
        catch (Win32Exception ex)
        {
            return (false, $"{Tool} could not run ({ex.Message})");
        }
    }

    /// <summary>
    /// The JSON netlist of module <paramref name="top"/> in <paramref name="verilog"/>, or null with the log when yosys
    /// fails or takes longer than <paramref name="timeout"/>. The log also holds <c>check</c>'s warnings.
    /// </summary>
    public async Task<(string? Json, string Log)> NetlistAsync(string verilog, string top, TimeSpan timeout)
    {
        // The library is read only for a design that instantiates a block: reading it shifts yosys's internal numbering,
        // and with it the order of some cells, which would change the bench's reference netlists (D-HW26).
        bool blocks = HardBlocks.All.Any(b => Regex.IsMatch(verilog, $@"\b{b.Type}\b"));
        string script = (blocks ? $"read_verilog -lib {HardBlockSources.VerilogFile}; " : "") + "read_verilog design.v; " +
                        $"{Script.Replace("{top}", top, StringComparison.Ordinal)}; write_json design.json";
        var files = new Dictionary<string, string> { ["design.v"] = verilog };
        if (blocks) files[HardBlockSources.VerilogFile] = HardBlockSources.Verilog;
        var (rc, log, outputs) = await ScriptAsync(files, script, ["design.json"], timeout);
        return rc == 0 && outputs["design.json"] is { } json ? (json, log) : (null, $"yosys exit {rc}: {BenchCorpus.OneLine(log)}");
    }

    /// <summary>
    /// Runs <paramref name="script"/> (yosys commands, separated by ';' or new lines) in a fresh folder holding
    /// <paramref name="files"/>; returns the exit code, the log and the text of each of <paramref name="outputs"/> the
    /// script wrote (null when it did not).
    /// </summary>
    public async Task<(int ExitCode, string Log, IReadOnlyDictionary<string, string?> Outputs)> ScriptAsync(
        IReadOnlyDictionary<string, string> files, string script, IReadOnlyList<string> outputs, TimeSpan timeout)
    {
        string work = ToolRun.NewFolder();
        try
        {
            foreach (var (name, text) in files)
                File.WriteAllText(Path.Combine(work, name), text);
            File.WriteAllText(Path.Combine(work, "script.ys"), script);
            var (rc, log) = await ToolRun.RunAsync(Tool, ["-s", "script.ys"], work, timeout);
            var texts = outputs.ToDictionary(o => o, o => File.Exists(Path.Combine(work, o)) ? File.ReadAllText(Path.Combine(work, o)) : null);
            return (rc, log, texts);
        }
        finally
        {
            ToolRun.DeleteFolder(work);
        }
    }

    /// <summary>The number of problems <c>check</c> reported in a log.</summary>
    public static int CheckProblems(string log) =>
        log.Split('\n').Count(l => l.TrimStart().StartsWith("Warning:", StringComparison.Ordinal));
}
