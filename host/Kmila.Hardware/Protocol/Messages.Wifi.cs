using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Kmila.Hardware.Protocol;

/// <summary>What the board does with its Wi-Fi (revision 2).</summary>
public enum WifiMode : byte
{
    /// <summary>No Wi-Fi: USB only.</summary>
    Off = 0,
    /// <summary>Join a network (station).</summary>
    Station = 1,
    /// <summary>Create its own network, Kmila-&lt;id&gt; (access point).</summary>
    AccessPoint = 2,
    /// <summary>Join the network; if it does not connect in 20 s, create its own until the next start.</summary>
    Auto = 3,
}

/// <summary>Where the board's Wi-Fi stands.</summary>
public enum WifiState : byte
{
    Off = 0,
    Connecting = 1,
    Connected = 2,
    /// <summary>It lost the network or could not join it, and retries.</summary>
    Retrying = 3,
    /// <summary>Its own network is up.</summary>
    AccessPoint = 4,
}

/// <summary>Why the board last failed to join or stay on its network (the ESP-IDF code comes alongside).</summary>
public enum WifiReason : byte
{
    None = 0,
    /// <summary>It does not see the network (name, distance, or a 5 GHz-only network: the ESP32 uses 2.4 GHz).</summary>
    NetworkNotFound = 1,
    /// <summary>The network rejected the password.</summary>
    PasswordRejected = 2,
    /// <summary>The access point refused the association (full, MAC filter, unsupported security).</summary>
    AssociationFailed = 3,
    /// <summary>It joined but got no address (DHCP).</summary>
    NoAddress = 4,
    /// <summary>It was connected and lost the signal.</summary>
    ConnectionLost = 5,
    /// <summary>Another reason: see the ESP-IDF code.</summary>
    Other = 6,
}

/// <summary>Security of a network the board sees.</summary>
public enum WifiSecurity : byte
{
    Open = 0,
    Wep = 1,
    Wpa = 2,
    Wpa2 = 3,
    WpaWpa2 = 4,
    Wpa2Enterprise = 5,
    Wpa3 = 6,
    Wpa2Wpa3 = 7,
    Other = 255,
}

/// <summary>Which parts of the board's Wi-Fi settings a WIFI_CONFIG changes; the mode always changes.</summary>
[Flags]
public enum WifiChanges : byte
{
    None = 0,
    /// <summary>The network to join and its password.</summary>
    Network = 1 << 0,
    /// <summary>The password of the board's own network.</summary>
    OwnNetworkPassword = 1 << 1,
    /// <summary>The board's name on the network (kmila-&lt;name&gt;.local).</summary>
    Name = 1 << 2,
}

/// <summary>A network the board sees.</summary>
public sealed record WifiNetwork(string Ssid, sbyte Rssi, byte Channel, WifiSecurity Security);

/// <summary>The answer to WIFI_SCAN: how many networks the board saw, and the strongest that fit in one frame.</summary>
public sealed record WifiScanResult(int Seen, IReadOnlyList<WifiNetwork> Networks);

/// <summary>The answer to WIFI_STATUS. It never carries a password or a key: only the names of the paired PCs.</summary>
public sealed record WifiStatusReport(WifiMode Mode, WifiState State, WifiReason Reason, byte IdfReason, sbyte Rssi, byte Channel,
    IPAddress Address, ushort Port, byte Clients, string Ssid, string HostName, IReadOnlyList<string> PairedPcs);

