using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Fpga;

/// <summary>The virtual FPGA core refused a bitstream or stopped (its kvfpga_describe sentence, with where).</summary>
public sealed class KvfpgaException(string message) : Exception(message);

/// <summary>
/// The virtual FPGA core (core/, kvfpga.h) running a .kbit in this process (M-FPGA-Kmila, V3). The image and the arena
/// live in native memory, freed on <see cref="Dispose"/> (or by the finalizer when it was forgotten). Every refusal or stop of the core becomes a
/// <see cref="KvfpgaException"/> with the core's own sentence and <c>origin</c> (rule 25).
/// </summary>
public sealed class NativeFpga : IDisposable
{
    private const string Library = "kvfpga";
    private readonly string _origin;
    private IntPtr _image, _arena;
    private readonly IntPtr _handle;
    private readonly Dictionary<int, int> _widths = [];  // by vector, for the ports and watches
    private readonly Dictionary<int, (FpgaSignal Data, FpgaSignal Enable)> _drivers = [];  // by port index, see DriverOf

    static NativeFpga() => NativeLibrary.SetDllImportResolver(typeof(NativeFpga).Assembly, Resolve);

    private NativeFpga(string origin, IntPtr image, IntPtr arena, IntPtr handle)
    {
        _origin = origin;
        _image = image;
        _arena = arena;
        _handle = handle;
        Ports = Signals(Native.kvfpga_port_count(handle), Native.kvfpga_port);
        Watches = Signals(Native.kvfpga_watch_count(handle), Native.kvfpga_watch);
        TriStates = ReadTriStates();
        foreach (var t in TriStates)
        {
            string name = Ports[t.Port].Name;
            _drivers[t.Port] = (new FpgaSignal($"{name} (data)", t.Data, FpgaDirection.Output),
                                new FpgaSignal($"{name} (enable)", t.Enable, FpgaDirection.Output));
        }
        var pins = new List<FpgaPin>();
        for (uint i = 0, n = Native.kvfpga_pin_count(handle); i < n; i++)
        {
            Native.kvfpga_pin(handle, i, out var p);
            pins.Add(FpgaPin.FromFlags((int)p.Port, (int)p.Bit, (int)p.Gpio, p.Flags));
        }
        Pins = pins;
        Blocks = ReadBlocks(handle);
        WatchSignals =
        [
            .. Ports.Concat(Watches).Select((s, k) => new FpgaWatchSignal((ushort)k, s.Name, Width(s))),
            .. Pins.Select((p, k) => new FpgaWatchSignal((ushort)(Ports.Count + Watches.Count + k), $"GPIO{p.Gpio}", 1)),
        ];
    }

    ~NativeFpga() => Free();

    /// <summary>
    /// The ports, in the bitstream's order: inputs and outputs, a board block's ports, tri-state outputs and inouts
    /// (<see cref="FpgaDirection"/>).
    /// </summary>
    public IReadOnlyList<FpgaSignal> Ports { get; }

    public IReadOnlyList<FpgaSignal> Watches { get; }

    /// <summary>
    /// The data and enable of each port with one, in port order (format 4, D-HW38): a tri-state output's and an inout's.
    /// None in formats 1 and 2.
    /// </summary>
    public IReadOnlyList<FpgaTriState> TriStates { get; }

    /// <summary>
    /// The data and the enable of <paramref name="port"/>, each a vector of its width to <see cref="Read(FpgaSignal)"/>;
    /// null for a port without an enable. A bit with enable 0 is released ('Z'); an inout's own vector is the outside
    /// value (<see cref="Set"/>), and the design reads its pad, enable ? data : outside.
    /// </summary>
    public (FpgaSignal Data, FpgaSignal Enable)? DriverOf(FpgaSignal port) =>
        _drivers.TryGetValue(IndexOf(port), out var d) ? d : null;

    /// <summary>
    /// <paramref name="port"/>'s value as text, most significant bit first: what the design drives, with 'Z' where a port
    /// with an enable releases a bit (an inout's outside value is <see cref="Read(FpgaSignal)"/>).
    /// </summary>
    public string Text(FpgaSignal port)
    {
        int width = Width(port);
        return DriverOf(port) is var (data, enable) ? FpgaBits.ToText(Read(data), Read(enable), width) : FpgaBits.ToText(Read(port), width);
    }

    /// <summary>The board pins of the image (a .kbit built for a board with <c>fpga build --map</c>; none otherwise).</summary>
    public IReadOnlyList<FpgaPin> Pins { get; }

