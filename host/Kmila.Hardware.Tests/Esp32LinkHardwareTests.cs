using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Discovery;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;
using Kmila.Hardware.Transport;
using Xunit;
using Xunit.Abstractions;

namespace Kmila.Hardware.Tests;

/// <summary>A test of the real board over Wi-Fi: skipped, saying why, unless <see cref="WifiBench"/> has what it needs.</summary>
public sealed class Esp32WifiFactAttribute : FactAttribute
{
    public Esp32WifiFactAttribute() => Skip = WifiBench.Missing(usb: false);
}

/// <summary>The theory form of <see cref="Esp32WifiFactAttribute"/>.</summary>
public sealed class Esp32WifiTheoryAttribute : TheoryAttribute
{
    public Esp32WifiTheoryAttribute() => Skip = WifiBench.Missing(usb: false);
}

/// <summary>A test over Wi-Fi that also needs the board's USB (to read its status, cut its Wi-Fi or restart it).</summary>
public sealed class Esp32WifiUsbFactAttribute : FactAttribute
{
    public Esp32WifiUsbFactAttribute() => Skip = WifiBench.Missing(usb: true);
}

/// <summary>
/// The real board on this PC's Wi-Fi network (HW-E3, docs/BANCO.md). KMILA_HW_WIFI names it (kmila-945b14, as
/// <c>kmila-board find</c> shows it, or tcp:ADDRESS). With KMILA_HW_PORT as well (the homelab), the bench pairs a key of
/// its own over USB and forgets it at the end; without it (the Mac), it uses this PC's key from the system's secret store
/// (paired before with <c>kmila-board wifi pair --via …</c>).
/// </summary>
internal sealed class WifiBench : IAsyncDisposable
{
    public const string WifiVariable = "KMILA_HW_WIFI";
    /// <summary>Each step: hello, AUTH, an answer.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(5);
    /// <summary>How long the board may take to be back on its network after a restart or a cut.</summary>
    public static readonly TimeSpan BackOnline = TimeSpan.FromSeconds(45);
    // The names this bench pairs under: a killed run's leftovers are recognized and removed.
    private const string PairedPrefix = "hil-";

    private readonly string? _paired;

    private WifiBench(BoardAddress address, string? usbPort, byte[] key, string? paired)
    {
        Address = address;
        UsbPort = usbPort;
        Key = key;
        _paired = paired;
    }

    public BoardAddress Address { get; }
    public string? UsbPort { get; }
    public byte[] Key { get; }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    /// <summary>Why a Wi-Fi test cannot run here, or null when it can.</summary>
    public static string? Missing(bool usb)
    {
        if (Env(WifiVariable) is null)
            return $"needs the real ESP32 on this PC's Wi-Fi network: set {WifiVariable} to its name (kmila-board find shows it), " +
                   $"with {Esp32HardwareFactAttribute.PortVariable} for a key of the test's own, or pair this PC first (kmila-board wifi pair).";
        if (usb && Env(Esp32HardwareFactAttribute.PortVariable) is null)
            return $"needs the board's USB port as well ({Esp32HardwareFactAttribute.PortVariable}): the test reads its status, cuts its Wi-Fi or restarts it over USB.";
        return null;
    }

    public static async Task<WifiBench> OpenAsync()
    {
        var address = BoardAddress.Parse(Env(WifiVariable)!);
        string? port = Env(Esp32HardwareFactAttribute.PortVariable);
        byte[] key;
        string? paired = null;
        if (port is not null)
        {
            key = LinkAuth.NewKey();
            paired = (PairedPrefix + Guid.NewGuid().ToString("N"))[..12];
            await using var usb = await UsbAsync(port, requireSession: true);
            var status = await usb.Session.WifiStatusAsync(Step);
            foreach (var stale in status.PairedPcs.Where(n => n.StartsWith(PairedPrefix, StringComparison.Ordinal)))
                await usb.Session.UnpairAsync(stale, Step); // left by a run killed before its cleanup: the board keeps 4 at most
            await usb.Session.PairAsync(paired, key, Step);
        }
        else
        {
            string name = address.BoardName ?? throw new InvalidOperationException(
                $"{WifiVariable}={Env(WifiVariable)}: without {Esp32HardwareFactAttribute.PortVariable} the key is read by the board's name; give the name (kmila-a1b2c3), not an address.");
            key = SecretStores.ForThisSystem().Read(name) ?? throw new InvalidOperationException(
                $"this PC is not paired with {name}: kmila-board wifi pair --port … (or --via \"ssh HOST kmila-board\" --port …) first.");
        }
        var bench = new WifiBench(address, port, key, paired);
        await bench.WaitOnlineAsync();
        return bench;
    }

