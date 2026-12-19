using System.Diagnostics;
using System.Text;
using Kmila.Hardware.Discovery;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;
using Kmila.Hardware.Transport;

namespace Kmila.Hardware.Cli;

/// <summary>
/// kmila-board wifi … and find: the board's Wi-Fi settings and pairing over USB (revision 2), and the boards this PC
/// can reach. Passwords and keys never come as arguments nor go to the screen (docs/SEGURIDAD.md).
/// </summary>
internal static class WifiCommands
{
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(15);

    public static async Task<int> RunAsync(string? sub, Options o, CancellationToken ct) => sub switch
    {
        "scan" => await ScanAsync(o, ct),
        "status" => await StatusAsync(o, ct),
        "setup" => await SetupAsync(o, ct),
        "ap" => await AccessPointAsync(o, ct),
        "forget" => await ForgetAsync(o, ct),
        "pair" => await PairAsync(o, ct),
        "unpair" => await UnpairAsync(o, ct),
        null => throw new UsageException("wifi needs a subcommand: scan, setup, ap, status, forget, pair or unpair."),
        _ => throw new UsageException($"unknown wifi subcommand '{sub}' (scan, setup, ap, status, forget, pair, unpair)."),
    };

    // The Wi-Fi orders travel only over USB, at the first baud rate: short and rare, nothing to negotiate. The board
    // must have Wi-Fi (firmware 0.3.0 and later).
    private static async Task<ConnectedBoard> UsbAsync(Options o, CancellationToken ct)
    {
        if (o.Get("--board") is not null)
            throw new UsageException("Wi-Fi settings and pairing travel only over USB: use --port, not --board.");
        var board = await BoardConnector.ConnectAsync(BoardAddress.Serial(o.Require("--port")),
            new ConnectOptions { Timeout = o.Timeout, ForcedBaud = o.Int("--baud"), Negotiate = false, RequireSession = false }, ct);
        if (board.Hello.Capabilities.Has(BoardFeatures.Wifi))
            return board;
        await board.DisposeAsync();
        throw new BoardException($"{board.Link.Where}: the board's firmware {board.Hello.Firmware} has no Wi-Fi (0.3.0 and later do). " +
                                 "Flash this KmilaHardware version's firmware (firmware/, `pio run -e esp32dev_debug -t upload`).");
    }

    private static async Task<int> ScanAsync(Options o, CancellationToken ct)
    {
        await using var board = await UsbAsync(o, ct);
        Console.WriteLine("buscando redes (unos segundos)…");
        var scan = await board.Session.ScanWifiAsync(ScanTimeout, ct);
        if (scan.Networks.Count == 0)
            Console.WriteLine("la placa no ve ninguna red. La ESP32 solo usa 2.4 GHz: una red de solo 5 GHz no aparece.");
        foreach (var n in scan.Networks)
            Console.WriteLine($"  canal {n.Channel,3}  {n.Rssi,4} dBm  {Security(n.Security),-10}  {(n.Ssid.Length == 0 ? "(oculta)" : n.Ssid)}");
        if (scan.Seen > scan.Networks.Count)
            Console.WriteLine($"la placa vio {scan.Seen} redes; aquí van las {scan.Networks.Count} más fuertes.");
        Console.WriteLine("Solo 2.4 GHz: si tu red no está, revisa que el router tenga esa banda encendida.");
        return 0;
    }

    private static async Task<int> StatusAsync(Options o, CancellationToken ct)
    {
        await using var board = await UsbAsync(o, ct);
        PrintStatus(await board.Session.WifiStatusAsync(o.UsbTimeout, ct));
        return 0;
    }

