using System.Buffers.Binary;
using System.Text;

namespace Kmila.Hardware.Fpga;

/// <summary>The virtual FPGA's operations (docs/KVFPGA.md «Instrucciones»; core/src/kvfpga.cpp runs them).</summary>
public enum FpgaOp : byte
{
    Copy = 0x01, Ext = 0x02,
    Not = 0x10, And = 0x11, Or = 0x12, Xor = 0x13, Xnor = 0x14,
    Add = 0x20, Sub = 0x21, Neg = 0x22, Mul = 0x23,
    DivU = 0x24, DivS = 0x25, ModU = 0x26, ModS = 0x27, DivFloor = 0x28, ModFloor = 0x29,
    Eq = 0x30, Ne = 0x31, LtU = 0x32, LtS = 0x33, LeU = 0x34, LeS = 0x35,
    RedAnd = 0x40, RedOr = 0x41, RedXor = 0x42,
    Shl = 0x50, ShrU = 0x51, ShrS = 0x52, Shift = 0x53, Sel = 0x54,
    Mux = 0x60,
    MemRead = 0x70,
}

/// <summary>Which operands an operation reads besides a (core/src/kvfpga.cpp, <c>shape_of</c>, keeps the same table).</summary>
public static class FpgaOps
{
    public static bool ReadsB(this FpgaOp op) => op is FpgaOp.And or FpgaOp.Or or FpgaOp.Xor or FpgaOp.Xnor
        or FpgaOp.Add or FpgaOp.Sub or FpgaOp.Mul or FpgaOp.DivU or FpgaOp.DivS or FpgaOp.ModU or FpgaOp.ModS
        or FpgaOp.DivFloor or FpgaOp.ModFloor or FpgaOp.Eq or FpgaOp.Ne or FpgaOp.LtU or FpgaOp.LtS or FpgaOp.LeU
        or FpgaOp.LeS or FpgaOp.Shl or FpgaOp.ShrU or FpgaOp.ShrS or FpgaOp.Shift or FpgaOp.Sel or FpgaOp.Mux;

    public static bool ReadsC(this FpgaOp op) => op == FpgaOp.Mux;
}

/// <summary>Instruction flags: bit 0 a signed operand (EXT's a, SHIFT's and SEL's b); bit 1 SHIFT fills with a's sign.</summary>
[Flags]
public enum FpgaOpFlags : byte { None = 0, Signed = 1, FillSign = 2 }

public readonly record struct FpgaInstruction(FpgaOp Op, FpgaOpFlags Flags, int Y, int A, int B = 0, int C = 0, uint P0 = 0, uint P1 = 0, uint P2 = 0);

[Flags]
public enum RegisterFlags : uint { None = 0, Rising = 1, AsyncReset = 2, ResetHigh = 4, Latch = 8 }

/// <summary>A flip-flop (or a latch, with <see cref="RegisterFlags.Latch"/>: <see cref="Trigger"/> is its enable).</summary>
public readonly record struct FpgaRegister(int Trigger, int TriggerBit, int D, int Q, RegisterFlags Flags, int Reset = 0, int ResetBit = 0, int ResetValue = 0);

public readonly record struct FpgaMemory(int Width, int Rows, uint Offset, int FirstWord);

public readonly record struct FpgaWritePort(int Memory, int Clock, int ClockBit, bool Rising, int Enable, int Address, int Data);

/// <summary>A port (<see cref="FpgaDirection"/>) or a watch, by the vector that holds it.</summary>
public sealed record FpgaSignal(string Name, int Vector, int Direction);

/// <summary>
/// A port's direction in the .kbit (kvfpga.h KVFPGA_DIR_*). <see cref="FromBlock"/> and <see cref="ToBlock"/> are a
/// board block's ports (format 2, HW-E6): the host writes what the block drives into the design and reads what the
/// design drives into it, at each edge (D-HW31). <see cref="TriState"/> and <see cref="Inout"/> have an enable (format
/// 4, D-HW38): the host reads a tri-state output's data and enable, and writes an inout's outside value, whose data
/// and enable it reads (<see cref="FpgaTriState"/>).
/// </summary>
public static class FpgaDirection
{
    public const int Input = 0, Output = 1, FromBlock = 3, ToBlock = 4, TriState = 5, Inout = 6;

