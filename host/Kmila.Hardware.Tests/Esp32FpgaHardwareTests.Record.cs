using System.Diagnostics;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Recording on the real board and replaying on the PC (HW-E7, plan E7.5), with no one at the board: each block's design
/// recorded while it talks to the world (the UART to itself, UDP to this PC, ESP-NOW by air, the PWM to its pad, BLE to
/// this PC's Bluetooth) replays the same on this PC; the counter with BOOT pressed between edges; the board's buffer full
/// while the run goes on; a session cut mid-recording; and the bridge answering while it records (D-HW29). Needs the
/// debug firmware 0.7.0.
/// </summary>
public partial class Esp32FpgaHardwareTests
{
    // At 115 200 baud, as the other tests of the board, unless `negotiate` (921 600, as kmila-board connects): 115 200
    // carries about 10 KB/s of recording, so the designs run at rates that record less than that.
    private async Task<Rig> OpenForRecordingAsync(bool negotiate = false)
    {
        var rig = await Rig.OpenAsync(output, negotiate: negotiate);
        if (rig.Hello.Firmware < BoardSession.RecordingFirmware)
        {
            await rig.DisposeAsync();
            Assert.Fail($"{rig.Port}: the recording's tests need the firmware {BoardSession.RecordingFirmware} or later, and the board has " +
                        $"{rig.Hello.Firmware}: flash it (cd firmware && pio run -e esp32dev_debug -t upload).");
        }
        return rig;
    }

    /// <summary>What the PC took of a recording: its stream and the last reply.</summary>
    private sealed record Taken(byte[] Stream, FpgaRecordReply Last);

    /// <summary>
    /// The recording read as kmila-board fpga record reads it (FpgaRecordingReader.DrainAsync, every 20 ms when the board
    /// holds nothing new) until it ends or fills, or until <paramref name="stop"/> or <paramref name="limit"/> says so: then
    /// the run is stopped and the rest read. Each read is an order, so the session stays open.
    /// </summary>
    private static async Task<Taken> DrainAsync(BoardSession session, Func<bool>? stop, TimeSpan limit)
    {
        var stream = new MemoryStream();
        var waited = Stopwatch.StartNew();
        var last = await new FpgaRecordingReader(session, Step).DrainAsync(data => stream.Write(data), TimeSpan.FromMilliseconds(20),
            () => stop?.Invoke() == true || waited.Elapsed > limit);
        return new Taken(stream.ToArray(), last);
    }

    private static async Task<(BlockDesign Design, uint Crc)> LoadAndRecordAsync(Rig rig, string top, FpgaRunMode mode, uint milliHz, uint cycles,
        params string[] outputs)
    {
        var design = DesignOf(top, outputs);
        byte[] image = File.ReadAllBytes(design.Kbit);
        await rig.Session.FpgaLoadAsync(image, null, Step);
        await rig.Session.FpgaRunRecordedAsync(new FpgaRunSettings(mode, design.Clock, milliHz, cycles), Step);
        return (design, Crc32.Compute(image));
    }

    // The recording replayed on this PC's core with the .kbit the board ran: the report, the values of `outputs` it leaves.
    private (ReplayReport Report, long[] Values) ReplayOnThePc(BlockDesign design, uint crc, byte[] stream, params string[] outputs)
    {
        using var fpga = NativeFpga.Open(File.ReadAllBytes(design.Kbit), design.Kbit);
        var report = FpgaReplay.Run(fpga, crc, stream);
        var values = outputs.Select(o => (long)fpga.Read(fpga.FindPort(o)!)[0]).ToArray();
        output.WriteLine($"{design.Top}: {stream.Length} bytes recorded; on the PC: {report.Describe()}; " +
                         string.Join(", ", outputs.Select((o, i) => $"{o} {values[i]}")));
        return (report, values);
    }

