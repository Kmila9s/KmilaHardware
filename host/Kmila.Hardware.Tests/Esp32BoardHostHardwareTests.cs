using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Service;
using Kmila.Hardware.Transport;
using Kmila.Shared.Services;
using Xunit;
using Xunit.Abstractions;

namespace Kmila.Hardware.Tests;

/// <summary>
/// BoardHost (HW-E8) on the real board, as the App and kmila-mcp use it: one connection kept open while nobody calls (over
/// USB the board ends a silent session after 3 s, over Wi-Fi after 15 s), counter8 run on the board's timer and read while
/// it runs, and a short recording that replays the same on this PC. Needs the debug firmware 0.7.0.
/// </summary>
[Trait("Category", "Hardware")]
[Collection(Esp32Board.Collection)]
public class Esp32BoardHostHardwareTests(ITestOutputHelper output)
{
    private const string Name = "counter8-esp32.kbit";
    private static readonly byte[] Counter = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "board", Name));

    private BoardHost NewHost() => new(new BoardHostOptions
    {
        BoardsDir = Path.Combine(AppContext.BaseDirectory, "boards"),
        IsClockName = ClockPortPolicy.IsClockPortName,
        Timeout = TimeSpan.FromSeconds(5),
    });

    private async Task<BoardConnectionInfo> ConnectAsync(BoardHost host, BoardAddress address, ConnectOptions? options = null)
    {
        host.Notice += n => output.WriteLine($"notice: {n}");
        var info = await host.ConnectAsync(address, options);
        output.WriteLine($"{info.Where}: {info.Hello.BoardId}, firmware {info.Hello.Firmware} ({info.Hello.Variant}), {info.Link.Kind} {info.Link.Baud}");
        Assert.True(info.Records && info.Hello.Variant == FirmwareVariant.Debug,
            $"{info.Where}: these tests need the debug firmware {BoardSession.RecordingFirmware} or later (it records and watches); the board " +
            $"says firmware {info.Hello.Firmware} ({info.Hello.Variant}). Flash it: cd firmware && pio run -e esp32dev_debug -t upload.");
        await host.EraseAsync();
        return info;
    }

    // counter8 on the board's timer at 10 Hz, `idle` without a call, then read while it runs: the session must still be
    // open, the board must say it keeps this .kbit and runs it, and cout must count.
    private async Task RunIdleAndReadAsync(BoardHost host, TimeSpan idle)
    {
        await host.LoadAsync(Counter, Name);
        var run = await host.RunAsync(new FpgaRunRequest(Counter, Name, FpgaRunMode.Timer, Hz: 10));
        await Task.Delay(idle);
        var status = await host.StatusAsync(Counter);
        var first = await host.WatchAsync(Counter, Name, ["COUT"]);
        await Task.Delay(TimeSpan.FromSeconds(0.5));
        var second = await host.WatchAsync(Counter, Name, ["cout"]);
        int a = Convert.ToInt32(first.Values[0].Bits, 2), b = Convert.ToInt32(second.Values[0].Bits, 2);
        output.WriteLine($"{run.Describe()}; after {idle.TotalSeconds} s idle: {status.Board.State}, this .kbit {status.IsThisKbit}; cout {a} then {b}");
        Assert.True(host.Connection is { Lost: null } && status.Board.State == FpgaBoardState.Running && status.IsThisKbit == true,
            $"after {idle.TotalSeconds} s without a call the connection must be open and the board running counter8; lost: " +
            $"{host.Connection?.Lost ?? "no"}, board {status.Board.State}, keeps this .kbit: {status.IsThisKbit}.");
        Assert.True(a > 0 && b > a,
            $"counter8 at 10 Hz for {idle.TotalSeconds} s must have counted, and go on counting half a second later; cout {a} then {b}.");
        await host.StopAsync();
        var stopped = await host.StatusAsync(Counter);
        Assert.True(stopped.Board.State == FpgaBoardState.Stopped && stopped.IsThisKbit == true,
            $"after a stop the board keeps counter8, stopped; got {stopped.Board.State}, keeps this .kbit: {stopped.IsThisKbit}.");
    }

    [Esp32HardwareFact]
    public async Task Host1_over_USB_the_connection_stays_open_6_s_idle_while_counter8_runs()
    {
        await using var host = NewHost();
        await ConnectAsync(host, BoardAddress.Serial(Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)!));
        await RunIdleAndReadAsync(host, TimeSpan.FromSeconds(6));
    }

    [Esp32WifiFact]
    public async Task Host2_over_WiFi_the_connection_stays_open_17_s_idle_while_counter8_runs()
    {
        await using var bench = await WifiBench.OpenAsync();
        await using var host = NewHost();
        await ConnectAsync(host, bench.Address, new ConnectOptions { Key = bench.Key });
        await RunIdleAndReadAsync(host, TimeSpan.FromSeconds(17));
    }

    [Esp32HardwareFact]
    public async Task Host3_a_recording_taken_through_the_service_replays_the_same_on_the_PC()
    {
        await using var host = NewHost();
        await ConnectAsync(host, BoardAddress.Serial(Environment.GetEnvironmentVariable(Esp32HardwareFactAttribute.PortVariable)!));
        await host.LoadAsync(Counter, Name);
        const uint cycles = 5_000;
        var stream = new MemoryStream();
        var outcome = await host.RecordAsync(new FpgaRunRequest(Counter, Name, FpgaRunMode.Fastest, Cycles: cycles), data => stream.Write(data));
        var board = await host.WatchAsync(Counter, Name, ["cout"]);

        using var fpga = NativeFpga.Open(Counter, Name);
        var report = FpgaReplay.Run(fpga, Crc32.Compute(Counter), stream.ToArray());
        long pc = (long)fpga.Read(fpga.FindPort("cout")!)[0];
        long onBoard = Convert.ToInt64(board.Values[0].Bits, 2);
        output.WriteLine($"{outcome.Bytes} bytes, {outcome.Retries} retries, {outcome.SetAside} set aside; on the PC: {report.Describe()}; " +
                         $"cout PC {pc}, board {onBoard}");
        Assert.True(outcome.Last.State == FpgaRecordState.Ended && report is { Matches: true, End: ReplayEnd.Ended } && report.Cycles == cycles,
            $"counter8 recorded through BoardHost for {cycles} cycles ({outcome.Last.State} at {outcome.Last.Cycles}, {outcome.Bytes} bytes) must " +
            $"replay whole and the same on the PC: {report.Describe()}.");
        Assert.True(pc == onBoard,
            $"counter8's cout on the PC after the replay must be the board's at the end of the run: PC {pc}, board {onBoard}.");
    }
}
