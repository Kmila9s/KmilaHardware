using System.ComponentModel;
using System.Diagnostics;

namespace Kmila.Hardware.Secrets;

/// <summary>Runs a system tool with its arguments as a list (no shell), a secret on stdin and its output captured.</summary>
internal static class SystemCommand
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr);

    public static Result Run(string file, IEnumerable<string> args, string? stdin, string store)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new SecretStoreException($"{store}: {file} did not start.");
        }
        catch (Win32Exception ex)
        {
            throw new SecretStoreException($"{store}: {file} could not run ({ex.Message}); is it installed?", ex);
        }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (stdin is not null)
                process.StandardInput.Write(stdin);
            process.StandardInput.Close();
            if (!process.WaitForExit(TimeSpan.FromSeconds(20)))
            {
                process.Kill(entireProcessTree: true);
                throw new SecretStoreException($"{store}: {file} did not finish in 20 s (is it waiting for a password or a confirmation " +
                                               "on the screen? Unlock the store and run again).");
            }
            return new Result(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }
    }
}
