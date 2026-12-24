using System.Globalization;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;
using Kmila.Hardware.Service;
using Kmila.Hardware.Transport;

namespace Kmila.Hardware.Cli;

/// <summary>kmila-board: Kmila's boards from the terminal (M-Puente, HW0 bench, board catalog).</summary>
public static class Program
{
    private const string Usage = """
        kmila-board — Kmila en el mundo físico (KmilaHardware)

          kmila-board boards [--boards DIR]                     placas del catálogo
          kmila-board ports                                     puertos serie de esta máquina
          kmila-board find [--seconds S]                        placas conectadas: por Wi-Fi (mDNS) y puertos USB
          kmila-board hello (--port P | --board B) [--baud N] [--key-stdin]
                                                                saludo: firmware, variante, placa y enlace
          kmila-board run --design F [--design F2 …] [--entity E] --map M (--port P | --board B)
                          [--boards DIR] [--clock C] [--tick-ms N] [--seconds S] [--baud N] [--key-stdin]
                                                                el diseño en Kmila, la placa como manos y ojos
          kmila-board bench --design F [--entity E] [--seconds S] [--clock fake]
                                                                ciclos reales por segundo del motor (HW0)
          kmila-board wifi scan --port P                        redes que ve la placa (solo 2.4 GHz)
          kmila-board wifi setup --port P --ssid RED [--auto] [--open] [--name N] [--password-stdin]
                                                                une la placa a una red; la contraseña se pide oculta
                                                                (sin --ssid: vuelve a la red que ya guarda, sin pedirla)
          kmila-board wifi ap --port P [--name N] [--password-stdin]
                                                                la placa crea su propia red (Kmila-<nombre>)
          kmila-board wifi status --port P                      red, dirección, nombre y PCs emparejadas
          kmila-board wifi forget --port P                      borra la red guardada (las PCs emparejadas quedan)
          kmila-board wifi pair --port P [--name PC] [--via "ssh HOST kmila-board"] [--key-stdin]
                                                                empareja esta PC con la placa (la clave, al llavero)
          kmila-board wifi unpair --port P (--name PC | --all)  olvida una PC o todas
          kmila-board map new --model ID --netlist F.json[.gz] [--top T] [--clock C] [--hz F] [--boards DIR] --out M.json
                                                                un mapa de pines para el diseño en la placa ID: cada bit
                                                                de sus puertos y los pines de sus bloques, por elegir
          kmila-board fpga build --netlist F.json[.gz] [--top T] [--watches] [--map M.json [--boards DIR]] --out F.kbit
                                                                compila la red de yosys a un «bitstream Kmila»; con
                                                                --map, para la placa del mapa (sus pines; LED y BOOT
                                                                por nombre)
          kmila-board fpga library --out DIR                    escribe la librería de bloques de la placa, kmila_hw
                                                                (paquete VHDL, stubs Verilog y modelos de simulación;
                                                                docs/BLOQUES.md)
          kmila-board fpga sim (--kbit F.kbit | --netlist F.json[.gz] [--top T]) --trace T.trace[.gz]
                                                                la FPGA virtual con las entradas del testbench, contra GHDL
          kmila-board fpga sim (--kbit F.kbit | --netlist F.json[.gz] [--top T]) [--cycles N] [--clock C] [--block I=T …]
                          [--set PUERTO=VALOR …] [--every K] [--record R.krec [--check-every C]]
                                                                la FPGA virtual con el reloj C (sin la opción: la primera
                                                                entrada de un bit con nombre de reloj, como en bench) N ciclos; las
                                                                salidas tras cada K flancos (0: solo la velocidad); --record la
                                                                graba como la placa (docs/GRABACION.md)
          kmila-board fpga replay (--kbit F.kbit | --netlist N.json [--top T]) --rec R.krec [--vcd S.vcd]
                                                                reproduce en la PC una corrida grabada (en la placa o con sim
                                                                --record): igual que lo grabado o dónde se separa; --vcd, sus
                                                                puertos para Surfer o Kmila
          kmila-board fpga load (--port P | --board B) --kbit F.kbit
                                                                guarda el .kbit en la flash de la placa
          kmila-board fpga run (--port P | --board B) (--hz F | --fastest | --free) [--kbit F.kbit] [--clock C]
                          [--cycles N] [--map M.json] [--autorun]
                                                                la placa corre su .kbit sola: con su temporizador, lo más
                                                                rápido o sin reloj; --autorun, también al encender
          kmila-board fpga record (--port P | --board B) --out R.krec (--hz F | --fastest | --free) --kbit F.kbit
                          [--clock C] [--cycles N] [--map M.json] [--every MS]
                                                                corre el .kbit de la placa grabando lo que entra al diseño y
                                                                lo baja a R.krec (firmware 0.7.0); Ctrl-C la detiene
          kmila-board fpga stop|status|erase (--port P | --board B) [--kbit F.kbit]
                                                                detenerla (sus pines a entrada), su estado, o borrar el .kbit
          kmila-board fpga watch (--port P | --board B) --kbit F.kbit [--signal S,…] [--count N] [--every MS]
                                                                los valores del diseño en la placa (variante debug): sus
                                                                puertos y watches, y GPIOn, el pad de uno de sus pines
          kmila-board fpga autorun (--port P | --board B) (--off | --hz F … como run)
                                                                correr o no el .kbit al encender la placa
          kmila-board fpga speed (--port P | --board B) --kbit F.kbit [--clock C] [--seconds S] [--pings N] [--recorded]
                                                                ciclos/s del .kbit guardado, lo más rápido (y lo detiene);
                                                                con --pings, la ida y vuelta sin y con la FPGA corriendo
                                                                con --recorded, grabando y bajando la grabación como fpga record

        --board: dónde está la placa. Un puerto serie (/dev/ttyUSB0, COM3), su nombre (kmila-a1b2c3 o
          kmila-a1b2c3.local, como lo muestran find y wifi status) o tcp:DIRECCIÓN[:PUERTO]. Por Wi-Fi la PC se
          identifica con la clave del emparejamiento y cada trama va firmada.
        --baud: por USB, abre el puerto a esa velocidad y no negocia. Sin la opción, arranca a 115200 y negocia
          la más alta de la placa (si falla, vuelve sola a 115200 y lo dice).
        --timeout S: cuánto esperar cada respuesta de la placa. Sin la opción, 3 s por USB y 15 s por Wi-Fi (el Wi-Fi
          de la placa a veces se detiene unos segundos con mucho tráfico y se recupera solo).
        Las contraseñas y claves nunca van como argumento: se piden ocultas, o por la entrada estándar
          (--password-stdin, --key-stdin) para scripts.

        --clock: quién marca el paso del diseño.
          timer:HZ                  el temporizador de la placa (p. ej. timer:50); la placa espera a la PC si esta
                                    se atrasa y lo cuenta
          pin:NOMBRE[:falling][:up|:down][:20ms]
                                    flancos en un pin de la placa: un oscilador, o un botón para ir ciclo a ciclo
                                    (p. ej. pin:GPIO0:falling:up:20ms, el botón BOOT)
          pc                        el reloj automático del modo visual, en la PC
          Sin la opción: la sección "clock" del mapa; si no la hay y el diseño tiene un puerto de reloj (clk, clock…),
          la placa lo genera a 4 Hz.
        --tick-ms: con el reloj de la PC, retardo por tick del motor (0 = tan rápido como pueda; sin la opción:
          velocidad normal del modo visual, ~4 Hz).
        bench --clock fake: el mismo motor con la compuerta del reloj de la placa y una placa en memoria sin atraso
          (el techo del reloj de la placa en esta máquina).
        Ctrl+C detiene la corrida, para el reloj de la placa y devuelve los pines a entradas.
        fpga: el núcleo nativo de la FPGA virtual (docs/KVFPGA.md). --set: bits de mayor a menor peso, o 0x y dígitos
          hexadecimales. --watches: toda señal con nombre queda legible (depuración). --block INSTANCIA=TRANSPORTE: un
          bloque de la placa (docs/BLOQUES.md) con loop, udp[:PUERTO], air:GRUPO (ESP-NOW entre simulaciones de esta PC) o
          tcp:PUERTO; solo en la interfaz local.
        """;