/// <summary>
/// The body of WIFI_CONFIG. Its passwords never show in <see cref="ToString"/> (secrets never in output): only their
/// length. <see cref="Problems"/> checks the same rules as the firmware (lib/kmila_wifi_cfg), so the host can say what is
/// wrong before sending anything.
/// </summary>
public sealed class WifiSettings(WifiMode mode, WifiChanges changes, string ssid = "", string password = "",
    string ownNetworkPassword = "", string name = "")
{
    public const int MaxSsidBytes = 32;
    public const int MinPassword = 8;
    public const int MaxPassword = 63;
    public const int MaxName = 20;

    public WifiMode Mode { get; } = mode;
    public WifiChanges Changes { get; } = changes;
    public string Ssid { get; } = ssid;
    public string Password { get; } = password;
    public string OwnNetworkPassword { get; } = ownNetworkPassword;
    public string Name { get; } = name;

    /// <summary>What is wrong with these settings, one sentence each; empty when the board will take them.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (!Enum.IsDefined(Mode))
            problems.Add($"Wi-Fi mode {(byte)Mode} is none of off, station, own network (ap) or auto.");
        if ((Changes & ~(WifiChanges.Network | WifiChanges.OwnNetworkPassword | WifiChanges.Name)) != 0)
            problems.Add($"unknown change bits 0x{(byte)Changes:x2}.");
        int ssidBytes = Encoding.UTF8.GetByteCount(Ssid);
        if (Changes.HasFlag(WifiChanges.Network))
        {
            if (ssidBytes is 0 or > MaxSsidBytes)
                problems.Add($"the network name «{Ssid}» has {ssidBytes} bytes; a Wi-Fi network name has 1 to {MaxSsidBytes}.");
            if (!PasswordIsValid(Password, allowOpen: true))
                problems.Add($"the network password has {Password.Length} characters; it must be empty (an open network), " +
                             $"{MinPassword} to {MaxPassword} printable ASCII characters, or 64 hexadecimal digits.");
        }
        else if (ssidBytes != 0 || Password.Length != 0)
            problems.Add("a network name or password was given without changing the network.");
        if (Changes.HasFlag(WifiChanges.OwnNetworkPassword))
        {
            if (!PasswordIsValid(OwnNetworkPassword, allowOpen: false) || OwnNetworkPassword.Length > MaxPassword)
                problems.Add($"the board's own-network password has {OwnNetworkPassword.Length} characters; it must have " +
                             $"{MinPassword} to {MaxPassword} printable ASCII characters (WPA2).");
        }
        else if (OwnNetworkPassword.Length != 0)
            problems.Add("an own-network password was given without changing it.");
        if (Changes.HasFlag(WifiChanges.Name))
        {
            if (!NameIsValid(Name))
                problems.Add($"the board name «{Name}» must have 1 to {MaxName} characters among a-z, 0-9 and '-', " +
                             "and not start or end with '-' (it becomes kmila-<name>.local).");
        }
        else if (Name.Length != 0)
            problems.Add("a board name was given without changing it.");
        return problems;
    }

    /// <summary>A board name for mDNS: lowercase letters, digits and inner hyphens.</summary>
    public static bool NameIsValid(string name) =>
        name.Length is > 0 and <= MaxName && name[0] != '-' && name[^1] != '-' &&
        name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    private static bool PasswordIsValid(string password, bool allowOpen) =>
        (allowOpen && password.Length == 0) ||
        (password.Length is >= MinPassword and <= MaxPassword && password.All(c => c is >= ' ' and <= '~')) ||
        (password.Length == 64 && password.All(Uri.IsHexDigit));

    /// <summary>Says which parts change and how long each password is, never the passwords themselves.</summary>
    public override string ToString() =>
        $"WifiSettings {{ Mode = {Mode}, Changes = {Changes}, Ssid = {Ssid}, Password = ({Password.Length} characters, hidden), " +
        $"OwnNetworkPassword = ({OwnNetworkPassword.Length} characters, hidden), Name = {Name} }}";
}

public static partial class Messages
{
    /// <summary>Bytes of a pairing key.</summary>
    public const int PairingKeyBytes = 32;
    /// <summary>Longest name of a paired PC.</summary>
    public const int MaxPairedName = 16;

    public static Frame WifiScan(byte seq) => new(MessageType.WifiScan, seq, []);

    public static Frame WifiStatus(byte seq) => new(MessageType.WifiStatus, seq, []);

    public static Frame WifiForget(byte seq) => new(MessageType.WifiForget, seq, []);

