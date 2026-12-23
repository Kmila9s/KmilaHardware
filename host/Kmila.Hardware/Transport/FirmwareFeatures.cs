using Kmila.Hardware.Protocol;

namespace Kmila.Hardware.Transport;

/// <summary>
/// What a board's firmware does that its hello has no capability bit for (the byte is full, and one more would break
/// 0.5.0 hosts): the firmware version says it.
/// </summary>
public enum FirmwareFeature
{
    /// <summary>The board's blocks (.kbit format 2, HW-E6): <see cref="BoardSession.BlocksFirmware"/>.</summary>
    Blocks,
    /// <summary>Recording a run (revision 5, HW-E7): <see cref="BoardSession.RecordingFirmware"/>.</summary>
    Recording,
}

/// <summary>The first firmware of each <see cref="FirmwareFeature"/>, in one table.</summary>
public static class FirmwareFeatures
{
    /// <summary>The first firmware that has <paramref name="feature"/>.</summary>
    public static Version Least(FirmwareFeature feature) => feature switch
    {
        FirmwareFeature.Blocks => BoardSession.BlocksFirmware,
        FirmwareFeature.Recording => BoardSession.RecordingFirmware,
        _ => throw new ArgumentOutOfRangeException(nameof(feature), feature, "a firmware feature without its first version in FirmwareFeatures.Least"),
    };

    /// <summary>Whether the board that said <paramref name="hello"/> has <paramref name="feature"/>.</summary>
    public static bool Has(this BoardHello hello, FirmwareFeature feature) => hello.Firmware >= Least(feature);
}
