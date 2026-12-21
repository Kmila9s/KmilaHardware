using Kmila.Hardware.Protocol;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Revision 3 of the protocol (the virtual FPGA on the board) against conformance/frames.txt: each order the host
/// builds is byte for byte the reference, each answer of the board reads back as the reference says, and each new
/// status and problem says what happened with the board's numbers and what to do.
/// </summary>
public class ProtocolRevision3Tests
{
    private static ProtocolTests.Vector V(string name) =>
        ProtocolTests.Reference.SingleOrDefault(v => v.Name == name)
        ?? throw new InvalidOperationException($"conformance/frames.txt has no vector «{name}» (gen_frames.py).");

    private static Frame Decode(string name)
    {
        var v = V(name);
        Assert.True(Frame.TryDecode(v.Wire.AsSpan(0, v.Wire.Length - 1), out var frame, out var error),
            $"{name}: the reference frame does not decode: {error}");
        return frame!;
    }

    private static void SameAs(string vector, Frame built)
    {
        var v = V(vector);
        Assert.True(built.Payload().AsSpan().SequenceEqual(v.Payload),
            $"{vector}: the host builds {Convert.ToHexStringLower(built.Payload())}; the reference is {Convert.ToHexStringLower(v.Payload)}.");
    }

    private static readonly FpgaRunSettings Timer2Hz = new(FpgaRunMode.Timer, 0, 2_000, 0);

    [Fact]
    public void Orders_are_the_reference_bytes()
    {
        SameAs("fpga_load_begin", Messages.FpgaLoadBegin(0x26, 1_234, 0xDEADBEEF));
        SameAs("fpga_load_first_chunk", Messages.FpgaLoad(0x27, 0, "KBIT\u0001\0\0\0"u8));
        SameAs("fpga_load_chunk_at_240", Messages.FpgaLoad(0x28, 240, Enumerable.Range(1, Messages.FpgaMaxChunk).Select(i => (byte)i).ToArray()));
        SameAs("fpga_load_end", Messages.FpgaLoadEnd(0x29));
        SameAs("fpga_run_timer_2hz_port0", Messages.FpgaRun(0x2A, Timer2Hz));
        SameAs("fpga_run_fastest_10000_cycles", Messages.FpgaRun(0x2B, new FpgaRunSettings(FpgaRunMode.Fastest, 0, 0, 10_000)));
        SameAs("fpga_run_free", Messages.FpgaRun(0x2C, new FpgaRunSettings(FpgaRunMode.Free, FpgaRunSettings.NoClock, 0, 0)));
        SameAs("fpga_stop", Messages.FpgaStop(0x2D));
        SameAs("fpga_status", Messages.FpgaStatus(0x2E));
        SameAs("fpga_autorun_on_timer_2hz", Messages.FpgaAutorun(0x31, Timer2Hz));
        SameAs("fpga_autorun_off", Messages.FpgaAutorun(0x32, null));
        SameAs("fpga_erase", Messages.FpgaErase(0x33));
        SameAs("fpga_watch_two_signals", Messages.FpgaWatch(0x34, [0, 3]));
    }

    [Fact]
    public void A_chunk_longer_than_a_frame_is_refused_saying_the_limit()
    {
        var e = Assert.Throws<ArgumentOutOfRangeException>(() => Messages.FpgaLoad(1, 0, new byte[Messages.FpgaMaxChunk + 1]));
        Assert.True(e.Message.Contains($"1 to {Messages.FpgaMaxChunk} bytes", StringComparison.Ordinal),
            $"the error must give the chunk limit ({Messages.FpgaMaxChunk}); got «{e.Message}».");
    }

    [Fact]
    public void Hello_of_revision_3_announces_the_fpga()
    {
        var hello = Messages.ParseHelloReply(Decode("hello_reply_rev3_usb"));
        Assert.True(hello.Capabilities.Has(BoardFeatures.Fpga) && hello.Firmware == new Version(0, 5, 0),
            $"a revision-3 hello must read the FPGA capability and firmware 0.5.0; got {hello.Capabilities.Features} and {hello.Firmware}.");
    }

    [Fact]
    public void Status_of_a_running_fpga_reads_every_field()
    {
        var s = Messages.ParseFpgaStatusReply(Decode("fpga_status_reply_running"));
        Assert.True(s is
            {
                State: FpgaBoardState.Running, Size: 1_234, Crc32: 0xDEADBEEF, Cycles: 5_000_000_123, Autorun: FpgaAutorunState.ThisBitstream,
                Ports: 3, Watches: 1, ArenaBytes: 512, HeapFree: 180_000, HeapLargestBlock: 110_000, FlashSpace: 1_400_000,
                Problem: FpgaProblem.None, Expected: 0, Got: 0, Core.Code: 0,
            } && s.Run == Timer2Hz,
            $"status read as {s}; expected running 1234 bytes CRC 0xdeadbeef, 5000000123 cycles, timer 2 Hz on port 0, autorun for this bitstream, " +
            "3 ports, 1 watch, arena 512, heap 180000/110000, flash 1400000, no problem.");
    }

