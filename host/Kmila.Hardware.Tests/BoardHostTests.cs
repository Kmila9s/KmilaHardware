using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Service;
using Kmila.Hardware.Transport;
using Kmila.Shared.Services;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// BoardHost (HW-E8), the board as a service, against the fake board over a TCP connection on loopback (as over Wi-Fi):
/// the run's clock and the watch's signals by name, the requests that make no sense, the .kbit the board keeps, the
/// session kept open while idle, and a connection that falls.
/// </summary>
public class BoardHostTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly string Boards = Path.Combine(AppContext.BaseDirectory, "boards");
    private static readonly BoardModel Esp32 = BoardCatalog.Load(Boards).Get("esp32-devkitc");

    private static byte[] Kbit(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "board", $"{name}-esp32.kbit"));

    /// <summary>A fake ESP32 with firmware 0.7.0 that keeps what it loads, served over TCP, and a BoardHost on it.</summary>
    private sealed class Bench : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _usbTask;
        private readonly Task _tcpTask;
        private readonly byte[] _key = LinkAuth.NewKey();

        public Bench(TimeSpan? silence = null, bool keepAlive = true, Func<ushort, uint>? watch = null)
        {
            var (_, boardEnd) = PipeEnd.Create();
            Fpga = new FakeFpga { KeepsWhatItLoads = true, WatchValue = watch ?? (_ => 0) };
            Board = new FakeBoard(boardEnd, "esp32-devkitc", Esp32.Pins.Where(p => p.Reserved is null).Select(p => p.Number))
            {
                Capabilities = WifiTests.Rev2 with { Features = WifiTests.Rev2.Features | BoardFeatures.Fpga },
                Revision2 = true,
                Fpga = Fpga,
                Firmware = new Version(0, 7, 0),
                SessionSilence = silence,
            };
            Board.Paired["mac"] = _key;
            _listener.Start();
            _usbTask = Board.RunAsync(_cts.Token);
            _tcpTask = Board.ServeTcpAsync(_listener, _cts.Token);
            Host = new BoardHost(new BoardHostOptions
            {
                BoardsDir = Boards,
                IsClockName = ClockPortPolicy.IsClockPortName,
                Secrets = new Secrets.InMemorySecretStore(),
                Timeout = Timeout,
                KeepAlive = keepAlive,
            });
        }

        public FakeBoard Board { get; }
        public FakeFpga Fpga { get; }
        public BoardHost Host { get; }

        public Task<BoardConnectionInfo> ConnectAsync() =>
            Host.ConnectAsync(BoardAddress.Parse($"tcp:127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}"),
                new ConnectOptions { Key = _key }, CancellationToken.None);

        /// <summary>The board's side goes away (its TCP server stops), as when the board restarts or the network drops.</summary>
        public async Task UnplugAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            await Task.WhenAll(_usbTask, _tcpTask);
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            if (!_cts.IsCancellationRequested) await UnplugAsync();
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task A_run_finds_the_clock_by_the_rule_or_by_name_in_any_case_on_the_kbit_the_board_keeps()
    {
        await using var bench = new Bench();
        await bench.ConnectAsync();
        byte[] counter = Kbit("counter8");
        await bench.Host.LoadAsync(counter, "counter8.kbit");

        var byRule = await bench.Host.RunAsync(new FpgaRunRequest(counter, "counter8.kbit", FpgaRunMode.Timer, Hz: 4));
        var byName = await bench.Host.RunAsync(new FpgaRunRequest(counter, "counter8.kbit", FpgaRunMode.Fastest, Clock: "CLK", Cycles: 100));
        using (var fpga = NativeFpga.Open(counter, "counter8"))
        {
            int clk = fpga.IndexOf(fpga.FindPort("clk")!);
            Assert.True(byRule.ClockPort == clk && byRule.MilliHz == 4000 && byRule.Mode == FpgaRunMode.Timer,
                $"counter8's clock by Kmila's rule is port {clk} (clk) at 4000 mHz on the timer; got port {byRule.ClockPort}, {byRule.MilliHz} mHz, {byRule.Mode}.");
            Assert.True(byName.ClockPort == clk && byName.Cycles == 100 && byName.Mode == FpgaRunMode.Fastest,
                $"'CLK' names counter8's clk in any case (port {clk}), as fast as it goes for 100 cycles; got port {byName.ClockPort}, {byName.Cycles} cycles, {byName.Mode}.");
        }

        byte[] other = Kbit("lfsr8");
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.Host.RunAsync(new FpgaRunRequest(other, "lfsr8.kbit", FpgaRunMode.Timer, Hz: 1)));
        string kept = $"{Crc32.Compute(counter):x8}", asked = $"{Crc32.Compute(other):x8}";
        Assert.True(ex.Message.Contains(kept, StringComparison.Ordinal) && ex.Message.Contains(asked, StringComparison.Ordinal) && ex.Message.Contains("load lfsr8.kbit", StringComparison.Ordinal),
            $"a run of a .kbit the board does not keep must say both CRC32 (kept {kept}, asked {asked}) and to load it first; got: {ex.Message}");
    }

    [Theory]
    [InlineData(FpgaRunMode.Free, null, "CLK", 0u, BoardRequestPart.Mode, "neither a clock port nor a number of cycles")]
    [InlineData(FpgaRunMode.Timer, 0.0, null, 0u, BoardRequestPart.Hz, "greater than 0")]
    [InlineData(FpgaRunMode.Fastest, null, "nope", 0u, BoardRequestPart.Clock, "its inputs are clk, n_rst")]
    public async Task A_request_that_makes_no_sense_says_which_part_and_nothing_runs(FpgaRunMode mode, double? hz, string? clock, uint cycles,
                                                                                    BoardRequestPart part, string says)
    {
        await using var bench = new Bench();
        await bench.ConnectAsync();
        byte[] counter = Kbit("counter8");
        await bench.Host.LoadAsync(counter, "counter8.kbit");
        var ex = await Assert.ThrowsAsync<BoardRequestException>(() => bench.Host.RunAsync(new FpgaRunRequest(counter, "counter8.kbit", mode, hz, clock, cycles)));
        Assert.True(ex.Part == part && ex.Message.Contains(says, StringComparison.Ordinal),
            $"{mode} with Hz {hz?.ToString() ?? "none"} and clock {clock ?? "none"} must be refused as its {part}, saying «{says}»; got {ex.Part}: {ex.Message}");
        Assert.True(bench.Fpga.LastRun is null, $"a refused request sends no FPGA_RUN; the board got one ({bench.Fpga.LastRun?.Length} bytes).");
    }

    [Fact]
    public async Task A_watch_reads_signals_by_name_in_any_case_and_asks_once_whether_the_board_keeps_the_kbit()
    {
        await using var bench = new Bench(watch: _ => 7);
        await bench.ConnectAsync();
        byte[] counter = Kbit("counter8");
        await bench.Host.LoadAsync(counter, "counter8.kbit");
        int asked = bench.Fpga.StatusAsked;

        var first = await bench.Host.WatchAsync(counter, "counter8.kbit", ["COUT"]);
        var outputs = await bench.Host.WatchAsync(counter, "counter8.kbit", null);
        Assert.True(first.Values is [("cout", "00000111")],
            $"'COUT' names counter8's cout (8 bits) in any case, and the board's 7 reads 00000111; got {string.Join(", ", first.Values)}.");
        Assert.True(outputs.Values.Select(v => v.Signal).SequenceEqual(["cout"]),
            $"with no names, a watch reads every output of counter8 (cout); got {string.Join(", ", outputs.Values.Select(v => v.Signal))}.");
        Assert.True(bench.Fpga.StatusAsked == asked,
            $"the service loaded counter8 itself, so a watch needs no FPGA_STATUS to know the board keeps it; the board answered {bench.Fpga.StatusAsked - asked}.");

        var ex = await Assert.ThrowsAsync<BoardRequestException>(() => bench.Host.WatchAsync(counter, "counter8.kbit", ["count"]));
        Assert.True(ex.Part == BoardRequestPart.Signal && ex.Message.Contains("'count'", StringComparison.Ordinal) && ex.Message.Contains("cout", StringComparison.Ordinal),
            $"a signal counter8 does not have must be refused naming it and what counter8 has (cout…); got {ex.Part}: {ex.Message}");
    }

    [Fact]
    public async Task The_status_says_whether_the_board_keeps_this_kbit_and_an_erase_empties_it()
    {
        await using var bench = new Bench();
        await bench.ConnectAsync();
        byte[] counter = Kbit("counter8"), other = Kbit("lfsr8");
        await bench.Host.LoadAsync(counter, "counter8.kbit");

        var mine = await bench.Host.StatusAsync(counter);
        var notMine = await bench.Host.StatusAsync(other);
        await bench.Host.EraseAsync();
        var empty = await bench.Host.StatusAsync(counter);
        Assert.True(mine.IsThisKbit == true && notMine.IsThisKbit == false && mine.Board.Size == counter.Length && !mine.HasRun,
            $"after loading counter8 the status says it keeps counter8 ({counter.Length} bytes) and not lfsr8, not yet run; got " +
            $"{mine.IsThisKbit}/{notMine.IsThisKbit}, {mine.Board.Size} bytes, has run {mine.HasRun}.");
        Assert.True(empty.Board.State == FpgaBoardState.Empty && empty.IsThisKbit is null,
            $"after an erase the board keeps nothing, so whether it is counter8 has no answer; got {empty.Board.State}, {empty.IsThisKbit}.");
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.Host.RunAsync(new FpgaRunRequest(counter, "counter8.kbit", FpgaRunMode.Timer, Hz: 1)));
        Assert.True(ex.Message.Contains("keeps no .kbit", StringComparison.Ordinal),
            $"after an erase, a run of counter8 must say the board keeps no .kbit (the service forgot what it loaded); got: {ex.Message}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_idle_connection_stays_open_and_without_the_keep_alive_the_board_ends_it(bool keepAlive)
    {
        await using var bench = new Bench(silence: TimeSpan.FromSeconds(1.5), keepAlive: keepAlive);
        await bench.ConnectAsync();
        await Task.Delay(TimeSpan.FromSeconds(4));  // longer than the board's silence (1.5 s here; 3 s over USB)
        if (keepAlive)
        {
            var status = await bench.Host.StatusAsync();
            Assert.True(status.Board.State == FpgaBoardState.Empty && bench.Host.Connection is { Lost: null },
                $"with the keep-alive, an answer comes after 4 s idle and the connection is not lost; got {status.Board.State}, lost: {bench.Host.Connection?.Lost}.");
            return;
        }
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.Host.StatusAsync());
        Assert.True(ex.Kind == BoardFailure.Refused && ex.Message.Contains("no session", StringComparison.Ordinal),
            $"without the keep-alive, the board ends the session after 1.5 s of silence and refuses the next order with NO_SESSION; got {ex.Kind}: {ex.Message}");
    }

    [Fact]
    public async Task A_connection_that_falls_says_why_and_the_next_call_says_to_connect_again()
    {
        await using var bench = new Bench();
        await bench.ConnectAsync();
        int changes = 0;
        bench.Host.Changed += () => Interlocked.Increment(ref changes);
        await bench.UnplugAsync();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (bench.Host.Connection?.Lost is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(bench.Host.Connection?.Lost is { Length: > 0 } && Volatile.Read(ref changes) > 0,
            $"when the board's side goes away the connection says why and Changed tells; lost: {bench.Host.Connection?.Lost ?? "null"}, changes: {changes}.");
        var ex = await Assert.ThrowsAsync<BoardException>(() => bench.Host.StatusAsync());
        Assert.True(ex.Kind == BoardFailure.SessionEnded && ex.Message.Contains("connect it again", StringComparison.Ordinal),
            $"the next call after a lost connection must say it was lost and to connect again; got {ex.Kind}: {ex.Message}");
    }

    [Fact]
    public async Task Calls_at_the_same_time_go_one_after_another_and_a_recorded_run_gives_its_bytes()
    {
        await using var bench = new Bench();
        await bench.ConnectAsync();
        byte[] counter = Kbit("counter8");
        await bench.Host.LoadAsync(counter, "counter8.kbit");
        var statuses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => bench.Host.StatusAsync(counter)));
        Assert.True(statuses.All(s => s.IsThisKbit == true), "eight status calls at once each get the board's answer, one after another.");

        var reply = new byte[Messages.FpgaRecordHeader + 3];
        reply[0] = (byte)FpgaRecordState.Ended;
        BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(1), 5);
        reply[^3] = 1; reply[^2] = 2; reply[^1] = 3;
        bench.Fpga.RecordReplies.Enqueue(reply);
        var taken = new List<byte>();
        FpgaRunSettings? started = null;
        var outcome = await bench.Host.RecordAsync(new FpgaRunRequest(counter, "counter8.kbit", FpgaRunMode.Fastest, Cycles: 5),
            data => taken.AddRange(data), TimeSpan.FromMilliseconds(10), run => started = run);
        Assert.True(taken.SequenceEqual(new byte[] { 1, 2, 3 }) && outcome.Bytes == 3 && outcome.Last.State == FpgaRecordState.Ended && started is { Cycles: 5 },
            $"a recorded run gives the board's bytes (1 2 3), ends with the run and says when it started; got [{string.Join(' ', taken)}], " +
            $"{outcome.Bytes} bytes, {outcome.Last.State}, started: {started}.");
        Assert.True(bench.Fpga.LastRun is { Length: 11 } run && run[10] == 1,
            $"the recorded run is FPGA_RUN with «record» (11 bytes, the last 1); got {bench.Fpga.LastRun?.Length} bytes.");
    }
}
