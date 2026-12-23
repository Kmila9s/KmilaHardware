using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Tests;

/// <summary>One end of an in-memory full-duplex byte pipe (a serial cable without a board).</summary>
internal sealed class PipeEnd(ChannelReader<byte[]> incoming, ChannelWriter<byte[]> outgoing) : Stream
{
    private byte[] _current = [];
    private int _offset;

    public static (PipeEnd Host, PipeEnd Board) Create()
    {
        var toBoard = Channel.CreateUnbounded<byte[]>();
        var toHost = Channel.CreateUnbounded<byte[]>();
        return (new PipeEnd(toHost.Reader, toBoard.Writer), new PipeEnd(toBoard.Reader, toHost.Writer));
    }

    /// <summary>Closes the cable: the other end reads 0 bytes (an unplugged board).</summary>
    public void Unplug() => outgoing.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_offset == _current.Length)
        {
            if (!await incoming.WaitToReadAsync(ct).ConfigureAwait(false))
                return 0;
            _current = await incoming.ReadAsync(ct).ConfigureAwait(false);
            _offset = 0;
        }
        int n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        outgoing.TryWrite(buffer.ToArray()) ? ValueTask.CompletedTask : throw new IOException("the cable is unplugged");

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        Unplug();
        base.Dispose(disposing);
    }
}

/// <summary>One link of the fake board: its stream, its reader, how it signs, and the challenge of its last hello.</summary>
internal sealed class FakeLink(Stream stream, bool tcp)
{
    public Stream Stream { get; } = stream;
    public bool Tcp { get; } = tcp;
    public FrameReader Reader { get; } = new();
    public IFrameGuard Guard { get; set; } = PlainFrames.Instance;
    public byte[]? Challenge { get; set; }
    public SemaphoreSlim WriteLock { get; } = new(1, 1);
    public bool Authenticated => Guard is SignedFrames;
}

/// <summary>
/// A board that follows docs/PROTOCOLO.md the way the firmware does: the reference the host is tested against
/// without hardware. It records every level it was told to drive. With <see cref="Capabilities"/> it speaks revision 1:
/// a board clock (the logic of firmware/lib/kmila_clock), cycle-stamped inputs and displays it records. With
/// <see cref="Revision2"/> it speaks revision 2 like firmware 0.3.0: one session for one link (its cable or a TCP
/// connection, <see cref="ServeTcpAsync"/>), pairing, AUTH and signed frames, Wi-Fi orders, SET_BAUD and BYE.
/// </summary>
internal sealed class FakeBoard
{
    private readonly FakeLink _usb;
    private readonly HashSet<int> _allowed;
    private readonly HashSet<int> _inputOnly;
    private readonly Dictionary<byte, PinMode> _modes = [];
    private readonly Lock _gate = new();
    private int _seq;
    // Board clock (revision 1), under _gate.
    private bool _clockRunning;
    private ClockSource _clockSource;
    private uint _window = 1, _issued, _applied, _waits, _lost, _lastReported = uint.MaxValue;
    private bool _waiting, _level;
    private long _waitStarted, _waitedMicros, _lastReportAt;
    private uint _halfMicros;
    private CancellationTokenSource? _timer;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public FakeBoard(Stream cable, string boardId, IEnumerable<int> allowed, IEnumerable<int>? inputOnly = null,
        FirmwareVariant variant = FirmwareVariant.Debug)
    {
        _usb = new FakeLink(cable, tcp: false);
        BoardId = boardId;
        _allowed = [.. allowed];
        _inputOnly = [.. inputOnly ?? []];
        Variant = variant;
    }

