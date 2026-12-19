using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>When the outputs reach the board one by one, and when a backlog is merged.</summary>
public class OutputSamplerTests
{
    private static readonly IReadOnlyList<(PinBinding Binding, byte Pin)> Q =
        [.. Enumerable.Range(0, 4).Select(i => (new PinBinding { Port = $"q[{i}]", Pin = $"GPIO{i}", Dir = BindingDirection.Out }, (byte)i))];

    // A counter on q[3:0]: Sample() after each value, as the engine's loop does after each tick.
    private static OutputSampler Count(int states, int maxPending)
    {
        int value = 0;
        string Bit(int i) => ((value >> i) & 1) == 1 ? "1" : "0";
        var sampler = new OutputSampler(Q, b => Bit(b[2] - '0'), _ => value.ToString(), maxPending);
        for (value = 1; value <= states; value++)
            sampler.Sample();
        return sampler;
    }

    private static List<IReadOnlyList<(byte Pin, bool High)>> Drain(OutputSampler sampler)
    {
        var writes = new List<IReadOnlyList<(byte Pin, bool High)>>();
        while (sampler.Take() is { } w)
            writes.Add(w);
        return writes;
    }

    [Fact]
    public void A_board_clock_catch_up_within_the_window_reaches_the_board_state_by_state()
    {
        // 2 kHz with the default lag: a window of 200 cycles. After a latency spike the engine applies up to 200 at once.
        var sampler = Count(200, OutputSampler.ForBoardClock(200));
        var writes = Drain(sampler);
        var leds = CounterLeds.Values(writes.Select(w => (IReadOnlyList<(byte, bool)>)[.. w.Select(p => (CounterLeds.Q[p.Pin], p.High))]));
        Assert.True(sampler.Merged == 0 && writes.Count == 200,
            $"a catch-up of one window must not be merged: expected 200 writes and 0 merged; got {writes.Count} writes, {sampler.Merged} merged.");
        CounterLeds.AssertConsecutive(leds, 200, "");
    }

    [Fact]
    public void Without_a_board_clock_a_long_backlog_is_merged_into_the_latest_state_and_counted()
    {
        var sampler = Count(200, OutputSampler.MaxPendingWrites);
        var writes = Drain(sampler);
        var net = writes.Single().ToDictionary(p => p.Pin, p => p.High);
        int value = Enumerable.Range(0, 4).Sum(i => net.TryGetValue((byte)i, out bool on) && on ? 1 << i : 0);
        Assert.True(sampler.Merged == 199 && value == 200 % 16,
            $"with the PC's clock a backlog over {OutputSampler.MaxPendingWrites} becomes one write with the latest levels: expected value " +
            $"{200 % 16} and 199 merged; got value {value} and {sampler.Merged} merged in {writes.Count} write(s).");
    }

    [Theory]
    [InlineData(1u, OutputSampler.MaxPendingWrites)]
    [InlineData(200u, 400)]
    [InlineData(10_000u, 20_000)]
    public void The_board_clock_limit_is_twice_the_window_and_never_below_the_default(uint window, int expected)
    {
        Assert.True(OutputSampler.ForBoardClock(window) == expected,
            $"window {window}: expected a limit of {expected}, got {OutputSampler.ForBoardClock(window)}.");
    }
}
