using System.Globalization;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;

namespace Kmila.Hardware.Service;

/// <summary>
/// A run of the .kbit the board keeps, as a head asks for it: <see cref="Kbit"/> (to find <see cref="Clock"/>'s port: by
/// that name, else the input named like a clock), the mode, the timer's frequency and how many cycles (0: until stopped).
/// A free run needs none of them.
/// </summary>
public sealed record FpgaRunRequest(byte[]? Kbit, string Name, FpgaRunMode Mode, double? Hz = null, string? Clock = null, uint Cycles = 0);

/// <summary>A request turned into FPGA_RUN's settings, and the check that the board keeps that very .kbit.</summary>
public static class FpgaRunPlan
{
    /// <summary>
    /// FPGA_RUN's settings for <paramref name="run"/>: what is wrong with it is said before anything is read or sent (the
    /// mode with the rest, the frequency); then its clock port is found in <paramref name="opened"/>, the core opened on
    /// its .kbit (opened here when not given).
    /// </summary>
    public static FpgaRunSettings Settings(FpgaRunRequest run, Func<string, bool> isClockName, NativeFpga? opened = null)
    {
        if (run.Mode == FpgaRunMode.Free)
        {
            if (run.Cycles != 0 || run.Clock is not null)
                throw new BoardRequestException(BoardRequestPart.Mode,
                    "a free run has no generated clock: it takes neither a clock port nor a number of cycles.");
            return new FpgaRunSettings(FpgaRunMode.Free, FpgaRunSettings.NoClock, 0, 0);
        }
        if (run.Kbit is null)
            throw new BoardRequestException(BoardRequestPart.Kbit,
                "a clocked run needs the .kbit the board keeps, to find its clock port by name (the clock's name, else clk, clock…).");
        if (run.Mode == FpgaRunMode.Timer && (run.Hz is not { } hz || !(hz > 0) || hz * 1000 > uint.MaxValue))
            throw new BoardRequestException(BoardRequestPart.Hz, "a run on the board's timer needs a frequency in Hz greater than 0 " +
                $"(0.5, 2, 1000…); got {run.Hz?.ToString(CultureInfo.InvariantCulture) ?? "none"}.");
        var fpga = opened ?? NativeFpga.Open(run.Kbit, run.Name);
        try
        {
            byte port = (byte)fpga.IndexOf(FpgaPorts.Clock(fpga, run.Clock, isClockName));
            uint milliHz = run.Mode == FpgaRunMode.Timer ? (uint)Math.Round(run.Hz!.Value * 1000) : 0;
            return new FpgaRunSettings(run.Mode, port, milliHz, run.Cycles);
        }
        finally
        {
            if (opened is null) fpga.Dispose();
        }
    }

    /// <summary>
    /// Throws unless the board keeps the .kbit named <paramref name="name"/>, of CRC32 <paramref name="crc"/>: a clock port
    /// or a signal number means something only in the .kbit it came from.
    /// </summary>
    public static async Task RequireKeptAsync(BoardSession session, uint crc, string name, TimeSpan timeout, CancellationToken ct)
    {
        var status = await session.FpgaStatusAsync(timeout, ct).ConfigureAwait(false);
        if (status.State == FpgaBoardState.Empty)
            throw new BoardException($"the board keeps no .kbit: load {name} on it first.");
        if (status.Crc32 != crc)
            throw new BoardException($"the board keeps another .kbit ({status.Size} bytes, CRC32 {status.Crc32:x8}); {name} has CRC32 " +
                                     $"{crc:x8}: load {name} on it first.");
    }
}
