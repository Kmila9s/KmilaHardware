using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using Kmila.Hardware.Discovery;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;

namespace Kmila.Hardware.Transport;

/// <summary>How <see cref="BoardConnector.ConnectAsync"/> opens a board.</summary>
public sealed record ConnectOptions
{
    /// <summary>
    /// How long each step (hello, AUTH, an answer) may take. Null: the link's own (<see cref="BoardSession.UsbTimeout"/>,
    /// <see cref="BoardSession.WifiTimeout"/>; reaching the board over TCP waits <see cref="BoardSession.UsbTimeout"/>).
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>USB: open at this rate and do not negotiate (--baud). Null: start at 115 200 and negotiate (D-HW21).</summary>
    public int? ForcedBaud { get; init; }

    /// <summary>USB: false keeps 115 200 without asking (the Wi-Fi settings commands: short and rare).</summary>
    public bool Negotiate { get; init; } = true;

    /// <summary>False lets a busy board through (WIFI_STATUS works while another link holds the session).</summary>
    public bool RequireSession { get; init; } = true;

    /// <summary>Wi-Fi: the pairing key (from --key-stdin). Null: read it from <see cref="Secrets"/>.</summary>
    public byte[]? Key { get; init; }

    /// <summary>Wi-Fi: where this PC keeps its keys, by board name.</summary>
    public ISecretStore? Secrets { get; init; }

    /// <summary>How long to wait for mDNS answers when a name or an address must be resolved.</summary>
    public TimeSpan DiscoveryWait { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>What carries an open session, for the run's summary.</summary>
public sealed record LinkInfo(BoardLinkKind Kind, string Where)
{
    /// <summary>USB: the baud rate the link runs at.</summary>
    public int? Baud { get; init; }
    /// <summary>USB: whether that rate was negotiated with SET_BAUD.</summary>
    public bool Negotiated { get; init; }
    /// <summary>USB: why the link runs at another rate than asked (a fallback, a forced rate, an older firmware).</summary>
    public string? BaudReason { get; init; }
    /// <summary>Wi-Fi: the board's name (kmila-a1b2c3) and address.</summary>
    public string? BoardName { get; init; }
    public IPAddress? Address { get; init; }
}

/// <summary>An open session with the board and what carries it; disposing it ends the session and closes the link.</summary>
public sealed class ConnectedBoard(BoardSession session, BoardHello hello, LinkInfo link, SerialPort? serial) : IAsyncDisposable
{
    public BoardSession Session { get; } = session;
    public BoardHello Hello { get; } = hello;
    public LinkInfo Link { get; } = link;

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync().ConfigureAwait(false);
        serial?.Dispose();
    }
}

/// <summary>
/// Opens a board wherever it is (docs/ARQUITECTURA.md): over USB it says hello and negotiates the baud rate; over
/// Wi-Fi it resolves the board's name (own mDNS), connects, says hello and authenticates with this PC's key.
/// </summary>
public static class BoardConnector
{
    public static async Task<ConnectedBoard> ConnectAsync(BoardAddress address, ConnectOptions options, CancellationToken ct)
    {
        return address.IsSerial
            ? await SerialAsync(address.SerialPort!, options, ct).ConfigureAwait(false)
            : await TcpAsync(address, options, ct).ConfigureAwait(false);
    }

    private static async Task<ConnectedBoard> SerialAsync(string port, ConnectOptions options, CancellationToken ct)
    {
        int openAt = options.ForcedBaud ?? SerialLink.DefaultBaud;
        var serial = SerialLink.OpenPort(port, openAt);
        var session = new BoardSession(serial.BaseStream, port);
        try
        {
            BoardHello hello;
            try
            {
                hello = await session.HelloAsync(options.Timeout ?? BoardSession.UsbTimeout, ct).ConfigureAwait(false);
            }
            catch (BoardException ex) when (openAt != SerialLink.DefaultBaud && session.Fault is null)
            {
                throw new BoardException($"{ex.Message} It was opened at {openAt} baud (--baud): firmware 0.3.0 and later start at " +
                                         $"{SerialLink.DefaultBaud} and negotiate by themselves; leave out --baud.", ex);
            }
            if (options.RequireSession)
                ThrowIfBusy(hello, port);
            var link = new LinkInfo(BoardLinkKind.Serial, port) { Baud = openAt, BaudReason = options.ForcedBaud is null ? null : "--baud" };
            if (options.ForcedBaud is null && options.Negotiate && hello.MaxBaud > SerialLink.DefaultBaud && !hello.LinkState.HasFlag(BoardLinkState.Busy))
            {
                var baud = await session.NegotiateBaudAsync((int)hello.MaxBaud, b => serial.BaudRate = b, options.Timeout ?? BoardSession.UsbTimeout, ct).ConfigureAwait(false);
                link = link with { Baud = baud.Baud, Negotiated = baud.Negotiated, BaudReason = baud.Reason };
            }
            else if (options.ForcedBaud is null && hello.MaxBaud == 0)
                link = link with { BaudReason = $"the board's firmware {hello.Firmware} does not negotiate (0.3.0 and later do)" };
            return new ConnectedBoard(session, hello, link, serial);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            serial.Dispose();
            throw;
        }
    }

