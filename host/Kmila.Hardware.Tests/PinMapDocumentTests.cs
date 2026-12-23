using Kmila.Hardware.Boards;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// PinMapDocument (HW-E8), the one writer of the pin map format: a new map reads as the board reads it, editing keeps
/// what the editor does not show, and text that is not a map says where.
/// </summary>
public class PinMapDocumentTests
{
    private static readonly BoardModel Esp32 = BoardCatalog.Load(Path.Combine(AppContext.BaseDirectory, "boards")).Get("esp32-devkitc");

    // counter8's ports (clk, n_rst, cout of 8 bits) and a UART block.
    private static readonly DesignPort[] Ports =
    [
        new("clk", true, false, 1), new("n_rst", true, false, 1), new("cout", false, true, 8, 0, 7),
    ];

    private static readonly DesignBlock[] Blocks = [new("u_uart", "kmila_uart")];

    [Fact]
    public void A_new_map_filled_in_reads_as_the_board_reads_it_and_has_no_problems()
    {
        var doc = PinMapDocument.New(Esp32.Id, Ports, Blocks, clock: "clk");
        string[] expected = ["n_rst", .. Enumerable.Range(0, 8).Select(i => $"cout[{i}]")];
        Assert.True(doc.Bindings.Select(b => b.Port).SequenceEqual(expected) && doc.Bindings.All(b => b.Pin == ""),
            $"a new map binds every bit but the clock's, from bit 0, with no pin chosen ({string.Join(", ", expected)}); got " +
            $"{string.Join(", ", doc.Bindings.Select(b => $"{b.Port}={b.Pin}"))}.");
        Assert.True(doc.Clock is { Port: "clk", Source: "timer", Hz: MapClock.DefaultHz },
            $"the clock goes on the board's timer at the reader's default {MapClock.DefaultHz} Hz; got {doc.Clock}.");
        Assert.True(doc.BlockPins.Select(p => $"{p.Instance}.{p.Role}").SequenceEqual(["u_uart.tx", "u_uart.rx"]),
            $"a new map lists every pin of every block (u_uart.tx, u_uart.rx); got {string.Join(", ", doc.BlockPins.Select(p => $"{p.Instance}.{p.Role}"))}.");

        // Every binding and block pin on its own free pin that can do its direction.
        var free = new Queue<BoardPin>(Esp32.Pins.Where(p => p.Reserved is null && p.Caps.Contains(PinCapability.In) && p.Caps.Contains(PinCapability.Out)));
        foreach (var b in doc.Bindings)
            doc.SetBindingPin(b.Index, free.Dequeue().Name);
        foreach (var p in doc.BlockPins)
            doc.SetBlockPin(p.Instance, p.Role, free.Dequeue().Name);
        var map = doc.ToMap();
        var problems = map.Validate(Esp32, Ports, Blocks);
        Assert.True(problems.Count == 0, $"a new map with every pin chosen must be usable; the board's reader says:\n{string.Join('\n', problems)}");
        Assert.True(map.TimerClockPort == "clk" && map.Clock!.EffectiveHz == MapClock.DefaultHz,
            $"the board reads the clock on its timer at {MapClock.DefaultHz} Hz; got {map.TimerClockPort} at {map.Clock?.EffectiveHz}.");
    }

    [Fact]
    public void Editing_a_map_keeps_what_the_editor_does_not_show()
    {
        const string text = """
            {
              "board": "esp32-devkitc",
              "bindings": [
                { "port": "n_rst", "pin": "BOOT", "dir": "in", "pull": "up", "activeLow": true },
                { "port": "led", "pin": "", "dir": "out" }
              ],
              "clock": { "port": "clk", "source": "pin", "pin": "GPIO34", "edge": "rising", "debounceMs": 5 },
              "note": "written by hand"
            }
            """;
        var doc = PinMapDocument.Parse(text, "hand.json");
        doc.SetBindingPin(1, "LED");
        var again = PinMapDocument.Parse(doc.ToText(), "hand.json");
        string written = doc.ToText();
        Assert.True(again.Bindings[1].Pin == "LED" && again.Bindings[0].Pin == "BOOT",
            $"the edited binding has its new pin and the other keeps its own; got {string.Join(", ", again.Bindings)}.");
        foreach (string kept in new[] { "\"pull\": \"up\"", "\"activeLow\": true", "\"pin\": \"GPIO34\"", "\"debounceMs\": 5", "\"note\": \"written by hand\"" })
            Assert.True(written.Contains(kept, StringComparison.Ordinal), $"editing a pin must keep {kept} as written; the map is now:\n{written}");
    }

    [Fact]
    public void A_map_the_board_reads_with_comments_a_trailing_comma_and_keys_in_any_case_is_read_too()
    {
        const string text = """
            {
              // written by hand
              "Board": "esp32-devkitc",
              "Bindings": [ { "Port": "led", "Pin": "LED", "Dir": "out" }, ],
            }
            """;
        var map = PinMap.Parse(text, "hand.json");
        var doc = PinMapDocument.Parse(text, "hand.json");
        Assert.True(doc.Board == map.Board && doc.Bindings is [{ Port: "led", Pin: "LED", Dir: "out" }],
            $"what PinMap reads ({map.Board}, {map.Bindings.Count} binding) the writer reads as well; got {doc.Board}, {string.Join(", ", doc.Bindings)}.");
    }

    [Theory]
    [InlineData("{\n  \"board\": ,\n}", "line 2")]
    [InlineData("{ \"bindings\": [] }", "no \"board\"")]
    public void Text_that_is_not_a_map_says_where(string text, string says)
    {
        var ex = Assert.Throws<InvalidDataException>(() => PinMapDocument.Parse(text, "bad.json"));
        Assert.True(ex.Message.StartsWith("bad.json: ", StringComparison.Ordinal) && ex.Message.Contains(says, StringComparison.Ordinal),
            $"«{text}» must be refused naming the file and saying «{says}»; got: {ex.Message}");
    }

    [Fact]
    public void A_pin_for_a_binding_that_does_not_exist_says_how_many_there_are()
    {
        var doc = PinMapDocument.New(Esp32.Id, Ports, [], clock: "clk");
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => doc.SetBindingPin(9, "GPIO4"));
        Assert.True(ex.Message.Contains("has 9 bindings", StringComparison.Ordinal) && ex.Message.Contains("#9", StringComparison.Ordinal),
            $"binding #9 of a map with 9 (0…8) must be refused saying how many there are; got: {ex.Message}");
    }
}
