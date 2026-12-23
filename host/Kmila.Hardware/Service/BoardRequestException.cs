namespace Kmila.Hardware.Service;

/// <summary>The part of a request to the board that is wrong (a head names it its own way: kmila-board as an option).</summary>
public enum BoardRequestPart
{
    /// <summary>The run's mode does not go with the rest (a free run with a clock or a number of cycles).</summary>
    Mode,
    /// <summary>The frequency of a run on the board's timer.</summary>
    Hz,
    /// <summary>The .kbit a clocked run or a watch needs (the one the board keeps).</summary>
    Kbit,
    /// <summary>The input that clocks the design.</summary>
    Clock,
    /// <summary>An input of the design given a value.</summary>
    Input,
    /// <summary>A signal to watch.</summary>
    Signal,
}

/// <summary>
/// A request the board was not even asked: it does not make sense for the design (an input it does not have, a frequency
/// out of range…). The message says what, in which .kbit, and what the design has instead (rule 25).
/// </summary>
public sealed class BoardRequestException(BoardRequestPart part, string message) : Exception(message)
{
    public BoardRequestPart Part { get; } = part;
}
