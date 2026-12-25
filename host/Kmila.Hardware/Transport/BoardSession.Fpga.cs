using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Transport;

/// <summary>
/// The FPGA on the board (revision 3, docs/PROTOCOLO.md «FPGA en la placa»): load a .kbit, run it, stop it, its status,
/// autorun, erase and watches. A refused order says the board's problem with it (FPGA_STATUS after the ACK).
/// </summary>
public sealed partial class BoardSession
{
    /// <summary>The first firmware that runs the board's blocks (<see cref="FirmwareFeature.Blocks"/>).</summary>
    public static Version BlocksFirmware => FirmwareFeatures.Least(FirmwareFeature.Blocks);

    /// <summary>The first firmware that records a run (<see cref="FirmwareFeature.Recording"/>).</summary>
    public static Version RecordingFirmware => FirmwareFeatures.Least(FirmwareFeature.Recording);

    /// <summary>The first firmware that drives ports with an enable (<see cref="FirmwareFeature.TriState"/>).</summary>
    public static Version TriStateFirmware => FirmwareFeatures.Least(FirmwareFeature.TriState);

    /// <summary>
    /// Sends <paramref name="image"/> in chunks of <see cref="Messages.FpgaMaxChunk"/> bytes, one ACK each, and waits for
    /// the board to check and store it. <paramref name="progress"/> gets the bytes sent so far.
    /// </summary>
    public async Task FpgaLoadAsync(byte[] image, IProgress<int>? progress, TimeSpan timeout, CancellationToken ct = default)
    {
        var hello = RequireFpga();
        // Only a .kbit's header says it; other bytes go to the board, whose core says what they are. Format 4 may have
        // blocks too: its firmware runs them.
        int? format = Bitstream.FormatOf(image);
        if (format >= Bitstream.TriStateFormatVersion)
            RequireFirmware(hello, FirmwareFeature.TriState, $"the bitstream has ports with an enable, which release their pins ('Z', .kbit format {format}, docs/KVFPGA.md), and",
                "does not drive them", ", then load it again");
        else if (format >= Bitstream.BlocksFormatVersion)
            RequireFirmware(hello, FirmwareFeature.Blocks, $"the bitstream uses the board's blocks (.kbit format {format}, docs/BLOQUES.md), and",
                "does not run them", ", then load it again");
        uint crc = Crc32.Compute(image);
        await FpgaCommandAsync(Messages.FpgaLoadBegin(NextSeq(), (uint)image.Length, crc), timeout,
            $"begin loading a {image.Length}-byte bitstream", ct).ConfigureAwait(false);
        for (int at = 0; at < image.Length; at += Messages.FpgaMaxChunk)
        {
            int n = Math.Min(Messages.FpgaMaxChunk, image.Length - at);
            await FpgaCommandAsync(Messages.FpgaLoad(NextSeq(), (uint)at, image.AsSpan(at, n)), timeout,
                $"take bytes {at}–{at + n - 1} of the bitstream", ct).ConfigureAwait(false);
            progress?.Report(at + n);
        }
        await FpgaCommandAsync(Messages.FpgaLoadEnd(NextSeq()), timeout,
            $"check and store the bitstream (CRC32 {crc:x8})", ct).ConfigureAwait(false);
    }

    public Task FpgaRunAsync(FpgaRunSettings run, TimeSpan timeout, CancellationToken ct = default)
    {
        CheckRun(run);
        return FpgaCommandAsync(Messages.FpgaRun(NextSeq(), run), timeout, $"run its FPGA ({run.Mode})", ct);
    }

    /// <summary>
    /// Runs the FPGA recording what enters the design (docs/GRABACION.md); <see cref="FpgaRecordReadAsync"/> takes the
    /// stream while it runs and after.
    /// </summary>
    public Task FpgaRunRecordedAsync(FpgaRunSettings run, TimeSpan timeout, CancellationToken ct = default)
    {
        CheckRun(run);
        RequireRecording();
        return FpgaCommandAsync(Messages.FpgaRun(NextSeq(), run, record: true), timeout, $"run its FPGA recording it ({run.Mode})", ct);
    }

    /// <summary>
    /// The recording of the last run from byte <paramref name="from"/> of its stream, with its state: the board releases
    /// the bytes before it and keeps these until the next read (<see cref="FpgaRecordingReader"/> reads it all).
    /// </summary>
    public async Task<FpgaRecordReply> FpgaRecordReadAsync(ulong from, TimeSpan timeout, CancellationToken ct = default)
    {
        RequireRecording();
        return Messages.ParseFpgaRecordReply(await RequestAsync(Messages.FpgaRecordRead(NextSeq(), from), timeout,
            $"send its recording from byte {from}", ct).ConfigureAwait(false));
    }

