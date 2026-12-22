using System.Runtime.InteropServices;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// What a block sends and receives on the PC (HW-E6 E6.4, docs/BLOQUES.md «En la PC»): a virtual transport in place of
/// the board's driver. The edge logic is the native core's (kvfpga_blocks.h); this is only the far side.
/// </summary>
public interface IBlockTransport : IDisposable
{
    /// <summary>A packet the design finished (the UART: one byte). False: busy, the block offers it again next edge.</summary>
    bool Send(ReadOnlySpan<byte> data, ReadOnlySpan<byte> dest);

    /// <summary>The next packet received (the UART: the bytes waiting) into <paramref name="data"/>; its length, 0 when none.</summary>
    int Receive(Span<byte> data, Span<byte> src);

    /// <summary>The state and events since the last call (<see cref="BlockIo"/>).</summary>
    uint Status();

    /// <summary>A PWM's duty and enable, when they change.</summary>
    void Pwm(uint duty, bool enable) { }
}

/// <summary>The bits of <see cref="IBlockTransport.Status"/> (kvfpga_blocks.h KVFPGA_IO_*).</summary>
public static class BlockIo
{
    public const uint Link = 1, TxDone = 2, TxOk = 4, Overrun = 8;
}

/// <summary>
/// The board's blocks of a <see cref="NativeFpga"/> run on the PC: the native edge logic (kvfpga_blocks) with a
/// transport per block. <see cref="RisingEdge"/> is one rising edge as the board takes it (D-HW31). A transport that
/// throws does not cross into the core: the failure comes back from <see cref="RisingEdge"/> naming the block.
/// </summary>
public sealed class NativeBlocks : IDisposable
{
    private readonly NativeFpga _fpga;
    private readonly IBlockTransport?[] _transports;
    private readonly IntPtr _arena, _handle;
    // The callbacks stay referenced here for as long as the core may call them.
    private readonly SendFn _send;
    private readonly ReceiveFn _receive;
    private readonly StatusFn _status;
    private readonly PwmFn _pwm;
    private Io _io;  // passed by reference to the core
    // What crosses to and from a transport, reused at every edge: it grows to the longest packet the core asks for.
    private byte[] _packet = [];
    private readonly byte[] _mac = new byte[6];
    private Exception? _failure;
    private bool _disposed;

