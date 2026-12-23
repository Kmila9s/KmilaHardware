using System.Runtime.InteropServices;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Fpga;

/// <summary>How a recording ended (kvfpga_record.h KVFPGA_REPLAY_*).</summary>
public enum ReplayEnd
{
    /// <summary>The replay stopped on a difference (<see cref="ReplayReport.Difference"/>).</summary>
    Differs = 0,
    /// <summary>The run ended and the recording with it: every cycle was replayed.</summary>
    Ended = 1,
    /// <summary>The recording's buffer filled at <see cref="ReplayReport.Recorded"/>: replayed up to its last record.</summary>
    Full = 2,
    /// <summary>The stream stops without its end (the transfer or the file was cut): replayed up to there.</summary>
    Cut = 3,
}

/// <summary>What a recording says of itself (its first record, docs/GRABACION.md).</summary>
public sealed record RecordingInfo(uint KbitCrc, int? ClockPort, uint CheckEvery, byte[] Host)
{
    /// <summary>A board's host bytes (firmware/lib/kmila_fpga board_record_info): FPGA_RUN's body and its firmware's version.</summary>
    public const int BoardHostBytes = Messages.FpgaRunBody + 3;

    /// <summary>The run a board recorded (FPGA_RUN's 10 bytes in its host bytes); null for a recording made on the PC.</summary>
    public FpgaRunSettings? BoardRun { get; } = Host.Length == BoardHostBytes ? Messages.ReadRun(Host) : null;

    /// <summary>The firmware of the board that recorded it; null for a recording made on the PC.</summary>
    public Version? BoardFirmware { get; } = Host.Length == BoardHostBytes
        ? new Version(Host[Messages.FpgaRunBody], Host[Messages.FpgaRunBody + 1], Host[Messages.FpgaRunBody + 2])
        : null;

    internal static RecordingInfo Of(NativeFpga.Native.RecordInfo i) =>
        new(i.KbitCrc, i.ClockPort == uint.MaxValue ? null : (int)i.ClockPort, i.CheckEvery,
            i.Host is null ? [] : i.Host.AsSpan(0, (int)Math.Min(i.HostLength, 16)).ToArray());
}

/// <summary>What a replay did, and the recording's <see cref="RecordingInfo"/>.</summary>
public sealed record ReplayReport(ulong Cycles, ulong Recorded, ulong Checked, uint Checks, ReplayEnd End, uint Used, RecordingInfo Info,
    string? Difference)
{
    /// <summary>True when everything replayed matched the recording (whatever end it had).</summary>
    public bool Matches => Difference is null;

    public string Describe()
    {
        string checks = Checks == 0 ? "no check of the outputs reached" : $"{Checks} checks of the outputs matched (the last at cycle {Checked})";
        if (Difference is not null)
            return $"it differs from the recording at cycle {Cycles}: {Difference} ({checks})";
        return End switch
        {
            ReplayEnd.Ended => $"{Cycles} cycles replayed, the whole run: the same as recorded ({checks})",
            ReplayEnd.Full => $"{Cycles} cycles replayed, the same as recorded ({checks}); the recording filled at cycle {Recorded} and " +
                              "holds nothing after it: read it more often while the run goes on, or ask for fewer cycles",
            _ => $"{Cycles} cycles replayed, the same as recorded ({checks}); the recording stops there without its end " +
                 $"(cut after {Used} bytes): what came after was not received",
        };
    }
}

/// <summary>
/// Replays a recording (docs/GRABACION.md) on a <see cref="NativeFpga"/> from its power-up, with the native replay
/// (kvfpga_replay): the same core as the board's, the inputs and the transports' answers as recorded, and the outputs
/// and packets sent compared with the run's.
/// </summary>
public static class FpgaReplay
{
    /// <summary>The first record of <paramref name="stream"/> (<paramref name="origin"/> names it in errors).</summary>
    public static RecordingInfo Info(byte[] stream, string origin)
    {
        var error = default(NativeFpga.Native.Error);
        int status = NativeFpga.Native.kvfpga_record_info_of(stream, (uint)stream.Length, out var info, ref error);
        NativeFpga.Check(status, error, origin);
        return RecordingInfo.Of(info);
    }

    /// <summary>
    /// Replays <paramref name="stream"/>; <paramref name="kbitCrc"/> is the CRC32 of the .kbit <paramref name="fpga"/> was
    /// opened from. A difference comes back in the report with its cycle; a recording that is not one, of another
    /// version or of another .kbit throws <see cref="KvfpgaException"/> saying so. <paramref name="onStep"/> sees each step.
    /// </summary>
    public static ReplayReport Run(NativeFpga fpga, uint kbitCrc, byte[] stream, Action<ulong, FpgaStep>? onStep = null)
    {
        uint bytes = NativeFpga.Native.kvfpga_replay_measure(fpga.Handle);
        IntPtr arena = Marshal.AllocHGlobal((nint)Math.Max(bytes, 8));
        Exception? stepFailure = null;
        NativeFpga.Native.ReplayStepFn? step = onStep is null ? null : (_, cycles, kind) =>
        {
            if (stepFailure is not null) return;
            try
            {
                onStep(cycles, (FpgaStep)kind);
            }
            catch (Exception ex)
            {
                // Not into the core: it comes back below, after the replay.
                stepFailure = ex;
            }
        };
        try
        {
            var error = default(NativeFpga.Native.Error);
            int status = NativeFpga.Native.kvfpga_replay(fpga.Handle, arena, bytes, kbitCrc, stream, (uint)stream.Length, step, IntPtr.Zero,
                out var r, ref error);
            GC.KeepAlive(step);
            if (stepFailure is not null)
                throw new InvalidOperationException($"{fpga.Origin}: at cycle {r.Cycles} of the replay: {stepFailure.Message}", stepFailure);
            const int Diverged = 25;  // KVFPGA_E_DIVERGED
            if (status != 0 && status != Diverged)
                NativeFpga.Check(status, error, $"{fpga.Origin}, replaying its recording");
            return new ReplayReport(r.Cycles, r.Recorded, r.Checked, r.Checks, status == 0 ? (ReplayEnd)r.End : ReplayEnd.Differs, r.Used,
                RecordingInfo.Of(r.Info), status == 0 ? null : NativeFpga.Describe(error));
        }
        finally
        {
            Marshal.FreeHGlobal(arena);
        }
    }
}