    /// <summary>WIFI_CONFIG; refuses settings the board would refuse, with every reason (rule 25).</summary>
    public static Frame WifiConfig(byte seq, WifiSettings settings)
    {
        var problems = settings.Problems();
        if (problems.Count > 0)
            throw new ArgumentException("Wi-Fi settings the board would refuse: " + string.Join(" ", problems), nameof(settings));
        var body = new List<byte> { (byte)settings.Mode, (byte)settings.Changes };
        foreach (var text in new[] { settings.Ssid, settings.Password, settings.OwnNetworkPassword, settings.Name })
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            body.Add((byte)bytes.Length);
            body.AddRange(bytes);
        }
        return new Frame(MessageType.WifiConfig, seq, [.. body]);
    }

    /// <summary>PAIR: the board remembers <paramref name="key"/> for the PC called <paramref name="name"/>.</summary>
    public static Frame Pair(byte seq, string name, ReadOnlySpan<byte> key)
    {
        CheckPairedName(name);
        if (key.Length != PairingKeyBytes)
            throw new ArgumentException($"a pairing key has {PairingKeyBytes} bytes; got {key.Length}.", nameof(key));
        var nameBytes = Encoding.ASCII.GetBytes(name);
        return new Frame(MessageType.Pair, seq, [(byte)nameBytes.Length, .. nameBytes, .. key]);
    }

    /// <summary>UNPAIR: forget the PC called <paramref name="name"/>, or every PC when it is null.</summary>
    public static Frame Unpair(byte seq, string? name)
    {
        if (name is null)
            return new Frame(MessageType.Unpair, seq, [0]);
        CheckPairedName(name);
        var nameBytes = Encoding.ASCII.GetBytes(name);
        return new Frame(MessageType.Unpair, seq, [(byte)nameBytes.Length, .. nameBytes]);
    }

    /// <summary>A paired PC's name: 1 to 16 characters among letters, digits, '.', '_' and '-'.</summary>
    public static bool PairedNameIsValid(string name) =>
        name.Length is > 0 and <= MaxPairedName && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static void CheckPairedName(string name)
    {
        if (!PairedNameIsValid(name))
            throw new ArgumentException($"the PC name «{name}» must have 1 to {MaxPairedName} characters among letters, digits, '.', '_' and '-'.", nameof(name));
    }

    /// <summary>AUTH: the host's nonce and its tag over the board's challenge (see <see cref="LinkAuth"/>).</summary>
    public static Frame Auth(byte seq, ReadOnlySpan<byte> hostNonce, ReadOnlySpan<byte> hostTag)
    {
        if (hostNonce.Length != NonceBytes || hostTag.Length != LinkAuth.TagBytes)
            throw new ArgumentException($"AUTH carries a {NonceBytes}-byte nonce and a {LinkAuth.TagBytes}-byte tag; got {hostNonce.Length} and {hostTag.Length}.");
        return new Frame(MessageType.Auth, seq, [.. hostNonce, .. hostTag]);
    }

    public static Frame Bye(byte seq) => new(MessageType.Bye, seq, []);

    public static Frame SetBaud(byte seq, uint baud)
    {
        var body = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, baud);
        return new Frame(MessageType.SetBaud, seq, body);
    }

    /// <summary>WIFI_DROP (debug variant): the board leaves its network for <paramref name="milliseconds"/>.</summary>
    public static Frame WifiDrop(byte seq, uint milliseconds)
    {
        var body = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, milliseconds);
        return new Frame(MessageType.WifiDrop, seq, body);
    }

    public static WifiScanResult ParseWifiScanReply(Frame f)
    {
        Expect(f, MessageType.WifiScanReply, minLength: 2);
        var r = new BodyReader(f);
        int seen = r.U8("networks seen");
        int n = r.U8("networks carried");
        var networks = new WifiNetwork[n];
        for (int i = 0; i < n; i++)
        {
            sbyte rssi = (sbyte)r.U8($"network {i + 1}'s signal");
            byte channel = r.U8($"network {i + 1}'s channel");
            var security = (WifiSecurity)r.U8($"network {i + 1}'s security");
            networks[i] = new WifiNetwork(r.Text($"network {i + 1}'s name", Encoding.UTF8), rssi, channel, security);
        }
        r.End();
        return new WifiScanResult(seen, networks);
    }

    public static WifiStatusReport ParseWifiStatusReply(Frame f)
    {
        Expect(f, MessageType.WifiStatusReply, minLength: 16);
        var r = new BodyReader(f);
        var mode = (WifiMode)r.U8("mode");
        var state = (WifiState)r.U8("state");
        var reason = (WifiReason)r.U8("reason");
        byte idf = r.U8("ESP-IDF reason");
        sbyte rssi = (sbyte)r.U8("signal");
        byte channel = r.U8("channel");
        var address = new IPAddress(r.Bytes(4, "IPv4 address"));
        ushort port = r.U16("TCP port");
        byte clients = r.U8("own-network clients");
        string ssid = r.Text("network name", Encoding.UTF8);
        string host = r.Text("mDNS name", Encoding.ASCII);
        int paired = r.U8("paired PCs");
        var names = new string[paired];
        for (int i = 0; i < paired; i++)
            names[i] = r.Text($"paired PC {i + 1}'s name", Encoding.ASCII);
        r.End();
        return new WifiStatusReport(mode, state, reason, idf, rssi, channel, address, port, clients, ssid, host, names);
    }

    /// <summary>The board's tag in AUTH_OK (32 bytes).</summary>
    public static byte[] ParseAuthOk(Frame f)
    {
        Expect(f, MessageType.AuthOk, exactLength: LinkAuth.TagBytes);
        return f.Body;
    }

    /// <summary>Reads a body field by field; a short or long body says which field and how many bytes were missing or left.</summary>
    private sealed class BodyReader(Frame frame)
    {
        private int _at;

        public byte U8(string field) => Bytes(1, field)[0];

        public ushort U16(string field) => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(2, field));

        public byte[] Bytes(int count, string field)
        {
            if (_at + count > frame.Body.Length)
                throw Bad(frame, $"ends at byte {frame.Body.Length} while reading its {field} ({count} bytes from byte {_at})");
            var bytes = frame.Body.AsSpan(_at, count).ToArray();
            _at += count;
            return bytes;
        }

        public string Text(string field, Encoding encoding)
        {
            int n = U8($"{field}'s length");
            return encoding.GetString(Bytes(n, field));
        }

        public void End()
        {
            if (_at != frame.Body.Length)
                throw Bad(frame, $"carries {frame.Body.Length - _at} bytes after its last field (byte {_at} of {frame.Body.Length})");
        }
    }
}
