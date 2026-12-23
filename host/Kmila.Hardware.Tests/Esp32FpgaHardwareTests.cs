using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Ports;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;
using Xunit.Abstractions;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The FPGA on the real board (HW-E5, plan E5.4), with no one at it: the .kbit files the PC linked for the board
/// (conformance/kvfpga/board/: the bench's 8-bit counter and LFSR, with their low bits on the LED, GPIO4, GPIO16 and
/// GPIO17 and their reset on BOOT), BOOT pressed through DTR, restarts through RTS, the LED's pad read back by the debug
/// firmware. Kmila does not take the board (D-HW29): the design keeps running and keeps its pins when a session ends.
/// Each test starts from an erased FPGA and erases it at the end, so the bridge's tests find the board free.
/// Needs KMILA_HW_PORT and the debug firmware 0.5.0 or later.
/// </summary>
[Trait("Category", "Hardware")]
[Collection(Esp32Board.Collection)]
public partial class Esp32FpgaHardwareTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    private static string Kbit(string name) => Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "board", name);

    // The counter (cout, 8 bits; n_rst on BOOT) and the LFSR (q, 8 bits; rst on BOOT), both clocked by clk.
    private static readonly string Counter = Kbit("counter8-esp32.kbit");
    private static readonly string Lfsr = Kbit("lfsr8-esp32.kbit");

    /// <summary>A design's numbers on the board: FPGA_RUN's clock port, and FPGA_WATCH's for its output and its pads.</summary>
    private sealed record Numbers(byte Clock, ushort Output, ushort LedPad, ushort Gpio4Pad, ushort BootPad);

    // Read from each .kbit once, when a test first needs them (a skipped test opens nothing).
    private static Numbers C => field ??= NumbersOf(Counter, "cout");
    private static Numbers L => field ??= NumbersOf(Lfsr, "q");

    private static Numbers NumbersOf(string kbit, string output)
    {
        using var fpga = NativeFpga.Open(File.ReadAllBytes(kbit), kbit);
        return new((byte)fpga.WatchNumber("clk"), fpga.WatchNumber(output), fpga.WatchNumber("GPIO2"), fpga.WatchNumber("GPIO4"),
            fpga.WatchNumber("GPIO0"));
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required string Port { get; init; }
        public required SerialPort Serial { get; init; }
        public required BoardSession Session { get; init; }
        public required ITestOutputHelper Output { get; init; }
        public BoardHello Hello { get; private set; } = null!;
        public ConcurrentQueue<string> Logs { get; } = new();
        private bool _closed;

        /// <summary>
        /// The board over USB (KMILA_HW_PORT, or <paramref name="port"/>); with <paramref name="erase"/>, its FPGA erased first
        /// (no .kbit, no autorun, stopped); with <paramref name="negotiate"/>, at the fastest rate both take (as kmila-board
        /// connects), else at 115 200.
        /// </summary>
        public static async Task<Rig> OpenAsync(ITestOutputHelper output, bool erase = true, string? port = null, bool negotiate = false)
        {
            port ??= Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)!;
            var serial = SerialLink.OpenPort(port);
            serial.RtsEnable = false;
            serial.DtrEnable = false;
            var session = new BoardSession(serial.BaseStream, port);
            var rig = new Rig { Port = port, Serial = serial, Session = session, Output = output };
            session.Log += l => rig.Logs.Enqueue(l.Text);
            var hello = await session.HelloAsync(TimeSpan.FromSeconds(3));
            rig.Hello = hello;
            if (negotiate && hello.MaxBaud > SerialLink.DefaultBaud)
            {
                try
                {
                    var baud = await session.NegotiateBaudAsync((int)hello.MaxBaud, b => serial.BaudRate = b, Step);
                    Assert.True(baud.Negotiated, $"{port}: the link stays at {baud.Baud} baud: {baud.Reason}");
                }
                catch
                {
                    // The port closed before the failure travels on: the next test opens it again.
                    await session.DisposeAsync();
                    serial.Dispose();
                    throw;
                }
            }
            Assert.True(hello.Capabilities.Has(BoardFeatures.Fpga) && hello.Variant == FirmwareVariant.Debug,
                $"{port}: these tests need the debug firmware 0.5.0 or later (the FPGA on the board, and its watches); the board says " +
                $"firmware {hello.Firmware} ({hello.Variant}), capabilities {hello.Capabilities.Features}. Flash it: cd firmware && " +
                "pio run -e esp32dev_debug -t upload.");
            if (erase)
                await session.FpgaEraseAsync(Step);
            return rig;
        }

        public void Boot(bool pressed) => Serial.DtrEnable = pressed;

        /// <summary>BYE and the port closed, the FPGA left as it is: what a PC does when it is done.</summary>
        public async Task ByeAsync()
        {
            _closed = true;
            await Session.DisposeAsync();
            Serial.Dispose();
        }

        /// <summary>
        /// The port closed without BYE, as when the PC's program dies (or the chip restarts under it): the board ends that
        /// session after 3 s of silence. The session object is dropped as it is: its stream is gone.
        /// </summary>
        public void Abandon()
        {
            _closed = true;
            Serial.Dispose();
        }

        public string Context() => $" Board log: {string.Join(" | ", Logs.TakeLast(12))}.";

        public async ValueTask DisposeAsync()
        {
            if (_closed) return;
            Serial.DtrEnable = false;
            try
            {
                await Session.FpgaEraseAsync(Step);
            }
            catch (BoardException ex)
            {
                // Best effort: the test's own result stands; the next FPGA test erases again, and a bridge test that finds
                // the FPGA running is refused with FPGA_RUNNING, which says to stop it.
                Output.WriteLine($"cleanup: the FPGA could not be erased: {ex.Message}");
            }
            await Session.DisposeAsync();
            Serial.Dispose();
        }
    }

    private static async Task<FpgaBoardStatus> WaitForState(BoardSession session, FpgaBoardState state, string what)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var status = await session.FpgaStatusAsync(Step);
            if (status.State == state) return status;
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20),
                $"timed out after 20 s waiting for {what}: the board's FPGA is {status.State} after {status.Cycles} cycles, problem {status.Problem}.");
            await Task.Delay(50);
        }
    }

    // What the PC's core gives for the LFSR after each of `counts` cycles (ascending) with rst = 1 (BOOT released), in one
    // run through them: the board must agree.
    private static Dictionary<uint, string> LfsrOnThePc(params uint[] counts)
    {
        using var fpga = NativeFpga.Open(File.ReadAllBytes(Lfsr), Lfsr);
        var rst = fpga.Port("rst");
        var clk = fpga.Port("clk");
        var q = fpga.Port("q");
        uint[] low = [0], high = [1], words = [0];
        fpga.Set(rst, high);
        fpga.Set(clk, low);
        fpga.PowerUp();
        var qAfter = new Dictionary<uint, string>();
        uint done = 0;
        foreach (uint n in counts)
        {
            for (; done < n; done++)
            {
                fpga.Set(clk, high);
                fpga.Settle();
                fpga.Set(clk, low);
                fpga.Settle();
            }
            fpga.Read(q, words);
            qAfter[n] = FpgaBits.ToText(words, 8);
        }
        return qAfter;
    }

    private static uint Value(FpgaWatchReply reply, int k) => reply.Values[k].Words[0];

    // When the board went silent over Wi-Fi: what it says over USB (how long it has been up and why it last restarted,
    // from the hello's LOG, and its Wi-Fi state), to tell a restart from a lost network. Never the network's name.
    private static async Task<string> SeenOverUsbAsync(string? port)
    {
        if (port is null) return "(no USB port to ask the board why.)";
        try
        {
            var logs = new ConcurrentQueue<string>();
            await using var usb = await WifiBench.UsbAsync(port, requireSession: false, onLog: l => logs.Enqueue(l.Text));
            var wifi = await usb.Session.WifiStatusAsync(Step);
            await Task.Delay(300);  // the hello's LOG follows its reply
            return $"Over USB the board says: {string.Join(" | ", logs)}; Wi-Fi {wifi.State} (reason {wifi.Reason}, " +
                   $"IDF reason {wifi.IdfReason}, RSSI {wifi.Rssi} dBm, channel {wifi.Channel}).";
        }
        catch (Exception ex) when (ex is BoardException or IOException or UnauthorizedAccessException)
        {
            return $"(asking the board over USB failed too: {ex.Message})";
        }
    }

    [Esp32HardwareFact]
    public async Task Test1_a_loaded_counter_runs_on_the_board_timer_and_its_watches_show_each_cycle()
    {
        await using var rig = await Rig.OpenAsync(output);
        byte[] image = File.ReadAllBytes(Counter);
        await rig.Session.FpgaLoadAsync(image, null, Step);
        var stored = await rig.Session.FpgaStatusAsync(Step);
        Assert.True(stored is { State: FpgaBoardState.Stopped, Autorun: FpgaAutorunState.Off } && stored.Size == image.Length && stored.Crc32 == Crc32.Compute(image),
            $"after the load the board must keep the .kbit, stopped: state {stored.State}, {stored.Size} bytes, CRC32 {stored.Crc32:x8}; " +
            $"expected {image.Length} bytes, CRC32 {Crc32.Compute(image):x8}.{rig.Context()}");

        await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Timer, C.Clock, 20_000, 0), Step);
        var seen = new List<(ulong Cycles, uint Count)>();
        for (int i = 0; i < 8; i++)
        {
            await Task.Delay(150);
            var reply = await rig.Session.FpgaWatchAsync([C.Output], Step);
            seen.Add((reply.Cycles, Value(reply, 0)));
        }
        string all = string.Join(", ", seen.Select(s => $"{s.Count}@{s.Cycles}"));
        Assert.True(seen.All(s => s.Count == s.Cycles % 256),
            $"at 20 Hz with n_rst = 1 (BOOT released) the counter must equal its cycles mod 256 at every read; read (count@cycles): {all}.{rig.Context()}");
        Assert.True(seen.Select(s => s.Cycles).Distinct().Count() >= 5 && seen.Zip(seen.Skip(1)).All(p => p.Second.Cycles >= p.First.Cycles),
            $"at 20 Hz, eight reads 150 ms apart must see the cycles advance; read: {all}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test2_n_cycles_on_the_board_give_what_the_PCs_core_gives()
    {
        await using var rig = await Rig.OpenAsync(output);
        await rig.Session.FpgaLoadAsync(File.ReadAllBytes(Lfsr), null, Step);
        uint[] counts = [1, 7, 1000, 10_000];
        var onThePc = LfsrOnThePc(counts);
        foreach (uint n in counts)
        {
            await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Fastest, L.Clock, 0, n), Step);
            var status = await WaitForState(rig.Session, FpgaBoardState.Stopped, $"the LFSR's {n} cycles to end");
            var reply = await rig.Session.FpgaWatchAsync([L.Output], Step);
            string board = FpgaBits.ToText(reply.Values[0].Words, 8), pc = onThePc[n];
            Assert.True(status.Cycles == n && reply.Cycles == n && board == pc,
                $"{n} cycles: the board ran {status.Cycles} (watch says {reply.Cycles}) and its q is {board}; the PC's core gives {pc} " +
                $"after {n}.{rig.Context()}");
        }
    }

    [Esp32HardwareFact]
    public async Task Test3_BOOT_pressed_resets_the_counter_at_once_between_edges()
    {
        await using var rig = await Rig.OpenAsync(output);
        await rig.Session.FpgaLoadAsync(File.ReadAllBytes(Counter), null, Step);
        var cout = C.Output;
        await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Timer, C.Clock, 2_000, 0), Step);  // 2 Hz
        await Task.Delay(1800);
        var before = await rig.Session.FpgaWatchAsync([cout], Step);
        Assert.True(Value(before, 0) >= 2, $"at 2 Hz the counter must reach 2 in 1.8 s; it shows {Value(before, 0)} after {before.Cycles} cycles.{rig.Context()}");

        rig.Boot(true);  // n_rst = 0: the counter's asynchronous reset, which the board must apply without waiting for an edge
        await Task.Delay(100);
        var held = await rig.Session.FpgaWatchAsync([cout, C.BootPad], Step);
        Assert.True(Value(held, 0) == 0 && Value(held, 1) == 0,
            $"100 ms after BOOT is pressed (less than the 500 ms to the next edge at 2 Hz) the counter must be 0 and BOOT's pad low; " +
            $"cout {Value(held, 0)}, GPIO0's pad {Value(held, 1)}, after {held.Cycles} cycles.{rig.Context()}");
        await Task.Delay(1200);
        var still = await rig.Session.FpgaWatchAsync([cout], Step);
        Assert.True(Value(still, 0) == 0 && still.Cycles > held.Cycles,
            $"with BOOT held the counter stays at 0 while the clock runs; cout {Value(still, 0)}, cycles {held.Cycles} → {still.Cycles}.{rig.Context()}");

        rig.Boot(false);
        await Task.Delay(1800);
        var after = await rig.Session.FpgaWatchAsync([cout], Step);
        Assert.True(Value(after, 0) >= 2, $"after BOOT is released the counter must count again; it shows {Value(after, 0)}.{rig.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test4_the_boards_LED_and_GPIO4_follow_the_designs_low_bits()
    {
        await using var rig = await Rig.OpenAsync(output);
        await rig.Session.FpgaLoadAsync(File.ReadAllBytes(Counter), null, Step);
        await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Timer, C.Clock, 5_000, 0), Step);
        var reads = new List<string>();
        var bits = new HashSet<uint>();
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(130);
            var r = await rig.Session.FpgaWatchAsync([C.Output, C.LedPad, C.Gpio4Pad], Step);
            uint count = Value(r, 0), led = Value(r, 1), gpio4 = Value(r, 2);
            reads.Add($"cout {count}: LED {led}, GPIO4 {gpio4}");
            Assert.True(led == (count & 1) && gpio4 == (count >> 1 & 1),
                $"the LED's pad (GPIO2) must show cout[0] and GPIO4's cout[1], at the same instant; read: {string.Join("; ", reads)}.{rig.Context()}");
            bits.Add(count & 3);
        }
        Assert.True(bits.Count >= 3, $"ten reads at 5 Hz must see the LED and GPIO4 change; read: {string.Join("; ", reads)}.");
        output.WriteLine("The pads follow the design; that the LED lights can only be confirmed by eye.");
    }

    [Esp32HardwareFact]
    public async Task Test5_autorun_runs_the_stored_bitstream_after_a_restart_without_a_session()
    {
        byte[] image = File.ReadAllBytes(Counter);
        await using (var rig = await Rig.OpenAsync(output))
        {
            await rig.Session.FpgaLoadAsync(image, null, Step);
            await rig.Session.FpgaAutorunAsync(new FpgaRunSettings(FpgaRunMode.Timer, C.Clock, 20_000, 0), Step);
            var status = await rig.Session.FpgaStatusAsync(Step);
            Assert.True(status.Autorun == FpgaAutorunState.ThisBitstream && status.State == FpgaBoardState.Stopped,
                $"FPGA_AUTORUN sets the autorun for the stored .kbit without running it now; autorun {status.Autorun}, state {status.State}.");
            // Restart the chip (EN low through RTS) as a power cut would; the session ends with it.
            rig.Serial.RtsEnable = true;
            await Task.Delay(100);
            rig.Serial.RtsEnable = false;
            rig.Abandon();
        }
        await Task.Delay(3000);  // the board boots, mounts its flash and starts the design: no PC talks to it meanwhile
        await using var again = await Rig.OpenAsync(output, erase: false);
        var first = await again.Session.FpgaStatusAsync(Step);
        await Task.Delay(500);
        var second = await again.Session.FpgaStatusAsync(Step);
        string later = "";
        if (second.Cycles == first.Cycles)
        {
            // Stalled or stopped for good? 2 s more, and what the design and BOOT's pad show.
            await Task.Delay(2000);
            var third = await again.Session.FpgaStatusAsync(Step);
            var w = await again.Session.FpgaWatchAsync([C.Output, C.BootPad], Step);
            later = $"; 2 s later: state {third.State}, cycles {third.Cycles}, problem {third.Problem}, cout {Value(w, 0)}, BOOT's pad {Value(w, 1)}";
        }
        Assert.True(first is { State: FpgaBoardState.Running, Autorun: FpgaAutorunState.ThisBitstream } && first.Crc32 == Crc32.Compute(image) &&
                    second.Cycles > first.Cycles && first.Problem == FpgaProblem.None,
            $"after the restart the board must run the stored .kbit by itself: state {first.State}, autorun {first.Autorun}, CRC32 " +
            $"{first.Crc32:x8} (expected {Crc32.Compute(image):x8}), cycles {first.Cycles} → {second.Cycles} in 500 ms, problem {first.Problem}" +
            $"{later}.{again.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test6_ending_the_session_leaves_the_FPGA_running_with_its_pins()
    {
        ulong cycles;
        await using (var first = await Rig.OpenAsync(output))
        {
            await first.Session.FpgaLoadAsync(File.ReadAllBytes(Counter), null, Step);
            await first.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Timer, C.Clock, 20_000, 0), Step);
            await Task.Delay(300);
            cycles = (await first.Session.FpgaStatusAsync(Step)).Cycles;
            await first.ByeAsync();
        }

        // A second PC session finds the design running, its pads still following it, and the bridge's pin orders refused.
        await using (var second = await Rig.OpenAsync(output, erase: false))
        {
            var status = await second.Session.FpgaStatusAsync(Step);
            var r = await second.Session.FpgaWatchAsync([C.Output, C.LedPad], Step);
            Assert.True(status.State == FpgaBoardState.Running && status.Cycles > cycles && Value(r, 1) == (Value(r, 0) & 1),
                $"after BYE the FPGA must keep running and keep its pins: state {status.State}, cycles {cycles} → {status.Cycles}, " +
                $"cout {Value(r, 0)} with the LED's pad at {Value(r, 1)}.{second.Context()}");
            var refused = await Assert.ThrowsAsync<BoardException>(() => second.Session.ConfigurePinAsync(13, PinMode.Output, false, Step));
            Assert.True(refused.Message.Contains("running its FPGA", StringComparison.Ordinal),
                $"while the FPGA runs a bridge pin order must be refused with FPGA_RUNNING, saying so; got «{refused.Message}».");
            cycles = (await second.Session.FpgaStatusAsync(Step)).Cycles;
            second.Abandon();  // the PC goes silent without BYE: the board ends that session after 3 s
        }
        await Task.Delay(4000);
        await using var third = await Rig.OpenAsync(output, erase: false);
        var later = await third.Session.FpgaStatusAsync(Step);
        Assert.True(later.State == FpgaBoardState.Running && later.Cycles > cycles,
            $"after a silent PC's session ended the FPGA must still run: state {later.State}, cycles {cycles} → {later.Cycles}.{third.Context()}");
    }

    [Esp32HardwareFact]
    public async Task Test7_a_corrupt_or_too_big_bitstream_is_refused_saying_why_and_the_stored_one_stays()
    {
        await using var rig = await Rig.OpenAsync(output);
        byte[] good = File.ReadAllBytes(Counter);
        await rig.Session.FpgaLoadAsync(good, null, Step);

        byte[] corrupt = (byte[])good.Clone();
        corrupt[100] ^= 0x40;  // in the payload: the header's CRC32 no longer matches (the transfer's CRC is of these bytes)
        var bad = await Assert.ThrowsAsync<BoardException>(() => rig.Session.FpgaLoadAsync(corrupt, null, Step));
        Assert.True(bad.Message.Contains("core refused the bitstream", StringComparison.Ordinal) && bad.Message.Contains("CRC32", StringComparison.Ordinal),
            $"a .kbit whose payload changed must be refused by the board's core, saying so; got «{bad.Message}».");

        var big = new byte[2_000_000];
        var tooBig = await Assert.ThrowsAsync<BoardException>(() => rig.Session.FpgaLoadAsync(big, null, Step));
        Assert.True(tooBig.Message.Contains("has 2000000 bytes and the board's flash has room for", StringComparison.Ordinal),
            $"a .kbit larger than the flash must be refused before it travels, with both sizes; got «{tooBig.Message}».");

        var status = await rig.Session.FpgaStatusAsync(Step);
        Assert.True(status.State == FpgaBoardState.Stopped && status.Crc32 == Crc32.Compute(good),
            $"after refused loads the stored .kbit stays: state {status.State}, CRC32 {status.Crc32:x8}, expected {Crc32.Compute(good):x8}.");
    }

    [Esp32HardwareFact]
    public async Task Test8_erase_returns_the_board_to_the_bridge()
    {
        await using var rig = await Rig.OpenAsync(output);
        await rig.Session.FpgaLoadAsync(File.ReadAllBytes(Counter), null, Step);
        await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Timer, C.Clock, 20_000, 0), Step);
        await rig.Session.FpgaEraseAsync(Step);
        var status = await rig.Session.FpgaStatusAsync(Step);
        Assert.True(status is { State: FpgaBoardState.Empty, Autorun: FpgaAutorunState.Off, Size: 0 },
            $"FPGA_ERASE leaves no .kbit and no autorun: state {status.State}, autorun {status.Autorun}, {status.Size} bytes.");
        await rig.Session.ConfigurePinAsync(2, PinMode.Output, true, Step);  // the LED is the bridge's again
        await rig.Session.ResetAsync(Step);
    }

    [Esp32WifiFact]
    public async Task Test9_the_FPGA_loads_and_runs_over_signed_WiFi()
    {
        await using var bench = await WifiBench.OpenAsync();
        await using var board = await bench.ConnectAsync();
        var session = board.Session;
        var steps = new List<string>();
        var watch = Stopwatch.StartNew();
        async Task Step(string what, Func<Task> order)
        {
            steps.Add($"{what} at {watch.ElapsedMilliseconds} ms");
            await order();
        }

        byte[] image = File.ReadAllBytes(Lfsr);
        FpgaBoardStatus? status = null;
        FpgaWatchReply? reply = null;
        try
        {
            await Step("erase", () => session.FpgaEraseAsync(WifiBench.Step));
            await Step("load", () => session.FpgaLoadAsync(image, null, WifiBench.Step));
            await Step("run", () => session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Fastest, L.Clock, 0, 1000), WifiBench.Step));
            await Step("wait", async () => status = await WaitForState(session, FpgaBoardState.Stopped, "the LFSR's 1000 cycles to end over Wi-Fi"));
            await Step("watch", async () => reply = await session.FpgaWatchAsync([L.Output], WifiBench.Step));
            await Step("erase", () => session.FpgaEraseAsync(WifiBench.Step));
        }
        catch (BoardException ex)
        {
            throw new BoardException($"over Wi-Fi ({board.Link.Where}), step «{steps[^1]}» failed after: {string.Join(", ", steps)}. {ex.Message} " +
                                     await SeenOverUsbAsync(bench.UsbPort), ex);
        }
        output.WriteLine($"over Wi-Fi: {string.Join(", ", steps)}");
        string onBoard = FpgaBits.ToText(reply!.Values[0].Words, 8), pc = LfsrOnThePc(1000)[1000];
        Assert.True(status!.Crc32 == Crc32.Compute(image) && status.Cycles == 1000 && onBoard == pc,
            $"over Wi-Fi: CRC32 {status.Crc32:x8} (expected {Crc32.Compute(image):x8}), {status.Cycles} cycles, q {onBoard}; the PC's core gives {pc}.");
    }
}
