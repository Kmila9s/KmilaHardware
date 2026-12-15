using System.Runtime.Versioning;

namespace Kmila.Hardware.Secrets;

/// <summary>
/// The login keychain, through /usr/bin/security. Writing goes through `security -i`, which reads its command from
/// stdin, so the key never appears in a process's arguments; it is read back to confirm it was kept.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacKeychain : ISecretStore
{
    private const string Tool = "/usr/bin/security";
    private const int NotFound = 44; // errSecItemNotFound, as security's exit code

    public string Name => "the macOS keychain";

    public byte[]? Read(string account)
    {
        var r = SystemCommand.Run(Tool, ["find-generic-password", "-a", account, "-s", SecretStores.Service, "-w"], null, Name);
        if (r.ExitCode == NotFound)
            return null;
        Check(r, $"read the key of {account}");
        return SecretStores.Decode(r.Stdout, account, Name);
    }

    public void Write(string account, byte[] key)
    {
        CheckName(account);
        string command = $"add-generic-password -U -a {account} -s {SecretStores.Service} -l \"Kmila: {account}\" -w {SecretStores.Encode(key)}\n";
        var r = SystemCommand.Run(Tool, ["-i"], command, Name);
        Check(r, $"keep the key of {account}");
        if (Read(account) is not { } back || !back.AsSpan().SequenceEqual(key))
            throw new SecretStoreException($"{Name}: the key of {account} did not stay in the keychain ({r.Stderr.Trim()}). Is the " +
                                           "login keychain locked (over SSH it often is: security unlock-keychain)?");
    }

    public bool Delete(string account)
    {
        var r = SystemCommand.Run(Tool, ["delete-generic-password", "-a", account, "-s", SecretStores.Service], null, Name);
        if (r.ExitCode == NotFound)
            return false;
        Check(r, $"forget the key of {account}");
        return true;
    }

    // Board names are letters, digits, '-' and '.': nothing `security -i` would split or quote.
    private static void CheckName(string account)
    {
        if (account.Length == 0 || !account.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            throw new ArgumentException($"key account «{account}»: only letters, digits, '-', '.' and '_'.", nameof(account));
    }

    private void Check(SystemCommand.Result r, string what)
    {
        if (r.ExitCode != 0)
            throw new SecretStoreException($"{Name}: could not {what} (security exit {r.ExitCode}: {r.Stderr.Trim()}). If the keychain " +
                                           "is locked (common over SSH), unlock it with security unlock-keychain and run again.");
    }
}
