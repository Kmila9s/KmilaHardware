using System.Buffers.Binary;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Kmila.Shared.Services.Vcd;
using Xunit;
using static Kmila.Hardware.Tests.ProtocolTests;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Recording a run and replaying it (HW-E7, docs/GRABACION.md) on the PC's side: revision 5's orders and answers against
/// conformance/frames.txt, the board's first record read back, a run recorded on the PC that replays the same (pins with
/// a reset between edges, and a block with its transport's answers), a replay that differs saying where, the .krec file
/// cut or damaged, and the replay's ports as a VCD that Kmila's reader reads.
/// </summary>
public class FpgaRecordingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly FpgaRunSettings Timer2Hz = new(FpgaRunMode.Timer, 0, 2_000, 0);

    private static string Kbit(string name) => Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "board", $"{name}-esp32.kbit");

    // ---- Revision 5 ----

    [Fact]
    public void Revision_5_orders_are_the_reference_bytes()
    {
        SameAs("fpga_run_recorded_timer_2hz", Messages.FpgaRun(0x3A, Timer2Hz, record: true));
        SameAs("fpga_record_read", Messages.FpgaRecordRead(0x3B, 0));
        SameAs("fpga_record_read_from_237", Messages.FpgaRecordRead(0x3E, 237));
        Assert.True(Messages.FpgaRun(0x2A, Timer2Hz, record: false).Body.AsSpan(0, 10).SequenceEqual(V("fpga_run_timer_2hz_port0").Payload.AsSpan(2)),
            "FPGA_RUN with «record» 0 carries revision 3's 10 bytes first.");
    }

    [Fact]
    public void The_boards_first_record_says_its_kbit_its_run_and_its_firmware()
    {
        var first = Messages.ParseFpgaRecordReply(Decode("fpga_record_reply_first_record"));
        Assert.True(first is { State: FpgaRecordState.Recording, Cycles: 0, Pending: 0 },
            $"fpga_record_reply_first_record: recording, cycle 0, nothing pending; got {first.State}, {first.Cycles}, {first.Pending}.");
        var info = FpgaReplay.Info(first.Data, "fpga_record_reply_first_record");
        Assert.True(info.KbitCrc == 0xDEADBEEF && info.ClockPort == 0 && info.CheckEvery == 1024 && info.BoardRun == Timer2Hz &&
                    info.BoardFirmware == new Version(0, 7, 0),
            $"the first record: .kbit DEADBEEF, clock port 0, a check every 1024 cycles, the run at 2 Hz on firmware 0.7.0; got " +
            $"{info.KbitCrc:X8}, {info.ClockPort}, {info.CheckEvery}, {info.BoardRun}, {info.BoardFirmware}.");

        var full = Messages.ParseFpgaRecordReply(Decode("fpga_record_reply_full"));
        Assert.True(full is { State: FpgaRecordState.Full, Cycles: 123_456 } && full.Data.SequenceEqual(new byte[] { 11, 0xC0, 0xC4, 0x07 }),
            $"fpga_record_reply_full: full at cycle 123456 with its record Full(123456); got {full.State}, {full.Cycles}, {Convert.ToHexString(full.Data)}.");
        var none = Messages.ParseFpgaRecordReply(Decode("fpga_record_reply_none"));
        Assert.True(none is { State: FpgaRecordState.None, Pending: 0 } && none.Data.Length == 0,
            $"fpga_record_reply_none: no recording, nothing; got {none.State}, {none.Data.Length} bytes.");
    }

    [Fact]
    public void A_reply_with_an_unknown_state_or_a_host_blob_that_is_not_a_run_is_refused_saying_why()
    {
        var body = new byte[Messages.FpgaRecordHeader];
        body[0] = 4;
        var ex = Assert.Throws<FormatException>(() => Messages.ParseFpgaRecordReply(new Frame(MessageType.FpgaRecordReply, 1, body)));
        Assert.True(ex.Message.Contains("recording state 4", StringComparison.Ordinal),
            $"a state past 3 says which; got «{ex.Message}».");
        var bad = Assert.Throws<InvalidDataException>(() => Messages.ReadRun([9, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.True(bad.Message.Contains("mode 0 to 2", StringComparison.Ordinal), $"FPGA_RUN's bytes with mode 9 say the modes; got «{bad.Message}».");
    }

    [Fact]
    public async Task A_recorded_run_goes_with_its_byte_and_is_refused_before_firmware_0_7_0()
    {
        var (board, session, stop) = await ConnectAsync(new Version(0, 6, 0));
        await using (session)
        using (stop)
        {
            var ex = await Assert.ThrowsAsync<BoardException>(() => session.FpgaRunRecordedAsync(Timer2Hz, Timeout));
            Assert.True(ex.Message.Contains("0.6.0", StringComparison.Ordinal) && ex.Message.Contains("0.7.0", StringComparison.Ordinal) &&
                        board.Fpga!.LastRun is null,
                $"firmware 0.6.0 does not record: the PC says to flash 0.7.0 and sends nothing; got «{ex.Message}», run sent: {board.Fpga!.LastRun is not null}.");
        }
        (board, session, stop) = await ConnectAsync(new Version(0, 7, 0));
        await using (session)
        using (stop)
        {
            await session.FpgaRunRecordedAsync(Timer2Hz, Timeout);
            Assert.True(board.Fpga!.LastRun is { Length: 11 } run && run[10] == 1,
                $"FPGA_RUN with «record» is 11 bytes ending in 1; the board got {Convert.ToHexString(board.Fpga.LastRun ?? [])}.");
            board.Fpga.RecordReplies.Enqueue(V("fpga_record_reply_full").Payload[2..]);
            var reply = await session.FpgaRecordReadAsync(0, Timeout);
            Assert.True(reply is { State: FpgaRecordState.Full, Cycles: 123_456 },
                $"FPGA_RECORD_READ reaches its reply; got {reply.State} at {reply.Cycles}.");
        }
    }

    private static async Task<(FakeBoard Board, BoardSession Session, CancellationTokenSource Stop)> ConnectAsync(Version firmware)
    {
        var esp32 = BoardCatalog.Load(Path.Combine(AppContext.BaseDirectory, "boards")).Get("esp32-devkitc");
        var (host, boardEnd) = PipeEnd.Create();
        var board = new FakeBoard(boardEnd, "esp32-devkitc", esp32.Pins.Where(p => p.Reserved is null).Select(p => p.Number)) {
            Capabilities = BoardClockTests.Rev1 with { Features = BoardClockTests.Rev1.Features | BoardFeatures.Fpga },
            Fpga = new FakeFpga(),
            Firmware = firmware,
        };
        var stop = new CancellationTokenSource();
        _ = board.RunAsync(stop.Token);
        var session = new BoardSession(host, "fake-port");
        await session.HelloAsync(Timeout);
        return (board, session, stop);
    }

    // ---- Recorded on the PC, replayed ----

    // counter8 recorded with n_rst low at the start, released, and pulled low between two edges (an asynchronous
    // reset), drained as the CLI drains it.
    private static (byte[] Stream, uint Crc) RecordCounter(int cycles, int checkEvery, int bufferBytes = 1 << 16, int drainEvery = 64)
    {
        byte[] image = File.ReadAllBytes(Kbit("counter8"));
        using var fpga = NativeFpga.Open(image, "counter8");
        var clock = fpga.FindPort("clk")!;
        var reset = fpga.FindPort("n_rst")!;
        uint crc = Crc32.Compute(image);
        using var recorder = new FpgaRecorder(fpga, crc, clock, checkEvery, bufferBytes);
        var drive = new FpgaDriver(fpga, clock, null, recorder);
        var stream = new MemoryStream();
        drive.PowerUp([(reset, [0u])]);
        for (int c = 1; c <= cycles; c++)
        {
            if (c == 3) drive.Set(reset, [1u]);
            if (c == 3) drive.Settle();
            drive.Rise();
            if (c == 40)
            {
                drive.Set(reset, [0u]);  // between the rising and the falling edge
                drive.Settle();
                drive.Set(reset, [1u]);
                drive.Settle();
            }
            drive.Fall();
            if (c % drainEvery == 0) recorder.Drain(b => stream.Write(b));
        }
        recorder.End();
        recorder.Drain(b => stream.Write(b));
        return (stream.ToArray(), crc);
    }

    [Fact]
    public void A_run_recorded_on_the_pc_replays_to_the_same_outputs_with_a_reset_between_edges()
    {
        var (stream, crc) = RecordCounter(300, 16);
        using var fpga = NativeFpga.Open(File.ReadAllBytes(Kbit("counter8")), "counter8");
        var steps = new Dictionary<FpgaStep, int>();
        var report = FpgaReplay.Run(fpga, crc, stream, (_, s) => steps[s] = steps.GetValueOrDefault(s) + 1);
        Assert.True(report is { Matches: true, End: ReplayEnd.Ended, Cycles: 300, Checks: > 18 },
            $"the whole run replays the same, 300 cycles with a check every 16; got {report.Describe()}.");
        Assert.True(steps.GetValueOrDefault(FpgaStep.Rise) == 300 && steps.GetValueOrDefault(FpgaStep.Fall) == 300 &&
                    steps.GetValueOrDefault(FpgaStep.Settle) == 3 && steps.GetValueOrDefault(FpgaStep.PowerUp) == 1,
            $"the replay steps as recorded: 1 power-up, 300 rises and falls, 3 settles; got {string.Join(", ", steps.Select(k => $"{k.Key} {k.Value}"))}.");
        var cout = fpga.FindPort("cout")!;
        var words = new uint[1];
        fpga.Read(cout, words);
        // Released before cycle 3 and reset between 40's edges: it counts 3..40 (38), then 41..300 (260).
        Assert.True(words[0] == 260 % 256, $"counter8 after the replay holds what the run left (260 mod 256 = 4); got {words[0]}.");
        Assert.True(report.Info.BoardRun is null && report.Info.ClockPort == fpga.IndexOf(fpga.FindPort("clk")!),
            $"a recording made on the PC has no board run and names the clock port; got {report.Info.BoardRun}, port {report.Info.ClockPort}.");
    }

    [Fact]
    public void A_block_recorded_with_its_transport_replays_without_it()
    {
        byte[] image = File.ReadAllBytes(Kbit("uart_probe"));
        uint crc = Crc32.Compute(image);
        var stream = new MemoryStream();
        long good;
        using (var fpga = NativeFpga.Open(image, "uart_probe"))
        {
            var clock = fpga.FindPort("clk")!;
            var block = fpga.Blocks.Single();
            using var blocks = new NativeBlocks(fpga, new Dictionary<string, IBlockTransport> { [block.Name] = BlockTransports.Create("loop", block) });
            using var recorder = new FpgaRecorder(fpga, crc, clock, 256, 1 << 16);
            var drive = new FpgaDriver(fpga, clock, blocks, recorder);
            drive.PowerUp([]);
            for (int c = 1; c <= 4000; c++)
            {
                drive.Rise();
                drive.Fall();
                if (c % 512 == 0) recorder.Drain(b => stream.Write(b));
            }
            recorder.End();
            recorder.Drain(b => stream.Write(b));
            good = Read(fpga, "good");
        }
        Assert.True(good > 0, $"uart_probe on a loop must receive what it sends (good > 0) for the test to mean something; got {good}.");
        using (var fpga = NativeFpga.Open(image, "uart_probe"))
        {
            var report = FpgaReplay.Run(fpga, crc, stream.ToArray());
            Assert.True(report is { Matches: true, End: ReplayEnd.Ended, Cycles: 4000 } && Read(fpga, "good") == good,
                $"the replay gives the design the loop's answers as recorded: the same {good} good bytes, every check matching; " +
                $"got {report.Describe()}, good {Read(fpga, "good")}.");
        }
    }

    private static long Read(NativeFpga fpga, string port)
    {
        var p = fpga.FindPort(port)!;
        var words = new uint[Bitstream.WordsOf(fpga.Width(p))];
        fpga.Read(p, words);
        return words.Length > 1 ? words[0] | (long)words[1] << 32 : words[0];
    }

    [Fact]
    public void A_replay_that_differs_says_at_which_cycle()
    {
        // counter8's recording with every check's CRC moved by one: the first check (cycle 1) no longer matches.
        var (stream, crc) = RecordCounter(10, 1);
        using var fpga = NativeFpga.Open(File.ReadAllBytes(Kbit("counter8")), "counter8");
        var lfsr = File.ReadAllBytes(Kbit("lfsr8"));
        var other = Assert.Throws<KvfpgaException>(() => FpgaReplay.Run(fpga, Crc32.Compute(lfsr), stream));
        Assert.True(other.Message.Contains($"0x{crc:x8}", StringComparison.Ordinal) && other.Message.Contains("replay it with that .kbit", StringComparison.Ordinal),
            $"replaying with another .kbit says which .kbit it was recorded with; got «{other.Message}».");

        byte[] changed = ChangeFirstCheck(stream);
        var report = FpgaReplay.Run(fpga, crc, changed);
        Assert.True(report is { Matches: false, End: ReplayEnd.Differs, Cycles: 1, Checks: 0 } &&
                    report.Difference!.Contains("keep the .kbit and the .krec", StringComparison.Ordinal),
            $"a check that does not match stops the replay at its cycle (1) and says to keep both files; got {report.Describe()}.");
        Assert.Contains("differs from the recording at cycle 1", report.Describe(), StringComparison.Ordinal);
    }

    // The stream with the CRC of its first Check record (tag 10: cycles varint, crc u32) plus one.
    private static byte[] ChangeFirstCheck(byte[] stream)
    {
        // The records before the first check of a counter8 run: Begin, Input, PowerUp, Rises(1). The check follows.
        byte[] copy = [.. stream];
        int at = Array.IndexOf(copy, (byte)10, 13);  // past Begin (13 bytes with check_every 1 and no host bytes)
        while (at > 0 && !(copy[at + 1] == 1 && at + 6 <= copy.Length))
            at = Array.IndexOf(copy, (byte)10, at + 1);
        Assert.True(at > 0, $"the recording must hold a Check record of cycle 1; stream {Convert.ToHexString(stream)}.");
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(at + 2));
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(at + 2), crc + 1);
        return copy;
    }

    [Fact]
    public void A_full_recording_and_a_cut_one_replay_up_to_where_they_stop()
    {
        var (full, crc) = RecordCounter(5000, 4, bufferBytes: 700, drainEvery: int.MaxValue);
        using var fpga = NativeFpga.Open(File.ReadAllBytes(Kbit("counter8")), "counter8");
        var report = FpgaReplay.Run(fpga, crc, full);
        Assert.True(report is { Matches: true, End: ReplayEnd.Full } && report.Recorded < 5000 && report.Cycles == report.Recorded &&
                    report.Describe().Contains($"filled at cycle {report.Recorded}", StringComparison.Ordinal),
            $"a buffer of 700 bytes never drained during the run, a check every 4 cycles, fills before 5000: replayed up to the cycle it filled, saying so; got {report.Describe()}.");

        var (stream, crc2) = RecordCounter(300, 16);
        var cut = stream.AsSpan(0, stream.Length / 2).ToArray();
        report = FpgaReplay.Run(fpga, crc2, cut);
        Assert.True(report is { Matches: true, End: ReplayEnd.Cut } && report.Cycles is > 0 and < 300 &&
                    report.Describe().Contains("without its end", StringComparison.Ordinal),
            $"half a recording replays up to its last whole record and says it was cut; got {report.Describe()}.");
    }

    // ---- The .krec file ----

    [Fact]
    public void A_krec_cut_or_damaged_reads_up_to_its_last_whole_chunk_and_says_where()
    {
        string dir = Directory.CreateTempSubdirectory("kmila-krec-").FullName;
        try
        {
            string path = Path.Combine(dir, "run.krec");
            using (var w = new KrecFile.Writer(path))
            {
                w.Append([1, 2, 3]);
                w.Append([]);
                w.Append([4, 5]);
                w.Append([6, 7, 8, 9]);
            }
            var whole = KrecFile.Read(path);
            Assert.True(whole is { Chunks: 3, Damage: null } && whole.Stream.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }),
                $"three chunks (the empty one is not written) read back as one stream; got {whole.Chunks} chunks, {Convert.ToHexString(whole.Stream)}, damage «{whole.Damage}».");

            byte[] file = File.ReadAllBytes(path);
            var cut = KrecFile.Parse(file.AsSpan(0, file.Length - 2), "cut.krec");
            Assert.True(cut is { Chunks: 2 } && cut.Stream.Length == 5 && cut.Damage!.Contains("chunk 3", StringComparison.Ordinal) &&
                        cut.Damage.Contains("cut", StringComparison.Ordinal),
                $"a file cut inside its third chunk keeps the first two and names the third; got {cut.Chunks}, «{cut.Damage}».");

            file[^1] ^= 0xFF;
            var damaged = KrecFile.Parse(file, "damaged.krec");
            Assert.True(damaged is { Chunks: 2 } && damaged.Damage!.Contains("damaged", StringComparison.Ordinal) &&
                        damaged.Damage.Contains("CRC32", StringComparison.Ordinal),
                $"a chunk whose CRC32 does not match is damaged, with both CRCs; got «{damaged.Damage}».");

            var notOne = Assert.Throws<InvalidDataException>(() => KrecFile.Parse("KBIT\u0001\0\0\0"u8, "x.krec"));
            Assert.Contains("not a Kmila recording", notOne.Message, StringComparison.Ordinal);
            var later = Assert.Throws<InvalidDataException>(() => KrecFile.Parse("KREC\u0002\0\0\0"u8, "y.krec"));
            Assert.Contains("version 2", later.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- VCD ----

    [Fact]
    public void The_vcd_of_a_run_reads_back_with_its_ports_and_values()
    {
        using var fpga = NativeFpga.Open(File.ReadAllBytes(Kbit("counter8")), "counter8");
        var clock = fpga.FindPort("clk")!;
        var text = new StringWriter();
        using (var vcd = new VcdWriter(text, fpga, "counter8", "1 ns", "half a cycle per unit"))
        {
            var drive = new FpgaDriver(fpga, clock, null, null);
            drive.PowerUp([(fpga.FindPort("n_rst")!, [1u])]);
            ulong t = 0;
            vcd.Sample(t);
            for (int c = 1; c <= 5; c++)
            {
                drive.Rise();
                vcd.Sample(++t);
                drive.Fall();
                vcd.Sample(++t);
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => vcd.Sample(0));
        }
        var doc = VcdReader.Parse(text.ToString());
        Assert.True(doc.ByName.ContainsKey("clk") && doc.ByName.ContainsKey("n_rst") && doc.ByName.TryGetValue("cout", out var cout) && cout.Width == 8,
            $"the VCD declares counter8's ports (clk, n_rst, cout of 8 bits); got {string.Join(", ", doc.Signals.Select(s => $"{s.Name}[{s.Width}]"))}.");
        var counts = doc.ByName["cout"].Transitions.Select(c => Convert.ToInt32(c.Value, 2)).ToArray();
        Assert.True(counts.SequenceEqual([0, 1, 2, 3, 4, 5]) && doc.ByName["clk"].Transitions.Count == 11,
            $"cout counts 0..5, one change per rising edge, and clk changes at every half cycle (11 values); got cout " +
            $"{string.Join(",", counts)}, clk {doc.ByName["clk"].Transitions.Count} values.");
    }
}