    private static async Task<int> SetupAsync(Options o, CancellationToken ct)
    {
        string? ssid = o.Get("--ssid");
        var mode = o.Flag("--auto") ? WifiMode.Auto : WifiMode.Station;
        // Without --ssid: back to the network the board keeps (after wifi ap, say), its password not asked again.
        var changes = ssid is null ? WifiChanges.None : WifiChanges.Network;
        if (ssid is null && (o.Flag("--open") || o.Flag("--password-stdin")))
            throw new UsageException("--open and --password-stdin set a new network: give it with --ssid.");
        string? name = o.Get("--name");
        if (name is not null)
            changes |= WifiChanges.Name;
        // Secrets are asked before opening the board: the board ends a session after 3 s without frames, and typing
        // a password takes longer than that.
        string password = ssid is null || o.Flag("--open") ? "" : o.Flag("--password-stdin") ? ReadLineFromStdin("--password-stdin") : AskHidden($"Contraseña de «{ssid}»: ");
        string own = "";
        if (mode == WifiMode.Auto && !o.Flag("--password-stdin"))
        {
            own = AskHidden("Contraseña de la red propia de la placa, por si la red no responde (Enter: la que ya tiene): ");
            if (own.Length > 0)
                changes |= WifiChanges.OwnNetworkPassword;
        }
        var settings = new WifiSettings(mode, changes, ssid ?? "", password, own, name ?? "");
        Refuse(settings);
        await using var board = await UsbAsync(o, ct);
        if (ssid is null && (await board.Session.WifiStatusAsync(o.UsbTimeout, ct)) is var before && before.State != WifiState.AccessPoint && before.Ssid.Length == 0)
            throw new UsageException($"{board.Link.Where}: the board keeps no network to go back to: give one with --ssid.");
        await board.Session.ConfigureWifiAsync(settings, o.UsbTimeout, ct);
        Console.WriteLine(ssid is null ? "la placa vuelve a su red guardada; uniéndose…" : $"la placa guardó la red «{ssid}»; uniéndose…");
        return await FollowAsync(board, ct, until: s => s.State == WifiState.Connected || (mode == WifiMode.Auto && s.State == WifiState.AccessPoint));
    }

    private static async Task<int> AccessPointAsync(Options o, CancellationToken ct)
    {
        string? name = o.Get("--name");
        // Asked before opening the board (see SetupAsync).
        string own = o.Flag("--password-stdin") ? ReadLineFromStdin("--password-stdin") : AskHidden("Contraseña de la red propia (8 a 63 caracteres): ");
        var settings = new WifiSettings(WifiMode.AccessPoint, WifiChanges.OwnNetworkPassword | (name is null ? 0 : WifiChanges.Name), "", "", own, name ?? "");
        Refuse(settings);
        await using var board = await UsbAsync(o, ct);
        if (!board.Hello.Capabilities.Has(BoardFeatures.AccessPoint))
            throw new BoardException($"{board.Link.Where}: this board's firmware cannot create its own network.");
        await board.Session.ConfigureWifiAsync(settings, o.UsbTimeout, ct);
        return await FollowAsync(board, ct, until: s => s.State == WifiState.AccessPoint);
    }

    private static async Task<int> ForgetAsync(Options o, CancellationToken ct)
    {
        await using var board = await UsbAsync(o, ct);
        await board.Session.ForgetWifiAsync(o.UsbTimeout, ct);
        Console.WriteLine("la placa olvidó su red y sus contraseñas; las PCs emparejadas siguen (wifi unpair --all las borra).");
        return 0;
    }

    private static async Task<int> PairAsync(Options o, CancellationToken ct)
    {
        string pc = o.Get("--name") ?? ThisPcName();
        if (!Messages.PairedNameIsValid(pc))
            throw new UsageException($"--name {pc}: a PC's name has 1–{Messages.MaxPairedName} letters, digits, '.', '_' or '-'.");
        if (o.Get("--via") is { } via)
            return await PairViaAsync(via, o.Require("--port"), pc, ct);
        bool fromStdin = o.Flag("--key-stdin");
        var key = fromStdin ? ReadKeyFromStdin() : LinkAuth.NewKey();
        var store = fromStdin ? null : SecretStores.ForThisSystem();
        await using var board = await UsbAsync(o, ct);
        await board.Session.PairAsync(pc, key, o.UsbTimeout, ct);
        var status = await board.Session.WifiStatusAsync(o.UsbTimeout, ct);
        if (store is null)
        {
            Console.WriteLine($"emparejada: la PC «{pc}» con la placa {status.HostName} (la clave la guarda quien la envió).");
            Console.WriteLine($"{ViaBoardLine}{status.HostName}");
            return 0;
        }
        store.Write(BoardNames.Bare(status.HostName), key);
        Console.WriteLine($"emparejada: esta PC «{pc}» con la placa {status.HostName}; la clave quedó en {store.Name}.");
        Console.WriteLine($"Por Wi-Fi: kmila-board run … --board {status.HostName}");
        return 0;
    }

    // What `pair --key-stdin` prints for `pair --via` to learn the board's name.
    private const string ViaBoardLine = "board=";

