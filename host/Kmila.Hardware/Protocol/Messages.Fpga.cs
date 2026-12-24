using System.Buffers.Binary;
using System.Globalization;

namespace Kmila.Hardware.Protocol;

/// <summary>How the board's FPGA gets its clock (revision 3, FPGA_RUN).</summary>
public enum FpgaRunMode : byte
{
    /// <summary>The board's timer toggles the clock port at the given frequency.</summary>
    Timer = 0,
    /// <summary>One cycle after another, as fast as the board goes.</summary>
    Fastest = 1,
    /// <summary>No generated clock: the design is evaluated continuously with its pins (a clock on a pin is one more input).</summary>
    Free = 2,
}

/// <summary>Where the board's FPGA stands (FPGA_STATUS_REPLY).</summary>
public enum FpgaBoardState : byte
{
    /// <summary>No bitstream kept: the board is only a bridge.</summary>
    Empty = 0,
    /// <summary>A bitstream is kept and not running.</summary>
    Stopped = 1,
    Running = 2,
}

/// <summary>Whether the board runs its bitstream at power-up.</summary>
public enum FpgaAutorunState : byte
{
    Off = 0,
    /// <summary>On, for the bitstream it keeps now.</summary>
    ThisBitstream = 1,
    /// <summary>Given for another bitstream (loaded before this one): it does nothing until given again.</summary>
    OtherBitstream = 2,
}

/// <summary>The last problem the board met with its FPGA (docs/PROTOCOLO.md, «FPGA en la placa»).</summary>
public enum FpgaProblem : byte
{
    None = 0,
    ChunkOutOfOrder = 1,
    NoLoadStarted = 2,
    LoadIncomplete = 3,
    CrcMismatch = 4,
    CoreRefused = 5,
    FlashFull = 6,
    RamFull = 7,
    FlashFailed = 8,
    NothingStored = 9,
    PinNotAllowed = 10,
    ClockPortNotInput = 11,
    PinInUse = 12,
    WatchTooLong = 13,
    RunFailed = 14,
    BlocksNeedClock = 15,
    BlockPinNotAllowed = 16,
    BlockFailedToStart = 17,
    BlockPinInUse = 18,
}

/// <summary>The 10 bytes of FPGA_RUN (and of FPGA_AUTORUN): mode, clock port (0xFF: none), millihertz, cycles (0: no limit).</summary>
public sealed record FpgaRunSettings(FpgaRunMode Mode, byte ClockPort, uint MilliHz, uint Cycles)
{
    public const byte NoClock = 0xFF;

    /// <summary>The run in words: «the board's timer at 4 Hz on port 0, 100 cycles», «as fast as the board goes…», «free…».</summary>
    public string Describe()
    {
        string limit = Cycles == 0 ? "" : $", {Cycles} cycles";
        return Mode switch
        {
            FpgaRunMode.Timer => string.Create(CultureInfo.InvariantCulture, $"the board's timer at {MilliHz / 1000.0:0.###} Hz on port {ClockPort}{limit}"),
            FpgaRunMode.Fastest => $"as fast as the board goes, clock on port {ClockPort}{limit}",
            _ => "free, with no generated clock (inputs only)",
        };
    }
}

/// <summary>Where a board's recording stands (FPGA_RECORD_REPLY, revision 5); the values of kvfpga_record.h.</summary>
public enum FpgaRecordState : byte
{
    /// <summary>The last run did not record (or no design has run since the board started or the design was loaded).</summary>
    None = 0,
    Recording = 1,
    /// <summary>The run ended and its recording with it: what is waiting is its last bytes.</summary>
    Ended = 2,
    /// <summary>The buffer filled at <see cref="FpgaRecordReply.Cycles"/>: the run went on, the recording stopped there.</summary>
    Full = 3,
}

/// <summary>FPGA_RECORD_REPLY: the recording's state, its cycles, the bytes still waiting after these, and these.</summary>
public sealed record FpgaRecordReply(FpgaRecordState State, ulong Cycles, uint Pending, byte[] Data)
{
    /// <summary>The recording is all read: it no longer grows (ended, full or none) and nothing of it waits on the board.</summary>
    public bool Done => Pending == 0 && State != FpgaRecordState.Recording;
}

/// <summary>A kvfpga_error as the board's core gave it (code 0: the problem did not come from the core).</summary>
public sealed record FpgaCoreError(int Code, uint Kind, uint Index, uint Field, uint Op, uint Expected, uint Got);

