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
        uint bytes = kvfpga_blocks_measure(fpga.Handle);
        _arena = Marshal.AllocHGlobal((nint)Math.Max(bytes, 8));
        var error = default(NativeFpga.Native.Error);
        _handle = kvfpga_blocks_open(fpga.Handle, _arena, bytes, ref error);
        if (_handle == IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_arena);
            throw new KvfpgaException($"{fpga.Origin}: {NativeFpga.Describe(error)}");
        }
    }

    /// <summary>One rising edge of <paramref name="clock"/>: sample the blocks, the design's edge, the blocks' edge, settle.</summary>
    public void RisingEdge(FpgaSignal clock, uint[] high)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        kvfpga_blocks_sample(_handle);
        _fpga.Set(clock, high);
        _fpga.Settle();
        var error = default(NativeFpga.Native.Error);
        int status = kvfpga_blocks_update(_handle, ref _io, ref error);
        if (_failure is { } failure)
        {
            _failure = null;
            throw new KvfpgaException($"{_fpga.Origin}: {failure.Message}") { Source = failure.Source };
        }
        if (status != 0) throw new KvfpgaException($"{_fpga.Origin}: {NativeFpga.Describe(error)}");
        _fpga.Settle();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Marshal.FreeHGlobal(_arena);
        foreach (var t in _transports) t?.Dispose();
    }

    // ---- From the core ----

    private uint Guard(uint block, string what, Func<IBlockTransport, uint> call)
    {
        if (_failure is not null || _transports[block] is not { } t) return 0;
        try
        {
            return call(t);
        }
        catch (Exception ex)
        {
            // Not across the native boundary: RisingEdge throws it, with the block and the call.
            _failure = new InvalidOperationException($"block {_fpga.Blocks[(int)block].Name}: its transport failed to {what}: {ex.Message}", ex);
            return 0;
        }
    }

    private uint Send(IntPtr user, uint block, IntPtr data, uint length, IntPtr dest) =>
        _transports[block] is null ? 1u : Guard(block, "send", t =>
        {
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, (int)length);
            var mac = new byte[dest == IntPtr.Zero ? 0 : 6];
            if (mac.Length > 0) Marshal.Copy(dest, mac, 0, 6);
            return t.Send(bytes, mac) ? 1u : 0u;
        });

    private uint Receive(IntPtr user, uint block, IntPtr data, uint capacity, IntPtr src) =>
        Guard(block, "receive", t =>
        {
            var bytes = new byte[capacity];
            var mac = new byte[6];
            int n = Math.Clamp(t.Receive(bytes, mac), 0, (int)capacity);
            Marshal.Copy(bytes, 0, data, n);
            Marshal.Copy(mac, 0, src, 6);
            return (uint)n;
        });

    private uint Status(IntPtr user, uint block) => Guard(block, "report its state", t => t.Status());

    private void Pwm(IntPtr user, uint block, uint duty, uint enable) => Guard(block, "set the PWM", t => { t.Pwm(duty, enable != 0); return 0; });

    // ---- Native ----

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint SendFn(IntPtr user, uint block, IntPtr data, uint length, IntPtr dest);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ReceiveFn(IntPtr user, uint block, IntPtr data, uint capacity, IntPtr src);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint StatusFn(IntPtr user, uint block);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PwmFn(IntPtr user, uint block, uint duty, uint enable);

    [StructLayout(LayoutKind.Sequential)]
    private struct Io
    {
        public IntPtr User, Send, Receive, Status, Pwm;
    }

    private const string Library = "kvfpga";
    [DllImport(Library)] private static extern uint kvfpga_blocks_measure(IntPtr f);
    [DllImport(Library)] private static extern IntPtr kvfpga_blocks_open(IntPtr f, IntPtr arena, uint arenaBytes, ref NativeFpga.Native.Error error);
    [DllImport(Library)] private static extern void kvfpga_blocks_sample(IntPtr b);
    [DllImport(Library)] private static extern int kvfpga_blocks_update(IntPtr b, ref Io io, ref NativeFpga.Native.Error error);
}
