using System.Globalization;
using System.Net;
using Kmila.Hardware.Protocol;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Revision 2 of the protocol (Wi-Fi, pairing, signed sessions, negotiated baud) against conformance/frames.txt and
/// conformance/auth.txt: each message the host builds is byte for byte the reference, each one the board sends reads
/// back as the reference says, and the HMAC arithmetic gives the tags Python's hmac gave.
/// </summary>
public class ProtocolRevision2Tests
{
    private static ProtocolTests.Vector V(string name) =>
        ProtocolTests.Reference.SingleOrDefault(v => v.Name == name)
        ?? throw new InvalidOperationException($"conformance/frames.txt has no vector «{name}» (gen_frames.py).");

    private static Frame Decode(string name)
    {
        var v = V(name);
        Assert.True(Frame.TryDecode(v.Wire.AsSpan(0, v.Wire.Length - 1), out var frame, out var error),
            $"{name}: the reference frame does not decode: {error}");
        return frame!;
    }

    private static void SameAs(string vector, Frame built)
    {
        var v = V(vector);
        Assert.True(built.Payload().AsSpan().SequenceEqual(v.Payload),
            $"{vector}: the host builds {Convert.ToHexStringLower(built.Payload())}; the reference is {Convert.ToHexStringLower(v.Payload)}.");
    }