/// <summary>FPGA_STATUS_REPLY: the board's FPGA, its memory and the last problem it met.</summary>
public sealed record FpgaBoardStatus(
    FpgaBoardState State,
    uint Size,
    uint Crc32,
    ulong Cycles,
    FpgaRunSettings Run,
    FpgaAutorunState Autorun,
    ushort Ports,
    ushort Watches,
    uint ArenaBytes,
    uint HeapFree,
    uint HeapLargestBlock,
    uint FlashSpace,
    FpgaProblem Problem,
    uint Expected,
    uint Got,
    FpgaCoreError Core);

/// <summary>One signal of FPGA_WATCH_REPLY: its index (ports, then watches) and its words (bit 0 in bit 0 of the first).</summary>
public sealed record FpgaWatchValue(ushort Signal, uint[] Words);

/// <summary>FPGA_WATCH_REPLY: the values of the asked signals, all from the same instant, between two cycles.</summary>
public sealed record FpgaWatchReply(ulong Cycles, IReadOnlyList<FpgaWatchValue> Values);

public static partial class Messages
{
    /// <summary>The bytes of a bitstream one FPGA_LOAD carries at most (the body is the offset and the chunk).</summary>
    public const int FpgaMaxChunk = Frame.MaxBody - 4;
    public const int FpgaStatusBody = 85;

