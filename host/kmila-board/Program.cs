using System.Globalization;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Transport;

namespace Kmila.Hardware.Cli;

/// <summary>kmila-board: Kmila's boards from the terminal (M-Puente, HW0 bench, board catalog).</summary>
public static class Program
{
    private const string Usage = """
        kmila-board — Kmila en el mundo físico (KmilaHardware)

          kmila-board boards [--boards DIR]                     placas del catálogo
          kmila-board ports                                     puertos serie de esta máquina
          kmila-board hello --port P [--baud N]                 saludo: firmware, variante y placa
          kmila-board run --design F [--design F2 …] [--entity E] --map M --port P
                          [--boards DIR] [--tick-ms N] [--seconds S] [--baud N]
                                                                el diseño en Kmila, la placa como manos y ojos
          kmila-board bench --design F [--entity E] [--seconds S]
                                                                ciclos reales por segundo del motor (HW0)

        --tick-ms: retardo por tick del motor (0 = tan rápido como pueda; sin la opción: velocidad normal del modo
        visual, reloj automático de ~4 Hz). Ctrl+C detiene la corrida y devuelve los pines a entradas.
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
            var options = Options.Parse(args.Skip(1));
            return args[0] switch
            {
                "boards" => Boards(options),
                "ports" => Ports(),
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
        catch (Exception ex) when (ex is BoardException or BridgeException or DesignLoadException
                                       or InvalidDataException or KeyNotFoundException or DirectoryNotFoundException)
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

    private static int Boards(Options o)
    {
        var catalog = BoardCatalog.Load(o.BoardsDir);
        foreach (var b in catalog.All.OrderBy(b => b.Id, StringComparer.Ordinal))
        {
            int usable = b.Pins.Count(p => p.Reserved is null);
            Console.WriteLine($"{b.Id,-16} {b.Name,-34} {b.Mcu,-12} {b.Voltage.ToString("0.0", CultureInfo.InvariantCulture)} V  " +
                              $"{usable,2} pines  {(b.Verified ? "verificada" : "sin verificar")}");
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
        await using var session = new BoardSession(SerialLink.Open(o.Require("--port"), o.Baud), o.Require("--port"));
        var hello = await session.HelloAsync(o.Timeout, ct);
        var rtt = await session.PingAsync(o.Timeout, ct);
        Console.WriteLine($"placa {hello.BoardId}, firmware {hello.Firmware} ({hello.Variant.ToString().ToLowerInvariant()}), " +
                          $"protocolo v{hello.ProtocolVersion}, ida y vuelta {rtt.TotalMilliseconds:0.0} ms");
        return 0;
    }

    private static async Task<int> RunAsync(Options o, CancellationToken ct)
    {
        var design = DesignLoader.Load(o.All("--design"), o.Get("--entity"));
        var map = PinMap.Load(o.Require("--map"));
        var board = BoardCatalog.Load(o.BoardsDir).Get(map.Board);
        var runner = new BridgeRunner(design, board, map, new BridgeOptions
        {
            TickDelayMs = o.Int("--tick-ms"),
            Timeout = o.Timeout,
            Log = Console.WriteLine,
        });
        string port = o.Require("--port");
        await using var session = new BoardSession(SerialLink.Open(port, o.Baud), port);
        Console.WriteLine($"diseño {design.Top} ({design.Path}) en {board.Name}, puerto {port}. Ctrl+C para detener.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (o.Int("--seconds") is { } s)
            limit.CancelAfter(TimeSpan.FromSeconds(s));
        var summary = await runner.RunAsync(session, limit.Token);
        Console.WriteLine($"fin: {summary.Ending}. {summary.Elapsed.TotalSeconds:0.0} s, {summary.Ticks} ticks, " +
                          $"{summary.WritesSent} escrituras a la placa, {summary.InputEdges} flancos de entrada.");
        return 0;
    }

    private static async Task<int> BenchAsync(Options o, CancellationToken ct)
    {
        var design = DesignLoader.Load(o.All("--design"), o.Get("--entity"));
        var r = await EngineBench.RunAsync(design, TimeSpan.FromSeconds(o.Int("--seconds") ?? 5), ct);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{Path.GetFileName(r.Design)}\t{design.Top}\treloj={r.ClockPort ?? "-"}\t{r.Elapsed.TotalSeconds:0.00} s\t" +
            $"{r.Ticks} ticks\t{r.TicksPerSecond:0} ticks/s\t{r.RisingEdges} flancos\t{r.ClockHz:0.0} Hz"));
        return 0;
    }
}

/// <summary>A command line that does not make sense; printed with the usage.</summary>
public sealed class UsageException(string message) : Exception(message);

/// <summary>The <c>--name value</c> options of a command.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);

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

    public string Require(string name) => Get(name) ?? throw new UsageException($"missing {name}.");

    public IReadOnlyList<string> All(string name) =>
        _values.TryGetValue(name, out var v) ? v : throw new UsageException($"missing {name}.");

    public int? Int(string name) => Get(name) is not { } s
        ? null
        : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0
            ? n
            : throw new UsageException($"{name} expects a whole number ≥ 0, got '{s}'.");

    public int Baud => Int("--baud") ?? SerialLink.DefaultBaud;

    public TimeSpan Timeout => TimeSpan.FromSeconds(Int("--timeout") ?? 3);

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