    /// <summary>
    /// The board over USB at 115 200, as the Wi-Fi commands open it; retries while a finished run's session expires.
    /// <paramref name="onLog"/> gets the board's LOGs from the hello on.
    /// </summary>
    public static async Task<ConnectedBoard> UsbAsync(string port, bool requireSession, Action<BoardLog>? onLog = null)
    {
        var options = new ConnectOptions { Negotiate = false, RequireSession = requireSession, Timeout = Step, OnLog = onLog };
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return await BoardConnector.ConnectAsync(BoardAddress.Serial(port), options, CancellationToken.None);
            }
            catch (BoardException ex) when (ex.Message.Contains("the board is busy", StringComparison.Ordinal) && waited.Elapsed < BoardSession.WifiTimeout + Step)
            {
                await Task.Delay(500); // a Wi-Fi session whose PC went silent ends 15 s after its last frame
            }
        }
    }

    /// <summary>A session over Wi-Fi with the bench's key.</summary>
    public Task<ConnectedBoard> ConnectAsync() =>
        BoardConnector.ConnectAsync(Address, new ConnectOptions { Key = Key, Timeout = Step }, CancellationToken.None);

    /// <summary>The board's address now: the one given, or what mDNS answers for its name.</summary>
    public async Task<IPAddress> ResolveAsync()
    {
        if (IPAddress.TryParse(Address.Host, out var ip))
            return ip;
        var (found, problems) = await MdnsBrowser.ResolveAsync(Address.BoardName!, TimeSpan.FromSeconds(2), CancellationToken.None);
        return found ?? throw new InvalidOperationException($"mDNS found no {Address.BoardName} in 2 s" +
                                                            (problems.Count == 0 ? " (no interface reported a problem: the board did not answer)" : ": " + string.Join("; ", problems)));
    }

    /// <summary>
    /// The address <see cref="WaitOnlineAsync"/> last reached. A test about AUTH uses it rather than asking mDNS again a
    /// moment later: the board's responder may not repeat an answer it gave under a second ago (mDNS itself is tested by
    /// Status_over_USB_gives_the_address_mDNS_finds).
    /// </summary>
    public IPAddress? OnlineAt { get; private set; }

    /// <summary>Waits until the board accepts a TCP connection (after a restart or a cut, it takes a few seconds).</summary>
    public async Task WaitOnlineAsync()
    {
        var waited = Stopwatch.StartNew();
        string last = "not tried";
        while (waited.Elapsed < BackOnline)
        {
            try
            {
                var ip = await ResolveAsync();
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(ip, Address.Port, cts.Token);
                OnlineAt = ip;
                return;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or InvalidOperationException)
            {
                last = ex.Message;
            }
            await Task.Delay(500);
        }
        throw new InvalidOperationException($"the board {Env(WifiVariable)} did not come back on Wi-Fi in {BackOnline.TotalSeconds:0} s (last try: {last}).");
    }

    public async ValueTask DisposeAsync()
    {
        if (_paired is null)
            return;
        await using var usb = await UsbAsync(UsbPort!, requireSession: true);
        await usb.Session.UnpairAsync(_paired, Step);
    }
}

