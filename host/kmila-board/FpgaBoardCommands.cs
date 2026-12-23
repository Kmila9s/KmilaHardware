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
    private delegate Task<int> Command(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct);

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

    /// <summary>Runs <paramref name="sub"/>, one of <see cref="Names"/>, on the board --port or --board names.</summary>
    public static async Task<int> RunAsync(string sub, Options o, CancellationToken ct)
    {
        var command = Commands[sub];
        await using var board = await o.ConnectAsync(ct);
        return await command(board.Session, o, o.Timeout ?? board.Session.Timeout, ct);
    }

    private static async Task<int> StopAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        await session.FpgaStopAsync(timeout, ct);
        Console.WriteLine("la FPGA de la placa se detuvo; sus pines volvieron a entrada (el .kbit sigue guardado).");
        return 0;
    }

    private static async Task<int> EraseAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        await session.FpgaEraseAsync(timeout, ct);
        Console.WriteLine("la placa borró su .kbit y su arranque automático: vuelve a ser solo puente.");
        return 0;
    }

    private static async Task<int> LoadAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        string path = o.Require("--kbit");
        byte[] image = File.ReadAllBytes(path);
        using (var fpga = NativeFpga.Open(image, path))  // refused here, with the core's reason, before it travels
            if (fpga.Pins.Count == 0 && !fpga.Blocks.SelectMany(b => b.Params).Any(p => p.Kind == FpgaParamKind.Pin))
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

    // FPGA_RUN with «record» (revision 5): the board runs its .kbit recording what enters the design, and the PC drains
    // the recording into --out as it comes (KrecFile: chunk by chunk, so a session that falls leaves what came). It ends
    // when the run does (--cycles), when the board's buffer fills, or on Ctrl-C, which stops the run and takes the rest.
    private static async Task<int> RecordAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        string output = o.Require("--out");
        int every = o.Int("--every") ?? 50;
        var run = await SettingsAsync(session, o, timeout, ct);
        // Frames the PC sets aside (damaged on the link, or late): the reader asks those bytes again; counted, and each one
        // said with KMILA_BOARD_TRACE=1.
        int setAside = 0;
        bool trace = Environment.GetEnvironmentVariable("KMILA_BOARD_TRACE") == "1";
        session.Dropped += why =>
        {
            Interlocked.Increment(ref setAside);
            if (trace) Console.Error.WriteLine($"aviso: {why}");
        };
        var reader = new FpgaRecordingReader(session, timeout);
        using var file = new KrecFile.Writer(output);
        var took = System.Diagnostics.Stopwatch.StartNew();
        await session.FpgaRunRecordedAsync(run, timeout, ct);
        if (trace) Console.Error.WriteLine($"traza: FPGA_RUN con grabación respondida en {took.ElapsedMilliseconds} ms");
        Console.WriteLine($"la FPGA de la placa corre grabando: {Describe(run)}. Ctrl-C la detiene y baja lo que falte.");
        bool stopped = false;
        FpgaRecordReply reply;
        while (true)
        {
            if (ct.IsCancellationRequested && !stopped)
            {
                // Ctrl-C: the run stops (its recording ends with it) and what the board holds still comes.
                await session.FpgaStopAsync(timeout, CancellationToken.None);
                stopped = true;
            }
            took.Restart();
            reply = await reader.NextAsync(CancellationToken.None);
            if (trace && took.ElapsedMilliseconds > 200)
                Console.Error.WriteLine($"traza: la lectura hasta el byte {reader.Received} tardó {took.ElapsedMilliseconds} ms");
            file.Append(reply.Data);
            if (reply.Pending > 0) continue;
            if (reply.State is FpgaRecordState.Ended or FpgaRecordState.Full or FpgaRecordState.None) break;
            try
            {
                await Task.Delay(every, ct);
            }
            catch (OperationCanceledException)
            {
                // Ctrl-C while waiting: handled at the top of the loop (the run stopped, the rest drained).
            }
        }
        string end = reply.State switch
        {
            FpgaRecordState.Ended => $"la corrida terminó en el ciclo {reply.Cycles}",
            FpgaRecordState.Full => $"el búfer de la placa se llenó en el ciclo {reply.Cycles}: la grabación se detuvo ahí y la corrida " +
                                    "sigue en la placa (fpga stop la detiene); pide menos ciclos (--cycles) o un reloj más lento (--hz) para grabarla entera",
            _ => "la placa ya no tiene la grabación (otra orden cerró el diseño mientras se bajaba): el archivo tiene lo bajado hasta ahí",
        };
        Console.WriteLine($"{output}: {file.Bytes} bytes; {end}. kmila-board fpga replay --kbit {o.Get("--kbit")} --rec {output} la reproduce.");
        if (reader.Retries > 0 || setAside > 0)
            Console.WriteLine($"enlace: {setAside} tramas de la placa llegaron dañadas o tarde y {reader.Retries} lecturas se pidieron de nuevo; " +
                              "la grabación está completa (cada lectura pide desde el último byte recibido).");
        return reply.State == FpgaRecordState.None ? 1 : 0;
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
        string? hz = o.Get("--hz") ?? (map?.TimerClockPort is null ? null : map.Clock!.EffectiveHz?.ToString(CultureInfo.InvariantCulture));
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
        byte port = await ClockPortAsync(session, o, o.Get("--clock") ?? map?.TimerClockPort, timeout, ct);
        if (!o.Flag("--fastest"))
        {
            if (!double.TryParse(hz, NumberStyles.Float, CultureInfo.InvariantCulture, out double f) || f <= 0 || f * 1000 > uint.MaxValue)
                throw new UsageException($"--hz expects a frequency in Hz greater than 0 (0.5, 2, 1000…), got '{hz}'.");
            return new FpgaRunSettings(FpgaRunMode.Timer, port, (uint)Math.Round(f * 1000), cycles);
        }
        return new FpgaRunSettings(FpgaRunMode.Fastest, port, 0, cycles);
    }

    // The clock port's index in --kbit (by --clock's name, else the input named like a clock), once the board is seen to
    // keep that very .kbit.
    private static async Task<byte> ClockPortAsync(BoardSession session, Options o, string? clockName, TimeSpan timeout, CancellationToken ct)
    {
        string path = o.Get("--kbit") ?? throw new UsageException(
            "missing --kbit: the .kbit the board keeps, to find the clock port by its name (--clock, else clk, clock…).");
        var asked = session.FpgaStatusAsync(timeout, ct);  // the .kbit is read while the board answers
        byte[] image = File.ReadAllBytes(path);
        uint crc = Crc32.Compute(image);
        var status = await asked;
        if (status.State == FpgaBoardState.Empty)
            throw new BoardException($"the board keeps no .kbit: load it first (kmila-board fpga load --kbit {path}).");
        if (status.Crc32 != crc)
            throw new BoardException($"the board keeps another .kbit ({status.Size} bytes, CRC32 {status.Crc32:x8}); {path} has CRC32 " +
                                     $"{crc:x8}: load it first (kmila-board fpga load --kbit {path}).");
        using var fpga = NativeFpga.Open(image, path);
        var clock = clockName is null ? FpgaCommands.DefaultClock(fpga) : FpgaCommands.Input(fpga, clockName, "--clock");
        return (byte)fpga.IndexOf(clock);
    }

    // The stored .kbit as fast as the board runs it, for --seconds (2): its cycles per second between two status reads,
    // then stopped. The rate includes the board's own pauses (the loop's turn on core 1 every slice). With --pings N,
    // N PINGs before the run and N during it: what the FPGA costs the protocol's answers.
    private static async Task<int> SpeedAsync(BoardSession session, Options o, TimeSpan timeout, CancellationToken ct)
    {
        int seconds = o.Int("--seconds") ?? 2, pings = o.Int("--pings") ?? 0;
        if (seconds == 0) throw new UsageException("--seconds must be at least 1.");
        byte port = await ClockPortAsync(session, o, o.Get("--clock"), timeout, ct);
        string? idle = pings > 0 ? await PingsAsync(session, pings, timeout, ct) : null;
        bool record = o.Flag("--recorded");
        var run = new FpgaRunSettings(FpgaRunMode.Fastest, port, 0, 0);
        if (record) await session.FpgaRunRecordedAsync(run, timeout, ct);
        else await session.FpgaRunAsync(run, timeout, ct);
        Exception? failure = null;
        try
        {
            // With --recorded, the PC reads the recording without a pause the whole time, as fpga record does: what the
            // board then gives is the cost of recording and of answering the reads.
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
                while (until.Elapsed < span) last = await reader.NextAsync(ct);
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
        var signals = fpga.WatchSignals;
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
            if (i > 0) await session.KeepOpenAsync(TimeSpan.FromMilliseconds(every), ct);
            var reply = await session.FpgaWatchAsync(chosen.Select(s => s.Number).ToList(), timeout, ct);
            Console.WriteLine(reply.Cycles.ToString(CultureInfo.InvariantCulture) + "\t" +
                              string.Join('\t', reply.Values.Select((v, k) => FpgaBits.ToText(v.Words, chosen[k].Width))));
        }
        return 0;
    }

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
