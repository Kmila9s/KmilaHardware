using System.Globalization;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;
using Kmila.Hardware.Service;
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
    private delegate Task<int> Command(BoardHost host, Options o, CancellationToken ct);

    private static readonly Dictionary<string, Command> Commands = new(StringComparer.Ordinal)
    {
        ["load"] = LoadAsync,
        ["run"] = RunDesignAsync,
        ["record"] = RecordAsync,
        ["stop"] = StopAsync,
        ["status"] = StatusAsync,
        ["watch"] = WatchAsync,
        ["autorun"] = AutorunAsync,
        ["speed"] = SpeedAsync,
        ["erase"] = EraseAsync,
    };

    // An array (not the dictionary's keys): FpgaCommands asks it whether a null command is one.
    public static readonly string[] Names = [.. Commands.Keys];

    /// <summary>Runs <paramref name="sub"/>, one of <see cref="Names"/>, on the board --port or --board names (BoardHost).</summary>
    public static async Task<int> RunAsync(string sub, Options o, CancellationToken ct)
    {
        var command = Commands[sub];
        await using var host = Host(o);
        await host.ConnectAsync(o.Address(), o.Connect(), ct);
        return await command(host, o, ct);
    }

    /// <summary>The board service with this command line's choices (the catalog only when --boards is given).</summary>
    internal static BoardHost Host(Options o) => new(new BoardHostOptions
    {
        BoardsDir = o.Get("--boards"),
        IsClockName = ClockPortPolicy.IsClockPortName,
        Secrets = SecretStores.ForThisSystem(),
        Timeout = o.Timeout,
    });

    private static async Task<int> StopAsync(BoardHost host, Options o, CancellationToken ct)
    {
        await host.StopAsync(ct);
        Console.WriteLine("la FPGA de la placa se detuvo; sus pines volvieron a entrada (el .kbit sigue guardado).");
        return 0;
    }

    private static async Task<int> EraseAsync(BoardHost host, Options o, CancellationToken ct)
    {
        await host.EraseAsync(ct);
        Console.WriteLine("la placa borró su .kbit y su arranque automático: vuelve a ser solo puente.");
        return 0;
    }

    private static async Task<int> LoadAsync(BoardHost host, Options o, CancellationToken ct)
    {
        string path = o.Require("--kbit");
        var report = await host.LoadAsync(File.ReadAllBytes(path), path, null, ct);
        if (report.Warning is { } warning)
            Console.WriteLine($"aviso: {warning}");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{path}: {report.Bytes} bytes guardados en la placa en {report.Elapsed.TotalMilliseconds:0} ms " +
            $"({report.Bytes / 1024.0 / Math.Max(report.Elapsed.TotalSeconds, 1e-9):0.0} KiB/s), CRC32 {report.Crc32:x8}"));
        return 0;
    }

    private static async Task<int> RunDesignAsync(BoardHost host, Options o, CancellationToken ct)
    {
        bool autorun = o.Flag("--autorun");
        var run = await host.RunAsync(Request(o), autorun, ct);
        Console.WriteLine($"la FPGA de la placa corre: {Describe(run)}{(autorun ? "; también al encenderla" : "")}. " +
                          "Sigue corriendo sin la PC; fpga stop la detiene.");
        return 0;
    }

    // FPGA_RUN with «record» (revision 5): the board runs its .kbit recording what enters the design, and the PC drains
    // the recording into --out as it comes (KrecFile: chunk by chunk, so a session that falls leaves what came). It ends
    // when the run does (--cycles), when the board's buffer fills, or on Ctrl-C, which stops the run and takes the rest.
    private static async Task<int> RecordAsync(BoardHost host, Options o, CancellationToken ct)
    {
        string output = o.Require("--out");
        var every = o.Int("--every") is int ms ? TimeSpan.FromMilliseconds(ms) : FpgaRecordingReader.Pause;
        var request = Request(o);
        using var file = new KrecFile.Writer(output);
        var outcome = await host.RecordAsync(request, data => file.Append(data), every,
            run => Console.WriteLine($"la FPGA de la placa corre grabando: {Describe(run)}. Ctrl-C la detiene y baja lo que falte."), ct);
        var reply = outcome.Last;
        string end = reply.State switch
        {
            FpgaRecordState.Ended => $"la corrida terminó en el ciclo {reply.Cycles}",
            FpgaRecordState.Full => $"el búfer de la placa se llenó en el ciclo {reply.Cycles}: la grabación se detuvo ahí y la corrida " +
                                    "sigue en la placa (fpga stop la detiene); pide menos ciclos (--cycles) o un reloj más lento (--hz) para grabarla entera",
            _ => "la placa ya no tiene la grabación (otra orden cerró el diseño mientras se bajaba): el archivo tiene lo bajado hasta ahí",
        };
        Console.WriteLine($"{output}: {file.Bytes} bytes; {end}. kmila-board fpga replay --kbit {o.Get("--kbit")} --rec {output} la reproduce.");
        if (outcome.Retries > 0 || outcome.SetAside > 0)
            Console.WriteLine($"enlace: {outcome.SetAside} tramas de la placa llegaron dañadas o tarde y {outcome.Retries} lecturas se pidieron de nuevo; " +
                              "la grabación está completa (cada lectura pide desde el último byte recibido).");
        return reply.State == FpgaRecordState.None ? 1 : 0;
    }

    private static async Task<int> AutorunAsync(BoardHost host, Options o, CancellationToken ct)
    {
        if (o.Flag("--off"))
        {
            await host.AutorunAsync(null, ct);
            Console.WriteLine("la placa ya no corre su .kbit al encender.");
            return 0;
        }
        var run = await host.AutorunAsync(Request(o), ct);
        Console.WriteLine($"al encender, la placa correrá su .kbit: {Describe(run!)}.");
        return 0;
    }

    // The run --hz/--fastest/--free, --clock, --cycles and the map's clock ask for, on --kbit (the .kbit the board keeps,
    // where the service finds the clock port by name).
    private static FpgaRunRequest Request(Options o)
    {
        var map = o.Get("--map") is { } mapPath ? PinMap.Load(mapPath) : null;
        string? hz = o.Get("--hz") ?? (map?.TimerClockPort is null ? null : map.Clock!.EffectiveHz?.ToString(CultureInfo.InvariantCulture));
        int modes = (hz is null ? 0 : 1) + (o.Flag("--fastest") ? 1 : 0) + (o.Flag("--free") ? 1 : 0);
        if (modes != 1)
            throw new UsageException("say how the board clocks the design: --hz F (its timer; or the map's timer clock), --fastest " +
                                     "(one cycle after another) or --free (no clock: inputs only), one of them.");
        double? frequency = null;
        if (hz is not null)
            frequency = double.TryParse(hz, NumberStyles.Float, CultureInfo.InvariantCulture, out double f)
                ? f
                : throw new UsageException($"--hz expects a frequency in Hz greater than 0 (0.5, 2, 1000…), got '{hz}'.");
        var mode = o.Flag("--free") ? FpgaRunMode.Free : o.Flag("--fastest") ? FpgaRunMode.Fastest : FpgaRunMode.Timer;
        string? path = o.Get("--kbit");
        string? clock = o.Get("--clock") ?? (mode == FpgaRunMode.Free ? null : map?.TimerClockPort);
        return new FpgaRunRequest(path is null ? null : File.ReadAllBytes(path), path ?? "--kbit", mode, frequency, clock, (uint)(o.Int("--cycles") ?? 0));
    }

    // The clock port's index in --kbit (by --clock's name, else the input named like a clock), once the board is seen to
    // keep that very .kbit: for speed, which speaks to the session itself.
    private static async Task<byte> ClockPortAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        string path = o.Get("--kbit") ?? throw new UsageException(
            "missing --kbit: the .kbit the board keeps, to find the clock port by its name (--clock, else clk, clock…).");
        byte[] image = File.ReadAllBytes(path);
        await FpgaRunPlan.RequireKeptAsync(session, image, path, timeout, ct);
        return FpgaRunPlan.Settings(new FpgaRunRequest(image, path, FpgaRunMode.Fastest, Clock: o.Get("--clock")), ClockPortPolicy.IsClockPortName).ClockPort;
    }

    // The stored .kbit as fast as the board runs it, for --seconds (2): its cycles per second between two status reads,
    // then stopped. The rate includes the board's own pauses (the loop's turn on core 1 every slice). With --pings N,
    // N PINGs before the run and N during it: what the FPGA costs the protocol's answers.
    private static Task<int> SpeedAsync(BoardHost host, Options o, CancellationToken ct) =>
        host.WithSessionAsync((session, timeout) => SpeedAsync(session, o, timeout, ct));

    private static async Task<int> SpeedAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        int seconds = o.Int("--seconds") ?? 2, pings = o.Int("--pings") ?? 0;
        if (seconds == 0) throw new UsageException("--seconds must be at least 1.");
        byte port = await ClockPortAsync(session, o, timeout, ct);
        string? idle = pings > 0 ? await PingsAsync(session, pings, timeout, ct) : null;
        bool record = o.Flag("--recorded");
        var run = new FpgaRunSettings(FpgaRunMode.Fastest, port, 0, 0);
        if (record) await session.FpgaRunRecordedAsync(run, timeout, ct);
        else await session.FpgaRunAsync(run, timeout, ct);
        Exception? failure = null;
        try
        {
            // With --recorded, the PC reads the recording the whole time as fpga record does (at once while the board holds
            // more, every FpgaRecordingReader.Pause otherwise): what the board then gives is the cost of recording and of
            // answering those reads.
            var reader = record ? new FpgaRecordingReader(session, timeout) : null;
            FpgaRecordReply? last = null;
            async Task WaitAsync(TimeSpan span)
            {
                if (reader is null)
                {
                    await session.KeepOpenAsync(span, ct);
                    return;
                }
                var until = System.Diagnostics.Stopwatch.StartNew();
                while (until.Elapsed < span)
                {
                    last = await reader.NextAsync(ct);
                    if (last.Pending == 0) await Task.Delay(FpgaRecordingReader.Pause, ct);
                }
            }
            await WaitAsync(TimeSpan.FromMilliseconds(200));  // past the start
            ulong drainedBefore = reader?.Received ?? 0;
            var first = await session.FpgaStatusAsync(timeout, ct);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await WaitAsync(TimeSpan.FromSeconds(seconds));
            var second = await session.FpgaStatusAsync(timeout, ct);
            watch.Stop();
            if (second.State != FpgaBoardState.Running)
                throw new BoardException($"the design stopped on the board while it was measured: " +
                                         Messages.DescribeFpgaProblem(second, NativeFpga.Describe));
            ulong cycles = second.Cycles - first.Cycles;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{cycles / watch.Elapsed.TotalSeconds:0} ciclos/s lo más rápido en la placa ({cycles} ciclos en {watch.Elapsed.TotalSeconds:0.00} s; " +
                $"arena de {second.ArenaBytes} bytes, {second.HeapFree} bytes libres)"));
            if (reader is not null)
            {
                ulong drained = reader.Received - drainedBefore;
                string end = last?.State == FpgaRecordState.Full
                    ? $"el búfer se llenó en el ciclo {last.Cycles}: desde ahí la placa ya no grababa y los ciclos/s no son los de grabar"
                    : "la grabación siguió todo el tiempo";
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"grabando: la PC bajó {drained / watch.Elapsed.TotalSeconds / 1024:0.0} KB/s ({drained} bytes, {reader.Retries} lecturas pedidas de nuevo); {end}"));
            }
            if (pings > 0)
            {
                Console.WriteLine($"PING sin la FPGA corriendo: {idle}");
                Console.WriteLine($"PING con la FPGA corriendo: {await PingsAsync(session, pings, timeout, ct)}");
            }
            return 0;
        }
        catch (Exception e)
        {
            failure = e;
            throw;
        }
        finally
        {
            // The design keeps running on the board without the PC (D-HW29): the measurement stops it. A stop that fails
            // after a failure says both, the first one first.
            try
            {
                await session.FpgaStopAsync(timeout, CancellationToken.None);
            }
            catch (BoardException stop) when (failure is not null)
            {
                throw new BoardException($"{failure.Message} Stopping the design afterwards failed too: {stop.Message} " +
                                         "It may still run on the board: kmila-board fpga stop stops it.", failure);
            }
        }
    }

    // `count` PINGs one after another: their round trips as min, p50, p90, p99 and max in ms.
    private static async Task<string> PingsAsync(BoardSession session, int count, TimeSpan timeout, CancellationToken ct)
    {
        var rtts = new double[count];
        for (int i = 0; i < count; i++)
            rtts[i] = (await session.PingAsync(timeout, ct)).TotalMilliseconds;
        Array.Sort(rtts);
        double At(double q) => rtts[Math.Min(count - 1, (int)(q * count))];
        return string.Create(CultureInfo.InvariantCulture,
            $"{count} pings: mín {rtts[0]:0.0} · p50 {At(0.5):0.0} · p90 {At(0.9):0.0} · p99 {At(0.99):0.0} · máx {rtts[^1]:0.0} ms");
    }

    private static async Task<int> StatusAsync(BoardHost host, Options o, CancellationToken ct)
    {
        string? path = o.Get("--kbit");
        var report = await host.StatusAsync(path is null ? null : File.ReadAllBytes(path), ct);
        var s = report.Board;
        string state = s.State switch
        {
            FpgaBoardState.Running => "corriendo",
            FpgaBoardState.Stopped => "detenida",
            _ => "vacía (sin .kbit)",
        };
        Console.WriteLine($"FPGA de la placa: {state}");
        if (s.State != FpgaBoardState.Empty)
        {
            string mine = report.IsThisKbit switch { true => $" (es {path})", false => $" (no es {path})", null => "" };
            Console.WriteLine($"  .kbit: {s.Size} bytes, CRC32 {s.Crc32:x8}{mine}");
            Console.WriteLine(report.HasRun
                ? $"  corrida: {Describe(s.Run)}; {s.Cycles} {(s.Run.Mode == FpgaRunMode.Free ? "cambios de entrada" : "ciclos")}"
                : "  corrida: aún no ha corrido");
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
        if (report.Problem is { } problem)
            Console.WriteLine($"  último problema: {problem}");
        return 0;
    }

    // The signals (by name, from --kbit: its ports, its watches, and GPIOn for the pad of one of its pins) read --count
    // times every --every ms; the service keeps the session open in between.
    private static async Task<int> WatchAsync(BoardHost host, Options o, CancellationToken ct)
    {
        string path = o.Require("--kbit");
        byte[] image = File.ReadAllBytes(path);
        IReadOnlyList<string>? names = o.Get("--signal") is null
            ? null
            : [.. o.All("--signal").SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];
        int count = o.Int("--count") ?? 1;
        int every = o.Int("--every") ?? 500;
        for (int i = 0; i < count; i++)
        {
            if (i > 0) await Task.Delay(every, ct);
            var sample = await host.WatchAsync(image, path, names, ct);
            if (i == 0) Console.WriteLine("ciclo\t" + string.Join('\t', sample.Values.Select(v => v.Signal)));
            Console.WriteLine(sample.Cycle.ToString(CultureInfo.InvariantCulture) + "\t" + string.Join('\t', sample.Values.Select(v => v.Bits)));
        }
        return 0;
    }

    // The run in kmila-board's words (the library's FpgaRunSettings.Describe says it in English for the App and MCP).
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
