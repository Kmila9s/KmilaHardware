using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;
using Xunit.Abstractions;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The own-network test: it moves a Wi-Fi interface of this PC to the board's network and back, so it runs only where
/// that is allowed: Linux with NetworkManager and sudo without a password (the homelab, whose SSH goes over another
/// interface), KMILA_HW_AP_IFACE naming the interface, plus what <see cref="WifiBench"/> needs with USB.
/// </summary>
public sealed class Esp32OwnNetworkFactAttribute : FactAttribute
{
    public const string InterfaceVariable = "KMILA_HW_AP_IFACE";

    public Esp32OwnNetworkFactAttribute()
    {
        if (WifiBench.Missing(usb: true) is { } missing)
            Skip = missing;
        else if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(InterfaceVariable)))
            Skip = $"moves a Wi-Fi interface to the board's own network and back: Linux with NetworkManager and passwordless sudo, " +
                   $"and {InterfaceVariable} naming an interface whose loss does not cut this machine off (not the one SSH uses).";
    }
}

/// <summary>
/// D-HW18 on the real board (plan E3.4, test 8): the board makes its own network Kmila-&lt;id&gt; with a password of the
/// test's own, this PC joins it, a run counts over it, and in the end both go back to the network they were on (the board
/// with the network it keeps: its password is never asked again).
/// </summary>
[Trait("Category", "HardwareAp")]
[Collection(Esp32Board.Collection)]
public class Esp32OwnNetworkHardwareTests(ITestOutputHelper output)
{
    private const string Profile = "kmila-hil-ap";
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    [Esp32OwnNetworkFact]
    public async Task The_boards_own_network_carries_a_run_and_both_go_back_to_their_network()
    {
        string iface = Environment.GetEnvironmentVariable(Esp32OwnNetworkFactAttribute.InterfaceVariable)!;
        await using var bench = await WifiBench.OpenAsync();
        string previous = await ActiveProfileAsync(iface);
        string password = RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", 20);
        string secrets = Path.Combine(Path.GetTempPath(), $"kmila-hil-ap-{Guid.NewGuid():N}");
        var cleanup = new List<string>();
        try
        {
            WifiStatusReport own;
            await using (var usb = await WifiBench.UsbAsync(bench.UsbPort!, requireSession: true))
            {
                await usb.Session.ConfigureWifiAsync(new WifiSettings(WifiMode.AccessPoint, WifiChanges.OwnNetworkPassword, ownNetworkPassword: password), WifiBench.Step);
                own = await StatusUntilAsync(usb, s => s.State == WifiState.AccessPoint, TimeSpan.FromSeconds(15), "its own network");
            }
            output.WriteLine($"own network «{own.Ssid}» on channel {own.Channel}, board at {own.Address}");

            // The password reaches nmcli in a file only this user reads, never as an argument (visible to every process).
            File.WriteAllText(secrets, $"802-11-wireless-security.psk:{password}\n");
            File.SetUnixFileMode(secrets, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await WaitVisibleAsync(iface, own.Ssid);
            await NmcliAsync("connection", "add", "type", "wifi", "ifname", iface, "con-name", Profile, "ssid", own.Ssid,
                "wifi-sec.key-mgmt", "wpa-psk", "wifi-sec.psk-flags", "2", "connection.autoconnect", "no",
                "ipv4.never-default", "yes", "ipv6.method", "disabled");
            await NmcliAsync("connection", "up", Profile, "passwd-file", secrets);

            await using var board = await BoardConnector.ConnectAsync(BoardAddress.Parse($"tcp:{own.Address}"),
                new ConnectOptions { Key = bench.Key, Timeout = WifiBench.Step }, CancellationToken.None);
            var rtts = new List<double>();
            for (int i = 0; i < 50; i++)
                rtts.Add((await board.Session.PingAsync(WifiBench.Step)).TotalMilliseconds);
            rtts.Sort();
            output.WriteLine($"PING over the own network: min {rtts[0]:0.0}, p50 {rtts[25]:0.0}, max {rtts[^1]:0.0} ms");

            var writes = new List<IReadOnlyList<(byte Pin, bool High)>>();
            var logs = new List<string>();
            var runner = new BridgeRunner(DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]),
                BoardCatalog.Load(Dir("boards")).Get("esp32-devkitc"), PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json")),
                new BridgeOptions { Clock = new MapClock { Port = "clk", Hz = 50 }, Wrote = w => { lock (writes) writes.Add(w); }, Log = l => { lock (logs) logs.Add(l); } });
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var summary = await runner.RunAsync(board.Session, cts.Token);
            var c = summary.Clock!;
            string context = $" Board log: {string.Join(" | ", logs.TakeLast(10))}.";
            Assert.True(c.Applied == c.Issued && c.Lost == 0 && c.Issued >= 50,
                $"4 s at 50 Hz over the own network: every issued cycle applied, none lost; issued {c.Issued}, applied {c.Applied}, lost {c.Lost}.{context}");
            CounterLeds.AssertConsecutive(CounterLeds.Values(writes), c.Applied, context);
        }
        finally
        {
            File.Delete(secrets);
            await TryAsync(cleanup, $"delete the profile {Profile}", () => NmcliAsync("connection", "delete", Profile));
            await TryAsync(cleanup, $"bring {iface} back to {previous}", () => NmcliAsync("connection", "up", previous));
            await TryAsync(cleanup, "send the board back to the network it keeps", async () =>
            {
                await using var usb = await WifiBench.UsbAsync(bench.UsbPort!, requireSession: true);
                await usb.Session.ConfigureWifiAsync(new WifiSettings(WifiMode.Station, WifiChanges.None), WifiBench.Step);
                await StatusUntilAsync(usb, s => s.State == WifiState.Connected, TimeSpan.FromSeconds(40), "its network");
            });
            await TryAsync(cleanup, "reach the board on its network again", bench.WaitOnlineAsync);
        }
        Assert.True(cleanup.Count == 0, "the test ran, but putting things back failed: " + string.Join(" | ", cleanup));
    }

    private static async Task TryAsync(List<string> failures, string what, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is BoardException or InvalidOperationException or IOException)
        {
            failures.Add($"{what}: {ex.Message}"); // reported at the end: one failed step must not skip the others
        }
    }

    private static async Task<WifiStatusReport> StatusUntilAsync(ConnectedBoard usb, Func<WifiStatusReport, bool> done, TimeSpan limit, string what)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var s = await usb.Session.WifiStatusAsync(WifiBench.Step);
            if (done(s))
                return s;
            if (waited.Elapsed > limit)
                throw new InvalidOperationException($"the board did not reach {what} in {limit.TotalSeconds:0} s: state {s.State}, reason {s.Reason} (ESP-IDF {s.IdfReason}).");
            await Task.Delay(500);
        }
    }

    // The NetworkManager profile active on iface now: where it goes back to.
    private static async Task<string> ActiveProfileAsync(string iface)
    {
        string list = await RunAsync("nmcli", "-t", "-f", "NAME,DEVICE", "connection", "show", "--active");
        return list.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith(":" + iface, StringComparison.Ordinal))
                   .Select(l => l[..^(iface.Length + 1)].Replace("\\:", ":", StringComparison.Ordinal)).FirstOrDefault()
               ?? throw new InvalidOperationException($"{iface} has no active NetworkManager profile to come back to: connect it to a network first.");
    }

    private static async Task WaitVisibleAsync(string iface, string ssid)
    {
        var waited = Stopwatch.StartNew();
        string seen = "";
        while (waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            seen = await RunAsync("sudo", "-n", "nmcli", "-t", "-f", "SSID", "device", "wifi", "list", "ifname", iface, "--rescan", "yes");
            if (seen.Split('\n').Any(l => l.Trim() == ssid))
                return;
            await Task.Delay(2000);
        }
        throw new InvalidOperationException($"{iface} does not see «{ssid}» after 30 s of scans; it sees: {string.Join(", ", seen.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct())}.");
    }

    private static Task NmcliAsync(params string[] args) => RunAsync("sudo", ["-n", "nmcli", .. args]);

    private static async Task<string> RunAsync(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        using var p = Process.Start(start) ?? throw new InvalidOperationException($"{file} did not start.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await p.WaitForExitAsync(cts.Token);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"{file} {string.Join(' ', args)} ended with {p.ExitCode}: {(await stderr).Trim()} {(await stdout).Trim()}");
        return await stdout;
    }
}
