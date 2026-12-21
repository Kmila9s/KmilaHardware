using System.Globalization;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Kmila.Shared.Services;

namespace Kmila.Hardware.Cli;

/// <summary>
/// <c>kmila-board fpga load|run|stop|status|watch|autorun|erase</c>: the FPGA on the board (M-FPGA-placa, revision 3;
/// docs/PROTOCOLO.md «FPGA en la placa»), over USB (--port) or Wi-Fi (--board). The board keeps the .kbit in its flash
/// and runs it without the PC; it touches only the pins of the .kbit (D-HW29).
/// </summary>
internal static class FpgaBoardCommands
{
    public static readonly string[] Names = ["load", "run", "stop", "status", "watch", "autorun", "erase"];

    public static async Task<int> RunAsync(string sub, Options o, CancellationToken ct)
    {
        await using var board = await o.ConnectAsync(ct);
        if (!board.Hello.Capabilities.Has(BoardFeatures.Fpga))
            throw new BoardException($"{board.Hello.BoardId} (firmware {board.Hello.Firmware}) has no FPGA: flash firmware 0.5.0 or later " +
                                     "(docs/BANCO.md), whose flash holds a .kbit.");
        var session = board.Session;
        var timeout = o.Timeout ?? session.Timeout;
        switch (sub)
        {
            case "load": return await LoadAsync(session, o, timeout, ct);
            case "run": return await RunDesignAsync(session, o, timeout, ct);
            case "stop":
                await session.FpgaStopAsync(timeout, ct);
                Console.WriteLine("la FPGA de la placa se detuvo; sus pines volvieron a entrada (el .kbit sigue guardado).");
                return 0;
            case "status": return await StatusAsync(session, o, timeout, ct);
            case "watch": return await WatchAsync(session, o, timeout, ct);
            case "autorun": return await AutorunAsync(session, o, timeout, ct);
            default:
                await session.FpgaEraseAsync(timeout, ct);
                Console.WriteLine("la placa borró su .kbit y su arranque automático: vuelve a ser solo puente.");
                return 0;
        }
    }

