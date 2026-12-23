using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Service;
using Kmila.Shared.Services;

namespace Kmila.Hardware.Cli;

/// <summary>
/// <c>kmila-board map new</c>: a pin map for a design on a board, written by <see cref="PinMapDocument"/> (the one writer
/// of the format): every port's bits to bind, the clock on the board's timer and every block's pins, all to choose.
/// </summary>
internal static class MapCommands
{
    public static int Run(string? sub, Options o) => sub switch
    {
        "new" => New(o),
        null => throw new UsageException("map needs what to do: new."),
        _ => throw new UsageException($"unknown map command '{sub}' (new)."),
    };

    // The design's ports and blocks as fpga build sees them (the netlist compiled), its clock by --clock or by Kmila's rule.
    private static int New(Options o)
    {
        string output = o.Require("--out");
        if (File.Exists(output))
            throw new UsageException($"--out {output} already exists: choose another file or remove that one (a map is not overwritten).");
        string model = o.Require("--model");
        var board = BoardCatalog.Load(o.BoardsDir).Get(model);
        string netlist = o.Require("--netlist");
        var compiled = FpgaCommands.Compile(netlist, o.Get("--top"), watches: false).Compiled.Bitstream;
        string? clock;
        using (var fpga = NativeFpga.Open(compiled.ToBytes(), netlist))
            clock = o.Get("--clock") is { } name
                ? FpgaPorts.Input(fpga, name, netlist, BoardRequestPart.Clock).Name
                : FpgaPorts.FindClock(fpga, ClockPortPolicy.IsClockPortName)?.Name;
        double? hz = o.Get("--hz") is { } text
            ? double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double f) && f > 0
                ? f
                : throw new UsageException($"--hz expects a frequency in Hz greater than 0 (0.5, 2, 1000…), got '{text}'.")
            : null;
        var map = PinMapDocument.New(board.Id, BoardLink.PortsOf(compiled), BoardLink.BlocksOf(compiled), clock, hz, output);
        File.WriteAllText(output, map.ToText());
        Console.WriteLine($"{output}: mapa de {netlist} para {board.Id}: {map.Bindings.Count} bits de puertos y {map.BlockPins.Count} pines de bloques " +
                          $"por elegir{(clock is null ? ", sin reloj" : $", reloj {clock} en el temporizador de la placa")}. Pon un pin en cada \"pin\" vacío " +
                          $"(kmila-board boards lista los de {board.Id}) y compílalo con kmila-board fpga build --map {output}.");
        return 0;
    }
}
