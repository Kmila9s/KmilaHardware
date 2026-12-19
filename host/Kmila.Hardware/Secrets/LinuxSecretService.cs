using System.Runtime.Versioning;

namespace Kmila.Hardware.Secrets;

/// <summary>The Secret Service (GNOME Keyring, KWallet) through secret-tool; the key goes on its stdin.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxSecretService : ISecretStore
{
    private const string Tool = "secret-tool";

    public string Name => "the Secret Service (secret-tool)";

    public static bool IsInstalled() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, Tool)));

    public byte[]? Read(string account)
    {
        var r = SystemCommand.Run(Tool, ["lookup", "service", SecretStores.Service, "account", account], null, Name);
        // secret-tool lookup exits 1 with nothing on stderr when there is no such secret.
        if (r.ExitCode == 1 && r.Stderr.Trim().Length == 0)
            return null;
        Check(r, $"read the key of {account}");
        return SecretStores.Decode(r.Stdout, account, Name);
    }

    public void Write(string account, byte[] key)
    {
        var r = SystemCommand.Run(Tool, ["store", "--label", $"Kmila: {account}", "service", SecretStores.Service, "account", account],
            SecretStores.Encode(key), Name);
        Check(r, $"keep the key of {account}");
    }

    public bool Delete(string account)
    {
        bool had = Read(account) is not null;
        var r = SystemCommand.Run(Tool, ["clear", "service", SecretStores.Service, "account", account], null, Name);
        Check(r, $"forget the key of {account}");
        return had;
    }

    private void Check(SystemCommand.Result r, string what)
    {
        if (r.ExitCode != 0)
            throw new SecretStoreException($"{Name}: could not {what} (exit {r.ExitCode}: {r.Stderr.Trim()}). It needs a running keyring " +
                                           "in a desktop session; without one (a server, SSH), pass the key with --key-stdin.");
    }
}
