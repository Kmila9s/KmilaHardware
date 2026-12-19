using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The count designs/contador.vhdl shows on the ESP32 map's four LEDs (maps/contador-esp32.json: q[0..3] on GPIO2, 4,
/// 16, 17), read from the WRITEs the host sent: the hardware tests check it never skips nor repeats a value.
/// </summary>
internal static class CounterLeds
{
    public static readonly byte[] Q = [2, 4, 16, 17];

    /// <summary>The count on the LEDs after each WRITE, from the first to the last (repeats folded).</summary>
    public static int[] Values(IEnumerable<IReadOnlyList<(byte Pin, bool High)>> writes)
    {
        var levels = new Dictionary<byte, bool>();
        var values = new List<int>();
        foreach (var write in writes)
        {
            foreach (var (pin, high) in write)
                levels[pin] = high;
            int v = Q.Select((pin, bit) => levels.TryGetValue(pin, out bool on) && on ? 1 << bit : 0).Sum();
            if (values.Count == 0 || values[^1] != v)
                values.Add(v);
        }
        return [.. values];
    }

    /// <summary>Each value is the previous one plus one (mod 16), and the last is <paramref name="applied"/> mod 16.</summary>
    public static void AssertConsecutive(int[] values, uint applied, string context)
    {
        for (int i = 1; i < values.Length; i++)
            Assert.True(values[i] == (values[i - 1] + 1) % 16,
                $"the LEDs went from {values[i - 1]} to {values[i]} (a cycle skipped or repeated); sequence: {string.Join(",", values)}.{context}");
        Assert.True(values.Length > 0 && values[^1] == applied % 16,
            $"after {applied} cycles the LEDs should show {applied % 16}; they show {(values.Length > 0 ? values[^1] : -1)}.{context}");
    }
}
