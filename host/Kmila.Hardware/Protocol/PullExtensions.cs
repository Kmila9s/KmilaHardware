using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Boards;

/// <summary>The pull of an input as the protocol's pin mode.</summary>
public static class PullExtensions
{
    public static PinMode ToPinMode(this Pull pull) => pull switch
    {
        Pull.Up => PinMode.InputPullUp,
        Pull.Down => PinMode.InputPullDown,
        _ => PinMode.Input,
    };
}