    [Esp32HardwareTheory]
    [InlineData("uart_probe", "good")]
    [InlineData("espnow_probe", "done")]
    [InlineData("pwm_probe", "rises")]
    public async Task Record1_a_block_recorded_on_the_board_replays_the_same_on_the_PC(string top, string counted)
    {
        await using var rig = await OpenForRecordingAsync();
        // The PWM (about 9.5 bytes a cycle, measured) sampled by the board's timer at 397 Hz and ESP-NOW (about 7) at 1 kHz:
        // under 10 KB/s each, the link's rate at 115 200 (as fast as the board goes they record more: Record5). The UART as
        // fast as it goes, 20 000 cycles. 397 Hz, not 400: the timer and the PWM's 1 kHz share the board's crystal, so at
        // 400 Hz (2.5 periods a sample) every sample falls on one of two fixed phases of the PWM, which the run's start
        // picks; in half of the starts neither is in its 25 % high and the pad is never seen high (HW-E10.1, docs/BLOQUES.md).
        // At 397 Hz each sample moves 0.518 of a period, so the samples sweep every phase (as the 3001 Hz of Blocks2).
        var (mode, milliHz, cycles) = top switch
        {
            "pwm_probe" => (FpgaRunMode.Timer, 397_000u, 2_400u),
            "espnow_probe" => (FpgaRunMode.Timer, 1_000_000u, 4_000u),
            _ => (FpgaRunMode.Fastest, 0u, 20_000u),
        };
        // The PWM's samples and high beside its rises, so that a 0 says whether the pad was ever high in the samples.
        string[] outputs = top == "pwm_probe" ? [counted, "samples", "high"] : [counted];
        var (design, crc) = await LoadAndRecordAsync(rig, top, mode, milliHz, cycles, outputs);
        var taken = await DrainAsync(rig.Session, null, TimeSpan.FromSeconds(30));
        var board = await ReadAsync(rig.Session, design);
        var (report, values) = ReplayOnThePc(design, crc, taken.Stream, counted);
        Assert.True(taken.Last.State == FpgaRecordState.Ended && report is { Matches: true, End: ReplayEnd.Ended } && report.Cycles == cycles,
            $"{top}: {cycles} cycles recorded on the board ({taken.Last.State} at {taken.Last.Cycles}, {taken.Stream.Length} bytes) must " +
            $"replay whole and the same on the PC: {report.Describe()}.{rig.Context()}");
        Assert.True(values[0] == board[0] && values[0] > 0,
            $"{top}: the design's {counted} on the PC after the replay must be the board's at the end of the run, and not 0: " +
            $"PC {values[0]}, board {board[0]} (on the board: {Show(design, board)}).{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Record2_a_udp_echo_recorded_while_this_PC_talks_to_it_replays_the_same()
    {
        await using var rig = await OpenForRecordingAsync();
        var address = await NetworkAddressAsync(rig.Session, rig.Port);
        var (design, crc) = await LoadAndRecordAsync(rig, "udp_echo", FpgaRunMode.Fastest, 0, 0, "echoed");
        var echo = Task.Run(async () =>
        {
            await Task.Delay(1500);  // its link up
            return await UdpEchoAsync(address, 4210, 30);
        });
        var taken = await DrainAsync(rig.Session, () => echo.IsCompleted, TimeSpan.FromSeconds(60));
        var echoed = await echo;
        var (report, values) = ReplayOnThePc(design, crc, taken.Stream, "echoed");
        Assert.True(echoed.Exact == 30 && report.Matches && values[0] >= 30,
            $"udp_echo recorded while this PC sent 30 datagrams ({echoed}): the replay must match and echo them too; " +
            $"{report.Describe()}, echoed {values[0]}.{rig.Context()}");
    }

    [Esp32BleFact]
    public async Task Record3_a_ble_echo_recorded_with_this_PCs_central_replays_the_same()
    {
        await using var rig = await OpenForRecordingAsync();
        var (design, crc) = await LoadAndRecordAsync(rig, "ble_echo", FpgaRunMode.Fastest, 0, 0, "echoed");
        string python = Environment.GetEnvironmentVariable(Esp32BleFactAttribute.PythonVariable)!, script = RepoFile("tools/ble-echo.py");
        using var central = Process.Start(new ProcessStartInfo(python, [script, "kmila-eco", "20", "20"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException($"{python} {script} did not start.");
        var said = Task.WhenAll(central.StandardOutput.ReadToEndAsync(), central.StandardError.ReadToEndAsync());
        var done = central.WaitForExitAsync();
        var taken = await DrainAsync(rig.Session, () => done.IsCompleted, TimeSpan.FromMinutes(2));
        if (!done.IsCompleted) central.Kill(entireProcessTree: true);
        string text = string.Join(" ", (await said).Select(s => s.Trim()));
        var (report, values) = ReplayOnThePc(design, crc, taken.Stream, "echoed");
        Assert.True(central.ExitCode == 0 && report.Matches && values[0] == 20,
            $"ble_echo recorded while this PC's central wrote 20 packets («{text}», exit {central.ExitCode}): the replay must match " +
            $"and echo the 20; {report.Describe()}, echoed {values[0]}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Record4_BOOT_pressed_between_edges_is_recorded_and_replays_on_the_PC_only_with_its_kbit()
    {
        await using var rig = await OpenForRecordingAsync();
        // 20 Hz: an edge each 25 ms; BOOT (n_rst) pressed for 20 ms and released, 3 times. The board reads its inputs each
        // tick between edges (a Settle when one changed) and at each edge too: a change it first reads at an edge goes in
        // with that edge, with no Settle (FpgaRunner::edge), once in about ten runs here. So BOOT's 6 changes are counted
        // on n_rst in the replay, wherever they came; at least one Settle shows the changes between edges recorded too.
        var (design, crc) = await LoadAndRecordAsync(rig, "counter8", FpgaRunMode.Timer, 20_000, 0, "cout");
        var presses = Task.Run(async () =>
        {
            for (int i = 0; i < 3; i++)
            {
                await Task.Delay(700);
                rig.Boot(true);
                await Task.Delay(20);
                rig.Boot(false);
            }
            await Task.Delay(700);
        });
        var taken = await DrainAsync(rig.Session, () => presses.IsCompleted, TimeSpan.FromSeconds(20));
        var board = await ReadAsync(rig.Session, design);
        using (var fpga = NativeFpga.Open(File.ReadAllBytes(design.Kbit), design.Kbit))
        {
            // n_rst read after each step: its changes, those an edge took with it included.
            var nRst = fpga.FindPort("n_rst")!;
            var level = new uint[1];
            uint? last = null;
            int settles = 0, nRstChanges = 0;
            var report = FpgaReplay.Run(fpga, crc, taken.Stream, (_, step) =>
            {
                settles += step == FpgaStep.Settle ? 1 : 0;
                fpga.Read(nRst, level);
                if (last is { } was && was != level[0]) nRstChanges++;
                last = level[0];
            });
            var cout = new uint[1];
            fpga.Read(fpga.FindPort("cout")!, cout);
            output.WriteLine($"counter8 with BOOT: {report.Describe()}; n_rst changed {nRstChanges} times, {settles} of them between edges " +
                             $"(Settle); cout PC {cout[0]}, board {board[0]}");
            Assert.True(report is { Matches: true, End: ReplayEnd.Ended } && nRstChanges >= 6 && settles >= 1 && cout[0] == board[0] &&
                        cout[0] < report.Cycles,
                $"BOOT pressed and released 3 times must be recorded and replay the same: n_rst changed {nRstChanges} times in the replay " +
                $"(expected at least 6), {settles} of them between edges as a Settle (expected at least 1; one the board read at an edge " +
                $"goes in with it); {report.Describe()}; cout on the PC {cout[0]}, on the board {board[0]} (below the {report.Cycles} " +
                $"cycles: it was reset).{rig.Context()}");
        }

        using var lfsr = NativeFpga.Open(File.ReadAllBytes(Lfsr), Lfsr);
        var other = Assert.Throws<KvfpgaException>(() => FpgaReplay.Run(lfsr, Crc32.Compute(File.ReadAllBytes(Lfsr)), taken.Stream));
        Assert.True(other.Message.Contains($"0x{crc:x8}", StringComparison.Ordinal),
            $"the counter's recording replayed with lfsr8's .kbit is refused naming the counter's CRC32 ({crc:x8}): {other.Message}");
    }

    [Esp32HardwareFact]
    public async Task Record5_a_full_buffer_stops_the_recording_not_the_run_and_says_its_cycle()
    {
        await using var rig = await OpenForRecordingAsync();
        // pwm_probe as fast as the board goes: its pad, an input, changes every few cycles; nothing is read for 3 s, so
        // the 16 KB fill.
        var (design, crc) = await LoadAndRecordAsync(rig, "pwm_probe", FpgaRunMode.Fastest, 0, 0, "rises");
        await rig.Session.KeepOpenAsync(TimeSpan.FromSeconds(3));
        var taken = await DrainAsync(rig.Session, null, TimeSpan.FromSeconds(30));
        var status = await rig.Session.FpgaStatusAsync(Step);
        var (report, _) = ReplayOnThePc(design, crc, taken.Stream, "rises");
        Assert.True(taken.Last.State == FpgaRecordState.Full && status.State == FpgaBoardState.Running && status.Cycles > taken.Last.Cycles,
            $"after 3 s unread the recording is full and the run goes on: recording {taken.Last.State} at {taken.Last.Cycles}, " +
            $"{taken.Stream.Length} bytes; FPGA {status.State} at {status.Cycles} cycles.{rig.Context()}");
        Assert.True(report is { Matches: true, End: ReplayEnd.Full } && report.Recorded == taken.Last.Cycles && report.Cycles == report.Recorded,
            $"the full recording replays the same up to the cycle it says ({taken.Last.Cycles}): {report.Describe()}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Record6_a_session_cut_mid_recording_leaves_a_krec_that_replays_up_to_where_it_came()
    {
        string dir = Directory.CreateTempSubdirectory("kmila-hil-krec-").FullName;
        try
        {
            string path = Path.Combine(dir, "cut.krec");
            BlockDesign design;
            uint crc;
            var rig = await OpenForRecordingAsync();
            try
            {
                // As fast as the board goes: a check of the outputs every 1024 cycles keeps the stream growing.
                (design, crc) = await LoadAndRecordAsync(rig, "counter8", FpgaRunMode.Fastest, 0, 0, "cout");
                using var file = new KrecFile.Writer(path);
                var reader = new FpgaRecordingReader(rig.Session, Step);
                for (int i = 0; i < 10; i++)
                {
                    file.Append((await reader.NextAsync()).Data);
                    await Task.Delay(100);
                }
            }
            finally
            {
                rig.Abandon();  // the port closed without BYE, as when the PC's program dies
            }
            var contents = KrecFile.Read(path);
            var (report, _) = ReplayOnThePc(design, crc, contents.Stream, "cout");
            Assert.True(contents.Damage is null && report is { Matches: true, End: ReplayEnd.Cut } && report.Cycles > 0,
                $"a .krec written chunk by chunk until the session was cut reads whole (damage: {contents.Damage ?? "none"}) and replays " +
                $"the same up to its last record, saying it was cut: {report.Describe()}.");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            await Task.Delay(3500);  // the board ends the abandoned session after 3 s
            await using (await Rig.OpenAsync(output)) { }  // erased for the next test
        }
    }

    [Esp32HardwareFact]
    public async Task Record8_read_without_a_pause_at_921600_baud_the_recording_comes_whole()
    {
        // The PC reading the recording as fast as the board answers, at the negotiated 921 600 baud, while the PWM records
        // about 9 bytes a cycle at 1 kHz, about 9 KB/s (measured in HW-E10.1; at 1 kHz the samples fall on one phase of the
        // PWM, so its pad is almost always or almost never high, which this test does not look at). At that rate the DevKit's USB
        // bridge (CP2102) at times holds frames for seconds or
        // drops bytes (NOTAS, «enlace a 921 600»): each read asks from the last byte received, so the recording must still
        // come whole and replay the same. The pauses and the reads asked again are reported.
        await using var rig = await OpenForRecordingAsync(negotiate: true);
        var setAside = new System.Collections.Concurrent.ConcurrentQueue<string>();
        rig.Session.Dropped += d => setAside.Enqueue(d);
        var (design, crc) = await LoadAndRecordAsync(rig, "pwm_probe", FpgaRunMode.Timer, 1_000_000, 4_000, "rises");
        var reader = new FpgaRecordingReader(rig.Session, Step);
        var stream = new MemoryStream();
        double slowest = 0;
        var watch = Stopwatch.StartNew();
        FpgaRecordReply reply;
        do
        {
            var one = Stopwatch.StartNew();
            reply = await reader.NextAsync();
            slowest = Math.Max(slowest, one.Elapsed.TotalMilliseconds);
            stream.Write(reply.Data);
        } while (!reply.Done);
        string link = $"{stream.Length} bytes in {watch.Elapsed.TotalSeconds:F2} s, the slowest read {slowest:F0} ms, {reader.Retries} reads " +
                      $"asked again, {setAside.Count} frames set aside ({string.Join(" | ", setAside.Take(3))}); ended {reply.State} at {reply.Cycles}";
        var (report, _) = ReplayOnThePc(design, crc, stream.ToArray(), "rises");
        output.WriteLine(link);
        Assert.True(reader.Received == (ulong)stream.Length && report.Matches &&
                    report.End == (reply.State == FpgaRecordState.Full ? ReplayEnd.Full : ReplayEnd.Ended) && report.Cycles == reply.Cycles,
            $"read without a pause at 921 600 baud the recording must come whole (no byte missing or repeated) and replay the same " +
            $"to the cycle the board says: {link}; on the PC: {report.Describe()}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Record7_the_session_answers_while_the_board_records()
    {
        await using var rig = await OpenForRecordingAsync();
        await LoadAndRecordAsync(rig, "uart_probe_fast", FpgaRunMode.Fastest, 0, 0, "good");
        var reader = new FpgaRecordingReader(rig.Session, Step);
        var pings = new List<double>();
        for (int i = 0; i < 100; i++)
        {
            pings.Add((await rig.Session.PingAsync(Step)).TotalMilliseconds);
            if (i % 10 == 0) await reader.NextAsync();
        }
        pings.Sort();
        string seen = $"PING while recording uart_probe_fast: p50 {pings[50]:F1} · p99 {pings[99]:F1} · max {pings[^1]:F1} ms";
        output.WriteLine(seen);
        Assert.True(pings[^1] < 200, $"D-HW29: the bridge must keep answering while the board records: {seen}; expected every PING under 200 ms.{rig.Context()}");
    }
}