    private static async Task<int> LoadAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        string path = o.Require("--kbit");
        byte[] image = File.ReadAllBytes(path);
        using (var fpga = NativeFpga.Open(image, path))  // refused here, with the core's reason, before it travels
            if (fpga.Pins.Count == 0)
                Console.WriteLine($"aviso: {path} has no board pins: on the board the design runs without touching any pin " +
                                  "(build it with fpga build --map for the board's pins).");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await session.FpgaLoadAsync(image, null, timeout, ct);
        watch.Stop();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{path}: {image.Length} bytes guardados en la placa en {watch.Elapsed.TotalMilliseconds:0} ms " +
            $"({image.Length / 1024.0 / Math.Max(watch.Elapsed.TotalSeconds, 1e-9):0.0} KiB/s), CRC32 {Crc32.Compute(image):x8}"));
        return 0;
    }

    private static async Task<int> RunDesignAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        var run = await SettingsAsync(session, o, timeout, ct);
        await session.FpgaRunAsync(run, timeout, ct);
        if (o.Flag("--autorun"))
            await session.FpgaAutorunAsync(run, timeout, ct);
        Console.WriteLine($"la FPGA de la placa corre: {Describe(run)}{(o.Flag("--autorun") ? "; también al encenderla" : "")}. " +
                          "Sigue corriendo sin la PC; fpga stop la detiene.");
        return 0;
    }

    private static async Task<int> AutorunAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        if (o.Flag("--off"))
        {
            await session.FpgaAutorunAsync(null, timeout, ct);
            Console.WriteLine("la placa ya no corre su .kbit al encender.");
            return 0;
        }
        var run = await SettingsAsync(session, o, timeout, ct);
        await session.FpgaAutorunAsync(run, timeout, ct);
        Console.WriteLine($"al encender, la placa correrá su .kbit: {Describe(run)}.");
        return 0;
    }

    // FPGA_RUN's settings from --hz/--fastest/--free, --clock, --cycles and the map's clock, with the clock port found in
    // --kbit, which must be the .kbit the board keeps.
    private static async Task<FpgaRunSettings> SettingsAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        var map = o.Get("--map") is { } mapPath ? PinMap.Load(mapPath) : null;
        var timerClock = map?.Clock is { Source: ClockKind.Timer } c ? c : null;
        string? hz = o.Get("--hz") ?? timerClock?.Hz?.ToString(CultureInfo.InvariantCulture);
        int modes = (hz is null ? 0 : 1) + (o.Flag("--fastest") ? 1 : 0) + (o.Flag("--free") ? 1 : 0);
        if (modes != 1)
            throw new UsageException("say how the board clocks the design: --hz F (its timer; or the map's timer clock), --fastest " +
                                     "(one cycle after another) or --free (no clock: inputs only), one of them.");
        uint cycles = (uint)(o.Int("--cycles") ?? 0);
        if (o.Flag("--free"))
        {
            if (cycles != 0 || o.Get("--clock") is not null)
                throw new UsageException("--free runs without a generated clock: it does not go with --clock or --cycles.");
            return new FpgaRunSettings(FpgaRunMode.Free, FpgaRunSettings.NoClock, 0, 0);
        }
        string path = o.Get("--kbit") ?? throw new UsageException(
            "missing --kbit: the .kbit the board keeps, to find the clock port by its name (--clock, else clk, clock…).");
        byte[] image = File.ReadAllBytes(path);
        var status = await session.FpgaStatusAsync(timeout, ct);
        uint crc = Crc32.Compute(image);
        if (status.State == FpgaBoardState.Empty)
            throw new BoardException($"the board keeps no .kbit: load it first (kmila-board fpga load --kbit {path}).");
        if (status.Crc32 != crc)
            throw new BoardException($"the board keeps another .kbit ({status.Size} bytes, CRC32 {status.Crc32:x8}); {path} has CRC32 " +
                                     $"{crc:x8}: load it first (kmila-board fpga load --kbit {path}).");
        using var fpga = NativeFpga.Open(image, path);
        string? clockName = o.Get("--clock") ?? (timerClock is null ? null : PinMap.SplitPort(timerClock.Port).Name);
        var clock = clockName is null ? FpgaCommands.DefaultClock(fpga) : FpgaCommands.Input(fpga, clockName, "--clock");
        byte port = (byte)fpga.Ports.ToList().IndexOf(clock);
        if (!o.Flag("--fastest"))
        {
            if (!double.TryParse(hz, NumberStyles.Float, CultureInfo.InvariantCulture, out double f) || f <= 0 || f * 1000 > uint.MaxValue)
                throw new UsageException($"--hz expects a frequency in Hz greater than 0 (0.5, 2, 1000…), got '{hz}'.");
            return new FpgaRunSettings(FpgaRunMode.Timer, port, (uint)Math.Round(f * 1000), cycles);
        }
        return new FpgaRunSettings(FpgaRunMode.Fastest, port, 0, cycles);
    }

    private static async Task<int> StatusAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        var s = await session.FpgaStatusAsync(timeout, ct);
        string state = s.State switch
        {
            FpgaBoardState.Running => "corriendo",
            FpgaBoardState.Stopped => "detenida",
            _ => "vacía (sin .kbit)",
        };
        Console.WriteLine($"FPGA de la placa: {state}");
        if (s.State != FpgaBoardState.Empty)
        {
            string mine = o.Get("--kbit") is { } path
                ? Crc32.Compute(File.ReadAllBytes(path)) == s.Crc32 ? $" (es {path})" : $" (no es {path})"
                : "";
            Console.WriteLine($"  .kbit: {s.Size} bytes, CRC32 {s.Crc32:x8}{mine}");
            Console.WriteLine(s.Run.Mode == FpgaRunMode.Timer && s.Run.MilliHz == 0 && s.Cycles == 0
                ? "  corrida: aún no ha corrido"
                : $"  corrida: {Describe(s.Run)}; {s.Cycles} {(s.Run.Mode == FpgaRunMode.Free ? "cambios de entrada" : "ciclos")}");
            if (s.ArenaBytes > 0)
                Console.WriteLine($"  diseño abierto: {s.Ports} puertos, {s.Watches} watches, arena de {s.ArenaBytes} bytes");
        }
        Console.WriteLine("  arranque automático: " + s.Autorun switch
        {
            FpgaAutorunState.ThisBitstream => "sí, para este .kbit",
            FpgaAutorunState.OtherBitstream => "dado para otro .kbit (sin efecto hasta darlo de nuevo)",
            _ => "no",
        });
        Console.WriteLine($"  memoria: {s.HeapFree} bytes libres (bloque mayor {s.HeapLargestBlock}); flash para un .kbit: {s.FlashSpace} bytes");
        if (s.Problem != FpgaProblem.None)
            Console.WriteLine($"  último problema: {Messages.DescribeFpgaProblem(s, NativeFpga.Describe)}");
        return 0;
    }

    // The signals (by name, from --kbit: its ports, its watches, and GPIOn for the pad of one of its pins) read --count
    // times every --every ms.
    private static async Task<int> WatchAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        string path = o.Require("--kbit");
        using var fpga = NativeFpga.Open(File.ReadAllBytes(path), path);
        var signals = WatchSignals(fpga);
        var chosen = o.Get("--signal") is null
            ? signals.Where(s => fpga.Ports.Any(p => p.Direction == 1 && p.Name == s.Name)).ToList()
            : o.All("--signal").SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(name => signals.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new UsageException($"--signal: {path} has no port, watch or pin '{name}'; it has {string.Join(", ", signals.Select(s => s.Name))}."))
                .ToList();
        int count = o.Int("--count") ?? 1;
        int every = o.Int("--every") ?? 500;
        Console.WriteLine("ciclo\t" + string.Join('\t', chosen.Select(s => s.Name)));
        for (int i = 0; i < count; i++)
        {
            if (i > 0) await Task.Delay(every, ct);
            var reply = await session.FpgaWatchAsync(chosen.Select(s => s.Index).ToList(), timeout, ct);
            Console.WriteLine(reply.Cycles.ToString(CultureInfo.InvariantCulture) + "\t" +
                              string.Join('\t', reply.Values.Select((v, k) => FpgaBits.ToText(v.Words, chosen[k].Width))));
        }
        return 0;
    }

    /// <summary>A signal FPGA_WATCH numbers: a port, a watch, or the pad of a pin of the .kbit (GPIOn, one bit).</summary>
    internal sealed record WatchSignal(ushort Index, string Name, int Width);

    // FPGA_WATCH's numbering (docs/PROTOCOLO.md): the ports, then the watches, then the .kbit's pins.
    internal static List<WatchSignal> WatchSignals(NativeFpga fpga) =>
    [
        .. fpga.Ports.Concat(fpga.Watches).Select((s, i) => new WatchSignal((ushort)i, s.Name, fpga.Width(s))),
        .. fpga.Pins.Select((p, i) => new WatchSignal((ushort)(fpga.Ports.Count + fpga.Watches.Count + i), $"GPIO{p.Gpio}", 1)),
    ];

    private static string Describe(FpgaRunSettings run)
    {
        string limit = run.Cycles == 0 ? "" : $", {run.Cycles} ciclos";
        return run.Mode switch
        {
            FpgaRunMode.Timer => string.Create(CultureInfo.InvariantCulture, $"reloj de la placa a {run.MilliHz / 1000.0:0.###} Hz en el puerto {run.ClockPort}{limit}"),
            FpgaRunMode.Fastest => $"lo más rápido, reloj en el puerto {run.ClockPort}{limit}",
            _ => "libre, sin reloj generado",
        };
    }
}