    public string BoardId { get; }
    public FirmwareVariant Variant { get; }
    /// <summary>Levels of the input pins as the board would read them.</summary>
    public Dictionary<byte, bool> InputLevels { get; } = [];
    /// <summary>Current level of every output pin.</summary>
    public Dictionary<byte, bool> Outputs { get; } = [];
    /// <summary>Every level change of every output, in order.</summary>
    public List<(byte Pin, bool High)> History { get; } = [];
    public int Resets { get; private set; }
    /// <summary>The PINGs answered.</summary>
    public int Pings { get; private set; }
    public byte ProtocolVersion { get; init; } = Frame.ProtocolVersion;
    /// <summary>The firmware version the hello announces (null: 0.1.0 without <see cref="Capabilities"/>, 0.2.0 with them).</summary>
    public Version? Firmware { get; init; }
    /// <summary>Revision 1: what the hello announces (null: a revision-0 board, firmware 0.1.0).</summary>
    public BoardCapabilities? Capabilities { get; init; }
    /// <summary>Every CLOCK_START it accepted.</summary>
    public List<ClockStart> ClockStarts { get; } = [];
    /// <summary>Every CLOCK_DONE it received, in order.</summary>
    public List<uint> ClockDones { get; } = [];
    /// <summary>Displays configured, by id.</summary>
    public Dictionary<byte, DisplayConfig> Displays { get; } = [];
    /// <summary>Each display's digits as last set (DISPLAY_DIGITS), by id.</summary>
    public Dictionary<byte, byte[]> DisplayFrames { get; } = [];
    /// <summary>Every DISPLAY_FEED state, by id, in order.</summary>
    public Dictionary<byte, List<(byte Segments, byte Selected)>> DisplayFeeds { get; } = [];
    /// <summary>Revision 2 (firmware 0.3.0): Wi-Fi, pairing, AUTH, SET_BAUD, BYE. Needs <see cref="Capabilities"/>.</summary>
    public bool Revision2 { get; init; }
    /// <summary>Revision 3: the FPGA on the board, as far as the PC's session sees it (null: the orders are unknown).</summary>
    public FakeFpga? Fpga { get; init; }
    /// <summary>Revision 2: the PCs paired with the board, by name.</summary>
    public Dictionary<string, byte[]> Paired { get; } = [];
    /// <summary>Revision 2: what WIFI_SCAN finds.</summary>
    public List<WifiNetwork> Networks { get; } = [];
    /// <summary>Revision 2: every WIFI_CONFIG body it accepted, in order (passwords included: it is the board).</summary>
    public List<byte[]> WifiConfigs { get; } = [];
    /// <summary>Revision 2: what WIFI_STATUS reports (its paired PCs are filled from <see cref="Paired"/>).</summary>
    public WifiStatusReport Status { get; set; } = new(WifiMode.Station, WifiState.Connected, WifiReason.None, 0, -50, 6,
        System.Net.IPAddress.Loopback, TcpPortForStatus, 0, "aula", "kmila-fake01", []);
    public const ushort TcpPortForStatus = 7269;
    /// <summary>Revision 2: the baud rates SET_BAUD asked for.</summary>
    public List<uint> BaudRequests { get; } = [];
    /// <summary>Revision 2: false = after SET_BAUD's ACK nothing arrives readable for 1 s (a cable that cannot go that fast).</summary>
    public bool BaudSwitchWorks { get; set; } = true;
    /// <summary>Revision 2: BYE orders received.</summary>
    public int Byes { get; private set; }
    /// <summary>Revision 2: frames from a host whose tag did not check (each one closed its connection).</summary>
    public int BadTags { get; private set; }
    /// <summary>Test knob: AUTH_OK carries a tag computed with another key (an impostor answering at the board's address).</summary>
    public bool Impostor { get; set; }
    /// <summary>Test knob: the next signed frame to the host goes out with one bit of its tag flipped.</summary>
    public bool CorruptNextSignedFrame { get; set; }
    /// <summary>Test knob: the next signed frame to the host is sent twice (a replay on the network).</summary>
    public bool ReplayNextSignedFrame { get; set; }
    /// <summary>
    /// Test knob: this many hellos arrive damaged, as when opening the port reboots the board and the first hellos fall
    /// into its boot: the board answers each with ACK BAD_CRC for order 0, as the firmware does for a frame it cannot read.
    /// </summary>
    public int DamagedHellos { get; set; }
    private long _garbledUntil;
    private FakeLink? _owner;
    private long _ownerHeardAt;

    /// <summary>
    /// Test knob: the board ends a session after this long without a frame from its owner, as the firmware does (3 s over
    /// USB, 15 s over Wi-Fi); null: never. It notices on the owner's next frame, which then gets NO_SESSION.
    /// </summary>
    public TimeSpan? SessionSilence { get; init; }
    private readonly List<FakeLink> _tcpLinks = [];

    /// <summary>Whether a link holds the session, and whether it is a TCP one.</summary>
    public (bool Open, bool OverTcp) Session => _owner is { } o ? (true, o.Tcp) : (false, false);

    /// <summary>Cycles the clock issued.</summary>
    public uint Issued
    {
        get
        {
            lock (_gate)
                return _issued;
        }
    }

    public Task RunAsync(CancellationToken ct) => Task.Run(() => ServeLinkAsync(_usb, ct), CancellationToken.None);

