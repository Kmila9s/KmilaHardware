using System.Runtime.InteropServices;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Fpga;

/// <summary>A step of a run as it is recorded and replayed (kvfpga_record.h KVFPGA_STEP_*).</summary>
public enum FpgaStep : uint
{
    PowerUp = 1,
    Rise = 2,
    Fall = 3,
    /// <summary>An input changed between edges (or in a run without a clock), settled.</summary>
    Settle = 4,
}

/// <summary>
/// A run of a <see cref="NativeFpga"/> on the PC recorded as the board records one (HW-E7, docs/GRABACION.md): the
/// native recorder (kvfpga_record.h), its buffer in native memory. <see cref="FpgaDriver"/> calls it around each step;
/// <see cref="Drain"/> takes what it wrote.
/// </summary>
public sealed class FpgaRecorder : IDisposable
{
    private readonly NativeFpga _fpga;
    private readonly IntPtr _arena, _handle;
    private readonly byte[] _chunk = new byte[4096];
    private ulong _drained;  // the stream's bytes handed out: the next read starts there and releases them
    private bool _disposed;

    /// <param name="fpga">The design, opened and with its blocks already opened (if it has any).</param>
    /// <param name="kbitCrc">The CRC32 of the .kbit it was opened from: the replay refuses another.</param>
    /// <param name="clock">The clock the run drives; null in a run without one.</param>
    /// <param name="checkEvery">Cycles between checks of the outputs' CRC; 0: only at the end.</param>
    /// <param name="bufferBytes">The recorder's buffer: <see cref="Drain"/> before it fills, or the recording stops there.</param>
    /// <param name="host">Up to 16 bytes the recording keeps for whoever made it (the board: its run and firmware).</param>
    public FpgaRecorder(NativeFpga fpga, uint kbitCrc, FpgaSignal? clock, int checkEvery, int bufferBytes, ReadOnlySpan<byte> host = default)
    {
        if (host.Length > 16) throw new ArgumentOutOfRangeException(nameof(host), host.Length, "a recording keeps at most 16 host bytes");
        _fpga = fpga;
        var info = new NativeFpga.Native.RecordInfo
        {
            KbitCrc = kbitCrc,
            ClockPort = clock is null ? uint.MaxValue : (uint)fpga.IndexOf(clock),
            CheckEvery = (uint)checkEvery,
            HostLength = (uint)host.Length,
            Host = new byte[16],
        };
        host.CopyTo(info.Host);
        uint bytes = NativeFpga.Native.kvfpga_recorder_measure(fpga.Handle, (uint)bufferBytes);
        _arena = Marshal.AllocHGlobal((nint)bytes);
        var error = default(NativeFpga.Native.Error);
        _handle = NativeFpga.Native.kvfpga_recorder_open(fpga.Handle, _arena, bytes, (uint)bufferBytes, ref info, ref error);
        if (_handle == IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_arena);
            NativeFpga.Check(error.Code == 0 ? -1 : error.Code, error, $"{fpga.Origin}, its recorder");
        }
    }

    public void Input(FpgaSignal port, uint[] words) =>
        NativeFpga.Native.kvfpga_recorder_input(Live(), (uint)_fpga.IndexOf(port), words, (uint)words.Length);

    public void Step(FpgaStep step) => NativeFpga.Native.kvfpga_recorder_step(Live(), (uint)step);

    public void Settled() => NativeFpga.Native.kvfpga_recorder_settled(Live());

    /// <summary>The run ended: the last check and the end record.</summary>
    public void End() => NativeFpga.Native.kvfpga_recorder_end(Live());

    /// <summary>The recording's state and the cycles it holds (where it filled, when full).</summary>
    public FpgaRecordState State(out ulong cycles) => (FpgaRecordState)NativeFpga.Native.kvfpga_recorder_state(Live(), out cycles);

    /// <summary>Hands every byte written since the last call to <paramref name="take"/>, in chunks; their total.</summary>
    public int Drain(Action<ReadOnlySpan<byte>> take)
    {
        int total = 0;
        while (true)
        {
            var error = default(NativeFpga.Native.Error);
            NativeFpga.Check(NativeFpga.Native.kvfpga_recorder_read(Live(), _drained, _chunk, (uint)_chunk.Length, out uint n, ref error),
                error, $"{_fpga.Origin}, its recorder");
            if (n == 0) return total;
            take(_chunk.AsSpan(0, (int)n));
            _drained += n;
            total += (int)n;
        }
    }

    // The recorder's io around the blocks' own (kvfpga_recorder_io copies it).
    internal IntPtr Around(ref NativeBlocks.Io io) => NativeFpga.Native.kvfpga_recorder_io(Live(), ref io);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Marshal.FreeHGlobal(_arena);
    }

    private IntPtr Live() => _disposed ? throw new ObjectDisposedException(nameof(FpgaRecorder)) : _handle;
}

/// <summary>
/// A design driven step by step the way the board's runner drives it (firmware/lib/kmila_fpga FpgaRunner): inputs,
/// power-up, the clock's edges (with the blocks at the rising one) and settles between edges; each step recorded when
/// there is a <see cref="FpgaRecorder"/>, so the run replays the same (kvfpga_replay drives the core in this order).
/// </summary>
public sealed class FpgaDriver(NativeFpga fpga, FpgaSignal? clock, NativeBlocks? blocks, FpgaRecorder? recorder)
{
    private static readonly uint[] Low = [0], High = [1];

    /// <summary>Rising edges so far.</summary>
    public long Cycles { get; private set; }

    /// <summary>The clock low and the inputs <paramref name="inputs"/> set, then the power-up.</summary>
    public void PowerUp(IEnumerable<(FpgaSignal Port, uint[] Words)> inputs)
    {
        if (clock is not null) fpga.Set(clock, Low);
        foreach (var (port, words) in inputs) Set(port, words);
        recorder?.Step(FpgaStep.PowerUp);
        fpga.PowerUp();
        recorder?.Settled();
    }

    /// <summary>An input (not the clock), recorded.</summary>
    public void Set(FpgaSignal port, uint[] words)
    {
        fpga.Set(port, words);
        recorder?.Input(port, words);
    }

    public void Rise()
    {
        var c = Clock();
        Cycles++;
        recorder?.Step(FpgaStep.Rise);
        if (blocks is null)
        {
            fpga.Set(c, High);
            fpga.Settle();
        }
        else
            blocks.RisingEdge(c, recorder);
        recorder?.Settled();
    }

    public void Fall()
    {
        var c = Clock();
        recorder?.Step(FpgaStep.Fall);
        fpga.Set(c, Low);
        fpga.Settle();
        recorder?.Settled();
    }

    /// <summary>The inputs set since the last step, settled without an edge.</summary>
    public void Settle()
    {
        recorder?.Step(FpgaStep.Settle);
        fpga.Settle();
        recorder?.Settled();
    }

    private FpgaSignal Clock() => clock ?? throw new InvalidOperationException($"{fpga.Origin}: a run without a clock has no edges.");
}
