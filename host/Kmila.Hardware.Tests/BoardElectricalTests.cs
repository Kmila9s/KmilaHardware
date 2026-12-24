using Kmila.Hardware.Boards;
using Kmila.Hardware.Bridge;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>The electrical data of the board catalog (HW-E9): every number with its unit and its document.</summary>
public class BoardElectricalTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static readonly BoardCatalog Catalog = BoardCatalog.Load(Dir("boards"));

    [Fact]
    public void Every_board_has_power_pins_and_electrical_data_from_its_documents()
    {
        foreach (var b in Catalog.All)
        {
            Assert.True(b.Electrical is { Io: { Vih: not null, Vil: not null, Voh: not null, Vol: not null } } && b.Power.Count > 0 && b.Sources.Count > 0,
                $"{b.Id}: expected sources, power pins and the four logic levels; sources {b.Sources.Count}, power {b.Power.Count}, " +
                $"electrical {(b.Electrical is null ? "none" : "present")}.");
            var levels = new[] { b.Electrical!.Io.Vih!, b.Electrical.Io.Vil!, b.Electrical.Io.Voh!, b.Electrical.Io.Vol! };
            foreach (var v in levels.Where(v => v.Derived is null))
                Assert.True(b.SourceOf(v) is not null && v.Where is not null,
                    $"{b.Id}: the level «{v.Text}» should name a document of the file and where in it; source {v.Source ?? b.Electrical.Source ?? "none"}, where {v.Where ?? "none"}.");
            Assert.True(b.Electrical.Io.Voh!.At is not null && b.Electrical.Io.Vol!.At is not null,
                $"{b.Id}: VOH and VOL need their test current (at) for the circuits simulator's output model; VOH at {b.Electrical.Io.Voh.At ?? "none"}, VOL at {b.Electrical.Io.Vol.At ?? "none"}.");
        }
    }

    [Fact]
    public void A_pin_takes_the_boards_values_with_what_it_changes()
    {
        var esp32 = Catalog.Get("esp32-devkitc");
        var cpu = esp32.ElectricalOf("GPIO4")!;
        var sdio = esp32.ElectricalOf("GPIO16")!;
        Assert.True(cpu.Recommended?.SourceCurrent?.Value is { Si: 0.040, Unit: "A" } && sdio.Recommended?.SourceCurrent?.Value is { Si: 0.020, Unit: "A" },
            $"GPIO4 (VDD3P3_CPU) should source 40 mA and GPIO16 (VDD_SDIO) 20 mA; got {cpu.Recommended?.SourceCurrent?.Text} and {sdio.Recommended?.SourceCurrent?.Text}.");
        Assert.True(sdio.Vih == cpu.Vih && sdio.Recommended?.SinkCurrent == cpu.Recommended?.SinkCurrent,
            $"what GPIO16 does not change comes from the board: VIH {sdio.Vih?.Text} vs {cpu.Vih?.Text}, sink {sdio.Recommended?.SinkCurrent?.Text} vs {cpu.Recommended?.SinkCurrent?.Text}.");
        var ex = Assert.Throws<KeyNotFoundException>(() => esp32.ElectricalOf("GPIO99"));
        Assert.True(ex.Message.Contains("'GPIO99'", StringComparison.Ordinal) && ex.Message.Contains("GPIO4", StringComparison.Ordinal),
            $"an unknown pin should be named, with the board's pins: {ex.Message}");
    }

    [Theory]
    [InlineData("\"vih\": \"2.4 mA\"", "electrical.io.vih is \"2.4 mA\"; expected a number in V")]
    [InlineData("\"vih\": {\"value\": \"2,4 V\", \"where\": \"T1\"}", "electrical.io.vih is \"2,4 V\"; expected a number in V")]
    [InlineData("\"vih\": {\"value\": \"2.4 V\", \"source\": \"nope\", \"where\": \"T1\"}", "electrical.io.vih cites source 'nope', which is not among the file's sources (ds)")]
    [InlineData("\"vih\": {\"value\": \"2.4 V\"}", "electrical.io.vih does not say where it comes from")]
    [InlineData("\"vih\": {\"value\": \"0.5 V\", \"where\": \"T1\"}, \"vil\": {\"value\": \"0.8 V\", \"where\": \"T1\"}", "electrical.io: vil 0.8 V is not below vih 0.5 V")]
    [InlineData("\"voh\": {\"value\": \"2.4 V\", \"at\": \"VOH >= 2 V\", \"where\": \"T1\"}", "electrical.io.voh.at is \"VOH >= 2 V\"; expected the test current in A")]
    [InlineData("\"vih\": {\"value\": \"2.4 V\", \"where\": \"T1\"}, \"absolute\": {\"sourceCurrent\": {\"value\": \"20 mA\", \"where\": \"T2\"}}, \"recommended\": {\"sourceCurrent\": {\"value\": \"40 mA\", \"where\": \"T3\"}}",
        "electrical.io: recommended.sourceCurrent 40 mA is above absolute.sourceCurrent 20 mA")]
    public void A_wrong_electrical_value_says_where_and_what_was_expected(string io, string expected)
    {
        string path = Write($$$"""
            {"id": "t", "name": "T", "mcu": "X", "voltage": 3.3,
             "sources": [{"id": "ds", "publisher": "P", "title": "Datasheet"}],
             "electrical": {"source": "ds", "supply": {"value": "3.3 V", "where": "T0"}, "io": { {{{io}}} }},
             "pins": [{"name": "IO1", "number": 1, "caps": ["in", "out"]}]}
            """);
        var ex = Assert.Throws<InvalidDataException>(() => LoadAndDelete(path));
        Assert.True(ex.Message.StartsWith(path, StringComparison.Ordinal) && ex.Message.Contains(expected, StringComparison.Ordinal),
            $"the error should name the file and say «{expected}»; it says: {ex.Message}");
    }

    [Fact]
    public void A_bank_and_a_power_pin_are_checked_against_the_pins()
    {
        string path = Write("""
            {"id": "t", "name": "T", "mcu": "X", "voltage": 3.3, "sources": [{"id": "ds", "publisher": "P", "title": "D"}],
             "power": [{"name": "IO1", "role": "out"}],
             "electrical": {"source": "ds", "banks": [{"name": "B0", "pins": ["IO1", "IO9"]}]},
             "pins": [{"name": "IO1", "number": 1, "caps": ["in"]}]}
            """);
        var ex = Assert.Throws<InvalidDataException>(() => LoadAndDelete(path));
        foreach (var expected in new[] { "electrical.banks[B0] lists pin 'IO9', which the board does not list", "power pin 'IO1' has the name of a signal pin" })
            Assert.True(ex.Message.Contains(expected, StringComparison.Ordinal), $"the error should say «{expected}»; it says: {ex.Message}");
    }

    [Fact]
    public void A_catalog_only_board_cannot_be_driven_and_says_why()
    {
        var gal = Catalog.Get("gal22v10");
        Assert.True(!gal.HasBridge && Catalog.Get("esp32-devkitc").HasBridge && Catalog.Get("pizero") is { HasBridge: false },
            $"the GALs and the Pi Zero are in the catalog only; esp32-devkitc has a bridge. gal22v10 bridge: {gal.HasBridge}.");
        var map = new PinMap { Board = gal.Id, Bindings = [new PinBinding { Port = "q[0]", Pin = "P14", Dir = BindingDirection.Out }] };
        var design = DesignLoader.Load([Path.Combine(Dir("designs"), "contador.vhdl")]);
        var ex = Assert.Throws<BridgeException>(() => BridgeRunner.EnsureUsable(design, gal, map));
        Assert.True(ex.Message.Contains("'gal22v10'", StringComparison.Ordinal) && ex.Message.Contains("no bridge firmware", StringComparison.Ordinal),
            $"the bridge should refuse the GAL and say it has no bridge firmware: {ex.Message}");
    }

    private static BoardModel LoadAndDelete(string path)
    {
        try
        {
            return BoardModel.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string Write(string json)
    {
        string path = Path.Combine(Path.GetTempPath(), $"kmila-board-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }
}
