using Kmila.Hardware.Fpga;
using Kmila.Hardware.Protocol;
using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// Ports with an enable on the real board (HW-E10, D-HW38), with no one at the board: open_drain-esp32.kbit (sda, an
/// inout on GPIO13 with its internal pull-up; pull_low on BOOT, pressed through DTR; level = sda on the LED; held counts
/// the cycles sda is low, up to 15). Released, GPIO13's pad reads its pull-up and the design reads it back; pulled low,
/// the pad reads 0 and held counts. Needs the debug firmware 0.8.0.
/// </summary>
public partial class Esp32FpgaHardwareTests
{
    private static readonly string OpenDrain = Kbit("open_drain-esp32.kbit");

    [Esp32HardwareFact]
    public async Task TriState1_an_open_drain_line_reads_its_pull_up_released_and_0_driven_and_the_design_reads_its_pad()
    {
        await using var rig = await Rig.OpenAsync(output);
        if (rig.Hello.Firmware < BoardSession.TriStateFirmware)
            Assert.Fail($"{rig.Port}: the tri-state tests need the firmware {BoardSession.TriStateFirmware} or later, and the board has " +
                        $"{rig.Hello.Firmware}: flash it (cd firmware && pio run -e esp32dev_debug -t upload).");
        byte[] image = File.ReadAllBytes(OpenDrain);
        ushort[] watched;
        byte clock;
        using (var pc = NativeFpga.Open(image, OpenDrain))
        {
            watched = [pc.WatchNumber("GPIO13"), pc.WatchNumber("GPIO2"), pc.WatchNumber("level"), pc.WatchNumber("held"), pc.WatchNumber("sda")];
            clock = (byte)pc.WatchNumber("clk");
        }
        async Task<string> Read()
        {
            var r = await rig.Session.FpgaWatchAsync(watched, Step);
            return $"GPIO13 {Value(r, 0)}, LED {Value(r, 1)}, level {Value(r, 2)}, held {Value(r, 3)}, sda's outside value {Value(r, 4)}";
        }

        await rig.Session.FpgaLoadAsync(image, null, Step);
        await rig.Session.FpgaRunAsync(new FpgaRunSettings(FpgaRunMode.Timer, clock, 20_000, 0), Step);  // 20 Hz
        await Task.Delay(500);
        string released = await Read();
        Assert.True(released == "GPIO13 1, LED 1, level 1, held 0, sda's outside value 1",
            $"released (BOOT up, pull_low = 0), GPIO13 must read its pull-up and the design read it back: expected 'GPIO13 1, LED 1, " +
            $"level 1, held 0, sda's outside value 1'; got '{released}'.{rig.Context()}");

        rig.Boot(true);  // pull_low = 1: the design drives sda low
        await Task.Delay(400);  // 8 cycles at 20 Hz: held counts them, below its 15
        var low = await rig.Session.FpgaWatchAsync(watched, Step);
        Assert.True(Value(low, 0) == 0 && Value(low, 1) == 0 && Value(low, 2) == 0 && Value(low, 3) > 0 && Value(low, 4) == 1,
            $"driven low (BOOT pressed), GPIO13's pad must read 0, the design read its own 0 (level, the LED), held count, and the " +
            $"outside value stay the last one released (1); got GPIO13 {Value(low, 0)}, LED {Value(low, 1)}, level {Value(low, 2)}, " +
            $"held {Value(low, 3)}, sda's outside value {Value(low, 4)} after {low.Cycles} cycles.{rig.Context()}");

        rig.Boot(false);
        await Task.Delay(300);
        var again = await rig.Session.FpgaWatchAsync(watched, Step);
        await Task.Delay(300);
        var later = await rig.Session.FpgaWatchAsync(watched, Step);
        Assert.True(Value(again, 0) == 1 && Value(again, 1) == 1 && Value(again, 2) == 1 && Value(again, 4) == 1 &&
                    Value(again, 3) >= Value(low, 3) && Value(later, 3) == Value(again, 3) && later.Cycles > again.Cycles,
            $"released again (BOOT up), GPIO13 must read its pull-up again and held stop counting; got GPIO13 {Value(again, 0)}, LED " +
            $"{Value(again, 1)}, level {Value(again, 2)}, sda's outside value {Value(again, 4)}, held {Value(low, 3)} → {Value(again, 3)} " +
            $"→ {Value(later, 3)} over cycles {again.Cycles} → {later.Cycles}.{rig.Context()}");
    }
}
