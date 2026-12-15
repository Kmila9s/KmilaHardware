using System.Net;

namespace Kmila.Hardware.Transport;

/// <summary>
/// Where a board is, as --board gives it: a serial port (/dev/ttyUSB0, /dev/cu.usbserial-…, COM3), an mDNS name
/// (kmila-a1b2c3, kmila-a1b2c3.local) or a TCP address (tcp:192.168.0.57, tcp:192.168.0.57:7269, tcp:kmila-a1b2c3).
/// </summary>
public sealed record BoardAddress
{
    private BoardAddress(string text) => Text = text;

    /// <summary>What the user wrote.</summary>
    public string Text { get; }

    /// <summary>The serial port, for a USB board; null over Wi-Fi.</summary>
    public string? SerialPort { get; private init; }

    /// <summary>The host to connect to over Wi-Fi (a name or an IP address); null over USB.</summary>
    public string? Host { get; private init; }

    /// <summary>The TCP port over Wi-Fi.</summary>
    public int Port { get; private init; } = TcpLink.DefaultPort;

    /// <summary>The board's mDNS name without ".local" (kmila-a1b2c3), when the address is a name: the key's account.</summary>
    public string? BoardName { get; private init; }

    public bool IsSerial => SerialPort is not null;

    /// <summary>A serial port as --port gives it (whatever its name looks like).</summary>
    public static BoardAddress Serial(string port) => new(port) { SerialPort = port };

    /// <summary>Reads an address; throws <see cref="FormatException"/> saying which forms exist.</summary>
    public static BoardAddress Parse(string text)
    {
        var t = text.Trim();
        if (t.Length == 0)
            throw new FormatException("--board is empty. " + Forms);
        if (t.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            return Tcp(text, t[4..]);
        if (t.StartsWith('/') || (t.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && t.Length > 3 && t[3..].All(char.IsAsciiDigit)))
            return new BoardAddress(text) { SerialPort = t };
        if (IPAddress.TryParse(t, out _) || t.StartsWith("kmila-", StringComparison.OrdinalIgnoreCase) || t.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return Tcp(text, t);
        throw new FormatException($"--board {text}: not a serial port, a board name or a TCP address. " + Forms);
    }

    private static BoardAddress Tcp(string text, string rest)
    {
        string host = rest;
        int port = TcpLink.DefaultPort;
        int colon = rest.LastIndexOf(':');
        if (colon > 0 && !rest.Contains("::", StringComparison.Ordinal) && rest.Count(c => c == ':') == 1)
        {
            if (!int.TryParse(rest[(colon + 1)..], out port) || port is < 1 or > 65535)
                throw new FormatException($"--board {text}: the port after ':' must be 1–65535.");
            host = rest[..colon];
        }
        if (host.Length == 0)
            throw new FormatException($"--board {text}: no host. " + Forms);
        string? name = IPAddress.TryParse(host, out _) ? null : StripLocal(host);
        return new BoardAddress(text) { Host = host, Port = port, BoardName = name };
    }

    private static string StripLocal(string host) =>
        (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? host[..^6] : host).ToLowerInvariant();

    private const string Forms =
        "Use a serial port (/dev/ttyUSB0, /dev/cu.usbserial-0001, COM3), the board's name (kmila-a1b2c3 or kmila-a1b2c3.local, " +
        "as kmila-board find or wifi status shows it) or tcp:ADDRESS[:PORT].";

    public override string ToString() => Text;
}