/// <summary>
/// The links of HW-E3 on the real ESP32 (plan E3.4): Wi-Fi with every frame signed, and USB at a negotiated rate.
/// Nobody at the board: restarts go through RTS, Wi-Fi cuts through the debug firmware's WIFI_DROP.
/// </summary>
[Trait("Category", "Hardware")]
[Collection(Esp32Board.Collection)]
public class Esp32LinkHardwareTests(ITestOutputHelper output)
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);
    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");

    [Esp32WifiUsbFact]
    public async Task Status_over_USB_gives_the_address_mDNS_finds()
    {
        await using var bench = await WifiBench.OpenAsync();
        await using var usb = await WifiBench.UsbAsync(bench.UsbPort!, requireSession: false);
        var s = await usb.Session.WifiStatusAsync(WifiBench.Step);
        Assert.True(s.State == WifiState.Connected,
            $"the board should be on its network (kmila-board wifi setup); it says {s.State}, reason {s.Reason} (ESP-IDF {s.IdfReason}), network «{s.Ssid}».");
        var (found, problems) = await MdnsBrowser.ResolveAsync(s.HostName, TimeSpan.FromSeconds(3), CancellationToken.None);
        Assert.True(Equals(found, s.Address), $"mDNS should answer {s.HostName} with {s.Address}, as WIFI_STATUS says; got {found?.ToString() ?? "nothing"} ({string.Join("; ", problems)}).");
        var browse = await MdnsBrowser.BrowseAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        var listed = browse.Boards.FirstOrDefault(b => b.BoardName == s.HostName);
        Assert.True(listed is not null && listed.Firmware == usb.Hello.Firmware.ToString(3) && listed.Model == Esp32.Id,
            $"find should list {s.HostName} as {Esp32.Id} with firmware {usb.Hello.Firmware.ToString(3)}; it listed " +
            $"{string.Join(", ", browse.Boards.Select(b => $"{b.BoardName} {b.Model} {b.Firmware}"))} ({string.Join("; ", browse.Problems)}).");
        output.WriteLine($"{s.HostName} on «{s.Ssid}» at {s.Address}, {s.Rssi} dBm, channel {s.Channel}; paired: {string.Join(", ", s.PairedPcs)}");
    }

    [Esp32WifiTheory]
    [InlineData(50)]
    [InlineData(2000)]
    [InlineData(10000)]
    public async Task The_counter_over_WiFi_applies_every_cycle_of_the_board_clock(double hz)
    {
        await using var bench = await WifiBench.OpenAsync();
        await using var board = await bench.ConnectAsync();
        Assert.True(board.Link.Kind == BoardLinkKind.Tcp && board.Session.Signing is not null,
            $"{board.Link.Where}: a session over Wi-Fi signs every frame after AUTH; link {board.Link.Kind}, signing {board.Session.Signing?.ToString() ?? "off"}.");
        await CounterBench.CountAsync(output, board, hz, TimeSpan.FromSeconds(5));
    }

    [Esp32WifiFact]
    public async Task A_key_the_board_does_not_know_is_refused_and_says_to_pair()
    {
        await using var bench = await WifiBench.OpenAsync();
        var ex = await Assert.ThrowsAsync<BoardException>(() =>
            BoardConnector.ConnectAsync(bench.Address, new ConnectOptions { Key = LinkAuth.NewKey(), Timeout = WifiBench.Step }, CancellationToken.None));
        Assert.True(ex.Message.Contains("pair it again", StringComparison.Ordinal),
            $"a key the board was never given must be refused, saying to pair over USB; got: {ex.Message}");
    }

    [Esp32WifiFact]
    public async Task Without_AUTH_the_board_answers_only_HELLO()
    {
        await using var bench = await WifiBench.OpenAsync();
        var ip = bench.OnlineAt ?? await bench.ResolveAsync();
        string where = $"{ip}:{bench.Address.Port}";
        var stream = await TcpLink.OpenAsync(ip, bench.Address.Port, where, WifiBench.Step, CancellationToken.None);
        await using var session = new BoardSession(stream, where, BoardLinkKind.Tcp);
        var hello = await session.HelloAsync(WifiBench.Step);
        Assert.True(hello.LinkState.HasFlag(BoardLinkState.NeedsAuth),
            $"over Wi-Fi the hello must ask for AUTH (with a challenge); link state {hello.LinkState}.");
        var ex = await Assert.ThrowsAsync<BoardException>(() => session.ResetAsync(WifiBench.Step));
        Assert.True(ex.Message.Contains("only after AUTH", StringComparison.Ordinal),
            $"an order before AUTH must be refused with AUTH_REQUIRED; got: {ex.Message}");
    }

    [Esp32WifiFact]
    public async Task A_second_PC_finds_the_board_busy_while_a_session_holds_it()
    {
        await using var bench = await WifiBench.OpenAsync();
        await using var first = await bench.ConnectAsync();
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.ConnectAsync());
        Assert.True(ex.Message.Contains("the board is busy", StringComparison.Ordinal) && ex.Message.Contains("over Wi-Fi", StringComparison.Ordinal),
            $"while one PC holds the session over Wi-Fi another must hear who has it; got: {ex.Message}");
        await first.Session.PingAsync(WifiBench.Step); // the first session goes on
    }

    [Esp32WifiUsbFact]
    public async Task A_restart_in_the_middle_of_a_run_ends_it_saying_where_and_why()
    {
        await using var bench = await WifiBench.OpenAsync();
        var board = await bench.ConnectAsync();
        var run = new CounterBench.CounterRun();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var running = run.Runner(50).RunAsync(board.Session, cts.Token);
        await BridgeTests.WaitUntil(() => CounterLeds.Values(run.Writes).Length >= 10, running, "the counter to count over Wi-Fi" + run.Context());
        using (var serial = SerialLink.OpenPort(bench.UsbPort!))
        {
            serial.RtsEnable = true; // EN low: the chip restarts, as if its power were cut
            await Task.Delay(150);
            serial.RtsEnable = false;
        }
        var ex = await Assert.ThrowsAnyAsync<BoardException>(() => running);
        output.WriteLine(ex.Message);
        Assert.True(ex.Message.Contains(board.Link.Where, StringComparison.Ordinal) && ex.Message.Contains("restarted", StringComparison.Ordinal),
            $"a board restarted mid-run must end it naming the board ({board.Link.Where}) and the likely cause; got: {ex.Message}");
        await board.DisposeAsync();
        await bench.WaitOnlineAsync();
    }

    [Esp32WifiUsbFact]
    public async Task A_lost_WiFi_ends_the_run_and_frees_the_board_for_another_session()
    {
        await using var bench = await WifiBench.OpenAsync();
        var board = await bench.ConnectAsync();
        var run = new CounterBench.CounterRun();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var running = run.Runner(50).RunAsync(board.Session, cts.Token);
        await BridgeTests.WaitUntil(() => CounterLeds.Values(run.Writes).Length >= 10, running, "the counter to count over Wi-Fi" + run.Context());

        var usbLogs = new ConcurrentQueue<string>();
        await using (var usb = await WifiBench.UsbAsync(bench.UsbPort!, requireSession: false))
        {
            Assert.True(usb.Hello.LinkState.HasFlag(BoardLinkState.Busy | BoardLinkState.OwnerOverWifi),
                $"over USB the hello must say the session is held over Wi-Fi; link state {usb.Hello.LinkState}.");
            usb.Session.Log += l => usbLogs.Enqueue(l.Text);
            await usb.Session.DropWifiAsync(4000, WifiBench.Step);
            var ex = await Assert.ThrowsAnyAsync<BoardException>(() => running);
            output.WriteLine(ex.Message);
            Assert.True(ex.Message.Contains(board.Link.Where, StringComparison.Ordinal) && ex.Message.Contains("lost its network", StringComparison.Ordinal),
                $"a board off its network must end the run naming it ({board.Link.Where}) and the likely cause; got: {ex.Message}");
            var waited = Stopwatch.StartNew();
            while (!usbLogs.Any(l => l.Contains("session over Wi-Fi ended", StringComparison.Ordinal)) && waited.Elapsed < TimeSpan.FromSeconds(6))
                await Task.Delay(100);
            Assert.True(usbLogs.Any(l => l.Contains("session over Wi-Fi ended", StringComparison.Ordinal) && l.Contains("every pin back to input", StringComparison.Ordinal)),
                $"the board must end the Wi-Fi session by itself and release its pins (its LOG over USB says so); USB heard: {string.Join(" | ", usbLogs)}");
        }
        await board.DisposeAsync();
        await using (var again = await WifiBench.UsbAsync(bench.UsbPort!, requireSession: true))
            await again.Session.PingAsync(WifiBench.Step); // free: a new session opens over USB
        await bench.WaitOnlineAsync();
    }

    [Esp32HardwareFact]
    public async Task USB_negotiates_921600_and_counts_at_that_rate()
    {
        string port = Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)!;
        await using var board = await BoardConnector.ConnectAsync(BoardAddress.Serial(port), new ConnectOptions(), CancellationToken.None);
        Assert.True(board.Link.Baud == 921_600 && board.Link.Negotiated,
            $"{port}: the board offers {board.Hello.MaxBaud} baud; the link should go to 921600 negotiated, it is at {board.Link.Baud} ({board.Link.BaudReason ?? "no reason given"}).");
        await CounterBench.CountAsync(output, board, 2000, TimeSpan.FromSeconds(5));
    }
}

