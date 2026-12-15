using System.Net;
using System.Net.Sockets;

namespace Kmila.Hardware.Transport;

/// <summary>Opens a TCP connection to a board over Wi-Fi (revision 2) with errors that say what to do (rule 25).</summary>
public static class TcpLink
{
    /// <summary>The port the bridge firmware listens on (docs/PROTOCOLO.md).</summary>
    public const int DefaultPort = 7269;

    /// <summary>Connects to <paramref name="address"/>:<paramref name="port"/>; <paramref name="where"/> names the board in messages.</summary>
    public static async Task<Stream> OpenAsync(IPAddress address, int port, string where, TimeSpan timeout, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            // One frame is often all there is to send: without this, Nagle holds it back up to 200 ms.
            NoDelay = true,
        };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new BoardException($"{where}: no answer from {address}:{port} in {timeout.TotalSeconds:0.#} s. Is the board on this " +
                                     $"network (kmila-board wifi status --port …)? {IsolationHint}");
        }
        catch (SocketException ex)
        {
            socket.Dispose();
            throw new BoardException($"{where}: could not connect to {address}:{port} ({ex.SocketErrorCode}: {ex.Message}). " + Hint(ex.SocketErrorCode, port), ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        return new NetworkStream(socket, ownsSocket: true);
    }

    private const string IsolationHint =
        "Networks that keep their devices apart (schools, guest networks) block this PC from reaching the board: use the " +
        "board's own network (kmila-board wifi ap --port …).";

    private static string Hint(SocketError error, int port) => error switch
    {
        SocketError.ConnectionRefused =>
            $"The address answered but nothing listens on port {port}: the board has firmware older than 0.3.0, has no network " +
            "yet, or another device took that address.",
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown =>
            $"This PC has no route to it: join the board's network, or check the address with kmila-board wifi status --port …. {IsolationHint}",
        SocketError.TimedOut => IsolationHint,
        SocketError.AccessDenied => "The firewall of this PC refused the connection: allow kmila-board to reach the local network.",
        _ => "Check the address with kmila-board wifi status --port … (over USB).",
    };
}