    public static async Task<int> Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        try
        {
            if (args[0] == "wifi")
                return await WifiCommands.RunAsync(args.ElementAtOrDefault(1), Options.Parse(args.Skip(2)), cts.Token);
            if (args[0] == "fpga")
                return await FpgaCommands.RunAsync(args.ElementAtOrDefault(1), Options.Parse(args.Skip(2)), cts.Token);
            if (args[0] == "map")
                return MapCommands.Run(args.ElementAtOrDefault(1), Options.Parse(args.Skip(2)));
            var options = Options.Parse(args.Skip(1));
            return args[0] switch
            {
                "boards" => Boards(options),
                "ports" => Ports(),
                "find" => await WifiCommands.FindAsync(options, cts.Token),
                "hello" => await HelloAsync(options, cts.Token),
                "run" => await RunAsync(options, cts.Token),
                "bench" => await BenchAsync(options, cts.Token),
                _ => throw new UsageException($"unknown command '{args[0]}'."),
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"kmila-board: {ex.Message}\n\n{Usage}");
            return 2;
        }
        catch (BoardRequestException ex)
        {
            Console.Error.WriteLine($"kmila-board: {OptionOf(ex.Part)}: {ex.Message}\n\n{Usage}");
            return 2;
        }
        catch (Exception ex) when (ex is BoardException or BridgeException or DesignLoadException or SecretStoreException
                                       or InvalidDataException or KeyNotFoundException or IOException
                                       or UnauthorizedAccessException or FormatException or FpgaCompileException or KvfpgaException)
        {
            Console.Error.WriteLine($"kmila-board: {ex.Message}");
            if (Environment.GetEnvironmentVariable("KMILA_BOARD_TRACE") == "1")
                Console.Error.WriteLine(ex);
            return 1;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine("kmila-board: stopped.");
            return 130;
        }
    }

    // The option of this command line that a part of a board request comes from.
    private static string OptionOf(BoardRequestPart part) => part switch
    {
        BoardRequestPart.Mode => "--free",
        BoardRequestPart.Hz => "--hz",
        BoardRequestPart.Kbit => "--kbit",
        BoardRequestPart.Clock => "--clock",
        BoardRequestPart.Input => "--set",
        BoardRequestPart.Signal => "--signal",
        _ => throw new ArgumentOutOfRangeException(nameof(part), part, "a board request part without its kmila-board option"),
    };

    private static int Boards(Options o)
    {
        var catalog = BoardCatalog.Load(o.BoardsDir);
        foreach (var b in catalog.All.OrderBy(b => b.Id, StringComparer.Ordinal))
        {
            int usable = b.Pins.Count(p => p.Reserved is null);
            Console.WriteLine($"{b.Id,-16} {b.Name,-34} {b.Mcu,-12} {b.Voltage.ToString("0.0", CultureInfo.InvariantCulture)} V  " +
                              $"{usable,2} pines  {(b.Verified ? "verificada" : "sin verificar")}  " +
                              $"{(b.HasBridge ? "puente" : "solo catálogo")}{(b.Electrical is null ? "" : ", datos eléctricos")}");
        }
        return 0;
    }

    private static int Ports()
    {
        var ports = SerialLink.Ports();
        if (ports.Count == 0)
            Console.WriteLine("Esta máquina no muestra puertos serie (¿la placa está conectada con un cable USB de datos?).");
        foreach (var p in ports)
            Console.WriteLine(p);
        return 0;
    }

    private static async Task<int> HelloAsync(Options o, CancellationToken ct)
    {
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var board = await o.ConnectAsync(ct, l => logs.Enqueue(l.Text));
        var hello = board.Hello;
        var rtt = await board.Session.PingAsync(o.Timeout ?? board.Session.Timeout, ct);
        Console.WriteLine($"placa {hello.BoardId}, firmware {hello.Firmware} ({hello.Variant.ToString().ToLowerInvariant()}), " +
                          $"protocolo v{hello.ProtocolVersion}, ida y vuelta {rtt.TotalMilliseconds:0.0} ms");
        Console.WriteLine($"enlace: {Describe(board.Link)}");
        // The debug variant follows the hello with its LOG: how long it has been up and why it last restarted.
        foreach (var line in logs)
            Console.WriteLine($"la placa: {line}");
        return 0;
    }

    /// <summary>The link as the summary says it: what carries it, its baud rate or its signing.</summary>
    internal static string Describe(LinkInfo link) => link.Kind switch
    {
        BoardLinkKind.Tcp => $"Wi-Fi a {link.Where}, cada trama firmada",
        _ => $"USB {link.Where} a {link.Baud} baudios" + (link.Negotiated ? " (negociado)" : link.BaudReason is { } why ? $" ({why})" : ""),
    };

    private static async Task<int> RunAsync(Options o, CancellationToken ct)
    {
        var design = DesignLoader.Load(o.All("--design"), o.Get("--entity"));
        // Rule 26: Kmila runs what it can, and says what GHDL or the standard would object to.
        foreach (string warning in design.Warnings)
            Console.WriteLine($"aviso: {warning}");
        var map = PinMap.Load(o.Require("--map"));
        var board = BoardCatalog.Load(o.BoardsDir).Get(map.Board);
        BridgeRunner.EnsureUsable(design, board, map); // before touching the port
        string? clockOption = o.Get("--clock");
        if (o.Int("--tick-ms") is not null)
        {
            if (clockOption is not null and not "pc")
                throw new UsageException($"--tick-ms paces the PC clock; it does not go with --clock {clockOption} (the board sets the pace).");
            clockOption = "pc";
        }

        await using var connected = await o.ConnectAsync(ct);
        var session = connected.Session;
        var hello = connected.Hello;
        session.Notice += Console.WriteLine;
        var clock = ClockChoice.Resolve(clockOption, map, design, hello, Console.WriteLine);
        var runner = new BridgeRunner(design, board, map, new BridgeOptions
        {
            TickDelayMs = clock is null ? o.Int("--tick-ms") : null,
            Clock = clock,
            Timeout = o.Timeout,
            Log = Console.WriteLine,
        });
        Console.WriteLine($"diseño {design.Top} ({design.Path}) en {board.Name}; enlace: {Describe(connected.Link)}. Ctrl+C para detener.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (o.Int("--seconds") is { } s)
            limit.CancelAfter(TimeSpan.FromSeconds(s));
        var summary = await runner.RunAsync(session, limit.Token);
        Console.WriteLine($"fin: {summary.Ending}. {summary.Elapsed.TotalSeconds:0.0} s, {summary.Ticks} ticks, " +
                          $"{summary.WritesSent} escrituras a la placa, {summary.InputEdges} flancos de entrada" +
                          (summary.OutputStatesMerged > 0 ? $", {summary.OutputStatesMerged} estados de salida fusionados porque el enlace no alcanzó." : "."));
        if (summary.Clock is { } c)
        {
            string measured = c.MeasuredHz is { } hz ? $"la placa dio {hz:0.##} Hz" : "la placa no anunció ciclos suficientes para medir su frecuencia";
            string asked = c.RequestedHz is { } want
                ? $" (pedidos {want:0.###}{(c.Waits > 0 && c.TimerHz is { } timer ? $"; su temporizador, sin las esperas, {timer:0.##}" : "")})"
                : "";
            Console.WriteLine($"reloj de la placa en {c.Port}: {measured}{asked}; Kmila aplicó {c.Applied} de {c.Issued} ciclos; " +
                              $"esperó a la PC {c.Waits} {(c.Waits == 1 ? "vez" : "veces")} ({c.Waited.TotalMilliseconds:0} ms)" +
                              (c.Lost > 0 ? $"; {c.Lost} flancos perdidos (el pin dio más ciclos de los que la PC alcanzó a aplicar)." : "."));
            if (c.SecondsPerDesignSecond is { } scale)
                Console.WriteLine($"escala: 1 s de tu diseño (a {Hz(c.DesignHz!.Value)}) tarda {Duration(scale)} aquí.");
        }
        string signed = session.Signing is { } sg ? $"; Kmila firmó {sg.Sent} tramas y comprobó {sg.Received} de la placa" : "";
        if (summary.BoardStats is { } st)
            Console.WriteLine($"enlace: {Describe(connected.Link)}; la placa recibió {st.FramesOk} tramas bien y {st.FramesBadCrc} con CRC malo" +
                              (hello.MaxBaud > 0 ? $", {st.FramesBadTag} con firma mala y {st.WifiReconnects} reconexiones de Wi-Fi" : "") +
                              $"{signed}; Kmila descartó {summary.FramesDropped} tramas de la placa.");
        else if (summary.FramesDropped > 0 || signed.Length > 0)
            Console.WriteLine($"enlace: {Describe(connected.Link)}{signed}; Kmila descartó {summary.FramesDropped} tramas de la placa.");
        if (summary.DisplayChanges > 0 || summary.DisplayStatesMerged > 0)
            Console.WriteLine($"displays: {summary.DisplayChanges} cambios del diseño" +
                              (summary.DisplayStatesMerged > 0 ? $", {summary.DisplayStatesMerged} estados fusionados porque el enlace no alcanzó." : "."));
        return 0;
    }

    private static string Hz(double hz) => hz switch
    {
        >= 1e9 => $"{hz / 1e9:0.###} GHz",
        >= 1e6 => $"{hz / 1e6:0.###} MHz",
        >= 1e3 => $"{hz / 1e3:0.###} kHz",
        _ => $"{hz:0.###} Hz",
    };

    private static string Duration(double seconds) => seconds switch
    {
        < 120 => $"{seconds:0.#} s",
        < 7200 => $"{seconds / 60:0.#} min",
        < 172800 => $"{seconds / 3600:0.#} h",
        < 31557600 * 2.0 => $"{seconds / 86400:0.#} días",
        _ => $"{seconds / 31557600:0.#} años",
    };

    private static async Task<int> BenchAsync(Options o, CancellationToken ct)
    {
        var design = DesignLoader.Load(o.All("--design"), o.Get("--entity"));
        bool gated = o.Get("--clock") switch
        {
            null => false,
            "fake" => true,
            var other => throw new UsageException($"bench --clock takes only 'fake' (the board clock's gate with an in-memory board), not '{other}'."),
        };
        var r = await EngineBench.RunAsync(design, TimeSpan.FromSeconds(o.Int("--seconds") ?? 5), gated, ct);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{Path.GetFileName(r.Design)}\t{design.Top}\treloj={r.ClockPort ?? "-"}\t{r.Elapsed.TotalSeconds:0.00} s\t" +
            $"{r.Ticks} ticks\t{r.TicksPerSecond:0} ticks/s\t{r.RisingEdges} flancos\t{r.ClockHz:0.0} Hz{(gated ? "\tcompuerta" : "")}"));
        return 0;
    }
}

