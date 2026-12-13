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
/// without hardware. It records every level it was told to drive.
/// </summary>
internal sealed class FakeBoard
{
    private readonly PipeEnd _cable;
    private readonly FrameReader _reader = new();
    private readonly HashSet<int> _allowed;
    private readonly HashSet<int> _inputOnly;
    private readonly Dictionary<byte, PinMode> _modes = [];
    private readonly Lock _gate = new();
    private byte _seq;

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

    private async Task HandleAsync(Frame f)
    {
        switch (f.Type)
        {
            case MessageType.Hello:
                var id = Encoding.ASCII.GetBytes(BoardId);
                byte[] body = [ProtocolVersion, 0, 1, 0, (byte)Variant, (byte)id.Length, .. id];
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
                _modes.Clear();
                lock (_gate)
                    Outputs.Clear();
                Resets++;
                await AckAsync(f.Seq, AckStatus.Ok).ConfigureAwait(false);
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

    /// <summary>A copy of <see cref="History"/> taken under the board's lock.</summary>
    public List<(byte Pin, bool High)> HistorySnapshot()
    {
        lock (_gate)
            return [.. History];
    }

    private Task SendInputAsync(byte pin)
    {
        var body = new byte[6];
        body[0] = pin;
        body[1] = InputLevels.TryGetValue(pin, out bool high) && high ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(2), (uint)Environment.TickCount);
        return SendAsync(new Frame(MessageType.Input, _seq++, body));
    }

    private Task AckAsync(byte seq, AckStatus status) => SendAsync(new Frame(MessageType.Ack, _seq++, [seq, (byte)status]));

    private Task SendAsync(Frame f) => _cable.WriteAsync(f.Encode()).AsTask();
}
