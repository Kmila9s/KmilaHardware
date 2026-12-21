using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Transport;

/// <summary>
/// The FPGA on the board (revision 3, docs/PROTOCOLO.md «FPGA en la placa»): load a .kbit, run it, stop it, its status,
/// autorun, erase and watches. A refused order says the board's problem with it (FPGA_STATUS after the ACK).
/// </summary>
public sealed partial class BoardSession
{
    /// <summary>
    /// Sends <paramref name="image"/> in chunks of <see cref="Messages.FpgaMaxChunk"/> bytes, one ACK each, and waits for
    /// the board to check and store it. <paramref name="progress"/> gets the bytes sent so far.
    /// </summary>
    public async Task FpgaLoadAsync(byte[] image, IProgress<int>? progress, TimeSpan timeout, CancellationToken ct = default)
    {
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

    public Task FpgaRunAsync(FpgaRunSettings run, TimeSpan timeout, CancellationToken ct = default) =>
        FpgaCommandAsync(Messages.FpgaRun(NextSeq(), run), timeout, $"run its FPGA ({run.Mode})", ct);

    /// <summary>Stops the FPGA; its pins go back to input, its values stay for <see cref="FpgaWatchAsync"/>.</summary>
    public Task FpgaStopAsync(TimeSpan timeout, CancellationToken ct = default) =>
        FpgaCommandAsync(Messages.FpgaStop(NextSeq()), timeout, "stop its FPGA", ct);

    public async Task<FpgaBoardStatus> FpgaStatusAsync(TimeSpan timeout, CancellationToken ct = default) =>
        Messages.ParseFpgaStatusReply(await RequestAsync(Messages.FpgaStatus(NextSeq()), timeout, "report its FPGA", ct).ConfigureAwait(false));

    /// <summary>Runs the stored .kbit at power-up with <paramref name="run"/> (no session needed), or no more with null.</summary>
    public Task FpgaAutorunAsync(FpgaRunSettings? run, TimeSpan timeout, CancellationToken ct = default) =>
        FpgaCommandAsync(Messages.FpgaAutorun(NextSeq(), run), timeout,
            run is null ? "turn its FPGA's autorun off" : $"run its FPGA at power-up ({run.Mode})", ct);

    /// <summary>Stops the FPGA and erases the .kbit and its autorun: the board is only the bridge again.</summary>
    public Task FpgaEraseAsync(TimeSpan timeout, CancellationToken ct = default) =>
        FpgaCommandAsync(Messages.FpgaErase(NextSeq()), timeout, "erase its FPGA's bitstream", ct);

    /// <summary>The values of <paramref name="signals"/> (ports, then watches) at one instant between two cycles (debug).</summary>
    public async Task<FpgaWatchReply> FpgaWatchAsync(IReadOnlyList<ushort> signals, TimeSpan timeout, CancellationToken ct = default) =>
        Messages.ParseFpgaWatchReply(await RequestAsync(Messages.FpgaWatch(NextSeq(), signals), timeout,
            $"read {signals.Count} signals of its FPGA", ct, explain: FpgaProblemAsync).ConfigureAwait(false));

    private Task FpgaCommandAsync(Frame order, TimeSpan timeout, string what, CancellationToken ct) =>
        RequestAsync(order, timeout, what, ct, acknowledged: true, explain: FpgaProblemAsync);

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
        return status.Problem == FpgaProblem.None ? "" : "; " + Messages.DescribeFpgaProblem(status, DescribeCore);
    }

    // The core's own sentence (the same core runs in the board and in this PC), or its numbers when the PC lacks the
    // native library that words it.
    private static string DescribeCore(FpgaCoreError e)
    {
        try
        {
            return NativeFpga.Describe(e);
        }
        catch (DllNotFoundException ex)
        {
            return $"core error {e.Code} (kind {e.Kind}, index {e.Index}, field {e.Field}, operation {e.Op}, expected {e.Expected}, " +
                   $"got {e.Got}; this PC cannot word it: {ex.Message})";
        }
    }
}
