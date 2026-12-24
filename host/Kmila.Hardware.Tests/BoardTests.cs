using Kmila.Hardware.Boards;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>The board catalog and the map validation (HW1).</summary>
public class BoardTests
{
    private static string Dir(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static readonly BoardCatalog Catalog = BoardCatalog.Load(Dir("boards"));

    private static readonly IReadOnlyList<DesignPort> Contador =
    [
        new("clk", true, false, 1),
        new("rst", true, false, 1),
        new("en", true, false, 1),
        new("q", false, true, 4, 0, 3),
    ];

    [Fact]
    public void Catalog_loads_every_board()
    {
        var ids = Catalog.All.Select(b => b.Id).Order(StringComparer.Ordinal).ToList();
        // HW-E9 adds the catalog-only files (Pi Zero and three GALs), approved by the user on 2026-12-23.
        string[] expected = ["atf22v10c", "esp32-devkitc", "gal16v8", "gal22v10", "mega2560", "nano", "pico2", "pizero", "uno-r3"];
        Assert.True(ids.SequenceEqual(expected), $"catalog ids: {string.Join(", ", ids)}; expected {string.Join(", ", expected)}.");
    }

    [Fact]
    public void Esp32_reserves_the_flash_and_serial_pins_and_has_input_only_pins()
    {
        var esp = Catalog.Get("esp32-devkitc");
        foreach (var n in new[] { 1, 3, 6, 7, 8, 9, 10, 11 })
            Assert.True(esp.PinByNumber(n)?.Reserved is not null, $"GPIO{n} must be reserved on the ESP32 (flash or USB serial).");
        foreach (var n in new[] { 34, 35, 36, 39 })
        {
            var pin = esp.PinByNumber(n)!;
            Assert.True(pin.Can(PinCapability.In) && !pin.Can(PinCapability.Out) && !pin.Can(PinCapability.PullUp),
                $"GPIO{n} is input-only without pulls on the ESP32; the catalog says: {string.Join(",", pin.Caps)}.");
        }
    }

    [Fact]
    public void Demo_map_is_valid_for_the_counter()
    {
        var map = PinMap.Load(Path.Combine(Dir("maps"), "contador-esp32.json"));
        var problems = map.Validate(Catalog.Get(map.Board), Contador);
        Assert.True(problems.Count == 0, "maps/contador-esp32.json should be valid:\n" + string.Join("\n", problems));
    }

    public static TheoryData<string, string, string> BadBindings() => new()
    {
        // port, pin + dir, expected fragment of the message
        { "q[0]", "GPIO1|out", "reserved" },
        { "q[0]", "GPIO34|out", "cannot be an output" },
        { "q[0]", "GPIO99|out", "has no pin 'GPIO99'" },
        { "q[4]", "GPIO4|out", "bit 4 does not exist" },
        { "q", "GPIO4|out", "has 4 bits" },
        { "q[x]", "GPIO4|out", "does not select one bit" },
        { "nada", "GPIO4|out", "has no port 'nada'" },
        { "rst", "GPIO4|out", "is an input of the design" },
        { "q[0]", "GPIO4|in", "is an output of the design" },
        { "rst", "GPIO34|in|up", "no internal pull-up" },
    };

    [Theory]
    [MemberData(nameof(BadBindings))]
    public void Bad_binding_is_explained(string port, string pinSpec, string expected)
    {
        var parts = pinSpec.Split('|');
        var binding = new PinBinding
        {
            Port = port,
            Pin = parts[0],
            Dir = parts[1] == "out" ? BindingDirection.Out : BindingDirection.In,
            Pull = parts.Length > 2 ? Pull.Up : Pull.None,
        };
        var map = new PinMap { Board = "esp32-devkitc", Bindings = [binding], Source = "test.json" };
        var problems = map.Validate(Catalog.Get("esp32-devkitc"), Contador);
        Assert.True(problems.Any(p => p.Contains(expected, StringComparison.Ordinal) && p.StartsWith("test.json: binding #1", StringComparison.Ordinal)),
            $"binding {port} → {pinSpec}: expected a problem naming the map, the binding and «{expected}»; got:\n  " +
            (problems.Count == 0 ? "(none)" : string.Join("\n  ", problems)));
    }

    [Fact]
    public void Two_bindings_on_one_pin_are_refused()
    {
        var map = new PinMap
        {
            Board = "esp32-devkitc",
            Source = "dup.json",
            Bindings =
            [
                new PinBinding { Port = "q[0]", Pin = "GPIO4", Dir = BindingDirection.Out },
                new PinBinding { Port = "q[1]", Pin = "gpio4", Dir = BindingDirection.Out },
            ],
        };
        var problems = map.Validate(Catalog.Get("esp32-devkitc"), Contador);
        Assert.True(problems.Any(p => p.Contains("already used by binding #1", StringComparison.Ordinal)),
            "a pin used twice (names compared without case) must be refused; got:\n  " + string.Join("\n  ", problems));
    }

    [Fact]
    public void Unknown_board_lists_the_known_ones()
    {
        var ex = Assert.Throws<KeyNotFoundException>(() => Catalog.Get("esp8266"));
        Assert.True(ex.Message.Contains("esp32-devkitc", StringComparison.Ordinal), $"the message should list the known boards: {ex.Message}");
    }
}

/// <summary>The firmware's pin tables say what the catalog says: one source of truth, checked.</summary>
public class FirmwarePinTableTests
{
    [Fact]
    public void Firmware_pin_tables_match_the_catalog()
    {
        string header = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "firmware", "board_esp32_devkitc.h"));
        var board = BoardCatalog.Load(Path.Combine(AppContext.BaseDirectory, "boards")).Get("esp32-devkitc");
        var usable = board.Pins.Where(p => p.Reserved is null).ToList();
        var expected = new Dictionary<string, IEnumerable<int>>
        {
            ["kOutputPins"] = usable.Where(p => p.Can(PinCapability.Out)).Select(p => p.Number),
            ["kInputPins"] = usable.Where(p => p.Can(PinCapability.In)).Select(p => p.Number),
            ["kPullUpPins"] = usable.Where(p => p.Can(PinCapability.PullUp)).Select(p => p.Number),
            ["kPullDownPins"] = usable.Where(p => p.Can(PinCapability.PullDown)).Select(p => p.Number),
        };
        foreach (var (table, pins) in expected)
        {
            var match = System.Text.RegularExpressions.Regex.Match(header, table + @"\[\] = \{([^}]*)\}");
            Assert.True(match.Success, $"firmware/include/board_esp32_devkitc.h has no table {table}.");
            var inFirmware = match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
            var inCatalog = pins.Order().ToList();
            Assert.True(inFirmware.SequenceEqual(inCatalog),
                $"{table}: firmware has [{string.Join(", ", inFirmware)}], boards/esp32-devkitc.json says [{string.Join(", ", inCatalog)}]. " +
                $"Only in firmware: [{string.Join(", ", inFirmware.Except(inCatalog))}]; only in the catalog: [{string.Join(", ", inCatalog.Except(inFirmware))}].");
        }
    }
}
