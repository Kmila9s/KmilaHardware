using System.Buffers.Binary;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The PC's side of the FPGA on the board (revision 3) against the fake board: the load in full chunks, in order, with
/// the CRC32 of the file; the status reply reaching the order that asked for it (the real board showed a reader that
/// dropped it); and a refused order saying the board's problem with it.
/// </summary>
public class FpgaSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly BoardModel Esp32 = BoardCatalog.Load(Path.Combine(AppContext.BaseDirectory, "boards")).Get("esp32-devkitc");

    // A session with a fake ESP32 that runs the FPGA orders; FpgaRecordingTests uses it too.
    internal static async Task<(FakeBoard Board, BoardSession Session, CancellationTokenSource Stop)> ConnectAsync(Version? firmware = null)
    {
        var (host, boardEnd) = PipeEnd.Create();
        var board = new FakeBoard(boardEnd, "esp32-devkitc", Esp32.Pins.Where(p => p.Reserved is null).Select(p => p.Number)) {
            Capabilities = BoardClockTests.Rev1 with { Features = BoardClockTests.Rev1.Features | BoardFeatures.Fpga },
            Fpga = new FakeFpga(),
            Firmware = firmware,
        };
        var stop = new CancellationTokenSource();
        _ = board.RunAsync(stop.Token);
        var session = new BoardSession(host, "fake-port");
        await session.HelloAsync(Timeout);
        return (board, session, stop);
    }

    [Fact]
    public async Task A_load_goes_in_full_chunks_in_order_and_the_status_reply_reaches_its_order()
    {
        var (board, session, stop) = await ConnectAsync();
        await using (session)
        using (stop)
        {
            byte[] image = [.. Enumerable.Range(0, 600).Select(i => (byte)(i * 7))];
            await session.FpgaLoadAsync(image, null, Timeout);
            var fpga = board.Fpga!;
            Assert.True(fpga.Chunks.SequenceEqual([246, 246, 108]) && fpga.Loaded.SequenceEqual(image) && fpga.Crc32Matches,
                $"600 bytes go as chunks of 246, 246 and 108 with the file's CRC32; the board got chunks {string.Join(", ", fpga.Chunks)}, " +
                $"{fpga.Loaded.Count} bytes, CRC32 {(fpga.Crc32Matches ? "matching" : "not matching")}.");

            fpga.Status[0] = (byte)FpgaBoardState.Running;
            BinaryPrimitives.WriteUInt32LittleEndian(fpga.Status.AsSpan(1), 600);
            var status = await session.FpgaStatusAsync(Timeout);
            Assert.True(status is { State: FpgaBoardState.Running, Size: 600, Problem: FpgaProblem.None },
                $"FPGA_STATUS_REPLY must reach FpgaStatusAsync as the board sent it; got state {status.State}, {status.Size} bytes, problem {status.Problem}.");
        }
    }

    [Fact]
    public async Task A_bitstream_with_blocks_is_refused_before_it_travels_to_a_firmware_older_than_0_6_0()
    {
        // uart_probe-esp32.kbit: format 2 (its UART is a board block).
        byte[] image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "board", "uart_probe-esp32.kbit"));
        var (board, session, stop) = await ConnectAsync(new Version(0, 5, 0));
        await using (session)
        using (stop)
        {
            var ex = await Assert.ThrowsAsync<BoardException>(() => session.FpgaLoadAsync(image, null, Timeout));
            Assert.True(ex.Message.Contains("firmware 0.5.0 does not run them") && ex.Message.Contains("flash firmware 0.6.0") &&
                        board.Fpga!.Chunks.Count == 0,
                $"a format-2 .kbit on firmware 0.5.0 is refused on the PC, saying to flash 0.6.0, with no chunk sent; got " +
                $"\"{ex.Message}\" and {board.Fpga!.Chunks.Count} chunks.");
        }
        (board, session, stop) = await ConnectAsync(new Version(0, 6, 0));
        await using (session)
        using (stop)
        {
            await session.FpgaLoadAsync(image, null, Timeout);
            Assert.True(board.Fpga!.Loaded.SequenceEqual(image), $"firmware 0.6.0 takes it; the board got {board.Fpga.Loaded.Count} of {image.Length} bytes.");
        }
    }

    [Fact]
    public async Task A_long_wait_keeps_the_session_open_with_a_ping_every_second()
    {
        var (board, session, stop) = await ConnectAsync();
        await using (session)
        using (stop)
        {
            await session.KeepOpenAsync(TimeSpan.FromSeconds(2.5));
            Assert.True(board.Pings == 2,
                $"waiting 2.5 s must ping at 1 s and 2 s (the board ends a USB session after 3 s of silence); the board answered {board.Pings} PING(s).");
        }
    }

    [Fact]
    public async Task A_refused_order_says_the_boards_problem_with_it()
    {
        var (board, session, stop) = await ConnectAsync();
        await using (session)
        using (stop)
        {
            var fpga = board.Fpga!;
            fpga.RunAnswer = AckStatus.PinNotAllowed;
            fpga.Status[48] = (byte)FpgaProblem.PinNotAllowed;
            BinaryPrimitives.WriteUInt32LittleEndian(fpga.Status.AsSpan(49), 3);   // pin #3 of the .kbit
            BinaryPrimitives.WriteUInt32LittleEndian(fpga.Status.AsSpan(53), 17);  // GPIO17
            var ex = await Assert.ThrowsAsync<BoardException>(() =>
                session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Fastest, 0, 0, 10), Timeout));
            Assert.True(ex.Message.Contains("the board refused to run its FPGA", StringComparison.Ordinal) &&
                        ex.Message.Contains("pin #3 of the bitstream is GPIO17", StringComparison.Ordinal),
                $"a refused FPGA_RUN must say the ACK and the board's problem (FPGA_STATUS after it); got «{ex.Message}».");
        }
    }
}