    /// <summary>
    /// Opens the blocks of <paramref name="fpga"/> with <paramref name="transports"/> by instance name (case ignored); a
    /// block without one sends nowhere and receives nothing.
    /// </summary>
    public NativeBlocks(NativeFpga fpga, IReadOnlyDictionary<string, IBlockTransport> transports)
    {
        _fpga = fpga;
        foreach (var name in transports.Keys.Where(k => !fpga.Blocks.Any(b => string.Equals(b.Name, k, StringComparison.OrdinalIgnoreCase))))
            throw new KvfpgaException($"{fpga.Origin}: the design has no block {name}; its blocks are " +
                                      (fpga.Blocks.Count == 0 ? "none." : string.Join(", ", fpga.Blocks.Select(b => $"{b.Name} ({b.Type})")) + "."));
        _transports = [.. fpga.Blocks.Select(b => transports.FirstOrDefault(t => string.Equals(t.Key, b.Name, StringComparison.OrdinalIgnoreCase)).Value)];
        _send = Send;
        _receive = Receive;
        _status = Status;
        _pwm = Pwm;
        _io = new Io
        {
            Send = Marshal.GetFunctionPointerForDelegate(_send),
            Receive = Marshal.GetFunctionPointerForDelegate(_receive),
            Status = Marshal.GetFunctionPointerForDelegate(_status),
            Pwm = Marshal.GetFunctionPointerForDelegate(_pwm),
        };
        uint bytes = NativeFpga.Native.kvfpga_blocks_measure(fpga.Handle);
        _arena = Marshal.AllocHGlobal((nint)Math.Max(bytes, 8));
        var error = default(NativeFpga.Native.Error);
        _handle = NativeFpga.Native.kvfpga_blocks_open(fpga.Handle, _arena, bytes, ref error);
        if (_handle == IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_arena);
            throw new KvfpgaException($"{fpga.Origin}: {NativeFpga.Describe(error)}");
        }
    }

    /// <summary>
    /// One rising edge of the input <paramref name="clock"/> as the board takes it (kvfpga_blocks_edge): the blocks
    /// sample the design, the design takes its edge, then the blocks take theirs. The falling edge is the caller's.
    /// With <paramref name="recorder"/>, what the transports answer is recorded (docs/GRABACION.md).
    /// </summary>
    public void RisingEdge(FpgaSignal clock, FpgaRecorder? recorder = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var error = default(NativeFpga.Native.Error);
        int status = recorder is null
            ? NativeFpga.Native.kvfpga_blocks_edge(_handle, (uint)_fpga.IndexOf(clock), ref _io, ref error)
            : NativeFpga.Native.kvfpga_blocks_edge_through(_handle, (uint)_fpga.IndexOf(clock), recorder.Around(ref _io), ref error);
        if (_failure is { } failure)
        {
            _failure = null;
            throw new KvfpgaException($"{_fpga.Origin}: {failure.Message}") { Source = failure.Source };
        }
        if (status != 0) throw new KvfpgaException($"{_fpga.Origin}: {NativeFpga.Describe(error)}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Marshal.FreeHGlobal(_arena);
        foreach (var t in _transports) t?.Dispose();
    }

    // ---- From the core ----

    // A transport that throws does not cross into the core: RisingEdge throws it, with the block and the call.
    private uint Fail(uint block, string what, Exception ex)
    {
        _failure = new InvalidOperationException($"block {_fpga.Blocks[(int)block].Name}: its transport failed to {what}: {ex.Message}", ex);
        return 0;
    }

    private void Room(uint bytes)
    {
        if (_packet.Length < bytes) _packet = new byte[bytes];
    }

    private IBlockTransport? Transport(uint block) => _failure is null ? _transports[block] : null;

    private uint Send(IntPtr user, uint block, IntPtr data, uint length, IntPtr dest)
    {
        if (_failure is null && _transports[block] is null) return 1;  // nobody listens: taken and dropped
        if (Transport(block) is not { } t) return 0;
        try
        {
            Room(length);
            Marshal.Copy(data, _packet, 0, (int)length);
            int mac = dest == IntPtr.Zero ? 0 : 6;
            if (mac > 0) Marshal.Copy(dest, _mac, 0, 6);
            return t.Send(_packet.AsSpan(0, (int)length), _mac.AsSpan(0, mac)) ? 1u : 0u;
        }
        catch (Exception ex)
        {
            return Fail(block, "send", ex);
        }
    }

    private uint Receive(IntPtr user, uint block, IntPtr data, uint capacity, IntPtr src)
    {
        if (Transport(block) is not { } t) return 0;
        try
        {
            Room(capacity);
            Array.Clear(_mac);
            int n = Math.Clamp(t.Receive(_packet.AsSpan(0, (int)capacity), _mac), 0, (int)capacity);
            if (n == 0) return 0;
            Marshal.Copy(_packet, 0, data, n);
            Marshal.Copy(_mac, 0, src, 6);
            return (uint)n;
        }
        catch (Exception ex)
        {
            return Fail(block, "receive", ex);
        }
    }

    private uint Status(IntPtr user, uint block)
    {
        if (Transport(block) is not { } t) return 0;
        try
        {
            return t.Status();
        }
        catch (Exception ex)
        {
            return Fail(block, "report its state", ex);
        }
    }

    private void Pwm(IntPtr user, uint block, uint duty, uint enable)
    {
        if (Transport(block) is not { } t) return;
        try
        {
            t.Pwm(duty, enable != 0);
        }
        catch (Exception ex)
        {
            Fail(block, "set the PWM", ex);
        }
    }

    // ---- Native ----

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint SendFn(IntPtr user, uint block, IntPtr data, uint length, IntPtr dest);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ReceiveFn(IntPtr user, uint block, IntPtr data, uint capacity, IntPtr src);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint StatusFn(IntPtr user, uint block);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PwmFn(IntPtr user, uint block, uint duty, uint enable);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Io
    {
        public IntPtr User, Send, Receive, Status, Pwm;
    }
}