    /// <summary>A port the design drives out, with or without an enable: an output, a tri-state output or an inout.</summary>
    public static bool DesignDrives(int direction) => direction is Output or TriState or Inout;

    /// <summary>A port whose value is set from outside the design (not by a block): an input, or an inout's outside value.</summary>
    public static bool TakesValue(int direction) => direction is Input or Inout;

    /// <summary>A port with an enable, which releases its bits ('Z'): a tri-state output or an inout (format 4).</summary>
    public static bool HasEnable(int direction) => direction is TriState or Inout;
}

/// <summary>
/// A port with an enable (format 4, D-HW38/D-HW39): <see cref="Data"/> and <see cref="Enable"/> are vectors of the
/// port's width; a bit with enable 0 is released ('Z'). For a <see cref="FpgaDirection.TriState"/> port the data is
/// the port's own vector; for an <see cref="FpgaDirection.Inout"/>, the port's vector is the outside value.
/// </summary>
public readonly record struct FpgaTriState(int Port, int Data, int Enable);

/// <summary>What a block's parameter holds: a generic's number or text, or a board pin from the map.</summary>
public enum FpgaParamKind : ushort { Number = 0, Text = 1, Pin = 2 }

/// <summary>A block's parameter (docs/KVFPGA.md «Bloques»): a generic (<see cref="Number"/> or <see cref="Text"/>) or a pin (<see cref="Gpio"/> and its <see cref="FpgaPin.Flags"/>).</summary>
public sealed record FpgaBlockParam(string Name, FpgaParamKind Kind, long Number = 0, string? Text = null, int Gpio = 0, uint PinFlags = 0)
{
    public static FpgaBlockParam Of(string name, long number) => new(name, FpgaParamKind.Number, number);

    public static FpgaBlockParam Of(string name, string text) => new(name, FpgaParamKind.Text, Text: text);

    /// <summary>A pin parameter's flag beyond FpgaPin's: the block reads the pin (UART rx); without it, it drives it.</summary>
    public const uint PinInput = 8;

    public static FpgaBlockParam OfPin(string name, int gpio, uint flags) => new(name, FpgaParamKind.Pin, Gpio: gpio, PinFlags: flags);

    public override string ToString() => Kind switch
    {
        FpgaParamKind.Text => $"{Name}=\"{Text}\"",
        FpgaParamKind.Pin => $"{Name}=GPIO{Gpio}",
        _ => $"{Name}={Number}",
    };
}

/// <summary>
/// A board's block (format 2, HW-E6; docs/BLOQUES.md): the library cell it is (<see cref="Type"/>, e.g. kmila_uart), the
/// instance in the design, its <see cref="PortCount"/> ports from <see cref="FirstPort"/> (each
/// <see cref="FpgaDirection.FromBlock"/> or <see cref="FpgaDirection.ToBlock"/>) and its parameters.
/// </summary>
public sealed record FpgaBlock(string Type, string Name, int FirstPort, int PortCount, IReadOnlyList<FpgaBlockParam> Params);

/// <summary>
/// A board pin bound to one bit of a port (only in a .kbit for a board, HW-E5): its polarity, and an input's pull.
/// Its flags in the .kbit: bit 0 active low, bit 1 pull-up, bit 2 pull-down (docs/KVFPGA.md «Pines»).
/// </summary>
public readonly record struct FpgaPin(int Port, int Bit, int Gpio, bool ActiveLow, Boards.Pull Pull = Boards.Pull.None)
{
    private const uint ActiveLowFlag = 1, PullUpFlag = 2, PullDownFlag = 4;

    public uint Flags => (ActiveLow ? ActiveLowFlag : 0) | (Pull == Boards.Pull.Up ? PullUpFlag : 0) | (Pull == Boards.Pull.Down ? PullDownFlag : 0);

    /// <summary>The pin as the .kbit keeps it: <see cref="Flags"/> read back.</summary>
    public static FpgaPin FromFlags(int port, int bit, int gpio, uint flags) =>
        new(port, bit, gpio, (flags & ActiveLowFlag) != 0,
            (flags & PullUpFlag) != 0 ? Boards.Pull.Up : (flags & PullDownFlag) != 0 ? Boards.Pull.Down : Boards.Pull.None);
}

