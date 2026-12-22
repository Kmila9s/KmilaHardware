using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Transport;

/// <summary>
/// Reads the board's recording (revision 5, docs/GRABACION.md) in order, from where the PC is: each read asks from the
/// byte after the last one received, so the board releases what came and keeps what it sends until the next read. A
/// reply that does not come (lost on the link: the USB bridge drops bytes when the board sends without a pause at
/// 921 600 baud) is asked again from the same byte, after <see cref="Retry"/>, up to <see cref="Tries"/> times.
/// </summary>
public sealed class FpgaRecordingReader(BoardSession session, TimeSpan timeout)
{
    public const int Tries = 5;
    public static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(400);

    /// <summary>The stream's bytes received so far.</summary>
    public ulong Received { get; private set; }

    /// <summary>Reads asked again because their reply did not come.</summary>
    public int Retries { get; private set; }

    /// <summary>The next reply; its bytes follow the ones received before.</summary>
    public async Task<FpgaRecordReply> NextAsync(CancellationToken ct = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var reply = await session.FpgaRecordReadAsync(Received, attempt < Tries ? Min(Retry, timeout) : timeout, ct).ConfigureAwait(false);
                Received += (ulong)reply.Data.Length;
                return reply;
            }
            catch (BoardException ex) when (ex.NoAnswer && attempt < Tries)
            {
                // Lost on the link: the board still holds those bytes; the next read asks for them again.
                Retries++;
            }
            catch (BoardException ex) when (ex.NoAnswer)
            {
                throw new BoardException($"{ex.Message} The recording was read up to byte {Received}; {Tries} reads from there got no " +
                                         "answer: the board may have restarted or the cable come loose (kmila-board hello says which).", ex)
                    { NoAnswer = true };
            }
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
