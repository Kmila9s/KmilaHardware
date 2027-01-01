using System.Text.Json;
using System.Text.Json.Nodes;
using Kmila.Hardware.Boards;
using Kmila.Hardware.Fpga;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// HW-E11: the board catalog in its own assembly (Kmila.Hardware.Boards). Read from text or built in, it is the catalog
/// read from boards/; its errors name where the text came from; and the assembly needs nothing but the BCL, so it can go
/// to the App in Wasm and to KmilaCircuits' adapter.
/// </summary>
public class BoardCatalogTextTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "boards");

    // A board as its JSON: the whole record, nested lists included (records compare lists by reference).
    private static string Spelled(BoardModel board) => JsonSerializer.Serialize(board, BoardModel.Json);

    public static TheoryData<string> BoardFiles()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(Folder, "*.json").Order(StringComparer.Ordinal))
            if (Path.GetFileName(file) != "schema.json")
                data.Add(Path.GetFileName(file));
        return data;
    }

    [Theory]
    [MemberData(nameof(BoardFiles))]
    public void A_board_parsed_from_its_text_is_the_one_loaded_from_its_file(string file)
    {
        string path = Path.Combine(Folder, file);
        string fromFile = Spelled(BoardModel.Load(path)), fromText = Spelled(BoardModel.Parse(File.ReadAllText(path), $"the text of {file}"));
        Assert.True(fromText == fromFile, $"{file}: read with Parse it must be the board Load reads.\ntext: {fromText}\nfile: {fromFile}");
    }

    [Fact]
    public void The_built_in_catalog_is_the_one_in_boards()
    {
        var folder = BoardCatalog.Load(Folder);
        var builtIn = BoardCatalog.BuiltIn;
        string[] want = [.. folder.All.Select(b => b.Id).Order(StringComparer.Ordinal)];
        string[] got = [.. builtIn.All.Select(b => b.Id).Order(StringComparer.Ordinal)];
        Assert.True(got.SequenceEqual(want),
            $"the catalog built into Kmila.Hardware.Boards must have the boards of boards/: built in [{string.Join(", ", got)}], " +
            $"boards/ [{string.Join(", ", want)}]. A board file added or removed asks to build again.");
        foreach (var board in folder.All)
        {
            string inFolder = Spelled(board), inAssembly = Spelled(builtIn.Get(board.Id));
            Assert.True(inAssembly == inFolder,
                $"board '{board.Id}' built in must be the one in boards/ (a board file edited asks to build again).\n" +
                $"built in: {inAssembly}\nboards/: {inFolder}");
        }
    }

    [Fact]
    public void A_board_text_that_is_not_json_names_its_origin_and_line()
    {
        var ex = Assert.Throws<InvalidDataException>(() => BoardModel.Parse("{\n  \"id\": \"x\",\n  oops\n}", "resource boards/x.json"));
        Assert.True(ex.Message.StartsWith("resource boards/x.json: not a valid board file at line 3", StringComparison.Ordinal),
            $"the message should start with the origin, what is wrong and the line (3); got: {ex.Message}");
    }

    [Fact]
    public void An_inconsistent_board_text_names_its_origin_and_what_is_wrong()
    {
        // The ESP32's file with its first pin twice: the name and the number appear twice.
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "esp32-devkitc.json")))!;
        var first = node["pins"]![0]!;
        node["pins"]!.AsArray().Add(first.DeepClone());
        string pin = first["name"]!.GetValue<string>();

        var ex = Assert.Throws<InvalidDataException>(() => BoardModel.Parse(node.ToJsonString(), "the App's copy"));
        Assert.True(ex.Message.StartsWith("the App's copy: board 'esp32-devkitc' is inconsistent", StringComparison.Ordinal) &&
                    ex.Message.Contains($"pin name '{pin}' appears 2 times", StringComparison.Ordinal),
            $"the message should name the origin, the board and the pin used twice ('{pin}'); got: {ex.Message}");
    }

    [Fact]
    public void A_board_id_used_twice_names_both_origins()
    {
        string esp32 = File.ReadAllText(Path.Combine(Folder, "esp32-devkitc.json"));
        var ex = Assert.Throws<InvalidDataException>(() => BoardCatalog.Of([("first.json", esp32), ("second.json", esp32)], "the test's texts"));
        Assert.True(ex.Message == "second.json: board id 'esp32-devkitc' is already used by another file of the test's texts (first.json).",
            $"the message should name the second origin, the id, where they come from and the first origin; got: {ex.Message}");
    }

    [Theory]
    [InlineData(typeof(HardBlocks))]
    [InlineData(typeof(HardBlockSources))]
    [InlineData(typeof(PinMap))]
    [InlineData(typeof(PinMapDocument))]
    public void The_blocks_and_the_pin_maps_are_where_a_host_without_a_board_can_use_them(Type type)
    {
        string with = typeof(BoardModel).Assembly.GetName().Name!, where = type.Assembly.GetName().Name!;
        Assert.True(where == with, $"{type.FullName} must be in {with}, beside the catalog and without packages or native code; it is in {where}.");
    }

    [Fact]
    public void Kmila_Hardware_Boards_needs_nothing_but_the_BCL()
    {
        var references = typeof(BoardModel).Assembly.GetReferencedAssemblies().Select(a => a.Name!).Order(StringComparer.Ordinal).ToList();
        var foreign = references.Where(n => !(n.StartsWith("System", StringComparison.Ordinal) || n is "netstandard" or "mscorlib")
                                            || n.StartsWith("System.IO.Ports", StringComparison.Ordinal)).ToList();
        Assert.True(foreign.Count == 0,
            $"Kmila.Hardware.Boards must reference only the BCL; it references [{string.Join(", ", foreign)}] (all: {string.Join(", ", references)}).");
    }
}