/// <summary>A command line that does not make sense; printed with the usage.</summary>
public sealed class UsageException(string message) : Exception(message);

/// <summary>The <c>--name value</c> options of a command, and its flags (<c>--name</c> alone).</summary>
internal sealed class Options
{
    // Options that take no value.
    private static readonly HashSet<string> FlagNames = new(StringComparer.Ordinal) { "--password-stdin", "--key-stdin", "--all", "--open", "--auto", "--watches", "--fastest", "--free", "--off", "--autorun", "--recorded" };

    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    public static Options Parse(IEnumerable<string> args)
    {
        var o = new Options();
        string? pending = null;
        foreach (var a in args)
        {
            if (pending is null)
            {
                if (!a.StartsWith("--", StringComparison.Ordinal))
                    throw new UsageException($"'{a}' is not an option (options start with --).");
                if (FlagNames.Contains(a))
                    o._flags.Add(a);
                else
                    pending = a;
                continue;
            }
            if (!o._values.TryGetValue(pending, out var list))
                o._values[pending] = list = [];
            list.Add(a);
            pending = null;
        }
        if (pending is not null)
            throw new UsageException($"option {pending} needs a value.");
        return o;
    }

    public string? Get(string name) => _values.TryGetValue(name, out var v) ? v[^1] : null;