    /// <summary>Stops the FPGA; its pins go back to input, its values stay for <see cref="FpgaWatchAsync"/>.</summary>
    public Task FpgaStopAsync(TimeSpan timeout, CancellationToken ct = default) =>
        FpgaCommandAsync(Messages.FpgaStop(NextSeq()), timeout, "stop its FPGA", ct);

    public async Task<FpgaBoardStatus> FpgaStatusAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        RequireFpga();
        return Messages.ParseFpgaStatusReply(await RequestAsync(Messages.FpgaStatus(NextSeq()), timeout, "report its FPGA", ct).ConfigureAwait(false));
    }

    /// <summary>Runs the stored .kbit at power-up with <paramref name="run"/> (no session needed), or no more with null.</summary>
    public Task FpgaAutorunAsync(FpgaRunSettings? run, TimeSpan timeout, CancellationToken ct = default)
    {
        if (run is not null) CheckRun(run);
        return FpgaCommandAsync(Messages.FpgaAutorun(NextSeq(), run), timeout,
            run is null ? "turn its FPGA's autorun off" : $"run its FPGA at power-up ({run.Mode})", ct);
    }

    /// <summary>Stops the FPGA and erases the .kbit and its autorun: the board is only the bridge again.</summary>
    public Task FpgaEraseAsync(TimeSpan timeout, CancellationToken ct = default) =>
        FpgaCommandAsync(Messages.FpgaErase(NextSeq()), timeout, "erase its FPGA's bitstream", ct);

    /// <summary>The values of <paramref name="signals"/> (ports, then watches) at one instant between two cycles (debug).</summary>
    public async Task<FpgaWatchReply> FpgaWatchAsync(IReadOnlyList<ushort> signals, TimeSpan timeout, CancellationToken ct = default)
    {
        RequireFpga();
        return Messages.ParseFpgaWatchReply(await RequestAsync(Messages.FpgaWatch(NextSeq(), signals), timeout,
            $"read {signals.Count} signals of its FPGA", ct, explain: FpgaProblemAsync).ConfigureAwait(false));
    }

    private Task FpgaCommandAsync(Frame order, TimeSpan timeout, string what, CancellationToken ct)
    {
        RequireFpga();
        return RequestAsync(order, timeout, what, ct, acknowledged: true, explain: FpgaProblemAsync);
    }

    // A board whose hello does not announce the FPGA (an older firmware) is refused here, before anything is sent.
    private BoardHello RequireFpga()
    {
        var hello = Board ?? throw new InvalidOperationException("an FPGA order before HelloAsync.");
        if (!hello.Capabilities.Has(BoardFeatures.Fpga))
            throw new BoardException($"{_where}: {hello.BoardId} (firmware {hello.Firmware}) has no FPGA: flash firmware 0.5.0 or later " +
                                     "(docs/BANCO.md), whose flash holds a .kbit.");
        return hello;
    }

    // A board whose firmware does not record (before 0.7.0) is refused before anything is sent: 0.6.0 would answer
    // BAD_LENGTH to FPGA_RUN's 11 bytes, without saying why.
    private void RequireRecording()
    {
        RequireFirmware(RequireFpga(), FirmwareFeature.Recording, "", "does not record a run", "");
    }

    // What the hello has no capability bit for (its byte is full) is said by the firmware version (FirmwareFeatures):
    // without it, refused with how to flash it. The message: "<where>: <why> <board>'s firmware <v> <lacks>: flash firmware
    // <least> or later (...)<then>."
    private void RequireFirmware(BoardHello hello, FirmwareFeature feature, string why, string lacks, string then)
    {
        if (hello.Has(feature)) return;
        throw new BoardException($"{_where}: {(why.Length > 0 ? why + " " : "")}{hello.BoardId}'s firmware {hello.Firmware} {lacks}: flash " +
                                 $"firmware {FirmwareFeatures.Least(feature)} or later (firmware/: pio run -e esp32dev_debug -t upload){then}.");
    }

    // A run on the board's timer within its range, said before it is sent (the board would refuse it with BAD_FREQUENCY).
    private void CheckRun(FpgaRunSettings run)
    {
        var hello = RequireFpga();
        if (run.Mode == FpgaRunMode.Timer)
            CheckTimerRange(hello.Capabilities, run.MilliHz);
    }

    // What the board says about the order it just refused: the problem of FPGA_STATUS_REPLY, as a clause of the message.
    private async Task<string> FpgaProblemAsync(CancellationToken ct)
    {
        FpgaBoardStatus status;
        try
        {
            status = await FpgaStatusAsync(Timeout, ct).ConfigureAwait(false);
        }
        catch (BoardException ex)
        {
            return $" (asked why, its FPGA_STATUS failed too: {ex.Message})";
        }
        return status.Problem == FpgaProblem.None ? "" : "; " + Messages.DescribeFpgaProblem(status, NativeFpga.Describe);
    }
}
