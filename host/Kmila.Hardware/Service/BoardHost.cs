using System.Diagnostics;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Discovery;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;
using Kmila.Hardware.Transport;

namespace Kmila.Hardware.Service;

/// <summary>
/// The board as a service (HW-E8): the catalog, pin maps, finding and connecting a board, and its FPGA (load, run,
/// record, stop, status, watch, autorun, erase). It returns data and never writes to a console: kmila-board prints it,
/// and the App (IBoardHost in Kmila.Shared, through Kmila.Board) and kmila-mcp show it. One connection at a time (a board
/// takes one session) and one call at a time on it. While idle it keeps the session open (<see cref="BoardHostOptions.KeepAlive"/>),
/// and when the session fails <see cref="Connection"/> says why and <see cref="Changed"/> tells.
/// </summary>
/// <remarks>
/// Errors keep their kind: <see cref="BoardRequestException"/> (the request makes no sense for the design),
/// <see cref="BoardException"/> (the board or the link; <see cref="BoardException.Kind"/>), <see cref="KvfpgaException"/>
/// (not a usable .kbit), <see cref="SecretStoreException"/>, and the catalog's and the map's
/// <see cref="InvalidDataException"/>/<see cref="IOException"/>. Each message says what, where and what to do (rule 25).
/// </remarks>
public sealed class BoardHost(BoardHostOptions options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private BoardCatalog? _catalog;
    private ConnectedBoard? _board;
    private TimeSpan _timeout;
    private (CancellationTokenSource Cts, Task Loop)? _keepAlive;
    // The CRC32 of the .kbit this session saw the board keep (it loaded it, or a status said so): a session is one PC's
    // at a time, so it stays until this session loads another or erases it. A clocked run or a watch then asks no status.
    private uint? _kept;
    // The .kbit the last call named, read once: the core opened on it (its ports and watches) and its CRC32. A watch
    // repeated on the same image reads it no more; another image replaces it.
    private (byte[] Image, string Name, NativeFpga Fpga, uint Crc)? _image;

    /// <summary>The open connection, or null; <see cref="BoardConnectionInfo.Lost"/> says when it stopped working.</summary>
    public BoardConnectionInfo? Connection { get; private set; }

    /// <summary>The connection opened, closed or was lost, or the FPGA's state changed (load, run, stop, autorun, erase).</summary>
    public event Action? Changed;

    /// <summary>Something the service did without being asked and could not do (keeping the session open): informative.</summary>
    public event Action<string>? Notice;

    /// <summary>The boards Kmila knows, read once from <see cref="BoardHostOptions.BoardsDir"/>.</summary>
    public BoardCatalog Catalog => _catalog ??= BoardCatalog.Load(options.BoardsDir ?? throw new DirectoryNotFoundException(
        "no board catalog was given to this service: pass the folder that holds boards/*.json (KmilaHardware's boards/)."));

    /// <summary>The boards of the catalog, by id.</summary>
    public IReadOnlyList<BoardModel> Boards() => [.. Catalog.All.OrderBy(b => b.Id, StringComparer.Ordinal)];

    /// <summary>
    /// Every reason the map at <paramref name="mapPath"/> cannot drive its board with a design of <paramref name="ports"/>
    /// and <paramref name="instances"/> (label, unit; the board's blocks among them), one line each as
    /// <c>kmila-board fpga build</c> words them. A map that cannot be read is one problem, not an exception.
    /// </summary>
    public MapReport CheckMap(string mapPath, IReadOnlyList<DesignPort> ports, IEnumerable<(string Label, string Unit)> instances)
    {
        PinMap map;
        try
        {
            map = PinMap.Load(mapPath);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new MapReport(mapPath, null, [e.Message]);
        }
        BoardModel board;
        try
        {
            board = Catalog.Get(map.Board);
        }
        catch (KeyNotFoundException e)
        {
            return new MapReport(mapPath, map.Board, [$"{mapPath}: {e.Message}"]);
        }
        return new MapReport(mapPath, map.Board, map.Validate(board, ports, DesignBlock.Among(instances)));
    }

    /// <summary>The board's block types (<c>kmila_uart</c>, <c>kmila_pwm</c>…), their ports and the pins each takes.</summary>
    public IReadOnlyList<HardBlock> BlockTypes() => HardBlocks.All;

    /// <summary>The board's blocks library, to add to a project: the VHDL package and its simulation models.</summary>
    public IReadOnlyList<BoardLibraryFile> Library() =>
    [
        new(HardBlockSources.VhdlFile, HardBlockSources.Vhdl, "the board's blocks as VHDL components (use work.kmila_hw.all)"),
        new(HardBlockSources.ModelsFile, HardBlockSources.Models, "their simulation models (only to simulate; the board runs the real blocks)"),
    ];

    /// <summary>The serial ports and the boards on the network (mDNS, <paramref name="wait"/>; as long as a connection waits by default).</summary>
    public async Task<BoardsFound> FindAsync(TimeSpan? wait = null, CancellationToken ct = default)
    {
        var serial = SerialLink.Ports();
        var net = await MdnsBrowser.BrowseAsync(wait ?? new ConnectOptions().DiscoveryWait, ct).ConfigureAwait(false);
        return new BoardsFound(serial, net.Boards, net.Problems);
    }

    /// <summary>Connects to <paramref name="address"/> (a serial port, <c>tcp:host</c>, an IP or a <c>kmila-*</c> name), closing any other.</summary>
    public Task<BoardConnectionInfo> ConnectAsync(string address, CancellationToken ct = default) =>
        ConnectAsync(BoardAddress.Parse(address), null, ct);

    /// <summary>
    /// Connects to <paramref name="address"/> with <paramref name="connect"/>'s choices (a forced baud rate, a key typed
    /// in, the board's LOG lines); what it leaves out comes from the service's options.
    /// </summary>
    public Task<BoardConnectionInfo> ConnectAsync(BoardAddress address, ConnectOptions? connect, CancellationToken ct = default) =>
        LockedAsync(async () =>
        {
            await CloseAsync().ConfigureAwait(false);
            connect ??= new ConnectOptions();
            var board = await BoardConnector.ConnectAsync(address, connect with
            {
                Timeout = connect.Timeout ?? options.Timeout,
                Secrets = connect.Secrets ?? options.Secrets ?? SecretStores.ForThisSystem(),
            }, ct).ConfigureAwait(false);
            _board = board;
            _timeout = connect.Timeout ?? options.Timeout ?? board.Session.Timeout;
            Connection = new BoardConnectionInfo(board.Hello, board.Link);
            board.Session.Faulted += fault => OnLost(board, fault);
            if (options.KeepAlive)
            {
                var cts = new CancellationTokenSource();
                _keepAlive = (cts, KeepAliveAsync(board, cts.Token));
            }
            return Connection;
        }, changes: true);

    /// <summary>Closes the connection; a design running on the board goes on running.</summary>
    public Task DisconnectAsync() => LockedAsync(CloseAsync, changes: true);

    /// <summary>
    /// Sends <paramref name="kbit"/> (named <paramref name="name"/> in messages) to the board, which keeps it. The core reads
    /// it first: a .kbit it refuses does not travel.
    /// </summary>
    public Task<FpgaLoadReport> LoadAsync(byte[] kbit, string name, IProgress<int>? progress = null, CancellationToken ct = default) =>
        OnBoardAsync(async session =>
        {
            var (fpga, crc) = Image(kbit, name);
            string? warning = fpga.Pins.Count == 0 && !fpga.Blocks.SelectMany(b => b.Params).Any(p => p.Kind == FpgaParamKind.Pin)
                ? $"{name} has no board pins: on the board the design runs without touching any pin (build it with a pin map: kmila-board fpga build --map)."
                : null;
            var watch = Stopwatch.StartNew();
            _kept = null;
            await session.FpgaLoadAsync(kbit, progress, _timeout, ct).ConfigureAwait(false);
            _kept = crc;
            return new FpgaLoadReport(kbit.Length, crc, watch.Elapsed, warning);
        }, changes: true);

    /// <summary>
    /// Runs the .kbit the board keeps as <paramref name="run"/> says (a clocked run checks that it keeps
    /// <see cref="FpgaRunRequest.Kbit"/>), and with <paramref name="autorun"/> also at power-up. Gives the settings sent.
    /// </summary>
    public Task<FpgaRunSettings> RunAsync(FpgaRunRequest run, bool autorun = false, CancellationToken ct = default) =>
        OnBoardAsync(async session =>
        {
            var settings = await SettingsAsync(session, run, ct).ConfigureAwait(false);
            await session.FpgaRunAsync(settings, _timeout, ct).ConfigureAwait(false);
            if (autorun)
                await session.FpgaAutorunAsync(settings, _timeout, ct).ConfigureAwait(false);
            return settings;
        }, changes: true);

    /// <summary>The board runs its .kbit at power-up as <paramref name="run"/> says, or no more with null; gives the settings.</summary>
    public Task<FpgaRunSettings?> AutorunAsync(FpgaRunRequest? run, CancellationToken ct = default) =>
        OnBoardAsync(async session =>
        {
            var settings = run is null ? null : await SettingsAsync(session, run, ct).ConfigureAwait(false);
            await session.FpgaAutorunAsync(settings, _timeout, ct).ConfigureAwait(false);
            return settings;
        }, changes: true);

    /// <summary>
    /// Runs the .kbit recording what enters the design (docs/GRABACION.md) and gives <paramref name="take"/> the recording
    /// as it comes, read every <paramref name="pause"/> (<see cref="FpgaRecordingReader.Pause"/>), until the run ends, the
    /// board's buffer fills, or <paramref name="ct"/> is cancelled: then the run stops and the rest is still read.
    /// <paramref name="started"/> learns when the board runs.
    /// </summary>
    public Task<FpgaRecordOutcome> RecordAsync(FpgaRunRequest run, Action<byte[]> take, TimeSpan? pause = null,
                                               Action<FpgaRunSettings>? started = null, CancellationToken ct = default) =>
        OnBoardAsync(async session =>
        {
            var settings = await SettingsAsync(session, run, ct).ConfigureAwait(false);
            int setAside = 0;
            void Count(string _) => Interlocked.Increment(ref setAside);
            var reader = new FpgaRecordingReader(session, _timeout);
            session.Dropped += Count;
            try
            {
                await session.FpgaRunRecordedAsync(settings, _timeout, ct).ConfigureAwait(false);
                started?.Invoke(settings);
                var last = await reader.DrainAsync(take, pause ?? FpgaRecordingReader.Pause, ct: ct).ConfigureAwait(false);
                return new FpgaRecordOutcome(settings, last, (long)reader.Received, reader.Retries, setAside);
            }
            finally
            {
                session.Dropped -= Count;
            }
        }, changes: true);

    /// <summary>Stops the FPGA; its pins go back to input and its .kbit stays.</summary>
    public Task StopAsync(CancellationToken ct = default) =>
        OnBoardAsync(session => session.FpgaStopAsync(_timeout, ct), changes: true);

    /// <summary>Stops the FPGA and erases its .kbit and autorun: the board is only the bridge again.</summary>
    public Task EraseAsync(CancellationToken ct = default) =>
        OnBoardAsync(session =>
        {
            _kept = null;
            return session.FpgaEraseAsync(_timeout, ct);
        }, changes: true);

    /// <summary>The FPGA's status; with <paramref name="kbit"/>, also whether the board keeps that very .kbit.</summary>
    public Task<FpgaStatusReport> StatusAsync(byte[]? kbit = null, CancellationToken ct = default) =>
        OnBoardAsync(async session =>
        {
            var s = await session.FpgaStatusAsync(_timeout, ct).ConfigureAwait(false);
            _kept = s.State == FpgaBoardState.Empty ? null : s.Crc32;
            bool? mine = kbit is null || s.State == FpgaBoardState.Empty ? null : Crc32.Compute(kbit) == s.Crc32;
            return new FpgaStatusReport(s, mine, s.Problem == FpgaProblem.None ? null : Messages.DescribeFpgaProblem(s, NativeFpga.Describe));
        }, changes: false);

    /// <summary>The signals of <paramref name="kbit"/> a watch can read: its ports, its watches and the pads of its pins.</summary>
    public static IReadOnlyList<FpgaWatchSignal> WatchableSignals(byte[] kbit, string name)
    {
        using var fpga = NativeFpga.Open(kbit, name);
        return fpga.WatchSignals;
    }

    /// <summary>
    /// The values of <paramref name="signals"/> (any case; all outputs when null) at one instant between two cycles; the
    /// board must keep <paramref name="kbit"/>, whose numbering the signals follow.
    /// </summary>
    public Task<FpgaWatchSample> WatchAsync(byte[] kbit, string name, IReadOnlyList<string>? signals, CancellationToken ct = default) =>
        OnBoardAsync(async session =>
        {
            var (fpga, crc) = Image(kbit, name);
            var chosen = FpgaPorts.Watched(fpga, signals);
            await RequireKeptAsync(session, crc, name, ct).ConfigureAwait(false);
            var reply = await session.FpgaWatchAsync([.. chosen.Select(s => s.Number)], _timeout, ct).ConfigureAwait(false);
            return new FpgaWatchSample(reply.Cycles,
                [.. reply.Values.Select((v, k) => (chosen[k].Name, FpgaBits.ToText(v.Words, chosen[k].Width)))]);
        }, changes: false);

    // FPGA_RUN's settings: the request checked first (nothing sent for a request that makes no sense), then a clocked run
    // checks that the board keeps its .kbit, whose clock port it names.
    private async Task<FpgaRunSettings> SettingsAsync(BoardSession session, FpgaRunRequest run, CancellationToken ct)
    {
        if (run.Mode == FpgaRunMode.Free || run.Kbit is null)
            return FpgaRunPlan.Settings(run, options.IsClockName);  // a free run, or the request's own error
        var (fpga, crc) = Image(run.Kbit, run.Name);
        var settings = FpgaRunPlan.Settings(run, options.IsClockName, fpga);
        await RequireKeptAsync(session, crc, run.Name, ct).ConfigureAwait(false);
        return settings;
    }

    private async Task RequireKeptAsync(BoardSession session, uint crc, string name, CancellationToken ct)
    {
        if (_kept == crc) return;
        await FpgaRunPlan.RequireKeptAsync(session, crc, name, _timeout, ct).ConfigureAwait(false);
        _kept = crc;
    }

    // Under the gate: the core on `kbit` and its CRC32, opened once for the same image (a watch every half second).
    private (NativeFpga Fpga, uint Crc) Image(byte[] kbit, string name)
    {
        if (_image is { } image && ReferenceEquals(image.Image, kbit) && image.Name == name)
            return (image.Fpga, image.Crc);
        var fpga = NativeFpga.Open(kbit, name);  // throws for a .kbit the core refuses, saying why
        _image?.Fpga.Dispose();
        _image = (kbit, name, fpga, Crc32.Compute(kbit));
        return (fpga, _image.Value.Crc);
    }

    // A call on the board's session, one at a time. A session that ended (before or during the call) says the connection
    // was lost, why, and to connect again.
    private Task<T> OnBoardAsync<T>(Func<BoardSession, Task<T>> work, bool changes) =>
        LockedAsync(async () =>
        {
            var board = _board ?? throw new BoardException(
                "no board is connected: connect one first (a USB port, tcp:host, an IP or a kmila-* name; kmila-board find lists them).");
            try
            {
                if (board.Session.Fault is { } fault)
                    throw fault;
                return await work(board.Session).ConfigureAwait(false);
            }
            catch (BoardException e) when (e.Kind == BoardFailure.SessionEnded)
            {
                throw new BoardException($"{board.Link.Where}: the connection with {board.Hello.BoardId} was lost ({e.Message.TrimEnd('.')}); " +
                                         "connect it again.", e) { Kind = BoardFailure.SessionEnded };
            }
        }, changes);

    private Task OnBoardAsync(Func<BoardSession, Task> work, bool changes) =>
        OnBoardAsync(async session => { await work(session).ConfigureAwait(false); return true; }, changes);

    private Task LockedAsync(Func<Task> work, bool changes) =>
        LockedAsync(async () => { await work().ConfigureAwait(false); return true; }, changes);

    private async Task<T> LockedAsync<T>(Func<Task<T>> work, bool changes)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            if (changes) Changed?.Invoke();
        }
    }

    // The session failed (the board restarted, the cable, the network, a frame altered on the way): the connection says
    // why until it is closed or another opens; the keep-alive stops by itself (it sees the fault).
    private void OnLost(ConnectedBoard board, BoardException fault)
    {
        if (!ReferenceEquals(_board, board) || Connection is null) return;
        Connection = Connection with { Lost = fault.Message };
        Changed?.Invoke();
    }

    // A PING once KeepOpenEvery passed since the last frame reached the board: a board ends a session after 3 s of silence
    // over USB (and goes back to 115 200 baud), 15 s over Wi-Fi. A call keeps it open by itself, so the PING waits its turn
    // behind it (the session matches one PONG at a time) and is skipped if the call just spoke to the board.
    private async Task KeepAliveAsync(ConnectedBoard board, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var due = BoardSession.KeepOpenEvery - board.Session.SinceLastSent;
                if (due > TimeSpan.Zero)
                {
                    await Task.Delay(due, ct).ConfigureAwait(false);
                    continue;
                }
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (board.Session.Fault is not null)
                        return;  // OnLost said why
                    if (board.Session.SinceLastSent >= BoardSession.KeepOpenEvery)
                        await board.Session.PingAsync(_timeout, ct).ConfigureAwait(false);
                }
                catch (BoardException e) when (e.Kind != BoardFailure.SessionEnded)
                {
                    // Not fatal by itself (a PONG lost on the link): said, and the next PING tries again. A session that
                    // ended is said by OnLost.
                    Notice?.Invoke($"keeping the session with {board.Hello.BoardId} open: {e.Message}");
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The connection is closing: nothing more to keep open.
        }
        catch (BoardException e) when (e.Kind == BoardFailure.SessionEnded)
        {
            // The session ended under a PING: OnLost already said why.
        }
    }

    // Under the gate (or from DisposeAsync): stops the keep-alive, then ends the session and closes the link.
    private async Task CloseAsync()
    {
        var board = _board;
        _board = null;
        _kept = null;
        Connection = null;
        if (_keepAlive is var (cts, loop))
        {
            _keepAlive = null;
            await cts.CancelAsync().ConfigureAwait(false);
            await loop.ConfigureAwait(false);
            cts.Dispose();
        }
        if (board is not null)
            await board.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await LockedAsync(CloseAsync, changes: false).ConfigureAwait(false);
        _image?.Fpga.Dispose();
        _image = null;
        _gate.Dispose();
    }
}