/// <summary>The counter run every Wi-Fi and USB link test makes: contador.vhdl on the board timer, checked cycle by cycle.</summary>
internal static class CounterBench
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);
    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");

    public sealed class CounterRun
    {
        public ConcurrentQueue<string> Logs { get; } = new();
        public ConcurrentQueue<IReadOnlyList<(byte Pin, bool High)>> Writes { get; } = new();

        public BridgeRunner Runner(double hz) => new(
            DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]), Esp32,
            PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json")),
            new BridgeOptions { Clock = new MapClock { Port = "clk", Hz = hz }, Log = Logs.Enqueue, Wrote = Writes.Enqueue });

        public string Context() => $" Board log: {string.Join(" | ", Logs.TakeLast(15))}.";
    }

    // Counts at hz for the given time and checks every cycle: issued = applied, none lost, the LEDs one by one.
    public static async Task<BridgeSummary> CountAsync(ITestOutputHelper output, ConnectedBoard board, double hz, TimeSpan time)
    {
        var run = new CounterBench.CounterRun();
        using var cts = new CancellationTokenSource(time);
        var summary = await run.Runner(hz).RunAsync(board.Session, cts.Token);
        var c = summary.Clock!;
        output.WriteLine($"{board.Link.Kind} {board.Link.Where}: {hz} Hz asked, {c.MeasuredHz:0.#} Hz effective (timer {c.TimerHz:0.#}); " +
                         $"{c.Applied}/{c.Issued} applied, {c.Waits} waits ({c.Waited.TotalMilliseconds:0} ms), {summary.WritesSent} writes, " +
                         $"{summary.OutputStatesMerged} merged" +
                         (board.Session.Signing is { } s ? $", {s.Sent} frames signed, {s.Received} checked" : ""));
        // Correctness only: the pace depends on the network and is measured, not asserted (docs/MEDICIONES.md).
        Assert.True(c.Applied == c.Issued && c.Lost == 0 && c.Issued >= 20,
            $"{time.TotalSeconds:0} s at {hz} Hz over {board.Link.Where}: every issued cycle applied, none lost, and the run going (20 cycles or more); " +
            $"issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.{run.Context()}");
        CounterLeds.AssertConsecutive(CounterLeds.Values(run.Writes), c.Applied, run.Context());
        if (summary.BoardStats is { } st)
            Assert.True(st.FramesBadTag == 0, $"no frame may fail its tag on a healthy network; the board counted {st.FramesBadTag}.{run.Context()}");
        return summary;
    }

}