    // Pairs this PC with a board plugged into another computer: the key is made here and kept here; it travels on the
    // stdin of the remote kmila-board (never as an argument), which hands it to the board over USB.
    private static async Task<int> PairViaAsync(string via, string port, string pc, CancellationToken ct)
    {
        var store = SecretStores.ForThisSystem();
        var key = LinkAuth.NewKey();
        string command = $"{via} wifi pair --port {Quote(port)} --name {Quote(pc)} --key-stdin";
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        Process? started;
        try
        {
            started = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new BoardException($"--via needs /bin/sh to run «{via} …», and it could not start ({ex.Message}). On this system, pair " +
                                     "on the computer that has the board and pass the key with --key-stdin.", ex);
        }
        using var process = started ?? throw new BoardException($"--via: /bin/sh did not start «{command}».");
        await process.StandardInput.WriteLineAsync(SecretStores.Encode(key).AsMemory(), ct);
        process.StandardInput.Close();
        string output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        string? board = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(ViaBoardLine, StringComparison.Ordinal))?[ViaBoardLine.Length..];
        if (process.ExitCode != 0 || board is null)
            throw new BoardException($"--via: «{command}» ended with code {process.ExitCode} without pairing (its messages are above). " +
                                     "Check that it runs there by itself, e.g. with wifi status instead of wifi pair.");
        store.Write(BoardNames.Bare(board), key);
        Console.WriteLine($"emparejada: esta PC «{pc}» con la placa {board} (conectada a otra computadora); la clave quedó en {store.Name}.");
        Console.WriteLine($"Por Wi-Fi: kmila-board run … --board {board}");
        return 0;
    }

    private static async Task<int> UnpairAsync(Options o, CancellationToken ct)
    {
        bool all = o.Flag("--all");
        string? pc = o.Get("--name");
        if (all == (pc is not null))
            throw new UsageException("wifi unpair takes --name PC (one PC) or --all (every PC).");
        await using var board = await UsbAsync(o, ct);
        var status = await board.Session.WifiStatusAsync(o.UsbTimeout, ct);
        if (pc is not null && !status.PairedPcs.Contains(pc))
            throw new BoardException($"{board.Link.Where}: the board has no PC named «{pc}»; it has: " +
                                     (status.PairedPcs.Count == 0 ? "none" : string.Join(", ", status.PairedPcs)) + ".");
        await board.Session.UnpairAsync(pc, o.UsbTimeout, ct);
        Console.WriteLine(all ? $"la placa {status.HostName} olvidó todas sus PCs." : $"la placa {status.HostName} olvidó la PC «{pc}».");
        if (all || pc == ThisPcName())
        {
            var store = SecretStores.ForThisSystem();
            if (store.Delete(BoardNames.Bare(status.HostName)))
                Console.WriteLine($"y esta PC borró su clave de {status.HostName} de {store.Name}.");
        }
        return 0;
    }

    public static async Task<int> FindAsync(Options o, CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(o.Int("--seconds") ?? 2);
        var result = await MdnsBrowser.BrowseAsync(wait, ct);
        ISecretStore store = SecretStores.ForThisSystem();
        string? storeProblem = null;
        Console.WriteLine(result.Boards.Count == 0 ? "Wi-Fi: ninguna placa respondió." : "Wi-Fi:");
        foreach (var b in result.Boards)
        {
            string paired;
            try
            {
                paired = store.Read(b.BoardName) is null ? "sin emparejar aquí" : "emparejada aquí";
            }
            catch (SecretStoreException ex)
            {
                storeProblem = ex.Message;
                paired = "¿emparejada? (ver abajo)";
            }
            Console.WriteLine($"  {b.BoardName,-18} {b.Address}:{b.Port,-6} {b.Model ?? "?",-14} fw {b.Firmware ?? "?"} {b.Variant ?? ""}  " +
                              $"{(b.Busy ? "ocupada" : "libre")}  {paired}");
        }
        if (result.Boards.Count == 0)
        {
            foreach (var p in result.Problems)
                Console.WriteLine($"aviso: {p}");
            Console.WriteLine("Una placa por Wi-Fi debe estar en la misma red que esta PC (kmila-board wifi status --port … lo dice).");
        }
        if (storeProblem is not null)
            Console.WriteLine($"aviso: {storeProblem}");
        var ports = SerialLink.Ports();
        Console.WriteLine(ports.Count == 0 ? "USB: ningún puerto serie." : "USB: " + string.Join(", ", ports));
        return 0;
    }

    private static async Task<int> FollowAsync(ConnectedBoard board, CancellationToken ct, Func<WifiStatusReport, bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        WifiStatusReport status;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            status = await board.Session.WifiStatusAsync(TimeSpan.FromSeconds(3), ct);
            // A rejected password or a network the board cannot see will not fix itself by waiting: say it now.
            bool hopeless = status.State == WifiState.Retrying && status.Reason is WifiReason.PasswordRejected or WifiReason.NetworkNotFound;
            if (until(status) || hopeless || DateTime.UtcNow > deadline)
                break;
        }
        PrintStatus(status);
        return until(status) ? 0 : 1;
    }

    private static void PrintStatus(WifiStatusReport s)
    {
        string mode = s.Mode switch
        {
            WifiMode.Station => "estación",
            WifiMode.AccessPoint => "red propia",
            WifiMode.Auto => "auto (la red, o la propia si no responde)",
            _ => "apagado",
        };
        string state = s.State switch
        {
            WifiState.Connected => $"conectada a «{s.Ssid}», IP {s.Address}, señal {s.Rssi} dBm, canal {s.Channel}",
            WifiState.AccessPoint => $"red propia «{s.Ssid}» en el canal {s.Channel}: la placa en {s.Address}, {s.Clients} equipo(s) unidos",
            WifiState.Connecting => $"uniéndose a «{s.Ssid}»",
            WifiState.Retrying => $"sin red: {Reason(s.Reason, s.IdfReason)}; reintenta sola",
            _ => "Wi-Fi apagado",
        };
        Console.WriteLine($"modo: {mode}");
        Console.WriteLine($"estado: {state}");
        if (s.State is WifiState.Connected or WifiState.AccessPoint)
            Console.WriteLine($"nombre: {s.HostName}.local, puerto {s.Port} (kmila-board run … --board {s.HostName})");
        Console.WriteLine($"PCs emparejadas: {(s.PairedPcs.Count == 0 ? "ninguna (kmila-board wifi pair --port …)" : string.Join(", ", s.PairedPcs))}");
    }

    private static string Reason(WifiReason reason, byte idf) => reason switch
    {
        WifiReason.NetworkNotFound => "no ve la red. La ESP32 solo usa 2.4 GHz: ¿la red es de 5 GHz o está lejos? (kmila-board wifi scan)",
        WifiReason.PasswordRejected => "la red rechazó la contraseña: vuelve a correr wifi setup",
        WifiReason.AssociationFailed => "la red no la aceptó (¿filtro de MAC o red llena?)",
        WifiReason.NoAddress => "se unió pero nadie le dio dirección (DHCP)",
        WifiReason.ConnectionLost => "perdió la red",
        WifiReason.Other => $"ESP-IDF dio el motivo {idf}",
        _ => "sin motivo registrado",
    };

    private static string Security(WifiSecurity s) => s switch
    {
        WifiSecurity.Open => "abierta",
        WifiSecurity.Wep => "WEP",
        WifiSecurity.Wpa => "WPA",
        WifiSecurity.Wpa2 => "WPA2",
        WifiSecurity.WpaWpa2 => "WPA/WPA2",
        WifiSecurity.Wpa2Enterprise => "WPA2-Ent",
        WifiSecurity.Wpa3 => "WPA3",
        WifiSecurity.Wpa2Wpa3 => "WPA2/WPA3",
        _ => "otra",
    };

    // The host's rules for WIFI_CONFIG (the firmware's): said here, before anything is sent.
    private static void Refuse(WifiSettings settings)
    {
        var problems = settings.Problems();
        if (problems.Count > 0)
            throw new UsageException("the board would refuse these Wi-Fi settings: " + string.Join("; ", problems) + ".");
    }

    /// <summary>A secret typed without showing it. Needs a terminal (over SSH: ssh -t).</summary>
    private static string AskHidden(string prompt)
    {
        if (Console.IsInputRedirected)
            throw new UsageException("there is no terminal to ask for the password without showing it (over SSH use ssh -t), " +
                                     "or give it on standard input with --password-stdin.");
        Console.Error.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter)
                break;
            if (k.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                    text.Length--;
                continue;
            }
            if (!char.IsControl(k.KeyChar))
                text.Append(k.KeyChar);
        }
        Console.Error.WriteLine();
        return text.ToString();
    }

    private static string ReadLineFromStdin(string option) =>
        Console.In.ReadLine() ?? throw new UsageException($"{option}: standard input ended before a line came.");

    /// <summary>A pairing key from standard input: 64 hexadecimal digits (never echoed).</summary>
    public static byte[] ReadKeyFromStdin()
    {
        string line = ReadLineFromStdin("--key-stdin").Trim();
        return SecretStores.TryParseKey(line) ?? throw new UsageException($"--key-stdin: standard input must bring {2 * Messages.PairingKeyBytes} " +
                                                                          $"hexadecimal digits (a {Messages.PairingKeyBytes}-byte key); it brought {line.Length} characters.");
    }

    /// <summary>This PC's name for the board: the machine's, in the characters a paired name allows.</summary>
    private static string ThisPcName()
    {
        var name = new string([.. Environment.MachineName.ToLowerInvariant().Split('.')[0].Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
        return name.Length == 0 ? "pc" : name[..Math.Min(name.Length, Messages.MaxPairedName)];
    }

    private static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
