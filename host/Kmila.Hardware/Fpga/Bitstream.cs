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

/// <summary>A port (direction 0 input, 1 output) or a watch, by the vector that holds it.</summary>
public sealed record FpgaSignal(string Name, int Vector, int Direction);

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
/// A «Kmila bitstream» (.kbit, format 1; docs/KVFPGA.md «Formato .kbit v1») being built: vectors with their initial
/// words, instructions in evaluation order, registers, memories, ports, watches and pins. <see cref="ToBytes"/> writes
/// it; checking that every index and width holds is the core's (kvfpga_open), which refuses a bad one with its cause.
/// </summary>
public sealed class Bitstream
{
    public const int FormatVersion = 1;
    public const int HeaderBytes = 64;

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
        byte[] nameBytes = Encoding.UTF8.GetBytes(names.ToString());
        int namesAt = HeaderBytes + body.Count * 4, pinsAt = namesAt + (nameBytes.Length + 3) / 4 * 4;
        int length = pinsAt + Pins.Count * 16;
        var image = new byte[length];
        var span = image.AsSpan();
        for (int i = 0; i < body.Count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(span[(HeaderBytes + i * 4)..], body[i]);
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
        "KBIT"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], FormatVersion);
        uint[] counts = [(uint)length, 0, (uint)_state.Count, (uint)_vectors.Count, (uint)Code.Count, (uint)Registers.Count, (uint)Memories.Count,
            (uint)WritePorts.Count, (uint)_memoryWords.Count, (uint)Ports.Count, (uint)Watches.Count, (uint)nameBytes.Length, (uint)Pins.Count, 0];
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