    public static Frame FpgaLoadBegin(byte seq, uint size, uint crc32)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(body, size);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), crc32);
        return new Frame(MessageType.FpgaLoadBegin, seq, body);
    }

    public static Frame FpgaLoad(byte seq, uint offset, ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length is 0 or > FpgaMaxChunk)
            throw new ArgumentOutOfRangeException(nameof(chunk), chunk.Length, $"an FPGA_LOAD carries 1 to {FpgaMaxChunk} bytes of the bitstream");
        var body = new byte[4 + chunk.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body, offset);
        chunk.CopyTo(body.AsSpan(4));
        return new Frame(MessageType.FpgaLoad, seq, body);
    }

    public static Frame FpgaLoadEnd(byte seq) => new(MessageType.FpgaLoadEnd, seq, []);

    public static Frame FpgaRun(byte seq, FpgaRunSettings run) => new(MessageType.FpgaRun, seq, RunBytes(run));

    /// <summary>FPGA_RUN with its byte «record» (revision 5): 1 records the run; 0 is the same as the 10 bytes alone.</summary>
    public static Frame FpgaRun(byte seq, FpgaRunSettings run, bool record) =>
        new(MessageType.FpgaRun, seq, [.. RunBytes(run), record ? (byte)1 : (byte)0]);

    /// <summary>
    /// FPGA_RECORD_READ (revision 5): the recording's stream from byte <paramref name="from"/>, the count of bytes the PC
    /// holds; the board releases those before it and keeps these until the next read, so a reply lost is read again.
    /// </summary>
    public static Frame FpgaRecordRead(byte seq, ulong from)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(body, from);
        return new(MessageType.FpgaRecordRead, seq, body);
    }

    public const int FpgaRecordHeader = 13;

    public static FpgaRecordReply ParseFpgaRecordReply(Frame f)
    {
        Expect(f, MessageType.FpgaRecordReply, minLength: FpgaRecordHeader);
        var state = f.Body[0] <= (byte)FpgaRecordState.Full
            ? (FpgaRecordState)f.Body[0]
            : throw Bad(f, $"has recording state {f.Body[0]}; it is 0 (none), 1 (recording), 2 (ended) or 3 (full)");
        return new FpgaRecordReply(state, BinaryPrimitives.ReadUInt64LittleEndian(f.Body.AsSpan(1)),
            BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(9)), f.Body[FpgaRecordHeader..]);
    }

    /// <summary>FPGA_RUN's body without revision 5's «record» byte: mode, clock port, millihertz and cycles.</summary>
    public const int FpgaRunBody = 10;

    /// <summary>FPGA_RUN's 10 bytes (as a board keeps them in its recording's first record, docs/GRABACION.md).</summary>
    public static FpgaRunSettings ReadRun(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= FpgaRunBody && bytes[0] <= (byte)FpgaRunMode.Free
            ? new FpgaRunSettings((FpgaRunMode)bytes[0], bytes[1], BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes[6..]))
            : throw new InvalidDataException($"{Convert.ToHexStringLower(bytes)} are not FPGA_RUN's 10 bytes (mode 0 to 2, then clock port, millihertz and cycles).");

    public static Frame FpgaStop(byte seq) => new(MessageType.FpgaStop, seq, []);

    public static Frame FpgaStatus(byte seq) => new(MessageType.FpgaStatus, seq, []);

    /// <summary>FPGA_AUTORUN: run the kept bitstream at power-up with <paramref name="run"/>, or (null) not.</summary>
    public static Frame FpgaAutorun(byte seq, FpgaRunSettings? run) =>
        new(MessageType.FpgaAutorun, seq, run is null ? [0] : [1, .. RunBytes(run)]);

    public static Frame FpgaErase(byte seq) => new(MessageType.FpgaErase, seq, []);

    /// <summary>FPGA_WATCH: the signals to read, by index (the design's ports, then its watches, in the .kbit's order).</summary>
    public static Frame FpgaWatch(byte seq, IReadOnlyList<ushort> signals)
    {
        if (signals.Count is 0 || 1 + 2 * signals.Count > Frame.MaxBody)
            throw new ArgumentOutOfRangeException(nameof(signals), signals.Count, $"an FPGA_WATCH asks for 1 to {(Frame.MaxBody - 1) / 2} signals");
        var body = new byte[1 + 2 * signals.Count];
        body[0] = (byte)signals.Count;
        for (int i = 0; i < signals.Count; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1 + 2 * i), signals[i]);
        return new Frame(MessageType.FpgaWatch, seq, body);
    }

    public static FpgaBoardStatus ParseFpgaStatusReply(Frame f)
    {
        Expect(f, MessageType.FpgaStatusReply, exactLength: FpgaStatusBody);
        byte[] b = f.Body;
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        var state = f.Body[0] <= (byte)FpgaBoardState.Running
            ? (FpgaBoardState)f.Body[0]
            : throw Bad(f, $"has state {f.Body[0]}; it is 0 (empty), 1 (stopped) or 2 (running)");
        var autorun = f.Body[27] <= (byte)FpgaAutorunState.OtherBitstream
            ? (FpgaAutorunState)f.Body[27]
            : throw Bad(f, $"has autorun {f.Body[27]}; it is 0 (off), 1 (this bitstream) or 2 (another one)");
        return new FpgaBoardStatus(
            state,
            U32(1),
            U32(5),
            BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(9)),
            ParseRun(f, 17),
            autorun,
            BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(28)),
            BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(30)),
            U32(32),
            U32(36),
            U32(40),
            U32(44),
            (FpgaProblem)f.Body[48],
            U32(49),
            U32(53),
            new FpgaCoreError((int)U32(57), U32(61), U32(65), U32(69), U32(73), U32(77), U32(81)));
    }

    public static FpgaWatchReply ParseFpgaWatchReply(Frame f)
    {
        Expect(f, MessageType.FpgaWatchReply, minLength: 9);
        var r = new BodyReader(f);
        ulong cycles = r.U64("cycle count");
        int n = r.U8("signal count");
        var values = new List<FpgaWatchValue>(n);
        for (int i = 0; i < n; i++)
        {
            ushort signal = r.U16($"signal #{i} of {n}");
            var w = new uint[r.U8($"signal {signal}'s word count")];
            for (int k = 0; k < w.Length; k++)
                w[k] = r.U32($"word {k} of signal {signal}");
            values.Add(new FpgaWatchValue(signal, w));
        }
        r.End();
        return new FpgaWatchReply(cycles, values);
    }

    /// <summary>The board's autorun in words: off, on for the .kbit it keeps, or given for another one.</summary>
    public static string Describe(FpgaAutorunState autorun) => autorun switch
    {
        FpgaAutorunState.ThisBitstream => "on, for the .kbit the board keeps",
        FpgaAutorunState.OtherBitstream => "given for another .kbit (no effect until given again)",
        _ => "off",
    };

    /// <summary>
    /// The board's last FPGA problem as a sentence: what happened, with the numbers the board gave and what to do.
    /// <paramref name="describeCore"/> turns the core's error into its sentence (NativeFpga.Describe on the PC).
    /// </summary>
    public static string DescribeFpgaProblem(FpgaBoardStatus s, Func<FpgaCoreError, string> describeCore) => s.Problem switch
    {
        FpgaProblem.None => "no problem",
        FpgaProblem.ChunkOutOfOrder => $"the board expected the chunk at byte {s.Expected} and got one at byte {s.Got}: load it again from the start",
        FpgaProblem.NoLoadStarted => "the board got a chunk or the end of a load without its start (FPGA_LOAD_BEGIN): load it again from the start",
        FpgaProblem.LoadIncomplete => $"the load ended after {s.Got} of the {s.Expected} bytes announced: load it again",
        FpgaProblem.CrcMismatch => $"the bitstream's CRC32 on the board is 0x{s.Got:x8}, not the 0x{s.Expected:x8} announced (bytes changed on the way): load it again",
        FpgaProblem.CoreRefused => $"the board's FPGA core refused the bitstream: {describeCore(s.Core)}",
        FpgaProblem.FlashFull => $"the bitstream has {s.Got} bytes and the board's flash has room for {s.Expected}",
        FpgaProblem.RamFull => $"the design needs {s.Got} bytes of RAM (bitstream and arena) and the board's largest free block has {s.Expected}",
        FpgaProblem.FlashFailed => $"the board's flash moved {s.Got} of {s.Expected} bytes: load it again; if it repeats, erase it (kmila-board fpga erase)",
        FpgaProblem.NothingStored => "the board keeps no bitstream: load one first (kmila-board fpga load)",
        FpgaProblem.PinNotAllowed => $"pin #{s.Expected} of the bitstream is GPIO{s.Got}, which this board reserves or does not have, or cannot drive in that direction: build it again with this board's map (kmila-board fpga build --map)",
        FpgaProblem.ClockPortNotInput => $"the clock port {s.Got} is not a 1-bit input of the design (it has {s.Expected} ports)",
        FpgaProblem.PinInUse => $"pin #{s.Expected} of the bitstream is GPIO{s.Got}, which the bridge is using (a pin binding, the board clock or a display): end that bridge run first",
        FpgaProblem.WatchTooLong => $"the answer would take {s.Got} bytes and a frame holds {s.Expected}: ask for fewer signals at a time",
        FpgaProblem.RunFailed => $"the design stopped on the board: {describeCore(s.Core)}",
        FpgaProblem.BlocksNeedClock => $"the design has {s.Expected} board blocks, and a block takes its edge with the design's clock (docs/BLOQUES.md, D-HW31): run it with a clock (kmila-board fpga run --clock), not in free mode",
        FpgaProblem.BlockPinNotAllowed => $"block #{s.Expected} of the bitstream has its pin on GPIO{s.Got}, which this board reserves or does not have, cannot use in that pin's role, or gives to another port or block: choose another pin in the map's \"blocks\" and build it again (kmila-board fpga build --map)",
        FpgaProblem.BlockFailedToStart => $"block #{s.Expected}'s driver did not start on the board (esp_err_t 0x{s.Got:x}{EspError(s.Got)}): see docs/BLOQUES.md for what each block takes; the debug firmware's log (kmila-board monitor) names it",
        FpgaProblem.BlockPinInUse => $"block #{s.Expected} of the bitstream has its pin on GPIO{s.Got}, which the bridge is using (a pin binding, the board clock or a display): end that bridge run first",
        _ => $"problem {(byte)s.Problem} (a firmware newer than this host?), expected {s.Expected}, got {s.Got}",
    };

    /// <summary>The ESP-IDF error a block's driver gave, as the board's blocks meet them (esp_err.h), after ", ".</summary>
    private static string EspError(uint code) => code switch
    {
        0xFFFFFFFF => ", ESP_FAIL: the peripheral refused its settings (a PWM's FREQ_HZ × 2^RES_BITS beyond what its clock divides to?)",
        0x101 => ", ESP_ERR_NO_MEM: the board ran out of RAM for the driver",
        0x102 => ", ESP_ERR_INVALID_ARG: a generic or pin the peripheral does not take",
        0x103 => ", ESP_ERR_INVALID_STATE: the peripheral was already in use",
        0x105 => ", ESP_ERR_NOT_FOUND: the board has no free peripheral of that kind left (2 UARTs, 4 PWM timers, 8 PWM channels)",
        0x106 => ", ESP_ERR_NOT_SUPPORTED: this firmware does not drive that block type",
        _ => "",
    };

    private static byte[] RunBytes(FpgaRunSettings run)
    {
        var body = new byte[10];
        body[0] = (byte)run.Mode;
        body[1] = run.ClockPort;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(2), run.MilliHz);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(6), run.Cycles);
        return body;
    }

    private static FpgaRunSettings ParseRun(Frame f, int at)
    {
        byte mode = f.Body[at];
        if (mode > (byte)FpgaRunMode.Free)
            throw Bad(f, $"has run mode {mode}; it is 0 (timer), 1 (fastest) or 2 (free)");
        return new FpgaRunSettings((FpgaRunMode)mode, f.Body[at + 1],
            BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(at + 2)),
            BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(at + 6)));
    }
}
