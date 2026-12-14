using System.Collections.Concurrent;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// A test that needs a real ESP32 DevKit with the bridge firmware: it runs only when KMILA_HW_PORT names its serial
/// port (the homelab: /dev/ttyUSB0) and is skipped, saying why, everywhere else.
/// </summary>
public sealed class Esp32HardwareFactAttribute : FactAttribute
{
    /// <summary>The variable that names the board's serial port.</summary>
    public const string PortVariable = "KMILA_HW_PORT";

    public Esp32HardwareFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PortVariable)))
            Skip = $"needs a real ESP32 DevKit with the bridge firmware: set {PortVariable} to its serial port.";
    }
}

/// <summary>
/// M-Puente against the real board, with no one at it. BOOT is pressed through the USB bridge's DTR line, as esptool
/// does: on the DevKit's auto-reset circuit, DTR asserted with RTS released pulls GPIO0 low without resetting the chip.
/// </summary>
[Trait("Category", "Hardware")]
[Collection(Esp32Board.Collection)]
public class Esp32HardwareTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    [Esp32HardwareFact]
    public async Task Counter_runs_on_the_real_board_and_BOOT_resets_it()
    {
        string port = Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)!;
        var board = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");
        var design = DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]);
        var map = PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json"));
        byte[] q = [2, 4, 16, 17];

        var levels = new ConcurrentDictionary<byte, bool>();
        int Count() => q.Select((pin, bit) => levels.TryGetValue(pin, out bool high) && high ? 1 << bit : 0).Sum();
        var boot = new ConcurrentQueue<bool>();
        var logs = new ConcurrentQueue<string>();

        using var serial = SerialLink.OpenPort(port);
        await using var session = new BoardSession(serial.BaseStream, port);
        session.Input += e => { if (e.Pin == 0) boot.Enqueue(e.High); };
        var hello = await session.HelloAsync(TimeSpan.FromSeconds(3));
        Assert.True(hello.BoardId == board.Id, $"{port}: the board says it is «{hello.BoardId}»; this test needs «{board.Id}».");

        var runner = new BridgeRunner(design, board, map, new BridgeOptions
        {
            TickDelayMs = 1,
            Log = logs.Enqueue,
            Wrote = changes => { foreach (var (pin, high) in changes) levels[pin] = high; },
        });
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(session, cts.Token);
        string Context() => $" Board log: {string.Join(" | ", logs)}. GPIO0 events: {string.Join(",", boot)}.";
        try
        {
            await BridgeTests.WaitUntil(() => Count() >= 3, run, "the counter to reach 3 on the board's LEDs" + Context());

            serial.RtsEnable = false;
            serial.DtrEnable = true; // BOOT pressed
            await BridgeTests.WaitUntil(() => boot.Contains(false), run,
                "the board to report GPIO0 low after asserting DTR (is the auto-reset circuit there?)" + Context());
            await BridgeTests.WaitUntil(() => Count() == 0, run, "the LEDs to show 0 with BOOT held" + Context());
            await Task.Delay(300);
            Assert.True(Count() == 0, $"with BOOT held the counter must stay at 0; the LEDs show {Count()}." + Context());

            serial.DtrEnable = false; // released
            await BridgeTests.WaitUntil(() => Count() != 0, run, "the counter to count again after releasing BOOT" + Context());
        }
        finally
        {
            serial.DtrEnable = false;
            await cts.CancelAsync();
        }
        var summary = await run;
        Assert.True(summary.Ending == "stopped by the user", $"run ended with «{summary.Ending}»; expected «stopped by the user».{Context()}");
        Assert.True(summary.InputEdges >= 4,
            $"expected at least 4 input events (2 initial levels + press + release), got {summary.InputEdges}.{Context()}");
    }
}