    /// <summary>The board's blocks of the image (format 2; none in format 1), each over its ports in <see cref="Ports"/>.</summary>
    public IReadOnlyList<FpgaBlock> Blocks { get; }

    /// <summary>
    /// FPGA_WATCH's numbering on the board (docs/PROTOCOLO.md): the ports, then the watches, then the pads of the pins
    /// (named GPIOn, one bit each).
    /// </summary>
    public IReadOnlyList<FpgaWatchSignal> WatchSignals { get; }

    /// <summary>
    /// The block types the native core runs (kvfpga_blocks.h), with their ports in .kbit order: what
    /// <see cref="HardBlocks"/> must say too (a test compares them).
    /// </summary>
    public static IReadOnlyList<HardBlock> NativeBlockTypes()
    {
        var types = new List<HardBlock>();
        for (uint i = 0, n = Native.kvfpga_block_type_count(); i < n; i++)
        {
            var t = Marshal.PtrToStructure<Native.BlockTypeInfo>(Native.kvfpga_block_type(i));
            var ports = new List<BlockPort>();
            for (int k = 0; k < t.PortCount; k++)
            {
                var p = Marshal.PtrToStructure<Native.BlockPortInfo>(t.Ports + k * Marshal.SizeOf<Native.BlockPortInfo>());
                ports.Add(new BlockPort(Marshal.PtrToStringUTF8(p.Name)!, p.ToBlock != 0 ? BlockPortDirection.In : BlockPortDirection.Out,
                    (int)p.Width, Marshal.PtrToStringUTF8(p.WidthGeneric)));
            }
            // Only the ports are the native table's to say: the rest stays empty here.
            types.Add(new HardBlock(Marshal.PtrToStringUTF8(t.Name)!, "", [], ports, []));
        }
        return types;
    }

    /// <summary>Opens <paramref name="image"/> (<paramref name="origin"/> names it in errors), at its initial state.</summary>
    public static NativeFpga Open(byte[] image, string origin)
    {
        var error = default(Native.Error);
        // Native memory is aligned for the core (the image at 4 bytes, the arena at 8): malloc's alignment.
        IntPtr imageAt = Marshal.AllocHGlobal(Math.Max(image.Length, 1)), arenaAt = IntPtr.Zero;
        try
        {
            Marshal.Copy(image, 0, imageAt, image.Length);
            Check(Native.kvfpga_measure(imageAt, (uint)image.Length, out uint arena, ref error), error, origin);
            arenaAt = Marshal.AllocHGlobal((nint)arena);
            IntPtr handle = Native.kvfpga_open(imageAt, (uint)image.Length, arenaAt, arena, ref error);
            if (handle == IntPtr.Zero)
                Check(error.Code == 0 ? -1 : error.Code, error, origin);
            return new NativeFpga(origin, imageAt, arenaAt, handle);
        }
        catch
        {
            // The handle was never made: its memory goes back before the error travels on.
            Marshal.FreeHGlobal(imageAt);
            if (arenaAt != IntPtr.Zero) Marshal.FreeHGlobal(arenaAt);
            throw;
        }
    }

    /// <summary>What names this design in errors (its file).</summary>
    public string Origin => _origin;

    /// <summary>The core's handle, for <see cref="NativeBlocks"/>.</summary>
    internal IntPtr Handle => Live();

    /// <summary>The port named <paramref name="name"/>, case ignored as in VHDL; null when there is none.</summary>
    public FpgaSignal? FindPort(string name) =>
        Ports.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public FpgaSignal Port(string name) =>
        FindPort(name) ?? throw new KvfpgaException($"{_origin}: the design has no port {name}; it has {string.Join(", ", Ports.Select(p => p.Name))}.");

