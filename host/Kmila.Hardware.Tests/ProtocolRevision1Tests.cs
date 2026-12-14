using Kmila.Hardware.Protocol;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Revision 1 of the protocol (board clock, cycle-stamped inputs, displays, capabilities) against the same
/// conformance vectors the firmware reads: each message the host builds is byte for byte the reference, and each one
/// the board sends reads back as the reference says.
/// </summary>
public class ProtocolRevision1Tests
{
    private static ProtocolTests.Vector V(string name) =>
        ProtocolTests.Reference.SingleOrDefault(v => v.Name == name)
        ?? throw new InvalidOperationException($"conformance/frames.txt has no vector «{name}» (gen_frames.py).");

    private static Frame Decode(ProtocolTests.Vector v)
    {
        Assert.True(Frame.TryDecode(v.Wire.AsSpan(0, v.Wire.Length - 1), out var frame, out var error),
            $"{v.Name}: the reference frame does not decode: {error}");
        return frame!;
    }

    private static void SameAs(string vector, Frame built)
    {
        var v = V(vector);
        Assert.True(built.Payload().AsSpan().SequenceEqual(v.Payload),
            $"{vector}: the host builds {Convert.ToHexStringLower(built.Payload())}; the reference is {Convert.ToHexStringLower(v.Payload)}.");
    }

    [Fact]
    public void Hello_with_capabilities_reads_features_range_and_limits()
    {
        var hello = Messages.ParseHelloReply(Decode(V("hello_reply_rev1_caps_debug_esp32")));
        var expected = new BoardCapabilities(BoardFeatures.ClockTimer | BoardFeatures.ClockPin | BoardFeatures.Display | BoardFeatures.DisplayTrace,
            10, 10_000_000, 2, 8);
        Assert.True(hello.Capabilities == expected,
            $"capabilities read as {hello.Capabilities}; expected {expected}.");
        Assert.True(hello is { BoardId: "esp32-devkitc", ProtocolVersion: 0 } && hello.Firmware == new Version(0, 2, 0),
            $"hello read as {hello}; expected esp32-devkitc, protocol 0, firmware 0.2.0.");
    }

    [Fact]
    public void Hello_of_a_revision_0_firmware_has_no_capabilities()
    {
        var hello = Messages.ParseHelloReply(Decode(V("hello_reply_debug_esp32")));
        Assert.True(hello.Capabilities == BoardCapabilities.None,
            $"a firmware 0.1 hello must read with no capabilities; got {hello.Capabilities}.");
    }

    [Fact]
    public void Hello_with_a_stray_tail_says_both_lengths_it_accepts()
    {
        var v = Decode(V("hello_reply_debug_esp32"));
        var bad = v with { Body = [.. v.Body, 1, 2, 3] };
        var ex = Assert.Throws<FormatException>(() => Messages.ParseHelloReply(bad));
        Assert.True(ex.Message.Contains("revision 0", StringComparison.Ordinal) && ex.Message.Contains("revision 1", StringComparison.Ordinal),
            $"the error should say what revision 0 and revision 1 carry: {ex.Message}");
    }

    [Fact]
    public void Input_of_revision_1_carries_cycle_and_bounces()
    {
        var input = Messages.ParseInput(Decode(V("input_rev1_cycle41_bounces6")));
        Assert.True(input is { Pin: 0, High: false, TimestampMicros: 2_000_000, Cycle: 41, Bounces: 6 },
            $"input read as {input}; expected pin 0 low at 2 000 000 µs, cycle 41, 6 bounces.");
    }

    [Fact]
    public void Input_of_revision_0_reads_with_cycle_0()
    {
        var input = Messages.ParseInput(Decode(V("input_gpio0_low_t1000000")));
        Assert.True(input is { Cycle: 0, Bounces: 0 }, $"a revision-0 input must read with cycle 0 and no bounces; got {input}.");
    }

