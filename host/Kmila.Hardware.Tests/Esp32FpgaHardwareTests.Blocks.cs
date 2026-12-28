using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>Skipped, saying why, without KMILA_HW_PORT, or without KMILA_HW_BLE: a Python with bleak and a Bluetooth adapter.</summary>
public sealed class Esp32BleFactAttribute : FactAttribute
{
    public const string PythonVariable = "KMILA_HW_BLE";

    public Esp32BleFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)))
            Skip = $"needs a real ESP32 DevKit with the bridge firmware: set {Esp32HardwareFactAttribute.PortVariable} to its serial port.";
        else if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PythonVariable)))
            Skip = $"needs this PC's Bluetooth: set {PythonVariable} to a Python with bleak (the homelab's ~/kmila-hw/venv/bin/python), " +
                   "which runs tools/ble-echo.py as the central.";
    }
}

/// <summary>Skipped, saying why, without KMILA_HW_PORT and KMILA_HW_PORT2: a second ESP32 with the bridge firmware.</summary>
public sealed class Esp32TwoBoardsFactAttribute : FactAttribute
{
    public const string SecondPortVariable = "KMILA_HW_PORT2";

    public Esp32TwoBoardsFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SecondPortVariable)))
            Skip = $"needs two ESP32 boards with the bridge firmware 0.6.0, one to send and one to hear: set " +
                   $"{Esp32HardwareFactAttribute.PortVariable} and {SecondPortVariable} to their serial ports.";
    }
}

/// <summary>
/// The board's blocks on the real board (HW-E6, plan E6.6), with no one at it: the designs of conformance/kvfpga/blocks,
/// linked for the board (conformance/kvfpga/board/*-esp32.kbit), each measured from what it counts. The PWM is read
/// back from its own pad, the UART hears itself on one pad, UDP answers this PC, ESP-NOW sends by air, and BLE answers
/// the PC's Bluetooth through tools/ble-echo.py. Needs the debug firmware 0.6.0 or later.
/// </summary>
public partial class Esp32FpgaHardwareTests
{
    /// <summary>A block design's .kbit on the board, its clock port and the watch numbers of the outputs a test reads.</summary>
    private sealed record BlockDesign(string Top, string Kbit, byte Clock, IReadOnlyList<ushort> Watches, IReadOnlyList<string> Names);

    private static BlockDesign DesignOf(string top, params string[] outputs)
    {
        string kbit = Kbit($"{top}-esp32.kbit");
        using var fpga = NativeFpga.Open(File.ReadAllBytes(kbit), kbit);
        return new(top, kbit, (byte)fpga.WatchNumber("clk"), [.. outputs.Select(o => fpga.WatchNumber(o))], outputs);
    }

    private async Task<Rig> OpenForBlocksAsync(string? port = null)
    {
        var rig = await Rig.OpenAsync(output, port: port);
        if (rig.Hello.Firmware < BoardSession.BlocksFirmware)
        {
            await rig.DisposeAsync();
            Assert.Fail($"{rig.Port}: the blocks' tests need the firmware {BoardSession.BlocksFirmware} or later, and the board has " +
                        $"{rig.Hello.Firmware}: flash it (cd firmware && pio run -e esp32dev_debug -t upload).");
        }
        return rig;
    }

    private static async Task<BlockDesign> LoadAndRunAsync(Rig rig, string top, FpgaRunMode mode, uint milliHz, params string[] outputs)
    {
        var design = DesignOf(top, outputs);
        await rig.Session.FpgaLoadAsync(File.ReadAllBytes(design.Kbit), null, Step);
        await rig.Session.FpgaRunAsync(new FpgaRunSettings(mode, design.Clock, milliHz, 0), Step);
        return design;
    }

    private static async Task<uint[]> ReadAsync(BoardSession session, BlockDesign design)
    {
        var reply = await session.FpgaWatchAsync(design.Watches, Step);
        return [.. reply.Values.Select(v => v.Words[0])];
    }