    /// <summary>Revision 2: accepts TCP connections on <paramref name="listener"/> (port 7269 of the firmware) until cancelled.</summary>
    public Task ServeTcpAsync(TcpListener listener, CancellationToken ct) => Task.Run(async () =>
    {
        var served = new List<Task>();
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            client.NoDelay = true;
            var link = new FakeLink(client.GetStream(), tcp: true);
            lock (_tcpLinks)
                _tcpLinks.Add(link);
            served.Add(Task.Run(async () =>
            {
                using (client)
                    await ServeLinkAsync(link, ct).ConfigureAwait(false);
            }, CancellationToken.None));
        }
        await Task.WhenAll(served).ConfigureAwait(false);
    }, CancellationToken.None);

    /// <summary>Revision 2: the board closes every TCP connection (it lost its network); a TCP session ends.</summary>
    public void DropTcp()
    {
        lock (_tcpLinks)
            foreach (var link in _tcpLinks)
                link.Stream.Dispose();
    }

    private async Task ServeLinkAsync(FakeLink link, CancellationToken ct)
    {
        var buffer = new byte[256];
        bool closed = false;
        while (!ct.IsCancellationRequested && !closed)
        {
            int n;
            try
            {
                n = await link.Stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                break;
            }
            if (n == 0)
                break;
            if (!link.Tcp && Environment.TickCount64 < Interlocked.Read(ref _garbledUntil))
                continue; // the cable at a rate it cannot carry: nothing readable arrives
            var frames = new List<Frame>();
            link.Reader.Feed(buffer.AsSpan(0, n), frames.Add, _ =>
            {
                if (link.Authenticated)
                    closed = true; // a bad tag: the firmware ends the session and closes the connection
            });
            foreach (var f in frames)
                await HandleAsync(link, f).ConfigureAwait(false);
            if (closed)
                BadTags++;
        }
        if (link.Tcp)
        {
            if (_owner == link)
                EndSession();
            lock (_tcpLinks)
                _tcpLinks.Remove(link);
            await link.Stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The board sees <paramref name="pin"/> change (a button press) and reports it.</summary>
    public Task PressAsync(byte pin, bool high)
    {
        InputLevels[pin] = high;
        return SendInputAsync(pin);
    }

    /// <summary>
    /// The board restarts, as with its reset button or a power cut: its configuration is gone and, like firmware 0.2.0,
    /// it answers every order but HELLO with NO_SESSION.
    /// </summary>
    public void Restart()
    {
        Forget();
        _owner = null;
    }

    private void EndSession()
    {
        Forget();
        _owner = null;
    }

    private void Forget()
    {
        StopClock();
        _modes.Clear();
        lock (_gate)
        {
            Outputs.Clear();
            Displays.Clear();
        }
    }

    // The firmware's SessionGate (lib/kmila_link): what an order from this link gets before it is handled.
    private AckStatus Admit(FakeLink link, MessageType type)
    {
        if (!Revision2)
            // Firmware 0.2.0 (revision 1) needs a session for everything but HELLO; 0.1.0 answered regardless.
            return Capabilities is not null && _owner is null && type != MessageType.Hello ? AckStatus.NoSession : AckStatus.Ok;
        bool usbOnly = type is MessageType.WifiScan or MessageType.WifiConfig or MessageType.WifiStatus or MessageType.WifiForget
            or MessageType.Pair or MessageType.Unpair or MessageType.SetBaud or MessageType.WifiDrop;
        if (link.Tcp && usbOnly)
            return AckStatus.UsbOnly;
        if (!link.Tcp && type == MessageType.Auth)
            return AckStatus.NotSupported;
        if (link.Tcp && !link.Authenticated && type is not (MessageType.Hello or MessageType.Auth))
            return AckStatus.AuthRequired;
        if (type == MessageType.Hello)
            return AckStatus.Ok;
        if (type == MessageType.Auth)
            return _owner is not null && _owner != link ? AckStatus.Busy : AckStatus.Ok;
        if (type is MessageType.WifiStatus or MessageType.WifiDrop)
            return AckStatus.Ok;
        if (_owner == link)
            return AckStatus.Ok;
        return _owner is null ? AckStatus.NoSession : AckStatus.Busy;
    }

    private async Task HandleAsync(FakeLink link, Frame f)
    {
        if (_owner == link && SessionSilence is { } silence && System.Diagnostics.Stopwatch.GetElapsedTime(_ownerHeardAt) > silence
            && f.Type != MessageType.Hello)
            EndSession();
        try
        {
            await HandleAdmittedAsync(link, f).ConfigureAwait(false);
        }
        finally
        {
            // Heard from the owner: also the frame that made it the owner (HELLO over USB, AUTH over TCP).
            if (_owner == link) _ownerHeardAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    private async Task HandleAdmittedAsync(FakeLink link, Frame f)
    {
        var admitted = Admit(link, f.Type);
        if (admitted != AckStatus.Ok)
        {
            await AckAsync(link, f.Seq, admitted).ConfigureAwait(false);
            return;
        }
        if (Revision2 && await HandleRevision2Async(link, f).ConfigureAwait(false))
            return;
        if (Fpga is not null && await HandleFpgaAsync(link, f).ConfigureAwait(false))
            return;
        switch (f.Type)
        {
            case MessageType.Hello when DamagedHellos > 0:
                DamagedHellos--;
                await AckAsync(link, 0, AckStatus.BadCrc).ConfigureAwait(false);
                break;
            case MessageType.Hello:
                var state = Revision2 ? HelloState(link) : BoardLinkState.None;
                if (!link.Tcp && !state.HasFlag(BoardLinkState.Busy))
                    _owner = link;
                var id = Encoding.ASCII.GetBytes(BoardId);
                var firmware = Firmware ?? new Version(0, Capabilities is null ? 1 : 2, 0);
                byte[] body = [ProtocolVersion, (byte)firmware.Major, (byte)firmware.Minor, (byte)firmware.Build, (byte)Variant, (byte)id.Length, .. id];
                if (Capabilities is { } caps)
                {
                    var tail = new byte[11];
                    tail[0] = (byte)caps.Features;
                    BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(1), caps.MinMilliHz);
                    BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(5), caps.MaxMilliHz);
                    tail[9] = caps.MaxDisplays;
                    tail[10] = caps.MaxDigits;
                    body = [.. body, .. tail];
                }
                if (Revision2)
                {
                    var rev2 = new byte[5];
                    BinaryPrimitives.WriteUInt32LittleEndian(rev2, 921_600);
                    rev2[4] = (byte)state;
                    body = [.. body, .. rev2];
                    if (state.HasFlag(BoardLinkState.NeedsAuth))
                    {
                        link.Challenge = LinkAuth.NewNonce();
                        body = [.. body, .. link.Challenge];
                    }
                }
                await SendAsync(link, new Frame(MessageType.HelloReply, f.Seq, body)).ConfigureAwait(false);
                break;
            case MessageType.ConfigPin:
            {
                byte pin = f.Body[0];
                var mode = (PinMode)f.Body[1];
                if (!_allowed.Contains(pin) || (mode == PinMode.Output && _inputOnly.Contains(pin)))
                {
                    await AckAsync(link, f.Seq, AckStatus.PinNotAllowed).ConfigureAwait(false);
                    return;
                }
                _modes[pin] = mode;
                if (mode == PinMode.Output)
                    SetOutput(pin, f.Body[2] != 0);
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                if (mode != PinMode.Output)
                    await SendInputAsync(pin).ConfigureAwait(false);
                break;
            }
            case MessageType.Write:
                for (int i = 0; i < f.Body[0]; i++)
                {
                    byte pin = f.Body[1 + 2 * i];
                    if (!_modes.TryGetValue(pin, out var m) || m != PinMode.Output)
                    {
                        await AckAsync(link, f.Seq, AckStatus.PinNotOutput).ConfigureAwait(false);
                        return;
                    }
                    SetOutput(pin, f.Body[2 + 2 * i] != 0);
                }
                break;
            case MessageType.Reset:
                Forget();
                Resets++;
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                break;
            case MessageType.ClockStart when Capabilities is not null:
                await StartClockAsync(link, f).ConfigureAwait(false);
                break;
            case MessageType.ClockDone when Capabilities is not null:
            {
                uint applied = BinaryPrimitives.ReadUInt32LittleEndian(f.Body);
                bool issuedNow = false;
                bool tooMany;
                lock (_gate)
                {
                    ClockDones.Add(applied);
                    tooMany = applied > _issued;
                    if (!tooMany)
                    {
                        _applied = Math.Max(_applied, applied);
                        if (_waiting && _issued - _applied < _window)
                        {
                            _waitedMicros += Micros() - _waitStarted;
                            _waiting = false;
                            _issued++;
                            _level = true;
                            issuedNow = true;
                        }
                    }
                }
                if (tooMany)
                    await AckAsync(link, f.Seq, AckStatus.BadArgument).ConfigureAwait(false);
                else if (issuedNow)
                    await ReportAsync(force: false).ConfigureAwait(false);
                break;
            }
            case MessageType.ClockStop when Capabilities is not null:
                StopClock();
                await ReportAsync(force: true).ConfigureAwait(false); // the final counters before the ACK
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                break;
            case MessageType.DisplayConfig when Capabilities is not null:
            {
                var d = ReadDisplayConfig(f);
                lock (_gate)
                {
                    Displays[d.Id] = d;
                    DisplayFrames[d.Id] = new byte[d.DigitPins.Count];
                    DisplayFeeds[d.Id] = [];
                }
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                break;
            }
            case MessageType.DisplayDigits when Capabilities is not null:
                lock (_gate)
                    f.Body.AsSpan(3, f.Body[2]).CopyTo(DisplayFrames[f.Body[0]].AsSpan(f.Body[1]));
                break;
            case MessageType.DisplayFeed when Capabilities is not null:
                lock (_gate)
                    for (int i = 0; i < f.Body[1]; i++)
                        DisplayFeeds[f.Body[0]].Add((f.Body[2 + 2 * i], f.Body[3 + 2 * i]));
                break;
            case MessageType.Ping:
                Pings++;
                await SendAsync(link, new Frame(MessageType.Pong, f.Seq, [])).ConfigureAwait(false);
                break;
            default:
                await AckAsync(link, f.Seq, AckStatus.UnknownType).ConfigureAwait(false);
                break;
        }
    }

    private BoardLinkState HelloState(FakeLink link)
    {
        if (_owner is not null && _owner != link)
            return BoardLinkState.Busy | (_owner.Tcp ? BoardLinkState.OwnerOverWifi : BoardLinkState.None);
        return link.Tcp && !link.Authenticated ? BoardLinkState.NeedsAuth : BoardLinkState.None;
    }

    // Revision 3's FPGA orders, as the session sees them: a load checked for order and CRC, a run refused as the test
    // says, and the status the test set; false for the others.
    private async Task<bool> HandleFpgaAsync(FakeLink link, Frame f)
    {
        var fpga = Fpga!;
        switch (f.Type)
        {
            case MessageType.FpgaLoadBegin:
                fpga.Loaded.Clear();
                fpga.Chunks.Clear();
                fpga.AnnouncedCrc = BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(4));
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                return true;
            case MessageType.FpgaLoad:
                bool inOrder = BinaryPrimitives.ReadUInt32LittleEndian(f.Body) == fpga.Loaded.Count;
                if (inOrder)
                {
                    fpga.Loaded.AddRange(f.Body[4..]);
                    fpga.Chunks.Add(f.Body.Length - 4);
                }
                await AckAsync(link, f.Seq, inOrder ? AckStatus.Ok : AckStatus.BitstreamBad).ConfigureAwait(false);
                return true;
            case MessageType.FpgaLoadEnd:
                if (fpga.Crc32Matches) fpga.Keep(FpgaBoardState.Stopped);
                await AckAsync(link, f.Seq, fpga.Crc32Matches ? AckStatus.Ok : AckStatus.BitstreamBad).ConfigureAwait(false);
                return true;
            case MessageType.FpgaRun:
                fpga.LastRun = f.Body;
                if (fpga.RunAnswer == AckStatus.Ok) fpga.Keep(FpgaBoardState.Running);
                await AckAsync(link, f.Seq, fpga.RunAnswer).ConfigureAwait(false);
                return true;
            case MessageType.FpgaWatch when fpga.KeepsWhatItLoads:
            {
                // Each asked signal's value as one word (WatchValue), at the cycle the status says.
                int n = f.Body[0];
                var signals = Enumerable.Range(0, n).Select(i => BinaryPrimitives.ReadUInt16LittleEndian(f.Body.AsSpan(1 + 2 * i))).ToArray();
                var watched = new byte[9 + 7 * n];
                fpga.Status.AsSpan(9, 8).CopyTo(watched);
                watched[8] = (byte)n;
                for (int i = 0; i < n; i++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(watched.AsSpan(9 + 7 * i), signals[i]);
                    watched[11 + 7 * i] = 1;
                    BinaryPrimitives.WriteUInt32LittleEndian(watched.AsSpan(12 + 7 * i), fpga.WatchValue(signals[i]));
                }
                fpga.Watched.Add(signals);
                await SendAsync(link, new Frame(MessageType.FpgaWatchReply, f.Seq, watched)).ConfigureAwait(false);
                return true;
            }
            case MessageType.FpgaRecordRead:
                // FPGA_RECORD_REPLY: the next queued body, or «no recording» (state 0, nothing pending).
                byte[] reply = fpga.RecordReplies.TryDequeue(out var queued) ? queued : new byte[Messages.FpgaRecordHeader];
                await SendAsync(link, new Frame(MessageType.FpgaRecordReply, f.Seq, reply)).ConfigureAwait(false);
                return true;
            case MessageType.FpgaStatus:
                fpga.StatusAsked++;
                await SendAsync(link, new Frame(MessageType.FpgaStatusReply, f.Seq, fpga.Status)).ConfigureAwait(false);
                return true;
            case MessageType.FpgaStop or MessageType.FpgaAutorun or MessageType.FpgaErase:
                if (f.Type == MessageType.FpgaStop && fpga.Status[0] == (byte)FpgaBoardState.Running) fpga.Keep(FpgaBoardState.Stopped);
                if (f.Type == MessageType.FpgaErase) fpga.Keep(FpgaBoardState.Empty);
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                return true;
            default:
                return false;
        }
    }

    // Revision 2's orders; false for the others.
    private async Task<bool> HandleRevision2Async(FakeLink link, Frame f)
    {
        switch (f.Type)
        {
            case MessageType.Auth:
            {
                var hostNonce = f.Body.AsSpan(0, Messages.NonceBytes).ToArray();
                var hostTag = f.Body.AsSpan(Messages.NonceBytes).ToArray();
                var challenge = link.Challenge;
                link.Challenge = null; // one AUTH per challenge
                var key = challenge is null ? null : Paired.Values.FirstOrDefault(k => LinkAuth.Same(LinkAuth.HostTag(k, challenge, hostNonce), hostTag));
                if (key is null)
                {
                    await AckAsync(link, f.Seq, AckStatus.AuthFailed).ConfigureAwait(false);
                    link.Stream.Dispose();
                    return true;
                }
                var proofKey = Impostor ? LinkAuth.NewKey() : key;
                await SendAsync(link, new Frame(MessageType.AuthOk, f.Seq, LinkAuth.BoardTag(proofKey, challenge!, hostNonce))).ConfigureAwait(false);
                var guard = SignedFrames.ForBoard(LinkAuth.SessionKey(key, challenge!, hostNonce));
                link.Reader.Guard = guard;
                link.Guard = guard;
                _owner = link;
                return true;
            }
            case MessageType.Bye:
                Byes++;
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                EndSession();
                if (link.Tcp)
                    link.Stream.Dispose();
                return true;
            case MessageType.SetBaud:
                BaudRequests.Add(BinaryPrimitives.ReadUInt32LittleEndian(f.Body));
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                if (!BaudSwitchWorks)
                    Interlocked.Exchange(ref _garbledUntil, Environment.TickCount64 + 1000);
                return true;
            case MessageType.WifiScan:
            {
                byte[] body = [(byte)Networks.Count, (byte)Networks.Count];
                foreach (var n in Networks)
                    body = [.. body, (byte)n.Rssi, n.Channel, (byte)n.Security, (byte)Encoding.UTF8.GetByteCount(n.Ssid), .. Encoding.UTF8.GetBytes(n.Ssid)];
                await SendAsync(link, new Frame(MessageType.WifiScanReply, f.Seq, body)).ConfigureAwait(false);
                return true;
            }
            case MessageType.WifiStatus:
            {
                var st = Status;
                var body = new List<byte> { (byte)st.Mode, (byte)st.State, (byte)st.Reason, st.IdfReason, (byte)st.Rssi, st.Channel };
                body.AddRange(st.Address.GetAddressBytes());
                body.Add((byte)(st.Port & 0xFF));
                body.Add((byte)(st.Port >> 8));
                body.Add(st.Clients);
                foreach (var text in new[] { st.Ssid, st.HostName })
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(text); // the length counts bytes, as the firmware writes it
                    body.Add((byte)utf8.Length);
                    body.AddRange(utf8);
                }
                body.Add((byte)Paired.Count);
                foreach (var name in Paired.Keys)
                {
                    body.Add((byte)name.Length);
                    body.AddRange(Encoding.ASCII.GetBytes(name));
                }
                await SendAsync(link, new Frame(MessageType.WifiStatusReply, f.Seq, [.. body])).ConfigureAwait(false);
                return true;
            }
            case MessageType.WifiConfig:
                WifiConfigs.Add(f.Body);
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                return true;
            case MessageType.WifiForget:
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                return true;
            case MessageType.Pair:
            {
                string name = Encoding.ASCII.GetString(f.Body, 1, f.Body[0]);
                if (!Paired.ContainsKey(name) && Paired.Count == 4)
                {
                    await AckAsync(link, f.Seq, AckStatus.PairingFull).ConfigureAwait(false);
                    return true;
                }
                Paired[name] = f.Body[(1 + f.Body[0])..];
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                return true;
            }
            case MessageType.Unpair:
                if (f.Body[0] == 0)
                    Paired.Clear();
                else
                    Paired.Remove(Encoding.ASCII.GetString(f.Body, 1, f.Body[0]));
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                return true;
            case MessageType.WifiDrop:
                await AckAsync(link, f.Seq, AckStatus.Ok).ConfigureAwait(false);
                DropTcp();
                return true;
            default:
                return false;
        }
    }

    private void SetOutput(byte pin, bool high)
    {
        lock (_gate)
        {
            if (Outputs.TryGetValue(pin, out bool was) && was == high)
                return;
            Outputs[pin] = high;
            History.Add((pin, high));
        }
    }

    /// <summary>A copy of display <paramref name="id"/>'s DISPLAY_FEED states taken under the board's lock.</summary>
    public List<(byte Segments, byte Selected)> FeedSnapshot(byte id)
    {
        lock (_gate)
            return DisplayFeeds.TryGetValue(id, out var feeds) ? [.. feeds] : [];
    }

    /// <summary>A copy of <see cref="History"/> taken under the board's lock.</summary>
    public List<(byte Pin, bool High)> HistorySnapshot()
    {
        lock (_gate)
            return [.. History];
    }

    private Task SendInputAsync(byte pin)
    {
        var body = new byte[Capabilities is null ? 6 : 11];
        body[0] = pin;
        body[1] = InputLevels.TryGetValue(pin, out bool high) && high ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(2), (uint)Environment.TickCount);
        if (Capabilities is not null)
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(6), Issued); // the cycles issued when it saw the edge
        return SendAsync(new Frame(MessageType.Input, NextSeq(), body));
    }

    /// <summary>A pin source's edge (an oscillator tick, a button press after debouncing): issued or lost.</summary>
    public async Task<bool> PulseClockPinAsync()
    {
        bool issued;
        lock (_gate)
        {
            if (!_clockRunning || _clockSource != ClockSource.Pin)
                return false;
            issued = _issued - _applied < _window;
            if (issued)
                _issued++;
            else
                _lost++;
        }
        await ReportAsync(force: false).ConfigureAwait(false);
        return issued;
    }

    private async Task StartClockAsync(FakeLink link, Frame f)
    {
        var body = f.Body;
        var source = (ClockSource)body[0];
        uint milliHz = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1));
        uint window = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(12));
        var caps = Capabilities!;
        AckStatus status = AckStatus.Ok;
        lock (_gate)
        {
            if (_clockRunning)
                status = AckStatus.ClockRunning;
            else if (window == 0)
                status = AckStatus.BadArgument;
            else if (source == ClockSource.Timer && (milliHz < caps.MinMilliHz || milliHz > caps.MaxMilliHz))
                status = AckStatus.BadFrequency;
            else
            {
                _clockRunning = true;
                _clockSource = source;
                _window = window;
                _issued = _applied = _waits = _lost = 0;
                _waitedMicros = 0;
                _waiting = _level = false;
                _lastReported = uint.MaxValue;
                _halfMicros = source == ClockSource.Timer ? (uint)((500_000_000UL + milliHz / 2) / milliHz) : 0;
                ClockStarts.Add(new ClockStart(source, milliHz, body[5], body[6] == 1, (PinMode)body[7],
                    BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8)), window, body[16]));
            }
        }
        await AckAsync(link, f.Seq, status).ConfigureAwait(false);
        if (status != AckStatus.Ok)
            return;
        await ReportAsync(force: true).ConfigureAwait(false);
        var cts = _timer = new CancellationTokenSource();
        if (source == ClockSource.Timer)
            _ = Task.Run(() => RunTimerAsync(cts.Token));
        _ = Task.Run(() => PollReportsAsync(cts.Token));
    }

    // The firmware's loop() checks every pass whether a CLOCK is due (20 ms, half a window, the heartbeat).
    private async Task PollReportsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await ReportAsync(force: false).ConfigureAwait(false);
        }
    }

    // The timer source: one half period at a time; with the window full it waits for the host (kmila_clock).
    private async Task RunTimerAsync(CancellationToken ct)
    {
        long next = Micros();
        while (!ct.IsCancellationRequested)
        {
            next += _halfMicros;
            long wait = next - Micros();
            try
            {
                if (wait > 1000)
                    await Task.Delay(TimeSpan.FromTicks(wait * 10), ct).ConfigureAwait(false);
                else
                    await Task.Yield();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            lock (_gate)
            {
                if (!_clockRunning)
                    return;
                if (_level)
                    _level = false;
                else if (!_waiting)
                {
                    if (_issued - _applied >= _window)
                    {
                        _waiting = true;
                        _waitStarted = Micros();
                        _waits++;
                    }
                    else
                    {
                        _issued++;
                        _level = true;
                    }
                }
            }
            await ReportAsync(force: false).ConfigureAwait(false);
        }
    }

    // CLOCK: at once with half the window unannounced, else every 20 ms, every 500 ms anyway (docs/PROTOCOLO.md).
    private Task ReportAsync(bool force)
    {
        byte[] body;
        lock (_gate)
        {
            long now = Micros();
            bool changed = _issued != _lastReported;
            uint halfWindow = Math.Max(1, _window / 2);
            bool due = changed ? _issued - _lastReported >= halfWindow || now - _lastReportAt >= 20_000 : now - _lastReportAt >= 500_000;
            if (!force && (!_clockRunning || !due))
                return Task.CompletedTask;
            body = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(body, _issued);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), (uint)now);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), _waits);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), (uint)(_waitedMicros + (_waiting ? now - _waitStarted : 0)));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16), _lost);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), _halfMicros);
            _lastReported = _issued;
            _lastReportAt = now;
        }
        return SendAsync(new Frame(MessageType.Clock, NextSeq(), body));
    }

    private void StopClock()
    {
        _timer?.Cancel();
        _timer = null;
        lock (_gate)
        {
            if (_waiting)
                _waitedMicros += Micros() - _waitStarted;
            _waiting = false;
            _clockRunning = false;
            _level = false;
        }
    }

    private long Micros() => _clock.ElapsedTicks * 1_000_000 / System.Diagnostics.Stopwatch.Frequency;

    // The board's side of DISPLAY_CONFIG (the host only builds it): id, digits, flags, refresh, 8 segment pins, digit pins.
    private static DisplayConfig ReadDisplayConfig(Frame f) =>
        new(f.Body[0], (DisplayFlags)f.Body[2], BinaryPrimitives.ReadUInt16LittleEndian(f.Body.AsSpan(3)),
            f.Body[5..13], f.Body[13..(13 + f.Body[1])]);

    private byte NextSeq() => (byte)Interlocked.Increment(ref _seq);

    private Task AckAsync(FakeLink link, byte seq, AckStatus status) => SendAsync(link, new Frame(MessageType.Ack, NextSeq(), [seq, (byte)status]));

    // Spontaneous messages (INPUT, CLOCK) go to the session's link, else the cable.
    private Task SendAsync(Frame f) => SendAsync(_owner ?? _usb, f);

    private async Task SendAsync(FakeLink link, Frame f)
    {
        await link.WriteLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var bytes = link.Guard.Encode(f);
            if (link.Guard is SignedFrames && CorruptNextSignedFrame)
            {
                CorruptNextSignedFrame = false;
                Cobs.TryDecode(bytes.AsSpan(0, bytes.Length - 1), out var block, out _);
                block[^1] ^= 0x01; // the last byte of the tag
                bytes = Frame.Wire(block);
            }
            await link.Stream.WriteAsync(bytes).ConfigureAwait(false);
            if (link.Guard is SignedFrames && ReplayNextSignedFrame)
            {
                ReplayNextSignedFrame = false;
                await link.Stream.WriteAsync(bytes).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            // The host closed this link (or the test cut it): what was in flight is lost, as on the real board.
        }
        finally
        {
            link.WriteLock.Release();
        }
    }

}