    /// <summary>The port, watch or pad (GPIOn) named <paramref name="name"/>, in any case; null when the design has none.</summary>
    public FpgaWatchSignal? FindWatchSignal(string name) =>
        WatchSignals.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The number FPGA_WATCH (and FPGA_RUN's clock port) gives the signal named <paramref name="name"/>, case ignored.</summary>
    public ushort WatchNumber(string name) =>
        FindWatchSignal(name)?.Number ??
        throw new KvfpgaException($"{_origin}: the design has no port, watch or pin {name}; it has {string.Join(", ", WatchSignals.Select(s => s.Name))}.");

    public int Width(FpgaSignal signal) =>
        _widths.TryGetValue(signal.Vector, out int width) ? width : (int)Native.kvfpga_read(Live(), (uint)signal.Vector, null, 0);

    /// <summary>
    /// Sets an input, a block's output or an inout's outside value (bit 0 in bit 0 of <c>words[0]</c>); it takes effect at
    /// the next <see cref="Settle"/>.
    /// </summary>
    public void Set(FpgaSignal input, uint[] words)
    {
        int index = IndexOf(input);
        var error = default(Native.Error);
        int status = Native.kvfpga_set_input(Live(), (uint)index, words, (uint)words.Length, ref error);
        if (status != 0) Check(status, error, $"{_origin}, input {input.Name}");
    }

    /// <summary>Evaluates until stable: logic, resets, latches and every clock edge since the last settle.</summary>
    public void Settle()
    {
        var error = default(Native.Error);
        Check(Native.kvfpga_settle(Live(), ref error), error, _origin);
    }

    /// <summary>
    /// Like <see cref="Settle"/>, but the inputs set since opening or <see cref="Reset"/> are their power-up values: no
    /// clock edge is taken (a testbench's values at time 0, a board's pins when it starts).
    /// </summary>
    public void PowerUp()
    {
        var error = default(Native.Error);
        Check(Native.kvfpga_power_up(Live(), ref error), error, _origin);
    }

    public uint[] Read(FpgaSignal signal)
    {
        var words = new uint[Bitstream.WordsOf(Width(signal))];
        Read(signal, words);
        return words;
    }

    /// <summary>Reads into <paramref name="words"/> (as many words as it holds): no allocation, for a loop.</summary>
    public void Read(FpgaSignal signal, uint[] words) =>
        Native.kvfpga_read(Live(), (uint)signal.Vector, words, (uint)words.Length);

    /// <summary>Back to the initial state (power-up), inputs included.</summary>
    public void Reset()
    {
        var error = default(Native.Error);
        Check(Native.kvfpga_reset(Live(), ref error), error, _origin);
    }

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        if (_arena == IntPtr.Zero) return;
        Marshal.FreeHGlobal(_arena);
        Marshal.FreeHGlobal(_image);
        _arena = _image = IntPtr.Zero;
    }

