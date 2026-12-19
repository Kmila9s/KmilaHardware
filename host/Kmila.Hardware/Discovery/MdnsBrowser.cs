using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Kmila.Hardware.Discovery;

/// <summary>A board that answered over mDNS (service _kmila._tcp, docs/PROTOCOLO.md «Wi-Fi»).</summary>
public sealed record FoundBoard(string Instance, string HostName, IPAddress Address, int Port, IReadOnlyDictionary<string, string> Txt)
{
    /// <summary>The board's name without ".local" (kmila-a1b2c3): what --board takes and the key's account.</summary>
    public string BoardName => HostName.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? HostName[..^6] : HostName;
    public string? Model => Txt.GetValueOrDefault("id");
    public string? Firmware => Txt.GetValueOrDefault("fw");
    public string? Variant => Txt.GetValueOrDefault("var");
    public bool Busy => Txt.GetValueOrDefault("busy") == "1";
}

/// <summary>What a search found, and what it could not use (an interface it could not send on, an unreadable answer).</summary>
public sealed record MdnsResult(IReadOnlyList<FoundBoard> Boards, IReadOnlyList<string> Problems);

/// <summary>
/// A minimal mDNS client (RFC 6762): one-shot queries from an ephemeral port on every IPv4 interface, which responders
/// answer by unicast (§6.7, legacy unicast). Own code because Linux without nss-mdns (the homelab) does not resolve
/// .local names, and the project adds no dependencies. It asks; it never answers.
/// </summary>
public static class MdnsBrowser
{
    /// <summary>The boards' service.</summary>
    public const string ServiceType = "_kmila._tcp.local";

    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);

    /// <summary>The boards that answer within <paramref name="wait"/>.</summary>
    public static async Task<MdnsResult> BrowseAsync(TimeSpan wait, CancellationToken ct)
    {
        var (records, problems) = await AskAsync(ServiceType, DnsType.Ptr, wait, ct).ConfigureAwait(false);
        return Assemble(records, problems);
    }

    /// <summary>The IPv4 address of <paramref name="boardName"/> (kmila-a1b2c3, with or without .local), or null.</summary>
    public static async Task<(IPAddress? Address, IReadOnlyList<string> Problems)> ResolveAsync(string boardName, TimeSpan wait, CancellationToken ct)
    {
        string host = boardName.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? boardName : boardName + ".local";
        var (records, problems) = await AskAsync(host, DnsType.A, wait, ct, stopWhen: r => r.Type == DnsType.A && Same(r.Name, host)).ConfigureAwait(false);
        return (records.FirstOrDefault(r => r.Type == DnsType.A && Same(r.Name, host))?.Address, problems);
    }

    /// <summary>Joins PTR, SRV, TXT and A records into boards (from one packet or several).</summary>
    public static MdnsResult Assemble(IEnumerable<DnsRecord> records, IReadOnlyList<string> problems)
    {
        var all = records.ToList();
        var boards = new List<FoundBoard>();
        var problemsOut = problems.ToList();
        foreach (var instance in all.Where(r => r.Type == DnsType.Ptr && Same(r.Name, ServiceType)).Select(r => r.Target!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var srv = all.FirstOrDefault(r => r.Type == DnsType.Srv && Same(r.Name, instance));
            if (srv is null)
            {
                problemsOut.Add($"{instance} announced itself without its address record (SRV); ask again");
                continue;
            }
            var txt = all.FirstOrDefault(r => r.Type == DnsType.Txt && Same(r.Name, instance))?.Txt ?? new Dictionary<string, string>();
            // The A record, else the address the answer came from (the board answers for itself).
            var address = all.FirstOrDefault(r => r.Type == DnsType.A && Same(r.Name, srv.Target!))?.Address ?? srv.From;
            if (address is null)
            {
                problemsOut.Add($"{instance} gave no IPv4 address");
                continue;
            }
            boards.Add(new FoundBoard(instance, srv.Target!, address, srv.Port, txt));
        }
        return new MdnsResult([.. boards.OrderBy(b => b.BoardName, StringComparer.Ordinal)], problemsOut);
    }

    // Queries sent within one wait (the first at once, then evenly spread).
    private const int QueriesPerWait = 4;

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    private static async Task<(List<DnsRecord> Records, List<string> Problems)> AskAsync(string name, DnsType type, TimeSpan wait,
        CancellationToken ct, Func<DnsRecord, bool>? stopWhen = null)
    {
        var records = new List<DnsRecord>();
        var problems = new List<string>();
        var sockets = OpenSockets(problems);
        if (sockets.Count == 0)
        {
            problems.Add("this PC has no network interface with IPv4 and multicast up: connect it to the board's network");
            return (records, problems);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        try
        {
            var query = DnsMessage.Query((ushort)Random.Shared.Next(1, 65536), name, type);
            var gather = sockets.Select(s => GatherAsync(s.Socket, records, problems, stopWhen, limit)).ToList();
            await SendAsync(sockets, query, problems, limit.Token).ConfigureAwait(false);
            try
            {
                // Again every quarter of the wait: a multicast datagram over Wi-Fi is easily lost (on the bench, one
                // query in four went unanswered at busy moments with only two of them in 2 s).
                for (int i = 1; i < QueriesPerWait; i++)
                {
                    await Task.Delay(wait / QueriesPerWait, limit.Token).ConfigureAwait(false);
                    await SendAsync(sockets, query, problems, limit.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The answer came already (stopWhen), or the wait is over: nothing more to ask.
            }
            await Task.WhenAll(gather).ConfigureAwait(false);
        }
        finally
        {
            foreach (var (socket, _) in sockets)
                socket.Dispose();
        }
        ct.ThrowIfCancellationRequested();
        return (records, [.. problems.Distinct(StringComparer.Ordinal)]);
    }

    // Sends the query on every socket; problems gets the interfaces that failed (once each: the list is deduplicated).
    private static async Task SendAsync(List<(UdpClient Socket, IPAddress Address)> sockets, byte[] query, List<string> problems, CancellationToken ct)
    {
        foreach (var (socket, address) in sockets)
        {
            try
            {
                await socket.SendAsync(query, Group, ct).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                lock (problems)
                    problems.Add($"could not ask on {address} ({ex.SocketErrorCode}): boards on that interface are not searched");
            }
        }
    }

    private static List<(UdpClient Socket, IPAddress Address)> OpenSockets(List<string> problems)
    {
        var sockets = new List<(UdpClient, IPAddress)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || !ni.SupportsMulticast || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                UdpClient? socket = null;
                try
                {
                    socket = new UdpClient(new IPEndPoint(address, 0));
                    socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                    socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                    sockets.Add((socket, address));
                }
                catch (SocketException ex)
                {
                    socket?.Dispose();
                    problems.Add($"interface {ni.Name} ({address}) could not be used ({ex.SocketErrorCode})");
                }
            }
        }
        return sockets;
    }

    private static async Task GatherAsync(UdpClient socket, List<DnsRecord> records, List<string> problems, Func<DnsRecord, bool>? stopWhen,
        CancellationTokenSource limit)
    {
        while (!limit.IsCancellationRequested)
        {
            UdpReceiveResult answer;
            try
            {
                answer = await socket.ReceiveAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // the wait is over
            }
            catch (SocketException ex)
            {
                lock (problems)
                    problems.Add($"reading answers on {socket.Client.LocalEndPoint} failed ({ex.SocketErrorCode})");
                return;
            }
            try
            {
                var parsed = DnsMessage.Parse(answer.Buffer, answer.RemoteEndPoint.Address);
                lock (records)
                    records.AddRange(parsed);
                if (stopWhen is not null && parsed.Any(stopWhen))
                    await limit.CancelAsync().ConfigureAwait(false);
            }
            catch (FormatException ex)
            {
                lock (problems)
                    problems.Add($"an answer from {answer.RemoteEndPoint.Address} could not be read ({ex.Message}); ignored");
            }
        }
    }
}