/// <summary>The fake board's FPGA (revision 3): what it was loaded with, and what it answers.</summary>
internal sealed class FakeFpga
{
    /// <summary>The bytes of the load in progress or the last one, in the order they came.</summary>
    public List<byte> Loaded { get; } = [];
    /// <summary>The size of each FPGA_LOAD's chunk.</summary>
    public List<int> Chunks { get; } = [];
    public uint AnnouncedCrc { get; set; }
    public bool Crc32Matches => Fpga.Crc32.Compute(Loaded.ToArray()) == AnnouncedCrc;
    /// <summary>The ACK of FPGA_RUN.</summary>
    public AckStatus RunAnswer { get; set; } = AckStatus.Ok;
    /// <summary>The body of the last FPGA_RUN (10 bytes, or 11 with «record»).</summary>
    public byte[]? LastRun { get; set; }
    /// <summary>The bodies of FPGA_RECORD_REPLY (revision 5), one per FPGA_RECORD_READ, in order.</summary>
    public Queue<byte[]> RecordReplies { get; } = new();
    /// <summary>The body of FPGA_STATUS_REPLY (85 bytes; all zeros: empty, no problem).</summary>
    public byte[] Status { get; } = new byte[Messages.FpgaStatusBody];

    /// <summary>
    /// Test knob: <see cref="Status"/> follows what the board keeps and does (load, run, stop, erase: its state, size and
    /// CRC32), and FPGA_WATCH answers with <see cref="WatchValue"/>. Off: Status is whatever the test writes.
    /// </summary>
    public bool KeepsWhatItLoads { get; init; }

    /// <summary>The value FPGA_WATCH gives each signal (one word).</summary>
    public Func<ushort, uint> WatchValue { get; init; } = _ => 0;

    /// <summary>The signals of each FPGA_WATCH, in order.</summary>
    public List<ushort[]> Watched { get; } = [];

    /// <summary>How many FPGA_STATUS the board answered.</summary>
    public int StatusAsked { get; set; }

    internal void Keep(FpgaBoardState state)
    {
        if (!KeepsWhatItLoads) return;
        if (state == FpgaBoardState.Empty)
        {
            Array.Clear(Status);
            return;
        }
        Status[0] = (byte)state;
        if (state == FpgaBoardState.Stopped)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(Status.AsSpan(1), (uint)Loaded.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(Status.AsSpan(5), AnnouncedCrc);
        }
    }
}