    private static async Task<ConnectedBoard> TcpAsync(BoardAddress address, ConnectOptions options, CancellationToken ct)
    {
        string host = address.Host!;
        IPAddress? ip = IPAddress.TryParse(host, out var literal) ? literal : null;
        string? name = address.BoardName;
        ip ??= await ResolveAsync(name!, host, options, ct).ConfigureAwait(false);
        if (name is null && options.Key is null)
            name = await NameOfAsync(ip, options, ct).ConfigureAwait(false);
        string where = $"{name ?? "board"} ({ip}:{address.Port})";
        var stream = await TcpLink.OpenAsync(ip, address.Port, where, options.Timeout ?? BoardSession.UsbTimeout, ct).ConfigureAwait(false);
        var session = new BoardSession(stream, where, BoardLinkKind.Tcp);
        try
        {
            var hello = await session.HelloAsync(options.Timeout ?? BoardSession.UsbTimeout, ct).ConfigureAwait(false);
            ThrowIfBusy(hello, where);
            if (!hello.LinkState.HasFlag(BoardLinkState.NeedsAuth))
                throw new BoardException($"{where}: the board did not ask for AUTH over TCP; its firmware {hello.Firmware} does not follow " +
                                         "revision 2. Flash this KmilaHardware version's firmware over USB.");
            var key = options.Key ?? KeyOf(name!, options);
            await session.AuthenticateAsync(key, options.Timeout ?? BoardSession.WifiTimeout, ct).ConfigureAwait(false);
            return new ConnectedBoard(session, hello, new LinkInfo(BoardLinkKind.Tcp, where) { BoardName = name, Address = ip }, null);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static byte[] KeyOf(string name, ConnectOptions options)
    {
        var store = options.Secrets ?? throw new InvalidOperationException("ConnectOptions needs Secrets or Key to reach a board over Wi-Fi.");
        return store.Read(name) ?? throw new BoardException(
            $"{name}: this PC has no key for that board in {store.Name}. Pair it once over USB: kmila-board wifi pair --port … " +
            "(from another computer: add --via \"ssh HOST kmila-board\"), or pass the key with --key-stdin.");
    }

    // A board name to an address: own mDNS first (Linux without nss-mdns resolves no .local), then the system's resolver.
    private static async Task<IPAddress> ResolveAsync(string name, string host, ConnectOptions options, CancellationToken ct)
    {
        var (found, mdnsProblems) = await MdnsBrowser.ResolveAsync(name, options.DiscoveryWait, ct).ConfigureAwait(false);
        if (found is not null)
            return found;
        var problems = new List<string>(mdnsProblems);
        string asked = host.Contains('.') ? host : name + ".local";
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(asked, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
            if (addresses.Length > 0)
                return addresses[0];
            problems.Add($"the system resolver knows {asked} but gave no IPv4 address");
        }
        catch (SocketException ex)
        {
            // Second try only: its failure goes into the error below with what mDNS said.
            problems.Add($"the system resolver does not know {asked} either ({ex.SocketErrorCode})");
        }
        string why = problems.Count == 0 ? "" : " (" + string.Join("; ", problems) + ")";
        throw new BoardException($"{name}.local did not answer over mDNS in {options.DiscoveryWait.TotalSeconds:0.#} s{why}. Is the board " +
                                 "on and on this PC's network? Over USB, kmila-board wifi status --port … shows its network and address; " +
                                 "then use --board tcp:ADDRESS.");
    }

    // An address to the board's name (the key's account), by asking every board over mDNS.
    private static async Task<string> NameOfAsync(IPAddress ip, ConnectOptions options, CancellationToken ct)
    {
        var result = await MdnsBrowser.BrowseAsync(options.DiscoveryWait, ct).ConfigureAwait(false);
        return result.Boards.FirstOrDefault(b => b.Address.Equals(ip))?.BoardName ?? throw new BoardException(
            $"{ip}: no Kmila board at that address answered over mDNS, so kmila-board cannot tell which key to use. Give the board's " +
            "name instead (kmila-a1b2c3, as kmila-board find or wifi status shows it), or pass the key with --key-stdin.");
    }

    private static void ThrowIfBusy(BoardHello hello, string where)
    {
        if (!hello.LinkState.HasFlag(BoardLinkState.Busy))
            return;
        bool wifi = hello.LinkState.HasFlag(BoardLinkState.OwnerOverWifi);
        var limit = wifi ? BoardSession.WifiTimeout : BoardSession.UsbTimeout;
        throw new BoardException($"{where}: the board is busy: {(wifi ? "a PC over Wi-Fi" : "a PC over USB")} has its session. End that run; " +
                                 $"if that PC went silent, the board frees itself {limit.TotalSeconds:0} s after its last frame.");
    }
}
