using System.Net;
using System.Net.Sockets;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Revision 2 against the fake board, over real TCP connections on loopback (as over Wi-Fi) and the in-memory cable
/// (as over USB): AUTH and signed frames, what an attacker or a broken network gets, one session for one link, the
/// baud negotiation, the Wi-Fi orders and BYE.
/// </summary>
public class WifiTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");

    internal static readonly BoardCapabilities Rev2 = BoardClockTests.Rev1 with
    {
        Features = BoardClockTests.Rev1.Features | BoardFeatures.Wifi | BoardFeatures.AccessPoint | BoardFeatures.BaudSwitch,
    };

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>A revision-2 fake board on an in-memory cable and a TCP listener on loopback, with this PC paired.</summary>
    private sealed class Bench : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _usbTask;
        private readonly Task _tcpTask;

        public Bench()
        {
            var (host, boardEnd) = PipeEnd.Create();
            Cable = host;
            var usable = Esp32.Pins.Where(p => p.Reserved is null).Select(p => p.Number);
            var inputOnly = Esp32.Pins.Where(p => !p.Caps.Contains(PinCapability.Out)).Select(p => p.Number);
            Board = new FakeBoard(boardEnd, "esp32-devkitc", usable, inputOnly) { Capabilities = Rev2, Revision2 = true };
            Board.InputLevels[0] = true;  // BOOT released: rst = '0'
            Board.InputLevels[13] = true; // en loose with its pull-up: '1'
            Board.Paired["mac"] = Key;
            _listener.Start();
            _usbTask = Board.RunAsync(_cts.Token);
            _tcpTask = Board.ServeTcpAsync(_listener, _cts.Token);
        }

        public FakeBoard Board { get; }
        public PipeEnd Cable { get; }
        public byte[] Key { get; } = LinkAuth.NewKey();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public BoardAddress Address => BoardAddress.Parse($"tcp:127.0.0.1:{Port}");

        public Task<ConnectedBoard> ConnectAsync(byte[]? key = null, int? port = null) =>
            BoardConnector.ConnectAsync(BoardAddress.Parse($"tcp:127.0.0.1:{port ?? Port}"),
                new ConnectOptions { Timeout = Timeout, Key = key ?? Key }, CancellationToken.None);

        public BoardSession UsbSession() => new(Cable, "fake-port");

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            Cable.Unplug();
            await Task.WhenAll(_usbTask, _tcpTask);
            _cts.Dispose();
        }
    }

    private static async Task<T> Within<T>(Task<T> task, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) != task)
            Assert.Fail($"timed out after 10 s waiting for {what}.");
        return await task;
    }

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"timed out after 5 s waiting for {what}.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task The_counter_over_wifi_counts_every_cycle_as_over_usb()
    {
        await using var bench = new Bench();
        var design = DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]);
        var map = PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json"));
        await using var board = await bench.ConnectAsync();
        Assert.True(board.Session.Signing is not null, "after AUTH the session must sign its frames.");
        var writes = new List<IReadOnlyList<(byte Pin, bool High)>>();
        var clock = new MapClock { Port = "clk", Source = ClockKind.Timer, Hz = 100 };
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { Clock = clock, Wrote = w => { lock (writes) writes.Add(w); } });
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(board.Session, cts.Token);
        await WaitFor(() => bench.Board.Issued >= 60 || run.IsCompleted, "60 cycles of the board timer over TCP");
        await cts.CancelAsync();
        var summary = await run;

        var c = summary.Clock!;
        Assert.True(summary.Ending == "stopped by the user", $"run over TCP ended with «{summary.Ending}»; expected «stopped by the user».");
        Assert.True(c.Applied == c.Issued && c.Lost == 0, $"over TCP every issued cycle must be applied: issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.");
        int[] values;
        lock (writes)
            values = CounterValues(writes);
        for (int i = 1; i < values.Length; i++)
            Assert.True(values[i] == (values[i - 1] + 1) % 16,
                $"over TCP the LEDs went from {values[i - 1]} to {values[i]} (cycle skipped or repeated); sequence: {string.Join(",", values)}.");
        Assert.True(values.Length > 0 && values[^1] == c.Applied % 16,
            $"after {c.Applied} cycles over TCP the LEDs should show {c.Applied % 16}; they show {(values.Length > 0 ? values[^1] : -1)}.");
        var signed = board.Session.Signing!.Value;
        Assert.True(signed.Sent > 0 && signed.Received > 0, $"every frame after AUTH is signed both ways; signed sent {signed.Sent}, checked {signed.Received}.");
    }

    private static int[] CounterValues(IEnumerable<IReadOnlyList<(byte Pin, bool High)>> writes)
    {
        int[] q = [2, 4, 16, 17];
        var levels = new Dictionary<byte, bool>();
        var values = new List<int>();
        foreach (var write in writes)
        {
            foreach (var (pin, high) in write)
                levels[pin] = high;
            int v = q.Select((pin, bit) => levels.TryGetValue((byte)pin, out bool on) && on ? 1 << bit : 0).Sum();
            if (values.Count == 0 || values[^1] != v)
                values.Add(v);
        }
        return [.. values];
    }

    [Fact]
    public async Task A_key_the_board_does_not_know_is_refused_with_what_to_do()
    {
        await using var bench = new Bench();
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.ConnectAsync(key: LinkAuth.NewKey()));
        Assert.True(ex.Message.Contains("does not know this PC's key", StringComparison.Ordinal) && ex.Message.Contains("wifi pair", StringComparison.Ordinal),
            $"a wrong key must say the board does not know it and how to pair; got: {ex.Message}");
        Assert.True(!bench.Board.Session.Open, $"a refused AUTH must not open a session; the board says {bench.Board.Session}.");
    }

    [Fact]
    public async Task An_impostor_at_the_boards_address_is_caught_before_anything_is_sent()
    {
        await using var bench = new Bench();
        bench.Board.Impostor = true;
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.ConnectAsync());
        Assert.True(ex.Message.Contains("does not prove it holds this PC's key", StringComparison.Ordinal),
            $"an AUTH_OK with another key's tag must be caught; got: {ex.Message}");
        Assert.True(bench.Board.Outputs.Count == 0, $"nothing may reach an impostor; it saw outputs {string.Join(",", bench.Board.Outputs.Keys)}.");
    }

    [Fact]
    public async Task An_address_without_a_name_says_which_key_is_missing()
    {
        await using var bench = new Bench();
        var options = new ConnectOptions { Timeout = Timeout, Secrets = new Secrets.InMemorySecretStore(), DiscoveryWait = TimeSpan.FromMilliseconds(300) };
        var ex = await Assert.ThrowsAsync<BoardException>(() => BoardConnector.ConnectAsync(bench.Address, options, CancellationToken.None));
        Assert.True(ex.Message.Contains("cannot tell which key to use", StringComparison.Ordinal) && ex.Message.Contains("kmila-a1b2c3", StringComparison.Ordinal),
            $"an address with no board name and no key must say how to name the board; got: {ex.Message}");
    }

    [Fact]
    public async Task A_frame_altered_on_its_way_from_the_board_ends_the_session_clearly()
    {
        await using var bench = new Bench();
        await using var board = await bench.ConnectAsync();
        bench.Board.CorruptNextSignedFrame = true;
        await Assert.ThrowsAsync<BoardException>(() => board.Session.PingAsync(TimeSpan.FromSeconds(2)));
        var fault = board.Session.Fault;
        Assert.True(fault is not null && fault.Message.Contains("altered, injected or repeated", StringComparison.Ordinal) && fault.Message.Contains("127.0.0.1", StringComparison.Ordinal),
            $"a PONG with a bad tag must end the session saying so and where; fault: {fault?.Message ?? "none"}");
    }

    [Fact]
    public async Task A_frame_repeated_on_the_network_ends_the_session()
    {
        await using var bench = new Bench();
        await using var board = await bench.ConnectAsync();
        bench.Board.ReplayNextSignedFrame = true;
        await board.Session.PingAsync(Timeout);
        await WaitFor(() => board.Session.Fault is not null, "the replayed PONG to fault the session");
        Assert.True(board.Session.Fault!.Message.Contains("altered, injected or repeated", StringComparison.Ordinal),
            $"the second copy of a frame must be refused as repeated; fault: {board.Session.Fault.Message}");
    }

    [Fact]
    public async Task A_frame_altered_on_its_way_to_the_board_closes_the_link()
    {
        await using var bench = new Bench();
        await using var proxy = new TamperingProxy(bench.Port);
        await using var board = await bench.ConnectAsync(port: proxy.Port);
        proxy.TamperNextChunk = true;
        await Assert.ThrowsAsync<BoardException>(() => board.Session.PingAsync(TimeSpan.FromSeconds(2)));
        await WaitFor(() => bench.Board.BadTags == 1, "the board to refuse the altered frame");
        Assert.True(!bench.Board.Session.Open, "the board must end the session when a frame's tag does not check.");
        await WaitFor(() => board.Session.Fault is not null, "the host to see the connection close");
        Assert.True(board.Session.Fault!.Message.Contains("closed", StringComparison.Ordinal),
            $"the host must say the connection closed; fault: {board.Session.Fault.Message}");
    }

    [Fact]
    public async Task Wifi_gets_busy_while_usb_holds_the_board_and_says_who()
    {
        await using var bench = new Bench();
        await using var usb = bench.UsbSession();
        await usb.HelloAsync(Timeout);
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.ConnectAsync());
        Assert.True(ex.Message.Contains("busy", StringComparison.Ordinal) && ex.Message.Contains("over USB", StringComparison.Ordinal),
            $"a TCP connection while USB holds the session must say busy over USB; got: {ex.Message}");
    }

    [Fact]
    public async Task Usb_sees_the_board_busy_over_wifi_but_can_still_read_its_status()
    {
        await using var bench = new Bench();
        await using var wifi = await bench.ConnectAsync();
        await using var usb = bench.UsbSession();
        var hello = await usb.HelloAsync(Timeout);
        Assert.True(hello.LinkState == (BoardLinkState.Busy | BoardLinkState.OwnerOverWifi),
            $"over USB the hello must say busy over Wi-Fi; it says {hello.LinkState}.");
        var status = await usb.WifiStatusAsync(Timeout);
        Assert.True(status.PairedPcs.SequenceEqual(["mac"]), $"WIFI_STATUS over USB works while Wi-Fi has the session; paired: {string.Join(",", status.PairedPcs)}.");
        var ex = await Assert.ThrowsAsync<BoardException>(() => usb.PingAsync(TimeSpan.FromMilliseconds(500)));
        Assert.True(ex.Message.Contains("already has a session over its other link", StringComparison.Ordinal),
            $"a PING over USB while Wi-Fi holds the board gets BUSY, said as such; got: {ex.Message}");
    }

    [Fact]
    public async Task A_cut_connection_ends_the_session_saying_where()
    {
        await using var bench = new Bench();
        await using var board = await bench.ConnectAsync();
        bench.Board.DropTcp();
        await WaitFor(() => board.Session.Fault is not null, "the host to notice the cut");
        var message = board.Session.Fault!.Message;
        Assert.True(message.Contains($"127.0.0.1:{bench.Port}", StringComparison.Ordinal) && message.Contains("closed", StringComparison.Ordinal),
            $"a cut connection must say where and what; got: {message}");
    }

    [Fact]
    public async Task Baud_negotiation_switches_both_sides_and_checks_with_a_ping()
    {
        await using var bench = new Bench();
        await using var usb = bench.UsbSession();
        await usb.HelloAsync(Timeout);
        var switched = new List<int>();
        var outcome = await usb.NegotiateBaudAsync(921_600, switched.Add, Timeout);
        Assert.True(outcome == new BaudOutcome(921_600, true, null), $"a working link must end at 921600, negotiated; got {outcome}.");
        Assert.True(switched.SequenceEqual([921_600]) && bench.Board.BaudRequests.SequenceEqual([921_600u]),
            $"one SET_BAUD and one switch of the port; port switched to [{string.Join(",", switched)}], board asked [{string.Join(",", bench.Board.BaudRequests)}].");
    }

    [Fact]
    public async Task Baud_negotiation_goes_back_by_itself_and_says_why()
    {
        await using var bench = new Bench();
        bench.Board.BaudSwitchWorks = false;
        await using var usb = bench.UsbSession();
        await usb.HelloAsync(Timeout);
        var switched = new List<int>();
        var outcome = await usb.NegotiateBaudAsync(921_600, switched.Add, Timeout);
        Assert.True(outcome.Baud == 115_200 && !outcome.Negotiated && outcome.Reason is { } r && r.Contains("PONG", StringComparison.Ordinal) &&
                    r.Contains("back to 115200", StringComparison.Ordinal),
            $"a link that cannot carry 921600 must end at 115200 saying why; got {outcome}.");
        Assert.True(switched.SequenceEqual([921_600, 115_200]), $"the port goes up and back; switches [{string.Join(",", switched)}].");
        await usb.PingAsync(Timeout); // and the link works at 115200
    }

    [Fact]
    public async Task Wifi_orders_over_usb_reach_the_board()
    {
        await using var bench = new Bench();
        bench.Board.Networks.Add(new WifiNetwork("aula-2.4", -48, 6, WifiSecurity.Wpa2));
        await using var usb = bench.UsbSession();
        await usb.HelloAsync(Timeout);

        var scan = await usb.ScanWifiAsync(Timeout);
        Assert.True(scan.Networks.Single() == new WifiNetwork("aula-2.4", -48, 6, WifiSecurity.Wpa2), $"scan should bring the one network; got {string.Join(",", scan.Networks)}.");

        var settings = new WifiSettings(WifiMode.Station, WifiChanges.Network, "aula-2.4", "contrasena-12");
        await usb.ConfigureWifiAsync(settings, Timeout);
        Assert.True(bench.Board.WifiConfigs.Single().SequenceEqual(Messages.WifiConfig(0, settings).Body),
            "WIFI_CONFIG must carry the settings as the codec builds them.");

        var second = LinkAuth.NewKey();
        await usb.PairAsync("homelab", second, Timeout);
        Assert.True(bench.Board.Paired["homelab"].SequenceEqual(second), "PAIR must give the board the key under its name.");
        var status = await usb.WifiStatusAsync(Timeout);
        Assert.True(status.PairedPcs.Order(StringComparer.Ordinal).SequenceEqual(["homelab", "mac"]), $"status lists the paired PCs; got {string.Join(",", status.PairedPcs)}.");
        await usb.UnpairAsync(null, Timeout);
        Assert.True(bench.Board.Paired.Count == 0, "UNPAIR without a name forgets every PC.");
    }

    [Fact]
    public async Task Closing_a_revision_2_session_says_bye_and_frees_the_board()
    {
        await using var bench = new Bench();
        var usb = bench.UsbSession();
        await usb.HelloAsync(Timeout);
        Assert.True(bench.Board.Session.Open, "a hello over USB opens the session.");
        await usb.DisposeAsync();
        Assert.True(bench.Board.Byes == 1 && !bench.Board.Session.Open,
            $"closing must send BYE and free the board at once; BYEs {bench.Board.Byes}, session {bench.Board.Session}.");
        await using var wifi = await bench.ConnectAsync(); // and Wi-Fi can take it right away, without waiting 3 s
    }
}

