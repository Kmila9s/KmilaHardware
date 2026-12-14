using System.Buffers.Binary;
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

/// <summary>
/// A board that follows docs/PROTOCOLO.md the way the firmware does: the reference the host is tested against
/// without hardware. It records every level it was told to drive. With <see cref="Capabilities"/> it speaks revision 1:
/// a board clock (the logic of firmware/lib/kmila_clock), cycle-stamped inputs and displays it records.
/// </summary>
internal sealed class FakeBoard
{
    private readonly PipeEnd _cable;
    private readonly FrameReader _reader = new();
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

    public FakeBoard(PipeEnd cable, string boardId, IEnumerable<int> allowed, IEnumerable<int>? inputOnly = null,
        FirmwareVariant variant = FirmwareVariant.Debug)
    {
        _cable = cable;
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
    public byte ProtocolVersion { get; init; } = Frame.ProtocolVersion;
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
    /// <summary>Cycles the clock issued.</summary>
    public uint Issued
    {
        get
        {
            lock (_gate)
                return _issued;
        }
    }

    public Task RunAsync(CancellationToken ct) => Task.Run(async () =>
    {
        var buffer = new byte[256];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try
            {
                n = await _cable.ReadAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (n == 0)
                return;
            var (frames, _) = _reader.Feed(buffer.AsSpan(0, n));
            foreach (var f in frames)
                await HandleAsync(f).ConfigureAwait(false);
        }
    }, CancellationToken.None);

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
        _session = false;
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

    private volatile bool _session;

    private async Task HandleAsync(Frame f)
    {
        // Firmware 0.2.0 (revision 1) needs a session for everything but HELLO; 0.1.0 answered regardless.
        if (Capabilities is not null && !_session && f.Type != MessageType.Hello)
        {
            await AckAsync(f.Seq, AckStatus.NoSession).ConfigureAwait(false);
            return;
        }
        switch (f.Type)
        {
            case MessageType.Hello:
                _session = true;
                var id = Encoding.ASCII.GetBytes(BoardId);
                byte[] body = [ProtocolVersion, 0, (byte)(Capabilities is null ? 1 : 2), 0, (byte)Variant, (byte)id.Length, .. id];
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
                await SendAsync(new Frame(MessageType.HelloReply, f.Seq, body)).ConfigureAwait(false);
                break;
            case MessageType.ConfigPin:
            {
                byte pin = f.Body[0];
                var mode = (PinMode)f.Body[1];
                if (!_allowed.Contains(pin) || (mode == PinMode.Output && _inputOnly.Contains(pin)))
                {
                    await AckAsync(f.Seq, AckStatus.PinNotAllowed).ConfigureAwait(false);
                    return;
                }
                _modes[pin] = mode;
                if (mode == PinMode.Output)
                    SetOutput(pin, f.Body[2] != 0);
                await AckAsync(f.Seq, AckStatus.Ok).ConfigureAwait(false);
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
                        await AckAsync(f.Seq, AckStatus.PinNotOutput).ConfigureAwait(false);
                        return;
                    }
                    SetOutput(pin, f.Body[2 + 2 * i] != 0);
                }
                break;
            case MessageType.Reset:
                Forget();
                Resets++;
                await AckAsync(f.Seq, AckStatus.Ok).ConfigureAwait(false);
                break;
            case MessageType.ClockStart when Capabilities is not null:
                await StartClockAsync(f).ConfigureAwait(false);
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
                    await AckAsync(f.Seq, AckStatus.BadArgument).ConfigureAwait(false);
                else if (issuedNow)
                    await ReportAsync(force: false).ConfigureAwait(false);
                break;
            }
            case MessageType.ClockStop when Capabilities is not null:
                StopClock();
                await ReportAsync(force: true).ConfigureAwait(false); // the final counters before the ACK
                await AckAsync(f.Seq, AckStatus.Ok).ConfigureAwait(false);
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
                await AckAsync(f.Seq, AckStatus.Ok).ConfigureAwait(false);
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
                await SendAsync(new Frame(MessageType.Pong, f.Seq, [])).ConfigureAwait(false);
                break;
            default:
                await AckAsync(f.Seq, AckStatus.UnknownType).ConfigureAwait(false);
                break;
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

    private async Task StartClockAsync(Frame f)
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
        await AckAsync(f.Seq, status).ConfigureAwait(false);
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

    private Task AckAsync(byte seq, AckStatus status) => SendAsync(new Frame(MessageType.Ack, NextSeq(), [seq, (byte)status]));

    private Task SendAsync(Frame f) => _cable.WriteAsync(f.Encode()).AsTask();
}