    private IntPtr Live() => _arena != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(NativeFpga), $"{_origin} was closed.");

    /// <summary>The port's index in the bitstream: FPGA_RUN's clock port.</summary>
    public int IndexOf(FpgaSignal port)
    {
        for (int i = 0; i < Ports.Count; i++)
            if (Ports[i] == port) return i;
        throw new KvfpgaException($"{_origin}: {port.Name} is not one of this design's ports.");
    }

    private static string Text(IntPtr at, uint length)
    {
        var bytes = new byte[length];
        if (length > 0) Marshal.Copy(at, bytes, 0, (int)length);
        return Encoding.UTF8.GetString(bytes);
    }

    private List<FpgaTriState> ReadTriStates()
    {
        var list = new List<FpgaTriState>();
        for (int i = 0; i < Ports.Count; i++)
        {
            if (Native.kvfpga_driver(_handle, (uint)i, out var d) != 0) continue;  // a port without an enable (E_DIRECTION)
            list.Add(new FpgaTriState(i, (int)d.Data, (int)d.Enable));
            int width = _widths[Ports[i].Vector];  // data and enable have the port's width (checked at open)
            _widths[(int)d.Data] = width;
            _widths[(int)d.Enable] = width;
        }
        return list;
    }

    private static List<FpgaBlock> ReadBlocks(IntPtr handle)
    {
        var blocks = new List<FpgaBlock>();
        for (uint i = 0, n = Native.kvfpga_block_count(handle); i < n; i++)
        {
            Native.kvfpga_block(handle, i, out var b);
            var ps = new List<FpgaBlockParam>((int)b.ParamCount);
            for (uint k = b.FirstParam; k < b.FirstParam + b.ParamCount; k++)
            {
                Native.kvfpga_param(handle, k, out var p);
                string name = Text(p.Name, p.NameLen);
                ps.Add((FpgaParamKind)p.Kind switch
                {
                    FpgaParamKind.Text => FpgaBlockParam.Of(name, Text(p.Text, p.TextLen)),
                    FpgaParamKind.Pin => FpgaBlockParam.OfPin(name, (int)p.Value, p.Flags),
                    _ => FpgaBlockParam.Of(name, p.Value),
                });
            }
            blocks.Add(new FpgaBlock(Text(b.Type, b.TypeLen), Text(b.Name, b.NameLen), (int)b.FirstPort, (int)b.PortCount, ps));
        }
        return blocks;
    }

    private delegate int SignalGetter(IntPtr f, uint index, out Native.SignalInfo info);

    private List<FpgaSignal> Signals(uint count, SignalGetter get)
    {
        var list = new List<FpgaSignal>((int)count);
        for (uint i = 0; i < count; i++)
        {
            get(_handle, i, out var info);
            list.Add(new FpgaSignal(Text(info.Name, info.NameLen), (int)info.Vector, (int)info.Direction));
            _widths[(int)info.Vector] = (int)info.Width;
        }
        return list;
    }

    internal static void Check(int status, Native.Error error, string origin)
    {
        if (status == 0) return;
        throw new KvfpgaException($"{origin}: {Describe(error)}.");
    }

    /// <summary>
    /// The core's sentence for an error (kvfpga_describe): also for one a board reports in FPGA_STATUS_REPLY, which runs
    /// the same core. A PC without the native library gets the error's numbers and why they are not words.
    /// </summary>
    public static string Describe(FpgaCoreError e)
    {
        try
        {
            return Describe(new Native.Error { Code = e.Code, Kind = e.Kind, Index = e.Index, Field = e.Field, Op = e.Op, Expected = e.Expected, Got = e.Got });
        }
        catch (DllNotFoundException ex)
        {
            return $"core error {e.Code} (kind {e.Kind}, index {e.Index}, field {e.Field}, operation {e.Op}, expected {e.Expected}, " +
                   $"got {e.Got}; this PC cannot word it: {ex.Message})";
        }
    }

    internal static string Describe(Native.Error error)
    {
        var text = new byte[512];
        uint length = Native.kvfpga_describe(ref error, text, (uint)text.Length);
        return Encoding.UTF8.GetString(text, 0, (int)Math.Min(length, (uint)text.Length - 1));
    }

    /// <summary>
    /// The library next to this assembly (where Kmila.Hardware's build copies it), else the system's search. Missing,
    /// it says how to build it (core/README.md).
    /// </summary>
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Library) return IntPtr.Zero;
        string file = OperatingSystem.IsWindows() ? "kvfpga.dll" : OperatingSystem.IsMacOS() ? "libkvfpga.dylib" : "libkvfpga.so";
        string here = Path.Combine(AppContext.BaseDirectory, file);
        if (NativeLibrary.TryLoad(here, out IntPtr handle) || NativeLibrary.TryLoad(file, assembly, path, out handle))
            return handle;
        throw new DllNotFoundException(
            $"The virtual FPGA's native library ({file}) is not in {AppContext.BaseDirectory} nor on the system's library path. " +
            "Kmila.Hardware builds it from core/ when CMake and a C++ compiler are installed (macOS: brew install cmake; " +
            "Debian/Ubuntu: apt install cmake g++); then build again (core/README.md).");
    }

    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Error
        {
            public int Code;
            public uint Kind, Index, Field, Op, Expected, Got;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PinInfo
        {
            public uint Port, Bit, Gpio, Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BlockPortInfo
        {
            public IntPtr Name;
            public uint ToBlock, Width;
            public IntPtr WidthGeneric;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BlockTypeInfo
        {
            public IntPtr Name;
            public uint PortCount;
            public IntPtr Ports;
            public uint MaxPacket;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BlockInfo
        {
            public uint FirstPort, PortCount, FirstParam, ParamCount, TypeLen, NameLen;
            public IntPtr Type, Name;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ParamInfo
        {
            public uint Kind, NameLen;
            public IntPtr Name;
            public long Value;
            public uint Flags, TextLen;
            public IntPtr Text;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SignalInfo
        {
            public uint Vector, Direction, Width, NameLen;
            public IntPtr Name;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DriverInfo
        {
            public uint Data, Enable;
        }

        [DllImport(Library)] public static extern int kvfpga_measure(IntPtr image, uint length, out uint arenaBytes, ref Error error);
        [DllImport(Library)] public static extern IntPtr kvfpga_open(IntPtr image, uint length, IntPtr arena, uint arenaBytes, ref Error error);
        [DllImport(Library)] public static extern int kvfpga_reset(IntPtr f, ref Error error);
        // The board's blocks (kvfpga_blocks.h, NativeBlocks).
        [DllImport(Library)] public static extern uint kvfpga_blocks_measure(IntPtr f);
        [DllImport(Library)] public static extern IntPtr kvfpga_blocks_open(IntPtr f, IntPtr arena, uint arenaBytes, ref Error error);
        [DllImport(Library)] public static extern int kvfpga_blocks_edge(IntPtr b, uint clockPort, ref NativeBlocks.Io io, ref Error error);
        [DllImport(Library)] public static extern uint kvfpga_port_count(IntPtr f);
        [DllImport(Library)] public static extern int kvfpga_port(IntPtr f, uint index, out SignalInfo info);
        [DllImport(Library)] public static extern uint kvfpga_watch_count(IntPtr f);
        [DllImport(Library)] public static extern int kvfpga_watch(IntPtr f, uint index, out SignalInfo info);
        [DllImport(Library)] public static extern uint kvfpga_pin_count(IntPtr f);
        [DllImport(Library)] public static extern int kvfpga_pin(IntPtr f, uint index, out PinInfo info);
        [DllImport(Library)] public static extern uint kvfpga_block_type_count();
        [DllImport(Library)] public static extern IntPtr kvfpga_block_type(uint index);
        [DllImport(Library)] public static extern uint kvfpga_block_count(IntPtr f);
        [DllImport(Library)] public static extern int kvfpga_block(IntPtr f, uint index, out BlockInfo info);
        [DllImport(Library)] public static extern int kvfpga_param(IntPtr f, uint index, out ParamInfo info);
        [DllImport(Library)] public static extern int kvfpga_driver(IntPtr f, uint port, out DriverInfo info);
        [DllImport(Library)] public static extern int kvfpga_set_input(IntPtr f, uint port, uint[] words, uint wordCount, ref Error error);
        [DllImport(Library)] public static extern int kvfpga_settle(IntPtr f, ref Error error);
        [DllImport(Library)] public static extern int kvfpga_power_up(IntPtr f, ref Error error);
        [DllImport(Library)] public static extern uint kvfpga_read(IntPtr f, uint vector, uint[]? words, uint wordCount);
        [DllImport(Library)] public static extern uint kvfpga_describe(ref Error error, byte[] text, uint size);
        // The blocks' edge through another io (a recorder's, kvfpga_recorder_io).
        [DllImport(Library, EntryPoint = "kvfpga_blocks_edge")] public static extern int kvfpga_blocks_edge_through(IntPtr b, uint clockPort, IntPtr io, ref Error error);

        // Recording and replay (kvfpga_record.h, FpgaRecorder, FpgaReplay).
        [StructLayout(LayoutKind.Sequential)]
        public struct RecordInfo
        {
            public uint KbitCrc, ClockPort, CheckEvery, HostLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] Host;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ReplayReport
        {
            public ulong Cycles, Recorded, Checked;
            public uint Checks, End, Used;
            public RecordInfo Info;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ReplayStepFn(IntPtr user, ulong cycles, uint step);

        [DllImport(Library)] public static extern uint kvfpga_recorder_measure(IntPtr f, uint bufferBytes);
        [DllImport(Library)] public static extern IntPtr kvfpga_recorder_open(IntPtr f, IntPtr arena, uint arenaBytes, uint bufferBytes, ref RecordInfo info, ref Error error);
        [DllImport(Library)] public static extern void kvfpga_recorder_input(IntPtr r, uint port, uint[] words, uint wordCount);
        // Called around every step: short, never blocking nor calling back, so without the GC transition.
        [DllImport(Library), SuppressGCTransition] public static extern void kvfpga_recorder_step(IntPtr r, uint step);
        [DllImport(Library), SuppressGCTransition] public static extern void kvfpga_recorder_settled(IntPtr r);
        [DllImport(Library)] public static extern IntPtr kvfpga_recorder_io(IntPtr r, ref NativeBlocks.Io inner);
        [DllImport(Library)] public static extern void kvfpga_recorder_end(IntPtr r);
        [DllImport(Library)] public static extern int kvfpga_recorder_read(IntPtr r, ulong from, byte[] output, uint capacity, out uint length, ref Error error);
        [DllImport(Library)] public static extern int kvfpga_record_info_of(byte[] stream, uint length, out RecordInfo info, ref Error error);
        [DllImport(Library)] public static extern uint kvfpga_replay_measure(IntPtr f);
        [DllImport(Library)] public static extern int kvfpga_replay(IntPtr f, IntPtr arena, uint arenaBytes, uint kbitCrc, byte[] stream, uint length,
                                                                   ReplayStepFn? step, IntPtr user, out ReplayReport report, ref Error error);
    }
}
