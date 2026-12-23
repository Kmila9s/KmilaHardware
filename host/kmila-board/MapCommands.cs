using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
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

    // The design's ports and blocks as the synthesized netlist has them (nothing compiled: a map comes before the .kbit),
    // its clock by --clock or by Kmila's rule.
    private static int New(Options o)
    {
        string output = o.Require("--out");
        if (File.Exists(output))
            throw new UsageException($"--out {output} already exists: choose another file or remove that one (a map is not overwritten).");
        var board = BoardCatalog.Load(o.BoardsDir).Get(o.Require("--model"));
        string netlist = o.Require("--netlist");
        var (ports, blocks) = BoardLink.Of(new YosysJsonSource(FpgaFiles.ReadText(netlist), netlist).Read(o.Get("--top")));
        string? clock = FpgaPorts.Clock(ports, o.Get("--clock"), netlist, ClockPortPolicy.IsClockPortName)?.Name;
        var map = PinMapDocument.New(board.Id, ports, blocks, clock, o.Hz(), output);
        File.WriteAllText(output, map.ToText());
        Console.WriteLine($"{output}: mapa de {netlist} para {board.Id}: {map.Bindings.Count} bits de puertos y {map.BlockPins.Count} pines de bloques " +
                          $"por elegir{(clock is null ? ", sin reloj" : $", reloj {clock} en el temporizador de la placa")}. Pon un pin en cada \"pin\" vacío " +
                          $"(kmila-board boards lista los de {board.Id}) y compílalo con kmila-board fpga build --map {output}.");
        return 0;
    }
}