    [Fact]
    public void A_crc_problem_says_both_checksums_and_what_to_do()
    {
        var s = Messages.ParseFpgaStatusReply(Decode("fpga_status_reply_crc_problem"));
        string text = Messages.DescribeFpgaProblem(s, _ => "unused");
        Assert.True(s is { State: FpgaBoardState.Empty, Problem: FpgaProblem.CrcMismatch, Expected: 0xDEADBEEF, Got: 0x12345678 }
                && text.Contains("0x12345678", StringComparison.Ordinal) && text.Contains("0xdeadbeef", StringComparison.Ordinal)
                && text.Contains("load it again", StringComparison.Ordinal),
            $"status read as {s} and described as «{text}»; expected an empty board with a CRC problem, both checksums and the advice to load again.");
    }

    [Fact]
    public void A_run_that_failed_carries_the_core_error_for_its_sentence()
    {
        var s = Messages.ParseFpgaStatusReply(Decode("fpga_status_reply_oscillation"));
        FpgaCoreError? seen = null;
        string text = Messages.DescribeFpgaProblem(s, e => { seen = e; return "the design did not settle"; });
        Assert.True(s is { State: FpgaBoardState.Stopped, Cycles: 41, Autorun: FpgaAutorunState.OtherBitstream, Problem: FpgaProblem.RunFailed }
                && seen == new FpgaCoreError(18, 2, 7, 0, 0, 256, 0) && text.Contains("the design did not settle", StringComparison.Ordinal),
            $"status read as {s} (core error {seen}) and described as «{text}»; expected a stopped FPGA after 41 cycles, autorun for another " +
            "bitstream, and the core's oscillation error (18, instruction 7, 256 passes) in the sentence.");
    }

    [Fact]
    public void Watch_reply_reads_each_signal_with_its_words()
    {
        var r = Messages.ParseFpgaWatchReply(Decode("fpga_watch_reply"));
        Assert.True(r.Cycles == 41 && r.Values.Count == 2
                && r.Values[0] is { Signal: 0 } && r.Values[0].Words.SequenceEqual([1u])
                && r.Values[1] is { Signal: 3 } && r.Values[1].Words.SequenceEqual([0x89ABCDEFu, 1u]),
            $"watch reply read as cycle {r.Cycles}: {string.Join("; ", r.Values.Select(v => $"{v.Signal} = {string.Join(",", v.Words.Select(w => w.ToString("x")))}"))}; " +
            "expected cycle 41, signal 0 = 1 and signal 3 = 89abcdef,1.");
    }

    [Theory]
    [InlineData("ack_fpga_running", AckStatus.FpgaRunning, "fpga stop")]
    [InlineData("ack_bitstream_bad", AckStatus.BitstreamBad, "FPGA status says which")]
    [InlineData("ack_bitstream_too_big", AckStatus.BitstreamTooBig, "how much it needs and has")]
    [InlineData("ack_fpga_empty", AckStatus.FpgaEmpty, "fpga load")]
    [InlineData("ack_fpga_storage", AckStatus.FpgaStorage, "fpga erase")]
    public void New_statuses_read_and_say_what_to_do(string vector, AckStatus expected, string advice)
    {
        var (_, status) = Messages.ParseAck(Decode(vector));
        string text = Messages.Describe(status);
        Assert.True(status == expected && text.Contains(advice, StringComparison.Ordinal),
            $"{vector} read as {status} («{text}»); expected {expected}, described with «{advice}».");
    }

    [Fact]
    public void Every_problem_has_its_own_sentence()
    {
        var empty = Messages.ParseFpgaStatusReply(Decode("fpga_status_reply_crc_problem"));
        var sentences = Enum.GetValues<FpgaProblem>()
            .Select(p => (Problem: p, Text: Messages.DescribeFpgaProblem(empty with { Problem = p }, _ => "core sentence")))
            .ToList();
        var unknown = sentences.Where(x => x.Text.Contains("newer than this host", StringComparison.Ordinal)).Select(x => x.Problem).ToList();
        Assert.True(unknown.Count == 0 && sentences.Select(x => x.Text).Distinct().Count() == sentences.Count,
            $"each problem needs its own sentence; without one: {string.Join(", ", unknown)}; sentences: {string.Join(" | ", sentences.Select(x => $"{x.Problem}: {x.Text}"))}.");
    }
}