    private static string Show(BlockDesign design, uint[] values) =>
        string.Join(", ", design.Names.Select((n, i) => $"{n} {values[i]}"));

    /// <summary>
    /// <paramref name="work"/> with the USB session kept open: a PING each <see cref="BoardSession.KeepOpenEvery"/> until it
    /// ends. The board ends a session after 3 s without frames (and its blocks keep running, D-HW29), and work that does not
    /// talk to the session (UDP, BLE) takes longer than that.
    /// </summary>
    private static async Task KeptOpenAsync(BoardSession session, Task work)
    {
        while (await Task.WhenAny(work, Task.Delay(BoardSession.KeepOpenEvery)) != work)
            await session.PingAsync(Step);
        await work;
    }

    // Watches until `done` says so or `limit` passes; the last values either way.
    private static async Task<uint[]> WatchUntilAsync(BoardSession session, BlockDesign design, Func<uint[], bool> done, TimeSpan limit)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var values = await ReadAsync(session, design);
            if (done(values) || waited.Elapsed > limit) return values;
            await Task.Delay(100);
        }
    }

    [Esp32HardwareTheory]
    [InlineData("uart_probe", 115_200)]
    [InlineData("uart_probe_fast", 921_600)]
    public async Task Blocks1_a_uart_in_loopback_on_one_pad_hears_its_thousand_bytes_in_order(string top, int baud)
    {
        await using var rig = await OpenForBlocksAsync();
        var design = await LoadAndRunAsync(rig, top, FpgaRunMode.Fastest, 0, "sent", "good", "bad");
        var v = await WatchUntilAsync(rig.Session, design, v => v[1] + v[2] >= 1000, TimeSpan.FromSeconds(20));
        Assert.True(v is [1000, 1000, 0],
            $"{top}: UART1 at {baud} baud with tx and rx on GPIO4 must hear the 1000 bytes it sends, each the one after the last: " +
            $"{Show(design, v)} (within 20 s); expected sent 1000, good 1000, bad 0.{rig.Context()}");
    }

    // A probe of the PWM's pad: its counts `span` apart, with the time between the two readings.
    private async Task<(double Samples, double High, double Rises, double Seconds)> SamplePwmAsync(string top, FpgaRunMode mode, uint milliHz,
        TimeSpan span)
    {
        await using var rig = await OpenForBlocksAsync();
        var design = await LoadAndRunAsync(rig, top, mode, milliHz, "samples", "high", "rises");
        await Task.Delay(500);
        var a = await ReadAsync(rig.Session, design);
        var between = Stopwatch.StartNew();
        await rig.Session.KeepOpenAsync(span);
        var b = await ReadAsync(rig.Session, design);
        double seconds = between.Elapsed.TotalSeconds;
        output.WriteLine($"{top}: {Show(design, a)} then {Show(design, b)}, {seconds:F3} s apart");
        return (b[0] - a[0], b[1] - a[1], b[2] - a[2], seconds);
    }

    [Esp32HardwareFact]
    public async Task Blocks2_the_pwm_drives_its_pad_at_its_frequency_and_duty()
    {
        // Duty: pwm_probe (1 kHz, 64/256 = 25 %) sampled by the board's timer at 3001 Hz, no simple fraction or
        // multiple of 1 kHz: the samples sweep the PWM's period instead of falling on the same few points of it
        // (docs/BLOQUES.md, kmila_pwm).
        var duty = await SamplePwmAsync("pwm_probe", FpgaRunMode.Timer, 3_001_000, TimeSpan.FromSeconds(4));
        double share = duty.High / duty.Samples, rate = duty.Samples / duty.Seconds;
        Assert.True(share is >= 0.225 and <= 0.275 && rate >= 0.9 * 3001,
            $"pwm_probe: the pad was high in {duty.High} of {duty.Samples} samples ({share:P1}); expected 25 % ± 10 % of it. The design " +
            $"ran {rate:F0} cycles/s; expected the timer's 3001 (at least 90 %).");

        // Frequency: pwm_probe_slow (50 Hz) as fast as the board goes. Its 5 ms on outlast any pause of the sampling (the
        // bridge loop's turn, 1 ms of each 5), so the design counts every period.
        var frequency = await SamplePwmAsync("pwm_probe_slow", FpgaRunMode.Fastest, 0, TimeSpan.FromSeconds(4));
        double hz = frequency.Rises / frequency.Seconds;
        Assert.True(hz is >= 47.5 and <= 52.5,
            $"pwm_probe_slow: {frequency.Rises} rising edges of the pad in {frequency.Seconds:F3} s ({hz:F2} Hz, from {frequency.Samples} " +
            "samples); expected 50 Hz ± 5 %.");
    }

    private sealed record EchoResult(int Count, int Exact, int Resent, IReadOnlyList<string> Problems, double MedianMs, double P95Ms)
    {
        public override string ToString() =>
            $"{Exact}/{Count} exact, {Resent} resent, rtt median {MedianMs:F1} ms, p95 {P95Ms:F1} ms" +
            (Problems.Count > 0 ? $"; {string.Join("; ", Problems.Take(5))}" : "");
    }

    /// <summary>
    /// <paramref name="count"/> datagrams to the board's UDP block, one at a time, each waited for 500 ms and sent up to 3
    /// times (Wi-Fi loses some): each must come back as it went. An echo of an earlier datagram (sent twice, answered
    /// twice) is not counted; any other reply is a problem.
    /// </summary>
    private static async Task<EchoResult> UdpEchoAsync(IPAddress board, int port, int count)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var target = new IPEndPoint(board, port);
        var rtts = new List<double>();
        var problems = new List<string>();
        int exact = 0, resent = 0;
        static string Packet(int i) => $"kmila udp {i:000} kmila udp {i:000} ";
        for (int i = 0; i < count; i++)
        {
            byte[] packet = Encoding.ASCII.GetBytes(Packet(i));
            bool back = false;
            for (int attempt = 0; attempt < 3 && !back; attempt++)
            {
                if (attempt > 0) resent++;
                var sent = Stopwatch.StartNew();
                await udp.SendAsync(packet, target);
                while (!back && sent.Elapsed < TimeSpan.FromMilliseconds(500))
                {
                    using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(500) - sent.Elapsed);
                    UdpReceiveResult reply;
                    try
                    {
                        reply = await udp.ReceiveAsync(wait.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;  // this try's 500 ms passed: the next try sends it again, and three without an echo are a problem below
                    }
                    if (reply.Buffer.AsSpan().SequenceEqual(packet))
                    {
                        back = true;
                        exact++;
                        rtts.Add(sent.Elapsed.TotalMilliseconds);
                    }
                    else if (!Enumerable.Range(0, i).Any(j => Encoding.ASCII.GetString(reply.Buffer) == Packet(j)))
                    {
                        problems.Add($"datagram {i}: {reply.Buffer.Length} bytes came back from {reply.RemoteEndPoint}, not the {packet.Length} sent " +
                                     $"(\"{Encoding.ASCII.GetString(reply.Buffer)}\")");
                    }
                }
            }
            if (!back) problems.Add($"datagram {i} did not come back in 3 tries of 500 ms");
        }
        rtts.Sort();
        return new(count, exact, resent, problems, rtts.Count > 0 ? rtts[rtts.Count / 2] : double.NaN,
            rtts.Count > 0 ? rtts[(int)(rtts.Count * 0.95)] : double.NaN);
    }

    private static async Task<IPAddress> NetworkAddressAsync(BoardSession session, string where)
    {
        // Only the state and the address: the report also carries the network's name, which never goes to the output.
        var wifi = await session.WifiStatusAsync(Step);
        Assert.True(wifi.State == WifiState.Connected,
            $"{where}: the board is not on a network (Wi-Fi {wifi.State}, reason {wifi.Reason}), and this test sends it UDP from this PC: " +
            "join it to this PC's network first (kmila-board wifi set …).");
        return wifi.Address;
    }

    [Esp32HardwareFact]
    public async Task Blocks3_a_udp_echo_answers_every_datagram_and_keeps_answering_after_the_session_ends()
    {
        IPAddress board;
        EchoResult first;
        uint[] counted;
        BlockDesign design;
        await using (var rig = await OpenForBlocksAsync())
        {
            board = await NetworkAddressAsync(rig.Session, rig.Port);
            design = await LoadAndRunAsync(rig, "udp_echo", FpgaRunMode.Fastest, 0, "link", "echoed");
            var up = await WatchUntilAsync(rig.Session, design, v => v[0] == 1, TimeSpan.FromSeconds(10));
            Assert.True(up[0] == 1, $"udp_echo: its link never rose within 10 s ({Show(design, up)}) though the board is on its network.{rig.Context()}");
            var echo = UdpEchoAsync(board, 4210, 200);
            await KeptOpenAsync(rig.Session, echo);
            first = await echo;
            counted = await ReadAsync(rig.Session, design);
            await rig.ByeAsync();  // the session ends; the design and its block keep running (D-HW29)
        }
        var after = await UdpEchoAsync(board, 4210, 20);
        await using (await OpenForBlocksAsync()) { }  // erased for the next test
        output.WriteLine($"udp_echo at {board}:4210: {first}; after the session ended: {after}");
        Assert.True(first.Exact == 200 && counted[1] >= 200,
            $"udp_echo at {board}:4210 must send back every datagram as it came: {first}; the design counted {Show(design, counted)}.");
        Assert.True(after.Exact == 20, $"after the session ended the design must go on answering (D-HW29): {after}.");
    }

    [Esp32WifiFact]
    public async Task Blocks3b_a_design_loaded_over_WiFi_answers_this_PC_by_UDP()
    {
        await using var bench = await WifiBench.OpenAsync();
        await using var board = await bench.ConnectAsync();
        var session = board.Session;
        var design = DesignOf("udp_echo", "link", "echoed");
        await session.FpgaEraseAsync(WifiBench.Step);
        try
        {
            await session.FpgaLoadAsync(File.ReadAllBytes(design.Kbit), null, WifiBench.Step);
            await session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Fastest, design.Clock, 0, 0), WifiBench.Step);
            // The address this session reached the board at (WIFI_STATUS only travels over USB, PROTOCOLO.md «Seguridad»).
            var address = await bench.ResolveAsync();
            var result = await UdpEchoAsync(address, 4210, 200);
            output.WriteLine($"udp_echo over Wi-Fi at {address}:4210: {result}");
            Assert.True(result.Exact == 200, $"udp_echo, loaded over Wi-Fi ({board.Link.Where}), must send back every datagram: {result}.");
        }
        finally
        {
            await session.FpgaEraseAsync(WifiBench.Step);
        }
    }

    // ESP-NOW for two seconds, then stopped: what the probe counted (its values stay after the stop).
    // FPGA_STOP with ESP-NOW running. An unacknowledged stop (once in 10 full HIL runs, NOTAS 2026-12-23) fails with the
    // board's log and what it says after it: «fpga: stopped» in the log means the stop happened and its ACK was lost;
    // without it, the stop itself took longer than the limit.
    private static async Task StopSayingWhyNotAsync(Rig rig, string top)
    {
        try
        {
            await rig.Session.FpgaStopAsync(Step);
        }
        catch (BoardException ex) when (ex.Kind == BoardFailure.NoAnswer)
        {
            string after;
            try
            {
                var status = await rig.Session.FpgaStatusAsync(Step);
                after = $"then the board said its FPGA is {status.State} at {status.Cycles} cycles";
            }
            catch (BoardException again)
            {
                after = $"and the status after it failed too: {again.Message}";
            }
            throw new BoardException($"{top}: {ex.Message} With ESP-NOW running, {after}.{rig.Context()}", ex);
        }
    }

    private async Task<(uint Done, uint Ok, WifiState WifiAfter)> EspNowAsync(string top)
    {
        await using var rig = await OpenForBlocksAsync();
        var before = (await rig.Session.WifiStatusAsync(Step)).State;
        var design = await LoadAndRunAsync(rig, top, FpgaRunMode.Fastest, 0, "done", "ok", "heard");
        await Task.Delay(2000);
        await StopSayingWhyNotAsync(rig, top);
        var v = await ReadAsync(rig.Session, design);
        // ESP-NOW shares the radio with the board's network (D-HW34): after the stop the board is where it was.
        var waited = Stopwatch.StartNew();
        var after = (await rig.Session.WifiStatusAsync(Step)).State;
        while (after != before && waited.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(500);
            after = (await rig.Session.WifiStatusAsync(Step)).State;
        }
        output.WriteLine($"{top}: {Show(design, v)}; Wi-Fi {before} before, {after} after.{rig.Context()}");
        Assert.True(after == before, $"{top}: the board's Wi-Fi was {before} before ESP-NOW ran and is {after} 15 s after it stopped.{rig.Context()}");
        return (v[0], v[1], after);
    }

    [Esp32HardwareFact]
    public async Task Blocks4_espnow_confirms_a_broadcast_and_not_a_send_to_a_board_that_is_not_there()
    {
        var all = await EspNowAsync("espnow_probe");
        Assert.True(all.Done >= 50 && all.Ok == all.Done,
            $"espnow_probe (broadcast): {all.Done} sends finished in 2 s, {all.Ok} confirmed; expected at least 50, all confirmed.");
        var nobody = await EspNowAsync("espnow_probe_nobody");
        Assert.True(nobody.Done >= 20 && nobody.Ok == 0,
            $"espnow_probe_nobody (to 02:00:00:00:00:01, no such board): {nobody.Done} sends finished in 2 s, {nobody.Ok} confirmed; " +
            "expected at least 20, none confirmed.");
    }

    [Esp32HardwareFact]
    public async Task Blocks4b_stopping_espnow_while_it_sends_never_restarts_the_board()
    {
        // Firmware 0.7.0 panicked about once in 120 stops: esp_now_deinit with a send in flight, and the Wi-Fi task then
        // called the send's callback deinit had just cleared (core dump, NOTAS 2026-12-23). espnow_probe sends as fast as
        // the radio takes it, so nearly every stop finds a send in flight: 300 stops, each 50 ms into its run.
        const int Stops = 300;
        await using var rig = await OpenForBlocksAsync();
        var design = DesignOf("espnow_probe", "done", "ok", "heard");
        await rig.Session.FpgaLoadAsync(File.ReadAllBytes(design.Kbit), null, Step);
        var run = new FpgaRunSettings(FpgaRunMode.Fastest, design.Clock, 0, 0);
        for (int i = 1; i <= Stops; i++)
        {
            await rig.Session.FpgaRunAsync(run, Step);
            await Task.Delay(50);
            await StopSayingWhyNotAsync(rig, $"espnow_probe, stop {i} of {Stops}");
        }
    }

    [Esp32TwoBoardsFact]
    public async Task Blocks5_a_second_board_hears_the_first_ones_espnow_broadcast()
    {
        await using var listener = await OpenForBlocksAsync(Environment.GetEnvironmentVariable(Esp32TwoBoardsFactAttribute.SecondPortVariable));
        await using var sender = await OpenForBlocksAsync();
        // Both run espnow_probe; on the listener `go` is its GPIO13, pulled up: it sends too, which does not change what it hears.
        var heard = await LoadAndRunAsync(listener, "espnow_probe", FpgaRunMode.Fastest, 0, "heard");
        var sent = await LoadAndRunAsync(sender, "espnow_probe", FpgaRunMode.Fastest, 0, "done");
        await Task.Delay(2000);
        var h = await ReadAsync(listener.Session, heard);
        var s = await ReadAsync(sender.Session, sent);
        Assert.True(h[0] >= 20, $"the board on {listener.Port} heard {h[0]} ESP-NOW packets in 2 s while the one on {sender.Port} finished " +
                                $"{s[0]} sends; expected at least 20.");
    }

    // The folder above the tests' own that holds `relative` (the KmilaHardware checkout).
    private static string RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException($"{relative} is in no folder above {AppContext.BaseDirectory}: run the tests from the KmilaHardware checkout.");
    }

    [Esp32BleFact]
    public async Task Blocks6_a_ble_echo_sends_back_what_the_PC_writes()
    {
        await using var rig = await OpenForBlocksAsync();
        var design = await LoadAndRunAsync(rig, "ble_echo", FpgaRunMode.Fastest, 0, "connected", "echoed");
        string python = Environment.GetEnvironmentVariable(Esp32BleFactAttribute.PythonVariable)!, script = RepoFile("tools/ble-echo.py");
        var start = new ProcessStartInfo(python, [script, "kmila-eco", "50", "20"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var central = Process.Start(start) ?? throw new InvalidOperationException($"{python} {script} did not start.");
        var stdout = central.StandardOutput.ReadToEndAsync();
        var stderr = central.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await KeptOpenAsync(rig.Session, central.WaitForExitAsync(limit.Token));
        }
        catch (OperationCanceledException)
        {
            central.Kill(entireProcessTree: true);
            Assert.Fail($"{script} did not end within 2 minutes; it said: {await stdout} {await stderr}{rig.Context()}");
        }
        string said = $"{(await stdout).Trim()} {(await stderr).Trim()}".Trim();
        output.WriteLine(said);
        var v = await WatchUntilAsync(rig.Session, design, v => v[0] == 0, TimeSpan.FromSeconds(5));
        Assert.True(central.ExitCode == 0 && v[1] == 50,
            $"ble_echo («kmila-eco»): the PC's central says «{said}» (exit {central.ExitCode}); the design counted {Show(design, v)}; " +
            $"expected 50/50 exact and echoed 50.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Blocks7_the_session_answers_while_the_blocks_run()
    {
        await using var rig = await OpenForBlocksAsync();
        var idle = new List<double>();
        for (int i = 0; i < 100; i++) idle.Add((await rig.Session.PingAsync(Step)).TotalMilliseconds);
        await LoadAndRunAsync(rig, "espnow_probe", FpgaRunMode.Fastest, 0, "done");
        var busy = new List<double>();
        for (int i = 0; i < 100; i++) busy.Add((await rig.Session.PingAsync(Step)).TotalMilliseconds);
        static string Of(List<double> ms) { ms.Sort(); return $"p50 {ms[50]:F1} · p99 {ms[99]:F1} · max {ms[^1]:F1} ms"; }
        string seen = $"PING without the FPGA {Of(idle)}; with espnow_probe broadcasting {Of(busy)}";
        output.WriteLine(seen);
        Assert.True(busy[^1] < 200, $"D-HW29: the bridge must keep answering while a design's blocks run: {seen}; expected every PING under 200 ms.");
    }

    // A .kbit the PC would refuse (BoardLink and BitstreamCompiler check what the board reserves), made by changing one
    // block parameter after the compiler and the map: the board must refuse it on its own.
    private static byte[] WithParam(string top, string map, Func<FpgaBlockParam, FpgaBlockParam> change)
    {
        string netlist = Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "blocks", $"{top}.json.gz");
        var k = BitstreamCompiler.Compile(new YosysJsonSource(FpgaFiles.ReadText(netlist), netlist).Read(top)).Bitstream;
        var board = BoardCatalog.Load(Path.Combine(AppContext.BaseDirectory, "boards")).Get("esp32-devkitc");
        var problems = BoardLink.Apply(k, PinMap.Load(Path.Combine(AppContext.BaseDirectory, "maps", map)), board);
        Assert.True(problems.Count == 0, $"{top} with maps/{map}: {string.Join(" | ", problems)}");
        var before = k.Blocks[0].Params;
        k.Blocks[0] = k.Blocks[0] with { Params = [.. before.Select(change)] };
        Assert.True(!k.Blocks[0].Params.SequenceEqual(before), $"{top}: the change touched none of its block's parameters ({string.Join(", ", before)}).");
        return k.ToBytes();
    }

    [Esp32HardwareFact]
    public async Task Blocks8_the_board_refuses_a_block_on_what_Kmila_keeps_saying_why()
    {
        await using var rig = await OpenForBlocksAsync();
        async Task<string> Refusal(string what, byte[] image, byte clock)
        {
            try
            {
                await rig.Session.FpgaLoadAsync(image, null, Step);
                await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Fastest, clock, 0, 0), Step);
            }
            catch (BoardException ex)
            {
                var status = await rig.Session.FpgaStatusAsync(Step);
                Assert.True(status.State != FpgaBoardState.Running, $"{what}: refused, yet the FPGA is {status.State}.{rig.Context()}");
                return ex.Message;
            }
            Assert.Fail($"{what}: the board took it and runs it.{rig.Context()}");
            return "";
        }
        byte udpClock = DesignOf("udp_echo").Clock, uartClock = DesignOf("uart_probe").Clock;
        string port = await Refusal("a UDP block on Kmila's port 7269",
            WithParam("udp_echo", "net-echo-fpga-esp32.json", p => p.Name == "LOCAL_PORT" ? FpgaBlockParam.Of("LOCAL_PORT", 7269) : p), udpClock);
        Assert.True(port.Contains("ESP_ERR_INVALID_ARG", StringComparison.Ordinal),
            $"a UDP block on port 7269 (the bridge's TCP port) must be refused with ESP_ERR_INVALID_ARG: {port}");
        string uart0 = await Refusal("a UART block on UART0's pins",
            WithParam("uart_probe", "uart-probe-fpga-esp32.json", p => p.Name switch { "tx" => p with { Gpio = 1 }, "rx" => p with { Gpio = 3 }, _ => p }), uartClock);
        Assert.True(uart0.Contains("GPIO1", StringComparison.Ordinal) && uart0.Contains("reserves", StringComparison.Ordinal),
            $"a UART on GPIO1/GPIO3 (UART0, the bridge's own) must be refused naming the pin: {uart0}");
    }

    [Esp32HardwareFact]
    public async Task Test10_a_board_clock_the_design_cannot_keep_leaves_the_session_its_turn()
    {
        // At 10 kHz the counter's edges take all of core 1 but the timer interrupt's own time; before the bridge loop kept
        // its turn (HW-E6), the board stopped answering, by USB and by Wi-Fi, until it was restarted.
        await using var rig = await Rig.OpenAsync(output);
        await rig.Session.FpgaLoadAsync(File.ReadAllBytes(Counter), null, Step);
        await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Timer, C.Clock, 10_000_000, 0), Step);
        var a = await rig.Session.FpgaStatusAsync(Step);
        var between = Stopwatch.StartNew();
        var pings = new List<double>();
        for (int i = 0; i < 50; i++) pings.Add((await rig.Session.PingAsync(Step)).TotalMilliseconds);
        var b = await rig.Session.FpgaStatusAsync(Step);
        double rate = (b.Cycles - a.Cycles) / between.Elapsed.TotalSeconds;
        pings.Sort();
        string seen = $"PING p50 {pings[25]:F1} · max {pings[^1]:F1} ms with the counter at {rate:F0} cycles/s (10 kHz asked)";
        output.WriteLine(seen);
        Assert.True(b.State == FpgaBoardState.Running && pings[^1] < 200 && rate > 1000,
            $"D-HW29: {seen}; the FPGA is {b.State}. Expected it running and every PING under 200 ms.{rig.Context()}");
    }
}
