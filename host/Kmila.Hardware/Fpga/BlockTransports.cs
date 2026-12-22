using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// The PC's transports for the board's blocks (HW-E6 E6.4, docs/BLOQUES.md «En la PC»), by the text of
/// <c>fpga sim --block INSTANCE=TRANSPORT</c>:
/// <list type="bullet">
/// <item><c>loop</c>: what the block sends comes back to it (any block);</item>
/// <item><c>udp</c> or <c>udp:PORT</c>: a real UDP socket on this PC's loopback, on the block's LOCAL_PORT or PORT;</item>
/// <item><c>air:GROUP</c>: ESP-NOW between simulations on this PC (up to 16 per group, MACs 02:00:00:00:GROUP:n);</item>
/// <item><c>tcp:PORT</c>: one TCP client on this PC's loopback (a UART's far end, or a BLE central).</item>
/// </list>
/// Only the loopback interface: a simulation never listens on the network.
/// </summary>
public static class BlockTransports
{
    public const string Kinds = "loop, udp[:PORT], air:GROUP, tcp:PORT";

    public static IBlockTransport Create(string spec, FpgaBlock block)
    {
        string kind = spec, arg = "";
        int colon = spec.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0) (kind, arg) = (spec[..colon], spec[(colon + 1)..]);
        string at = $"--block {block.Name}={spec}";
        int Number(string what, int min, int max) =>
            int.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max
                ? n
                : throw new FormatException($"{at}: {what} is a whole number from {min} to {max}, got '{arg}'.");
        long Generic(string name) => block.Params.FirstOrDefault(p => p.Name == name && p.Kind == FpgaParamKind.Number)?.Number ?? 0;
        return kind switch
        {
            "loop" => new LoopTransport(),
            "udp" when block.Type != "kmila_udp" => throw new FormatException($"{at}: udp is for kmila_udp; {block.Name} is a {block.Type} ({Kinds})."),
            "udp" => new UdpBlockTransport(arg.Length == 0 ? (int)Generic("LOCAL_PORT") : Number("the port", 1, 65_535), (int)Generic("REMOTE_PORT")),
            "air" when block.Type != "kmila_espnow" => throw new FormatException($"{at}: air is for kmila_espnow; {block.Name} is a {block.Type} ({Kinds})."),
            "air" => new AirTransport(Number("the group", 0, 255)),
            "tcp" => new TcpBlockTransport(Number("the port", 1, 65_535)),
            _ => throw new FormatException($"{at}: unknown transport '{kind}'; the transports are {Kinds}."),
        };
    }
}

/// <summary>What the block sends comes back to it, a packet at a time; a send is confirmed at once.</summary>
public sealed class LoopTransport : IBlockTransport
{
    private readonly Queue<byte[]> _packets = new();
    private uint _events;

    /// <summary>The last duty and enable a PWM set (null before the first edge).</summary>
    public (uint Duty, bool Enable)? LastPwm { get; private set; }

    public bool Send(ReadOnlySpan<byte> data, ReadOnlySpan<byte> dest)
    {
        _packets.Enqueue(data.ToArray());
        _events |= BlockIo.TxDone | BlockIo.TxOk;
        return true;
    }

    public int Receive(Span<byte> data, Span<byte> src)
    {
        if (!_packets.TryDequeue(out var packet)) return 0;
        int n = Math.Min(packet.Length, data.Length);
        packet.AsSpan(0, n).CopyTo(data);
        return n;
    }

    public uint Status()
    {
        uint events = BlockIo.Link | _events;
        _events = 0;
        return events;
    }

    public void Pwm(uint duty, bool enable) => LastPwm = (duty, enable);

    public void Dispose() { }
}

/// <summary>
/// UDP on this PC's loopback, on <c>localPort</c>: a packet sent goes to whoever sent the last datagram (to
/// <c>remotePort</c> on that address when it is not 0); before the first one, it is dropped (docs/BLOQUES.md).
/// </summary>
public sealed class UdpBlockTransport : IBlockTransport
{
    private readonly UdpClient _socket;
    private readonly int _remotePort;
    private IPEndPoint? _last;

    public UdpBlockTransport(int localPort, int remotePort)
    {
        _remotePort = remotePort;
        try
        {
            _socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, localPort));
        }
        catch (SocketException ex)
        {
            throw new IOException($"UDP port {localPort} on this PC's loopback is not free ({ex.SocketErrorCode}): another program, or another " +
                                  "simulation, has it; choose another with udp:PORT.", ex);
        }
    }

    /// <summary>The port it listens on.</summary>
    public int Port => ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;

    public bool Send(ReadOnlySpan<byte> data, ReadOnlySpan<byte> dest)
    {
        if (_last is { } last)
            _socket.Send(data, _remotePort == 0 ? last : new IPEndPoint(last.Address, _remotePort));
        return true;
    }

    public int Receive(Span<byte> data, Span<byte> src)
    {
        if (_socket.Available == 0) return 0;
        IPEndPoint? from = null;
        byte[] packet = _socket.Receive(ref from);
        _last = from;
        int n = Math.Min(packet.Length, data.Length);
        packet.AsSpan(0, n).CopyTo(data);
        return n;
    }

    public uint Status() => BlockIo.Link;

    public void Dispose() => _socket.Dispose();
}