/// <summary>A TCP relay between the host and the fake board that can flip one bit of the host's next bytes.</summary>
internal sealed class TamperingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _relay;

    public TamperingProxy(int boardPort)
    {
        _listener.Start();
        _relay = Task.Run(() => RelayAsync(boardPort));
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The next bytes from the host reach the board with one bit flipped in their last data byte.</summary>
    public volatile bool TamperNextChunk;

    private async Task RelayAsync(int boardPort)
    {
        try
        {
            using var host = await _listener.AcceptTcpClientAsync(_cts.Token);
            using var board = new TcpClient();
            await board.ConnectAsync(IPAddress.Loopback, boardPort, _cts.Token);
            await Task.WhenAny(PumpAsync(host.GetStream(), board.GetStream(), tamper: true), PumpAsync(board.GetStream(), host.GetStream(), tamper: false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The test ended or a side closed: the relay ends with it.
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to, bool tamper)
    {
        var buffer = new byte[512];
        int n;
        while ((n = await from.ReadAsync(buffer, _cts.Token)) > 0)
        {
            if (tamper && TamperNextChunk && n >= 3)
            {
                TamperNextChunk = false;
                ref byte b = ref buffer[n - 2]; // the last byte before the 0x00 delimiter: never turned into 0x00
                b ^= (byte)(b == 0x80 ? 0x40 : 0x80);
            }
            await to.WriteAsync(buffer.AsMemory(0, n), _cts.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _relay;
        _cts.Dispose();
    }
}
