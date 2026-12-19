namespace Kmila.Hardware.Discovery;

/// <summary>
/// A board's name in one spelling everywhere: lower case, without ".local" (kmila-a1b2c3). It is what --board takes, what
/// find and wifi status show, and the account of the board's key in the secret store; mDNS asks for it with ".local".
/// </summary>
public static class BoardNames
{
    private const string Local = ".local";

    /// <summary>kmila-a1b2c3 from kmila-a1b2c3, kmila-a1b2c3.local or KMILA-A1B2C3.local.</summary>
    public static string Bare(string name) =>
        (name.EndsWith(Local, StringComparison.OrdinalIgnoreCase) ? name[..^Local.Length] : name).ToLowerInvariant();

    /// <summary>kmila-a1b2c3.local, the host name mDNS answers for.</summary>
    public static string Host(string name) => Bare(name) + Local;
}