/// <summary>
/// ESP-NOW between simulations on this PC: group G is the loopback UDP ports 47000 + 16·G … + 15, one per simulation,
/// whose MAC is 02:00:00:00:G:n. A frame is [kind][dest 6][src 6][payload]; a unicast is acknowledged, and a send
/// with no acknowledgement in <see cref="AckTimeout"/> is done but not confirmed (tx_ok 0), as on the radio.
/// </summary>
public sealed class AirTransport : IBlockTransport
{
    public static readonly TimeSpan AckTimeout = TimeSpan.FromMilliseconds(100);
    private const int Base = 47_000, Slots = 16;
    private const byte Data = 0, Ack = 1;
    private static readonly byte[] Broadcast = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
    private readonly UdpClient _socket;
    private readonly int _group;
    private readonly Queue<(byte[] Src, byte[] Payload)> _received = new();
    private byte[]? _awaiting;  // the destination of the unicast waiting for its acknowledgement
    private DateTime _deadline;
    private uint _events;

    public AirTransport(int group)
    {
        _group = group;
        for (int slot = 0; slot < Slots; slot++)
        {
            try
            {
                _socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, Base + Slots * group + slot));
                Mac = [0x02, 0, 0, 0, (byte)group, (byte)slot];
                return;
            }
            catch (SocketException)
            {
                // That slot is another simulation's: try the next one.
            }
        }
        throw new IOException($"air:{group}: its {Slots} places (UDP {Base + Slots * group}…{Base + Slots * group + Slots - 1} on this PC's " +
                              "loopback) are taken: close a simulation, or use another group.");
    }

    /// <summary>This simulation's MAC in the group.</summary>
    public byte[] Mac { get; } = [];

    public bool Send(ReadOnlySpan<byte> data, ReadOnlySpan<byte> dest)
    {
        bool broadcast = dest.SequenceEqual(Broadcast);
        if (_awaiting is not null) return false;  // the radio sends one at a time
        var frame = new byte[13 + data.Length];
        frame[0] = Data;
        dest.CopyTo(frame.AsSpan(1));
        Mac.CopyTo(frame, 7);
        data.CopyTo(frame.AsSpan(13));
        foreach (int slot in broadcast ? Enumerable.Range(0, Slots) : SlotOf(dest) is int s ? [s] : [])
            if (slot != Mac[5]) _socket.Send(frame, new IPEndPoint(IPAddress.Loopback, Base + Slots * _group + slot));
        if (broadcast)
            _events |= BlockIo.TxDone | BlockIo.TxOk;
        else
            (_awaiting, _deadline) = (dest.ToArray(), DateTime.UtcNow + AckTimeout);
        return true;
    }

    public int Receive(Span<byte> data, Span<byte> src)
    {
        Pump();
        if (!_received.TryDequeue(out var r)) return 0;
        r.Src.CopyTo(src);
        int n = Math.Min(r.Payload.Length, data.Length);
        r.Payload.AsSpan(0, n).CopyTo(data);
        return n;
    }

    public uint Status()
    {
        Pump();
        if (_awaiting is not null && DateTime.UtcNow > _deadline)
        {
            _awaiting = null;
            _events |= BlockIo.TxDone;
        }
        uint events = BlockIo.Link | _events;
        _events = 0;
        return events;
    }

    public void Dispose() => _socket.Dispose();

    private int? SlotOf(ReadOnlySpan<byte> mac) =>
        mac[0] == 0x02 && mac[1] == 0 && mac[2] == 0 && mac[3] == 0 && mac[4] == _group && mac[5] < Slots ? mac[5] : null;

    // Everything that arrived: data for this MAC (or broadcast) is queued, and acknowledged when it was a unicast.
    private void Pump()
    {
        while (_socket.Available > 0)
        {
            IPEndPoint? from = null;
            byte[] frame = _socket.Receive(ref from);
            if (frame.Length < 13) continue;  // not a frame of this group: nothing to deliver
            var dest = frame.AsSpan(1, 6);
            byte[] src = frame[7..13];
            if (frame[0] == Ack)
            {
                if (_awaiting is not null && src.AsSpan().SequenceEqual(_awaiting))
                {
                    _awaiting = null;
                    _events |= BlockIo.TxDone | BlockIo.TxOk;
                }
                continue;
            }
            bool mine = dest.SequenceEqual(Mac);
            if (!mine && !dest.SequenceEqual(Broadcast)) continue;
            _received.Enqueue((src, frame[13..]));
            if (mine && SlotOf(src) is int slot)
            {
                var ack = new byte[13];
                ack[0] = Ack;
                src.CopyTo(ack, 1);
                Mac.CopyTo(ack, 7);
                _socket.Send(ack, new IPEndPoint(IPAddress.Loopback, Base + Slots * _group + slot));
            }
        }
    }
}

/// <summary>
/// One TCP client on this PC's loopback, on <c>port</c>: what it writes comes in (a UART's bytes, or a BLE central's
/// writes, one read per packet), what the block sends goes out to it; <see cref="BlockIo.Link"/> while it is connected.
/// </summary>
public sealed class TcpBlockTransport : IBlockTransport
{
    private readonly TcpListener _listener;
    private TcpClient? _client;

    public TcpBlockTransport(int port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            _listener.Start(1);
        }
        catch (SocketException ex)
        {
            throw new IOException($"TCP port {port} on this PC's loopback is not free ({ex.SocketErrorCode}): choose another with tcp:PORT.", ex);
        }
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public bool Send(ReadOnlySpan<byte> data, ReadOnlySpan<byte> dest)
    {
        if (Connected() is { } c) c.GetStream().Write(data);
        return true;
    }

    public int Receive(Span<byte> data, Span<byte> src) =>
        Connected() is { Available: > 0 } c ? c.GetStream().Read(data) : 0;

    public uint Status() => Connected() is null ? 0 : BlockIo.Link;

    public void Dispose()
    {
        _client?.Dispose();
        _listener.Stop();
    }

    private TcpClient? Connected()
    {
        if (_client is { Connected: false })
        {
            _client.Dispose();
            _client = null;
        }
        if (_client is null && _listener.Pending()) _client = _listener.AcceptTcpClient();
        return _client;
    }
}