/// <summary>A signal FPGA_WATCH numbers: a port, a watch, or the pad of a pin of the .kbit (GPIOn, one bit).</summary>
public sealed record FpgaWatchSignal(ushort Number, string Name, int Width);

/// <summary>
/// A «Kmila bitstream» (.kbit; docs/KVFPGA.md «Formato .kbit») being built: vectors with their initial words,
/// instructions in evaluation order, registers, memories, ports, watches, pins and the board's blocks.
/// <see cref="ToBytes"/> writes it as format 1 when it has no blocks (byte for byte what every board since 0.5.0 runs),
/// as format 2 when it has, and as format 4 when a port has an enable (<see cref="TriStates"/>, D-HW39); checking that
/// every index and width holds is the core's (kvfpga_open), which refuses a bad one with its cause.
/// </summary>
public sealed class Bitstream
{
    public const int FormatVersion = 1;
    public const int BlocksFormatVersion = 2;
    public const int TriStateFormatVersion = 4;  // 3 is not used: cores since HW-E6 refuse it as unknown (D-HW39)

    /// <summary>The format a .kbit's header gives (after its magic "KBIT"); null when the bytes are not a .kbit.</summary>
    public static int? FormatOf(ReadOnlySpan<byte> image) =>
        image.Length >= 6 && image[..4].SequenceEqual(Magic) ? BinaryPrimitives.ReadUInt16LittleEndian(image[4..]) : null;

    private static ReadOnlySpan<byte> Magic => "KBIT"u8;
    public const int HeaderBytes = 64;
    public const int BlocksHeaderBytes = 72;

    private readonly List<(int Word, int Width)> _vectors = [];
    private readonly List<uint> _state = [];
    private readonly List<uint> _memoryWords = [];

    public List<FpgaInstruction> Code { get; } = [];
    public List<FpgaRegister> Registers { get; } = [];
    public List<FpgaMemory> Memories { get; } = [];
    public List<FpgaWritePort> WritePorts { get; } = [];
    public List<FpgaSignal> Ports { get; } = [];
    public List<FpgaSignal> Watches { get; } = [];
    public List<FpgaPin> Pins { get; } = [];
    public List<FpgaBlock> Blocks { get; } = [];

    /// <summary>The ports with an enable, in port order (format 4).</summary>
    public List<FpgaTriState> TriStates { get; } = [];

    /// <summary>The format <see cref="ToBytes"/> writes: 4 with a port with an enable, 2 with a block, otherwise 1.</summary>
    public int Format => TriStates.Count > 0 ? TriStateFormatVersion : Blocks.Count > 0 ? BlocksFormatVersion : FormatVersion;

    public int Width(int vector) => _vectors[vector].Width;

    /// <summary>The vector's initial words (what it holds at power-up).</summary>
    public uint[] InitialWords(int vector)
    {
        var (word, width) = _vectors[vector];
        return _state.GetRange(word, WordsOf(width)).ToArray();
    }

