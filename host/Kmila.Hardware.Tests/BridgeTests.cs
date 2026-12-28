using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>M-Puente end to end: Kmila's engine runs the counter, a fake board on an in-memory cable plays the ESP32.</summary>
public class BridgeTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static readonly BoardModel Esp32 = BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc");

    private static (FakeBoard Board, BoardSession Session, PipeEnd BoardEnd) Connect(string boardId = "esp32-devkitc",
        FirmwareVariant variant = FirmwareVariant.Debug, byte protocol = Frame.ProtocolVersion)
    {
        var (host, boardEnd) = PipeEnd.Create();
        var usable = Esp32.Pins.Where(p => p.Reserved is null).Select(p => p.Number);
        var inputOnly = Esp32.Pins.Where(p => !p.Caps.Contains(PinCapability.Out)).Select(p => p.Number);
        var board = new FakeBoard(boardEnd, boardId, usable, inputOnly, variant) { ProtocolVersion = protocol };
        return (board, new BoardSession(host, "fake-port"), boardEnd);
    }

    private static (LoadedDesign Design, PinMap Map) Contador() =>
        (DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]),
         PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json")));

    private static int Count(FakeBoard board, int[] qPins)
    {
        int value = 0;
        for (int bit = 0; bit < qPins.Length; bit++)
            if (board.Outputs.TryGetValue((byte)qPins[bit], out bool high) && high)
                value |= 1 << bit;
        return value;
    }

    [Fact]
    public void Design_loads_with_the_ports_the_map_needs()
    {
        var (design, _) = Contador();
        string ports = string.Join(", ", design.Ports.Select(p => $"{p.Name}:{(p.IsInput ? "in" : "out")}[{p.Low}..{p.High}]"));
        Assert.True(ports == "clk:in[0..0], rst:in[0..0], en:in[0..0], q:out[0..3]", $"contador.vhdl ports read as {ports}.");
    }

    [Fact]
    public void Design_ports_keep_their_directions_and_declared_bits()
    {
        // Every mode a map can bind and the ranges a wrong Low/High would hide: not from 0, and ascending.
        const string source = """
            library ieee;
            use ieee.std_logic_1164.all;

            entity puertos is
              port (
                a      : in     std_logic;
                hi     : in     std_logic_vector(7 downto 4);
                up     : out    std_logic_vector(2 to 6);
                bus_io : inout  std_logic_vector(1 downto 0);
                q      : buffer std_logic
              );
            end entity puertos;

            architecture rtl of puertos is
            begin
              up <= hi & a;
              bus_io <= "ZZ";
              q <= a;
            end architecture rtl;
            """;
        string dir = Directory.CreateTempSubdirectory("kmila-ports-").FullName;
        try
        {
            string file = Path.Combine(dir, "puertos.vhdl");
            File.WriteAllText(file, source);
            string ports = string.Join(", ", DesignLoader.Load([file]).Ports.Select(p =>
                $"{p.Name}:{(p.IsInput ? "in" : "")}{(p.IsOutput ? "out" : "")}/{p.Width}[{p.Low}..{p.High}]"));
            const string want = "a:in/1[0..0], hi:in/4[4..7], up:out/5[2..6], bus_io:inout/2[0..1], q:out/1[0..0]";
            Assert.True(ports == want, $"puertos.vhdl (name:direction/width[low..high]): expected {want}; read as {ports}.");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Counter_counts_on_the_leds_and_the_button_resets_it()
    {
        var (design, map) = Contador();
        var (board, session, _) = Connect();
        // BOOT released (pull-up: high = logical 0, no reset); GPIO13 loose (pull-up: high = enable).
        board.InputLevels[0] = true;
        board.InputLevels[13] = true;
        using var cts = new CancellationTokenSource();
        // The board outlives the run: it must still answer the RESET the bridge sends when it stops.
        using var boardCts = new CancellationTokenSource();
        var boardTask = board.RunAsync(boardCts.Token);
        var logs = new List<string>();
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { TickDelayMs = 0, Log = l => { lock (logs) logs.Add(l); } });

        var run = runner.RunAsync(session, cts.Token);
        int[] q = [2, 4, 16, 17];
        await WaitUntil(() => board.HistorySnapshot().Count(h => h.Pin == 2) >= 8, run, "LED q[0] (GPIO2) to toggle 8 times");
        var seen = board.HistorySnapshot();
        Assert.True(seen.Any(h => h.Pin == 4 && h.High), "q[1] (GPIO4) never went high while the counter ran; history: " + Describe(seen));

        // The running counter shows 0 each 16 counts, so a 0 on the LEDs says nothing until the bridge has the press:
        // wait for that first (pipeline 1974 took a wrap through 0 for the reset and then saw 13). Subscribed after the
        // runner, which subscribed before driving any pin: handlers run in order, so rst is written when this one fires.
        var pressReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Input += e => { if (e.Pin == 0 && !e.High) pressReceived.TrySetResult(); };
        await board.PressAsync(0, false); // BOOT pressed: active low → rst = '1'
        await WaitUntil(() => pressReceived.Task.IsCompleted, run, "the bridge to receive the BOOT press (GPIO0 low)");
        await WaitUntil(() => Count(board, q) == 0, run, "the LEDs to show 0 with reset held");
        await Task.Delay(100);
        Assert.True(Count(board, q) == 0, $"with reset held the counter should stay at 0; LEDs show {Count(board, q)}.");

        await board.PressAsync(0, true); // released
        await WaitUntil(() => Count(board, q) != 0, run, "the counter to count again after releasing reset");

        await cts.CancelAsync();
        var summary = await run;
        Assert.True(summary.Ending == "stopped by the user", $"run ended with «{summary.Ending}»; expected «stopped by the user».");
        Assert.True(summary.InputEdges >= 4, $"expected at least 4 input events (2 initial levels + press + release), got {summary.InputEdges}.");
        Assert.True(board.Resets >= 2, $"the board should be reset at the start and at the end (pins back to inputs); resets: {board.Resets}.");
        await session.DisposeAsync();
        await boardCts.CancelAsync();
        await boardTask;
    }

    [Fact]
    public async Task Unplugging_the_board_ends_the_run_with_a_clear_error()
    {
        var (design, map) = Contador();
        var (board, session, boardEnd) = Connect();
        board.InputLevels[0] = true;
        board.InputLevels[13] = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = board.RunAsync(cts.Token);
        var runner = new BridgeRunner(design, Esp32, map, new BridgeOptions { TickDelayMs = 0 });
        var run = runner.RunAsync(session, cts.Token);
        await WaitUntil(() => board.HistorySnapshot().Count >= 4, run, "the run to start driving LEDs");

        boardEnd.Unplug();
        var ex = await Assert.ThrowsAsync<BoardException>(() => run);
        Assert.True(ex.Message.StartsWith("fake-port:", StringComparison.Ordinal) && ex.Message.Contains("unplugged", StringComparison.Ordinal),
            $"the error should name the port and say the board was unplugged: {ex.Message}");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A_board_of_another_kind_is_refused_before_driving_pins()
    {
        var (design, map) = Contador();
        var (board, session, _) = Connect(boardId: "uno-r3");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _ = board.RunAsync(cts.Token);
        var runner = new BridgeRunner(design, Esp32, map);
        var ex = await Assert.ThrowsAsync<BridgeException>(() => runner.RunAsync(session, cts.Token));
        Assert.True(ex.Message.Contains("'uno-r3'", StringComparison.Ordinal) && ex.Message.Contains("'esp32-devkitc'", StringComparison.Ordinal),
            $"the error should name the board found and the one expected: {ex.Message}");
        Assert.True(board.History.Count == 0, $"no pin may be driven on the wrong board; history: {Describe(board.History)}");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A_firmware_of_another_protocol_version_is_refused()
    {
        var (board, session, _) = Connect(protocol: 9);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _ = board.RunAsync(cts.Token);
        var ex = await Assert.ThrowsAsync<BoardException>(() => session.HelloAsync(TimeSpan.FromSeconds(3), cts.Token));
        Assert.True(ex.Message.Contains("protocol v9", StringComparison.Ordinal) && ex.Message.Contains("v0", StringComparison.Ordinal),
            $"the error should give the board's and the host's protocol versions: {ex.Message}");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A_hello_damaged_by_the_boards_reboot_is_said_again_not_taken_as_a_refusal()
    {
        var (board, session, _) = Connect();
        board.DamagedHellos = 2;
        var dropped = new List<string>();
        session.Dropped += dropped.Add;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _ = board.RunAsync(cts.Token);
        var hello = await session.HelloAsync(TimeSpan.FromSeconds(3), cts.Token);
        Assert.True(hello.BoardId == "esp32-devkitc" && dropped.Count == 2 && dropped.All(d => d.Contains("reboots it", StringComparison.Ordinal)),
            $"two damaged hellos (ACK BAD_CRC for order 0) must be reported as noise and the third answered; got board {hello.BoardId}, " +
            $"reports: {string.Join(" / ", dropped)}");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A_silent_port_says_what_to_check()
    {
        var (host, _) = PipeEnd.Create();
        await using var session = new BoardSession(host, "/dev/ttyUSB9");
        var ex = await Assert.ThrowsAsync<BoardException>(() => session.HelloAsync(TimeSpan.FromMilliseconds(500)));
        Assert.True(ex.Message.Contains("/dev/ttyUSB9", StringComparison.Ordinal) && ex.Message.Contains("firmware", StringComparison.Ordinal),
            $"a board that never answers should be explained (port, firmware to flash): {ex.Message}");
    }

    [Fact]
    public void Invalid_map_is_refused_with_every_problem()
    {
        var (design, _) = Contador();
        var map = new PinMap
        {
            Board = "esp32-devkitc",
            Source = "malo.json",
            Bindings =
            [
                new PinBinding { Port = "q[0]", Pin = "GPIO6", Dir = BindingDirection.Out },
                new PinBinding { Port = "q[9]", Pin = "GPIO4", Dir = BindingDirection.Out },
            ],
        };
        var ex = Assert.Throws<BridgeException>(() => new BridgeRunner(design, Esp32, map));
        Assert.True(ex.Message.Contains("binding #1", StringComparison.Ordinal) && ex.Message.Contains("binding #2", StringComparison.Ordinal),
            $"both bad bindings should be listed: {ex.Message}");
    }

    internal static async Task WaitUntil(Func<bool> condition, Task run, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            if (run.IsCompleted)
            {
                await run; // surfaces the run's own error
                Assert.Fail($"the run ended before {what}.");
            }
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"timed out after 20 s waiting for {what}.");
            await Task.Delay(10);
        }
    }

    private static string Describe(IEnumerable<(byte Pin, bool High)> history) =>
        string.Join(" ", history.Take(40).Select(h => $"{h.Pin}={(h.High ? 1 : 0)}"));
}
