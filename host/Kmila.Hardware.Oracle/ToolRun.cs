using System.Diagnostics;
using System.Text;

namespace Kmila.Hardware.Oracle;

/// <summary>Runs the oracle's external tools (yosys, ghdl, ghwdump) in a work folder of their own, with a time limit.</summary>
internal static class ToolRun
{
    /// <summary>A new empty folder under the system's temporary folder.</summary>
    public static string NewFolder()
    {
        string work = Path.Combine(Path.GetTempPath(), "kvfpga-oracle", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        return work;
    }

    /// <summary>Best effort: a folder left in the temporary folder is harmless, so a failure is said on stderr and the run's result stands.</summary>
    public static void DeleteFolder(string work)
    {
        try { Directory.Delete(work, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[oracle] could not delete {work}: {ex.Message} (left in the temporary folder)");
        }
    }

    /// <summary>
    /// The exit code and the output (standard output, then errors); -1 and why when it took longer than
    /// <paramref name="timeout"/>. With <paramref name="onLine"/>, each line of the standard output goes there as it
    /// comes (a long dump is never held whole) and the output returned is only the errors.
    /// </summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(string tool, IEnumerable<string> args, string work, TimeSpan timeout, CancellationToken ct, Action<string>? onLine = null)
    {
        var start = new ProcessStartInfo(tool)
        {
            WorkingDirectory = work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} did not start.");
        var output = onLine is null ? process.StandardOutput.ReadToEndAsync(ct) : LinesAsync(process.StandardOutput, onLine, ct);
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
            return (-1, $"{tool} gave up after {timeout.TotalSeconds:0} s (--timeout)");
        }
        return (process.ExitCode, new StringBuilder(await output).Append(await errors).ToString());
    }

    private static async Task<string> LinesAsync(StreamReader reader, Action<string> onLine, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line) onLine(line);
        return "";
    }
}