    /// <summary>One line of conformance/auth.txt, split in fields.</summary>
    private static string[] Auth(string kind, string name)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "conformance", "auth.txt");
        return File.ReadLines(path)
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split('|', StringSplitOptions.TrimEntries))
            .SingleOrDefault(c => c[0] == kind && c[1] == name)
            ?? throw new InvalidOperationException($"conformance/auth.txt has no {kind} «{name}» (gen_frames.py).");
    }

    private static byte[] Hex(string s) => Convert.FromHexString(s);

    private static readonly string[] Handshake = Auth("handshake", "session_a");
    private static byte[] Key => Hex(Handshake[2]);
    private static byte[] BoardNonce => Hex(Handshake[3]);
    private static byte[] HostNonce => Hex(Handshake[4]);

    [Fact]
    public void Handshake_tags_and_session_key_match_the_reference()
    {
        var host = LinkAuth.HostTag(Key, BoardNonce, HostNonce);
        var board = LinkAuth.BoardTag(Key, BoardNonce, HostNonce);
        var session = LinkAuth.SessionKey(Key, BoardNonce, HostNonce);
        Assert.True(Convert.ToHexStringLower(host) == Handshake[5], $"host tag {Convert.ToHexStringLower(host)}; reference {Handshake[5]}.");
        Assert.True(Convert.ToHexStringLower(board) == Handshake[6], $"board tag {Convert.ToHexStringLower(board)}; reference {Handshake[6]}.");
        Assert.True(Convert.ToHexStringLower(session) == Handshake[7], $"session key {Convert.ToHexStringLower(session)}; reference {Handshake[7]}.");
    }

    [Theory]
    [InlineData("host_ping_n0")]
    [InlineData("host_write_n1")]
    [InlineData("board_pong_n0")]
    [InlineData("board_clock_n7")]
    [InlineData("host_ping_n4294967295")]
    public void Frame_tags_match_the_reference(string name)
    {
        var c = Auth("tag", name);
        byte direction = (byte)c[3][0];
        uint n = uint.Parse(c[4], CultureInfo.InvariantCulture);
        var raw = Hex(c[5]);
        var tag = LinkAuth.FrameTag(Hex(c[2]), direction, n, raw);
        Assert.True(Convert.ToHexStringLower(tag) == c[6], $"{name}: tag {Convert.ToHexStringLower(tag)}; reference {c[6]}.");
        var wire = Frame.Wire([.. raw, .. tag]);
        Assert.True(Convert.ToHexStringLower(wire) == c[7], $"{name}: wire {Convert.ToHexStringLower(wire)}; reference {c[7]}.");
    }

    [Fact]
    public void A_signed_host_sends_the_reference_frames_in_order()
    {
        var host = SignedFrames.ForHost(LinkAuth.SessionKey(Key, BoardNonce, HostNonce));
        var ping = host.Encode(Messages.Ping(0x01));
        var write = host.Encode(Messages.Write(0x02, [(2, true), (4, false)]));
        Assert.True(Convert.ToHexStringLower(ping) == Auth("tag", "host_ping_n0")[7],
            $"first signed frame {Convert.ToHexStringLower(ping)}; reference {Auth("tag", "host_ping_n0")[7]}.");
        Assert.True(Convert.ToHexStringLower(write) == Auth("tag", "host_write_n1")[7],
            $"second signed frame {Convert.ToHexStringLower(write)}; reference {Auth("tag", "host_write_n1")[7]}.");
    }

    [Fact]
    public void A_signed_host_reads_the_board_frame_and_refuses_it_altered_or_repeated()
    {
        var wire = Hex(Auth("tag", "board_pong_n0")[7]);
        var block = wire.AsSpan(0, wire.Length - 1).ToArray();
        var host = SignedFrames.ForHost(LinkAuth.SessionKey(Key, BoardNonce, HostNonce));
        Assert.True(host.TryDecode(block, out var frame, out var error) && frame!.Type == MessageType.Pong,
            $"the board's first signed frame must read as PONG; got {frame?.Type.ToString() ?? "nothing"} ({error}).");

        Assert.False(host.TryDecode(block, out _, out var repeated), "the same frame again (a replay) must be refused.");
        Assert.True(repeated!.Contains("altered, injected or repeated", StringComparison.Ordinal),
            $"a replay must say why it was refused: {repeated}");

        var fresh = SignedFrames.ForHost(LinkAuth.SessionKey(Key, BoardNonce, HostNonce));
        var raw = Hex(Auth("tag", "board_pong_n0")[5]);
        raw[1] ^= 0x01; // seq 1 → 0: the CRC and the tag still are the original frame's
        var altered = Cobs.Encode([.. raw, .. Hex(Auth("tag", "board_pong_n0")[6])]);
        Assert.False(fresh.TryDecode(altered, out _, out var tampered), "a frame with an altered seq must be refused.");
        Assert.True(tampered!.Contains("frame #0", StringComparison.Ordinal),
            $"the refusal must say which frame of the session: {tampered}");
    }

    [Fact]
    public void The_reader_switches_to_signed_frames_between_two_frames_of_the_same_bytes()
    {
        var sessionKey = LinkAuth.SessionKey(Key, BoardNonce, HostNonce);
        var authOk = Decode("auth_ok").Encode();
        var pong = Hex(Auth("tag", "board_pong_n0")[7]);
        var reader = new FrameReader();
        var seen = new List<MessageType>();
        var dropped = new List<string>();
        reader.Feed([.. authOk, .. pong], f =>
        {
            seen.Add(f.Type);
            if (f.Type == MessageType.AuthOk)
                reader.Guard = SignedFrames.ForHost(sessionKey);
        }, dropped.Add);
        Assert.True(seen.SequenceEqual([MessageType.AuthOk, MessageType.Pong]) && dropped.Count == 0,
            $"AUTH_OK then a signed PONG in one read must give both; got [{string.Join(", ", seen)}], dropped [{string.Join("; ", dropped)}].");
    }

    [Fact]
    public void Hello_over_usb_reads_capabilities_baud_and_a_free_link()
    {
        var hello = Messages.ParseHelloReply(Decode("hello_reply_rev2_usb"));
        Assert.True(hello.Capabilities.Has(BoardFeatures.Wifi | BoardFeatures.AccessPoint | BoardFeatures.BaudSwitch),
            $"a revision-2 hello must read Wi-Fi, own network and baud switch; got {hello.Capabilities.Features}.");
        Assert.True(hello is { MaxBaud: 921_600, LinkState: BoardLinkState.None, Nonce: null } && hello.Firmware == new Version(0, 3, 0),
            $"hello read as {hello} (max baud {hello.MaxBaud}, state {hello.LinkState}); expected firmware 0.3.0, 921600 baud, a free USB link and no challenge.");
    }

    [Fact]
    public void Hello_over_tcp_carries_the_challenge()
    {
        var hello = Messages.ParseHelloReply(Decode("hello_reply_rev2_tcp_with_nonce"));
        Assert.True(hello.LinkState == BoardLinkState.NeedsAuth && hello.Nonce is { } n && n.AsSpan().SequenceEqual(BoardNonce),
            $"a hello over TCP must ask for AUTH and carry the board's nonce {Convert.ToHexStringLower(BoardNonce)}; " +
            $"got {hello.LinkState} and {(hello.Nonce is null ? "no nonce" : Convert.ToHexStringLower(hello.Nonce))}.");
    }

    [Fact]
    public void Hello_says_which_link_has_the_board()
    {
        var hello = Messages.ParseHelloReply(Decode("hello_reply_rev2_busy_over_wifi"));
        Assert.True(hello.LinkState == (BoardLinkState.Busy | BoardLinkState.OwnerOverWifi),
            $"the hello must say the board is busy over Wi-Fi; got {hello.LinkState}.");
    }

    [Fact]
    public void Hello_that_asks_for_auth_without_a_challenge_is_refused_with_why()
    {
        var f = Decode("hello_reply_rev2_usb");
        var lying = f with { Body = [.. f.Body[..^1], (byte)BoardLinkState.NeedsAuth] };
        var ex = Assert.Throws<FormatException>(() => Messages.ParseHelloReply(lying));
        Assert.True(ex.Message.Contains("no challenge", StringComparison.Ordinal), $"the error must say the challenge is missing: {ex.Message}");
    }

    [Fact]
    public void Wifi_orders_are_byte_for_byte_the_reference()
    {
        SameAs("wifi_scan", Messages.WifiScan(0x14));
        SameAs("wifi_config_station", Messages.WifiConfig(0x15, new WifiSettings(WifiMode.Station, WifiChanges.Network, "aula-2.4", "contrasena-12")));
        SameAs("wifi_config_own_network_named", Messages.WifiConfig(0x16,
            new WifiSettings(WifiMode.AccessPoint, WifiChanges.OwnNetworkPassword | WifiChanges.Name, ownNetworkPassword: "clave-de-la-placa", name: "lab1")));
        SameAs("wifi_status", Messages.WifiStatus(0x17));
        SameAs("wifi_forget", Messages.WifiForget(0x18));
        SameAs("pair_mac", Messages.Pair(0x19, "mac", Key));
        SameAs("unpair_all", Messages.Unpair(0x1A, null));
        SameAs("auth", Messages.Auth(0x1B, HostNonce, LinkAuth.HostTag(Key, BoardNonce, HostNonce)));
        SameAs("set_baud_921600", Messages.SetBaud(0x1C, 921_600));
        SameAs("wifi_drop_3000ms", Messages.WifiDrop(0x1D, 3_000));
        SameAs("bye", Messages.Bye(0x25));
    }

    [Fact]
    public void Scan_reply_reads_every_network()
    {
        var scan = Messages.ParseWifiScanReply(Decode("wifi_scan_reply_two_networks"));
        Assert.True(scan.Seen == 5 && scan.Networks.SequenceEqual([
                new WifiNetwork("aula-2.4", -60, 6, WifiSecurity.Wpa2Wpa3), new WifiNetwork("lab", -75, 11, WifiSecurity.Wpa2)]),
            $"scan read as {scan.Seen} seen, [{string.Join(", ", scan.Networks)}]; expected 5 seen, aula-2.4 (-60 dBm, ch 6, WPA2/WPA3) and lab (-75 dBm, ch 11, WPA2).");
    }

    [Fact]
    public void Status_reply_reads_the_network_address_and_paired_pcs()
    {
        var s = Messages.ParseWifiStatusReply(Decode("wifi_status_reply_connected"));
        Assert.True(s is { Mode: WifiMode.Station, State: WifiState.Connected, Reason: WifiReason.None, Rssi: -60, Channel: 6, Port: 7269,
                Ssid: "aula-2.4", HostName: "kmila-a1b2c3" } && s.Address.Equals(IPAddress.Parse("192.168.0.57")) && s.PairedPcs.SequenceEqual(["mac", "homelab"]),
            $"status read as {s} (paired: {string.Join(", ", s.PairedPcs)}); expected station connected to aula-2.4 at 192.168.0.57:7269, kmila-a1b2c3, paired mac and homelab.");
    }

    [Fact]
    public void Status_reply_cut_short_names_the_field_it_was_reading()
    {
        var f = Decode("wifi_status_reply_connected");
        var ex = Assert.Throws<FormatException>(() => Messages.ParseWifiStatusReply(f with { Body = f.Body[..^3] }));
        Assert.True(ex.Message.Contains("paired PC 2", StringComparison.Ordinal), $"the error must name the field being read: {ex.Message}");
    }

    [Fact]
    public void Auth_ok_carries_the_board_tag()
    {
        var tag = Messages.ParseAuthOk(Decode("auth_ok"));
        Assert.True(LinkAuth.Same(tag, LinkAuth.BoardTag(Key, BoardNonce, HostNonce)),
            $"AUTH_OK carries {Convert.ToHexStringLower(tag)}; the board's tag for this key is {Convert.ToHexStringLower(LinkAuth.BoardTag(Key, BoardNonce, HostNonce))}.");
    }

    [Fact]
    public void Stats_of_revision_2_read_bad_tags_and_reconnections()
    {
        var stats = Messages.ParseStats(Decode("stats_rev2"));
        Assert.True(stats is { FramesOk: 10, FramesBadCrc: 0, Writes: 7, Edges: 3, FramesBadTag: 1, WifiReconnects: 2 },
            $"stats read as {stats}; expected 10 ok, 0 bad CRC, 7 writes, 3 edges, 1 bad tag, 2 reconnections.");
    }

    [Theory]
    [InlineData("ack_busy", AckStatus.Busy, "other link")]
    [InlineData("ack_auth_required", AckStatus.AuthRequired, "AUTH")]
    [InlineData("ack_auth_failed", AckStatus.AuthFailed, "pair it again over USB")]
    [InlineData("ack_usb_only", AckStatus.UsbOnly, "only travels over USB")]
    [InlineData("ack_wifi_bad_config", AckStatus.WifiBadConfig, "8–63")]
    [InlineData("ack_pairing_full", AckStatus.PairingFull, "unpair one")]
    public void New_statuses_read_and_say_what_to_do(string vector, AckStatus expected, string advice)
    {
        var (_, status) = Messages.ParseAck(Decode(vector));
        string text = Messages.Describe(status);
        Assert.True(status == expected && text.Contains(advice, StringComparison.Ordinal),
            $"{vector} read as {status} («{text}»); expected {expected}, described with «{advice}».");
    }

    [Fact]
    public void Wifi_settings_say_every_problem_and_never_show_a_password()
    {
        var bad = new WifiSettings(WifiMode.Station, WifiChanges.Network | WifiChanges.Name, new string('x', 33), "corta", name: "-Lab");
        var problems = bad.Problems();
        Assert.True(problems.Count == 3 && problems[0].Contains("33 bytes", StringComparison.Ordinal) && problems[1].Contains("5 characters", StringComparison.Ordinal)
                && problems[2].Contains("-Lab", StringComparison.Ordinal),
            $"expected three problems (name of 33 bytes, password of 5 characters, board name «-Lab»); got: {string.Join(" / ", problems)}");
        var ex = Assert.Throws<ArgumentException>(() => Messages.WifiConfig(1, bad));
        var good = new WifiSettings(WifiMode.Auto, WifiChanges.Network | WifiChanges.OwnNetworkPassword, "aula", "secreto-de-prueba", "otro-secreto-123");
        Assert.True(!ex.Message.Contains("corta", StringComparison.Ordinal) && !good.ToString().Contains("secreto", StringComparison.Ordinal),
            $"passwords must never show in messages: «{ex.Message}» / «{good}».");
    }
}
