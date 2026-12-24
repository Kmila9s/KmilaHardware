using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Transport;

/// <summary>
/// What a board's firmware does that its hello has no capability bit for (the byte is full, and one more would break
/// 0.5.0 hosts): the firmware version says it.
/// </summary>
public enum FirmwareFeature
{
    /// <summary>The board's blocks (.kbit format 2, HW-E6): firmware 0.6.0.</summary>
    Blocks,
    /// <summary>Recording a run (revision 5, HW-E7): firmware 0.7.0.</summary>
    Recording,
    /// <summary>Ports with an enable, tri-state outputs and inouts on the board's pins (.kbit format 4, HW-E10): firmware 0.8.0.</summary>
    TriState,
}

/// <summary>The first firmware of each <see cref="FirmwareFeature"/>, in one table.</summary>
public static class FirmwareFeatures
{
    /// <summary>The first firmware that has <paramref name="feature"/>.</summary>
    public static Version Least(FirmwareFeature feature) => feature switch
    {
        FirmwareFeature.Blocks => Blocks,
        FirmwareFeature.Recording => Recording,
        FirmwareFeature.TriState => TriState,
        _ => throw new ArgumentOutOfRangeException(nameof(feature), feature, "a firmware feature without its first version in FirmwareFeatures.Least"),
    };

    private static readonly Version Blocks = new(0, 6, 0), Recording = new(0, 7, 0), TriState = new(0, 8, 0);

    /// <summary>Whether the board that said <paramref name="hello"/> has <paramref name="feature"/>.</summary>
    public static bool Has(this BoardHello hello, FirmwareFeature feature) => hello.Firmware >= Least(feature);
}