    [Fact]
    public void Input_of_another_length_names_both_revisions()
    {
        var ex = Assert.Throws<FormatException>(() => Messages.ParseInput(new Frame(MessageType.Input, 1, new byte[8])));
        Assert.True(ex.Message.Contains("8 bytes", StringComparison.Ordinal) && ex.Message.Contains("11", StringComparison.Ordinal),
            $"the error should give the length it got and the ones it accepts: {ex.Message}");
    }

    [Fact]
    public void Clock_messages_match_the_reference()
    {
        SameAs("clock_start_timer_50hz_echo_gpio2",
            Messages.StartClock(0x09, new ClockStart(ClockSource.Timer, 50_000, Messages.NoPin, false, PinMode.Input, 0, 5, 2)));
        SameAs("clock_start_pin_gpio0_falling_pullup_20ms",
            Messages.StartClock(0x0A, new ClockStart(ClockSource.Pin, 0, 0, true, PinMode.InputPullUp, 20_000, 1, Messages.NoPin)));
        SameAs("clock_done_250", Messages.ClockDone(0x0B, 250));
        SameAs("clock_stop", Messages.StopClock(0x0C));
    }

    [Fact]
    public void A_clock_window_of_0_is_refused_before_sending()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            Messages.StartClock(1, new ClockStart(ClockSource.Timer, 1000, Messages.NoPin, false, PinMode.Input, 0, 0, Messages.NoPin)));
        Assert.True(ex.Message.Contains("at least 1", StringComparison.Ordinal), $"the error should say the window must be at least 1: {ex.Message}");
    }

    [Fact]
    public void Clock_report_reads_every_counter()
    {
        var report = Messages.ParseClock(Decode(V("clock_report")));
        var expected = new ClockReport(250, 5_000_000, 3, 41_000, 0, 10_000);
        Assert.True(report == expected, $"clock report read as {report}; expected {expected}.");
    }

    [Fact]
    public void Display_messages_match_the_reference()
    {
        SameAs("display_config_4_digits_common_anode",
            Messages.ConfigureDisplay(0x0E, new DisplayConfig(0, DisplayFlags.SegmentsActiveLow | DisplayFlags.DigitsActiveLow | DisplayFlags.Persistence,
                100, [18, 19, 21, 22, 23, 25, 26, Messages.NoPin], [27, 32, 33, 14])));
        SameAs("display_digits_1234", Messages.DisplayDigits(0x0F, 0, 0, [0x06, 0x5B, 0x4F, 0x66]));
        SameAs("display_feed_two_states", Messages.DisplayFeed(0x10, 0, [(0x3F, 0x01), (0x06, 0x02)]));
    }

    [Fact]
    public void Display_trace_reads_one_round()
    {
        var trace = Messages.ParseDisplayTrace(Decode(V("display_trace_one_round")));
        (byte, byte)[] expected = [(0x0E, 0xF9), (0x0D, 0xA4), (0x0B, 0xB0), (0x07, 0x99)];
        Assert.True(trace is { Id: 0, TimestampMicros: 1_000, SlotMicros: 2_500 } && trace.Samples.SequenceEqual(expected),
            $"trace read as id {trace.Id}, t {trace.TimestampMicros} µs, slot {trace.SlotMicros} µs, samples " +
            $"[{string.Join(", ", trace.Samples.Select(s => $"{s.DigitPads:x2}/{s.SegmentPads:x2}"))}]; expected id 0, 1000 µs, 2500 µs, [0e/f9, 0d/a4, 0b/b0, 07/99].");
    }

    [Fact]
    public void New_statuses_say_what_to_do()
    {
        foreach (var status in new[] { AckStatus.PinInUse, AckStatus.BadFrequency, AckStatus.ClockRunning, AckStatus.NotSupported })
        {
            string text = Messages.Describe(status);
            Assert.False(text.StartsWith("unknown status", StringComparison.Ordinal), $"{status} has no description: «{text}».");
        }
        var (seq, ack) = Messages.ParseAck(Decode(V("ack_pin_in_use")));
        Assert.True(seq == 0x0A && ack == AckStatus.PinInUse, $"ack read as order #{seq} {ack}; expected order #10 PinInUse.");
    }
}