    public bool Flag(string name) => _flags.Contains(name);

    public string Require(string name) => Get(name) ?? throw new UsageException($"missing {name}.");

    public IReadOnlyList<string> All(string name) =>
        _values.TryGetValue(name, out var v) ? v : throw new UsageException($"missing {name}.");

    public int? Int(string name) => Get(name) is not { } s
        ? null
        : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0
            ? n
            : throw new UsageException($"{name} expects a whole number ≥ 0, got '{s}'.");

    /// <summary>--hz, a frequency in Hz greater than 0, else null.</summary>
    public double? Hz() => Get("--hz") is not { } s
        ? null
        : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double f) && f > 0
            ? f
            : throw new UsageException($"--hz expects a frequency in Hz greater than 0 (0.5, 2, 1000…), got '{s}'.");

    /// <summary>--timeout, else null: the link's own wait (3 s over USB, 15 s over Wi-Fi; BoardSession).</summary>
    public TimeSpan? Timeout => Int("--timeout") is { } s ? TimeSpan.FromSeconds(s) : null;

    /// <summary>The wait for commands that always go over USB (wifi …).</summary>
    public TimeSpan UsbTimeout => Timeout ?? BoardSession.UsbTimeout;

    /// <summary>--board, else --port: where the board is.</summary>
    public BoardAddress Address()
    {
        if (Get("--board") is { } board)
        {
            if (Get("--port") is not null)
                throw new UsageException("give --board or --port, not both.");
            try
            {
                return BoardAddress.Parse(board);
            }
            catch (FormatException ex)
            {
                throw new UsageException(ex.Message);
            }
        }
        return Get("--port") is { } port ? BoardAddress.Serial(port) : throw new UsageException("missing --port (USB) or --board (USB or Wi-Fi).");
    }

    /// <summary>Opens the board of --board/--port for a run: negotiated USB, or Wi-Fi with this PC's key.</summary>
    public Task<ConnectedBoard> ConnectAsync(CancellationToken ct, Action<BoardLog>? onLog = null) =>
        BoardConnector.ConnectAsync(Address(), Connect(onLog), ct);

    /// <summary>How to open the board of --board/--port: --timeout, --baud, --key-stdin and this PC's keys.</summary>
    public ConnectOptions Connect(Action<BoardLog>? onLog = null) => new()
    {
        Timeout = Timeout,
        ForcedBaud = Int("--baud"),
        Key = Flag("--key-stdin") ? WifiCommands.ReadKeyFromStdin() : null,
        Secrets = SecretStores.ForThisSystem(),
        OnLog = onLog,
    };

    /// <summary>--boards, else the repo's boards/ next to the tool or above the working directory.</summary>
    public string BoardsDir => Get("--boards") ?? FindBoards();

    private static string FindBoards()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "boards");
                if (File.Exists(Path.Combine(candidate, "schema.json")))
                    return candidate;
            }
        }
        throw new DirectoryNotFoundException(
            "board catalog not found: no boards/schema.json next to kmila-board or above the working directory; pass --boards DIR.");
    }
}
