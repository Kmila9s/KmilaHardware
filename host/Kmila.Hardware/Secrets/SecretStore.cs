using System.Runtime.InteropServices;

namespace Kmila.Hardware.Secrets;

/// <summary>A secret store failed or does not exist here; the message says which, why and what to do (rule 25).</summary>
public sealed class SecretStoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Where this PC keeps its pairing keys, one per board (account = the board's name, kmila-a1b2c3), under the service
/// <see cref="SecretStores.Service"/>. Keys never go to files, command lines or the screen (docs/SEGURIDAD.md).
/// </summary>
public interface ISecretStore
{
    /// <summary>What the store is, for messages ("the macOS keychain").</summary>
    string Name { get; }

    /// <summary>The key kept for <paramref name="account"/>, or null if there is none.</summary>
    byte[]? Read(string account);

    /// <summary>Keeps <paramref name="key"/> for <paramref name="account"/>, replacing any earlier one.</summary>
    void Write(string account, byte[] key);

    /// <summary>Forgets the key of <paramref name="account"/>; false if there was none.</summary>
    bool Delete(string account);
}

/// <summary>Chooses this system's store, in one place.</summary>
public static class SecretStores
{
    /// <summary>The service name the keys are kept under.</summary>
    public const string Service = "kmila-board";

    public static ISecretStore ForThisSystem()
    {
        if (OperatingSystem.IsMacOS())
            return new MacKeychain();
        if (OperatingSystem.IsWindows())
            return new WindowsCredentials();
        if (OperatingSystem.IsLinux())
            return LinuxSecretService.IsInstalled()
                ? new LinuxSecretService()
                : new MissingSecretStore("this Linux has no secret-tool (Secret Service): install it (Debian/Ubuntu: sudo apt install " +
                                         "libsecret-tools, with a keyring such as GNOME Keyring or KWallet running), or pass the key " +
                                         "with --key-stdin");
        return new MissingSecretStore($"{RuntimeInformation.OSDescription} has no secret store kmila-board knows: pass the key with --key-stdin");
    }

    /// <summary>A key as text, the way the stores keep it and --key-stdin reads it: 64 hexadecimal digits.</summary>
    public static string Encode(byte[] key) => Convert.ToHexStringLower(key);

    /// <summary>The key in <paramref name="text"/> (64 hexadecimal digits, spaces around ignored), or null if it is not one.</summary>
    public static byte[]? TryParseKey(string text)
    {
        var t = text.Trim();
        return t.Length == 2 * Protocol.Messages.PairingKeyBytes && t.All(char.IsAsciiHexDigit) ? Convert.FromHexString(t) : null;
    }

    /// <summary>The key a store gave back, checked (null text = no key).</summary>
    internal static byte[]? Decode(string? text, string account, string store)
    {
        if (text is null)
            return null;
        return TryParseKey(text) ?? throw new SecretStoreException($"{store}: the secret kept for {account} (service {Service}) is not {2 * Protocol.Messages.PairingKeyBytes} " +
                                           "hexadecimal digits, so kmila-board did not write it. Delete it there and pair again over USB.");
    }
}

/// <summary>Keys in memory only: the tests, and runs that read the key from stdin.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public string Name => "memory (this run only)";

    public byte[]? Read(string account)
    {
        lock (_keys)
            return _keys.TryGetValue(account, out var key) ? [.. key] : null;
    }

    public void Write(string account, byte[] key)
    {
        lock (_keys)
            _keys[account] = [.. key];
    }

    public bool Delete(string account)
    {
        lock (_keys)
            return _keys.Remove(account);
    }
}

/// <summary>A system without a store kmila-board can use: every use says why and what to do instead.</summary>
internal sealed class MissingSecretStore(string why) : ISecretStore
{
    public string Name => "no secret store";
    public byte[]? Read(string account) => throw new SecretStoreException($"cannot read the key of {account}: {why}.");
    public void Write(string account, byte[] key) => throw new SecretStoreException($"cannot keep the key of {account}: {why}.");
    public bool Delete(string account) => throw new SecretStoreException($"cannot forget the key of {account}: {why}.");
}
