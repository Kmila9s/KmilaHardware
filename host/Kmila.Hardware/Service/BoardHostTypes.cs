using Kmila.Hardware.Boards;
using Kmila.Hardware.Discovery;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;
using Kmila.Hardware.Transport;

namespace Kmila.Hardware.Service;

/// <summary>How a <see cref="BoardHost"/> works.</summary>
public sealed record BoardHostOptions
{
    /// <summary>The board catalog's folder (KmilaHardware's boards/, copied next to a head); null when a head only drives
    /// a board's FPGA and never reads the catalog.</summary>
    public string? BoardsDir { get; init; }

    /// <summary>
    /// Whether a port's name reads like a clock: Kmila's rule (ClockPortPolicy.IsClockPortName in Kmila.Shared), given
    /// by the head so there is one rule and no copy of it here.
    /// </summary>
    public required Func<string, bool> IsClockName { get; init; }

    /// <summary>Where this PC keeps its pairing keys (Wi-Fi). Null: <see cref="SecretStores.ForThisSystem"/>.</summary>
    public ISecretStore? Secrets { get; init; }

    /// <summary>How long each answer may take. Null: the link's own (3 s over USB, 15 s over Wi-Fi).</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// A PING every <see cref="BoardSession.KeepOpenEvery"/> while no call is on the board, so an open connection
    /// outlives the board's 3 s of silence over USB (15 s over Wi-Fi). Off only to show what happens without it.
    /// </summary>
    public bool KeepAlive { get; init; } = true;
}

/// <summary>The open connection: where, the board's hello, the link and, once it failed, why.</summary>
public sealed record BoardConnectionInfo(BoardHello Hello, LinkInfo Link)
{
    /// <summary>Where the board is: its port, or its name and address on the network.</summary>
    public string Where => Link.Where;

    /// <summary>Whether the board's firmware runs the board's blocks (.kbit format 2).</summary>
    public bool RunsBlocks => Hello.Has(FirmwareFeature.Blocks);

    /// <summary>Whether the board's firmware records a run (docs/GRABACION.md).</summary>
    public bool Records => Hello.Has(FirmwareFeature.Recording);

    /// <summary>Whether the board's firmware runs ports with an enable, tri-state outputs and inouts (.kbit format 4).</summary>
    public bool RunsTriState => Hello.Has(FirmwareFeature.TriState);

    /// <summary>Why the connection stopped working (the cable, a restart, the network); null while it works.</summary>
    public string? Lost { get; init; }
}

/// <summary>Where boards can be reached: serial ports, boards on the network, and what could not be searched.</summary>
public sealed record BoardsFound(IReadOnlyList<string> SerialPorts, IReadOnlyList<FoundBoard> Network, IReadOnlyList<string> Problems);

/// <summary>A pin map checked against a design: its board (null when the map could not be read) and its problems.</summary>
public sealed record MapReport(string MapPath, string? Board, IReadOnlyList<string> Problems)
{
    /// <summary>True when the map can drive its board with the design.</summary>
    public bool Ok => Problems.Count == 0;
}

/// <summary>A .kbit the board took: its size, CRC32, how long it took and a warning (no board pins), if any.</summary>
public sealed record FpgaLoadReport(int Bytes, uint Crc32, TimeSpan Elapsed, string? Warning);

/// <summary>
/// The FPGA's status (<see cref="Board"/>), with what it means: whether it keeps the .kbit asked about, whether it has
/// run, and its last problem in words.
/// </summary>
public sealed record FpgaStatusReport(FpgaBoardStatus Board, bool? IsThisKbit, string? Problem)
{
    /// <summary>False until the stored .kbit ran once (the board reports a timer run at 0 Hz with no cycles).</summary>
    public bool HasRun => !(Board.Run.Mode == FpgaRunMode.Timer && Board.Run.MilliHz == 0 && Board.Cycles == 0);
}

/// <summary>One reading of watched signals: the cycle and each signal's value as bits, most significant first.</summary>
public sealed record FpgaWatchSample(ulong Cycle, IReadOnlyList<(string Signal, string Bits)> Values);

/// <summary>How a recorded run went: its settings, the last reply (how the recording ended) and the link's retries.</summary>
public sealed record FpgaRecordOutcome(FpgaRunSettings Run, FpgaRecordReply Last, long Bytes, int Retries, int SetAside);

/// <summary>A file of the board's blocks library: its name, text and what it is for.</summary>
public sealed record BoardLibraryFile(string FileName, string Text, string Purpose);