    /// <summary>A new vector of <paramref name="width"/> bits whose words start as <paramref name="initial"/> (0 beyond).</summary>
    public int AddVector(int width, ReadOnlySpan<uint> initial = default)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "a vector has at least one bit");
        int words = WordsOf(width), word = _state.Count;
        for (int i = 0; i < words; i++)
            _state.Add(i < initial.Length ? initial[i] : 0);
        _state[^1] &= TopMask(width);
        _vectors.Add((word, width));
        return _vectors.Count - 1;
    }

    /// <summary>Sets bit <paramref name="bit"/> of the vector's initial value (a register's power-up value).</summary>
    public void SetInitialBit(int vector, int bit, bool one)
    {
        var (word, width) = _vectors[vector];
        if (bit >= width)
            throw new ArgumentOutOfRangeException(nameof(bit), bit, $"vector {vector} has {width} bits");
        int at = word + bit / 32;
        uint mask = 1u << (bit % 32);
        _state[at] = one ? _state[at] | mask : _state[at] & ~mask;
    }

    /// <summary>A memory of <paramref name="rows"/> × <paramref name="width"/> bits, row 0 at address <paramref name="offset"/>.</summary>
    public int AddMemory(int width, int rows, uint offset, Func<int, int, bool> initialBit)
    {
        int words = WordsOf(width), first = _memoryWords.Count;
        for (int r = 0; r < rows; r++)
            for (int w = 0; w < words; w++)
            {
                uint v = 0;
                for (int b = 0; b < 32 && w * 32 + b < width; b++)
                    if (initialBit(r, w * 32 + b))
                        v |= 1u << b;
                _memoryWords.Add(v);
            }
        Memories.Add(new FpgaMemory(width, rows, offset, first));
        return Memories.Count - 1;
    }

    public void Emit(FpgaOp op, int y, int a, int b = 0, int c = 0, FpgaOpFlags flags = FpgaOpFlags.None, uint p0 = 0, uint p1 = 0, uint p2 = 0) =>
        Code.Add(new FpgaInstruction(op, flags, y, a, b, c, p0, p1, p2));

    public byte[] ToBytes()
    {
        var names = new StringBuilder();
        uint nameEnd = 0;
        (uint Off, uint Len) Name(string n)
        {
            uint off = nameEnd, len = (uint)Encoding.UTF8.GetByteCount(n);
            names.Append(n);
            nameEnd += len;
            return (off, len);
        }
        var body = new List<uint>();
        foreach (var (word, width) in _vectors)
            body.AddRange([(uint)word, (uint)width]);
        body.AddRange(_state);
        foreach (var i in Code)
            body.AddRange([(uint)i.Op | (uint)i.Flags << 8, (uint)i.Y, (uint)i.A, (uint)i.B, (uint)i.C, i.P0, i.P1, i.P2]);
        foreach (var r in Registers)
            body.AddRange([(uint)r.Trigger, (uint)r.TriggerBit, (uint)r.D, (uint)r.Q, (uint)r.Flags, (uint)r.Reset, (uint)r.ResetBit, (uint)r.ResetValue]);
        foreach (var m in Memories)
            body.AddRange([(uint)m.Width, (uint)m.Rows, m.Offset, (uint)m.FirstWord]);
        foreach (var w in WritePorts)
            body.AddRange([(uint)w.Memory, (uint)w.Clock, (uint)w.ClockBit, w.Rising ? 1u : 0u, (uint)w.Enable, (uint)w.Address, (uint)w.Data, 0]);
        body.AddRange(_memoryWords);
        foreach (var p in Ports)
        {
            var (off, len) = Name(p.Name);
            body.AddRange([(uint)p.Vector, (uint)p.Direction, off, len]);
        }
        foreach (var w in Watches)
        {
            var (off, len) = Name(w.Name);
            body.AddRange([(uint)w.Vector, off, len]);
        }
        int format = Format;
        bool extended = format >= BlocksFormatVersion;  // formats 2 and 4: the 72-byte header, blocks and parameters
        int headerBytes = extended ? BlocksHeaderBytes : HeaderBytes;
        var blockWords = new List<uint>();
        var paramWords = new List<uint>();
        foreach (var b in Blocks)
        {
            var (typeOff, typeLen) = Name(b.Type);
            var (nameOff, nameLen) = Name(b.Name);
            blockWords.AddRange([typeOff, typeLen, nameOff, nameLen, (uint)b.FirstPort, (uint)b.PortCount, (uint)paramWords.Count / 4, (uint)b.Params.Count]);
            foreach (var p in b.Params)
            {
                var (keyOff, keyLen) = Name(p.Name);
                var (a, c) = p.Kind switch
                {
                    FpgaParamKind.Text => Name(p.Text ?? ""),
                    FpgaParamKind.Pin => ((uint)p.Gpio, p.PinFlags),
                    _ => (unchecked((uint)p.Number), unchecked((uint)(p.Number >> 32))),
                };
                paramWords.AddRange([keyOff, keyLen | (uint)p.Kind << 16, a, c]);
            }
        }
        byte[] nameBytes = Encoding.UTF8.GetBytes(names.ToString());
        int namesAt = headerBytes + body.Count * 4, pinsAt = namesAt + (nameBytes.Length + 3) / 4 * 4;
        int blocksAt = pinsAt + Pins.Count * 16;
        int length = blocksAt + (blockWords.Count + paramWords.Count + TriStates.Count * 4) * 4;
        var image = new byte[length];
        var span = image.AsSpan();
        for (int i = 0; i < body.Count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(span[(headerBytes + i * 4)..], body[i]);
        nameBytes.CopyTo(span[namesAt..]);
        for (int i = 0; i < Pins.Count; i++)
        {
            var p = Pins[i];
            var at = span[(pinsAt + i * 16)..];
            BinaryPrimitives.WriteUInt32LittleEndian(at, (uint)p.Port);
            BinaryPrimitives.WriteUInt32LittleEndian(at[4..], (uint)p.Bit);
            BinaryPrimitives.WriteUInt32LittleEndian(at[8..], (uint)p.Gpio);
            BinaryPrimitives.WriteUInt32LittleEndian(at[12..], p.Flags);
        }
        var driverWords = TriStates.SelectMany(d => new[] { (uint)d.Port, (uint)d.Data, (uint)d.Enable, 0u });
        uint[] tail = [.. blockWords, .. paramWords, .. driverWords];
        for (int i = 0; i < tail.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(span[(blocksAt + i * 4)..], tail[i]);
        Magic.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], (ushort)format);
        if (extended)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span[HeaderBytes..], (uint)Blocks.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(span[(HeaderBytes + 4)..], (uint)paramWords.Count / 4);
        }
        uint[] counts = [(uint)length, 0, (uint)_state.Count, (uint)_vectors.Count, (uint)Code.Count, (uint)Registers.Count, (uint)Memories.Count,
            (uint)WritePorts.Count, (uint)_memoryWords.Count, (uint)Ports.Count, (uint)Watches.Count, (uint)nameBytes.Length, (uint)Pins.Count,
            (uint)TriStates.Count];  // format 4's drivers, in what formats 1 and 2 keep reserved (0)
        for (int i = 0; i < counts.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(span[(8 + i * 4)..], counts[i]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], Crc32.Compute(span[16..]));
        return image;
    }

    public static int WordsOf(int width) => (width + 31) / 32;

    public static uint TopMask(int width) => width % 32 == 0 ? uint.MaxValue : (1u << (width % 32)) - 1;
}

/// <summary>CRC32 (IEEE 802.3, as zlib), the .kbit header's checksum; the same table as core/src/kvfpga.cpp.</summary>
public static class Crc32
{
    private static readonly uint[] Nibble =
    [
        0x00000000, 0x1DB71064, 0x3B6E20C8, 0x26D930AC, 0x76DC4190, 0x6B6B51F4, 0x4DB26158, 0x5005713C,
        0xEDB88320, 0xF00F9344, 0xD6D6A3E8, 0xCB61B38C, 0x9B64C2B0, 0x86D3D2D4, 0xA00AE278, 0xBDBDF21C,
    ];

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint c = uint.MaxValue;
        foreach (byte b in data)
        {
            c ^= b;
            c = c >> 4 ^ Nibble[c & 15];
            c = c >> 4 ^ Nibble[c & 15];
        }
        return ~c;
    }
}
