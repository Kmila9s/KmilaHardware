using System.Globalization;
using Kmila.Hardware.Protocol;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>The host's codec against conformance/frames.txt, the same vectors the firmware is tested with.</summary>
public class ProtocolTests
{
    public sealed record Vector(string Name, byte[] Payload, ushort Crc, byte[] Wire)
    {
        public override string ToString() => Name;
    }

    private static readonly Lazy<IReadOnlyList<Vector>> Vectors = new(() =>
    {
        string path = Path.Combine(AppContext.BaseDirectory, "conformance", "frames.txt");
        return File.ReadLines(path)
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split('|', StringSplitOptions.TrimEntries))
            .Select(c => new Vector(c[0], Convert.FromHexString(c[1]),
                ushort.Parse(c[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture), Convert.FromHexString(c[3])))
            .ToList();
    });

    /// <summary>Every vector of conformance/frames.txt, in file order.</summary>
    internal static IReadOnlyList<Vector> Reference => Vectors.Value;

    /// <summary>The vector of conformance/frames.txt named <paramref name="name"/>.</summary>
    internal static Vector V(string name) =>
        Reference.SingleOrDefault(v => v.Name == name)
        ?? throw new InvalidOperationException($"conformance/frames.txt has no vector «{name}» (gen_frames.py).");

    /// <summary>The frame the vector <paramref name="name"/> carries, as the board sends it.</summary>
    internal static Frame Decode(string name)
    {
        var v = V(name);
        Assert.True(Frame.TryDecode(v.Wire.AsSpan(0, v.Wire.Length - 1), out var frame, out var error),
            $"{name}: the reference frame does not decode: {error}");
        return frame!;
    }

    /// <summary>Asserts the host built <paramref name="vector"/>'s payload byte for byte.</summary>
    internal static void SameAs(string vector, Frame built)
    {
        var v = V(vector);
        Assert.True(built.Payload().AsSpan().SequenceEqual(v.Payload),
            $"{vector}: the host builds {Convert.ToHexStringLower(built.Payload())}; the reference is {Convert.ToHexStringLower(v.Payload)}.");
    }

    public static TheoryData<Vector> All()
    {
        var data = new TheoryData<Vector>();
        foreach (var v in Vectors.Value)
            data.Add(v);
        return data;
    }

    [Fact]
    public void Crc_matches_the_published_check_value()
    {
        ushort crc = Crc16.Compute("123456789"u8);
        Assert.True(crc == 0x29B1, $"CRC-16/CCITT-FALSE of \"123456789\" is 0x29b1 by definition; the host gives 0x{crc:x4}.");
    }

    [Fact]
    public void Conformance_file_has_the_vectors() =>
        Assert.True(Vectors.Value.Count >= 17, $"conformance/frames.txt has {Vectors.Value.Count} vectors; expected at least 17 (gen_frames.py).");

    [Theory]
    [MemberData(nameof(All))]
    public void Encodes_like_the_reference(Vector v)
    {
        ushort crc = Crc16.Compute(v.Payload);
        Assert.True(crc == v.Crc, $"{v.Name}: CRC expected 0x{v.Crc:x4}, host gives 0x{crc:x4}.");
        var frame = new Frame((MessageType)v.Payload[0], v.Payload[1], v.Payload[2..]);
        var wire = frame.Encode();
        Assert.True(wire.AsSpan().SequenceEqual(v.Wire),
            $"{v.Name}: wire bytes differ.\n expected {Convert.ToHexStringLower(v.Wire)}\n got      {Convert.ToHexStringLower(wire)}");
    }

    [Theory]
    [MemberData(nameof(All))]
    public void Decodes_the_reference(Vector v)
    {
        bool ok = Frame.TryDecode(v.Wire.AsSpan(0, v.Wire.Length - 1), out var frame, out var error);
        Assert.True(ok, $"{v.Name}: the reference frame does not decode: {error}");
        Assert.True(frame!.Payload().AsSpan().SequenceEqual(v.Payload),
            $"{v.Name}: decoded payload {Convert.ToHexStringLower(frame.Payload())}, expected {Convert.ToHexStringLower(v.Payload)}.");
    }

    [Fact]
    public void Reader_splits_a_stream_and_skips_a_boot_banner()
    {
        var stream = new List<byte>();
        stream.AddRange("ets Jun  8 2016 00:22:57\r\nrst:0x1 (POWERON_RESET)\r\n"u8.ToArray());
        stream.Add(0);
        foreach (var v in Vectors.Value)
            stream.AddRange(v.Wire);
        var reader = new FrameReader();
        var frames = new List<Frame>();
        var dropped = new List<string>();
        // Feed in odd-sized chunks, as a serial port delivers.
        for (int i = 0; i < stream.Count; i += 7)
        {
            var (f, d) = reader.Feed(stream.Skip(i).Take(7).ToArray());
            frames.AddRange(f);
            dropped.AddRange(d);
        }
        Assert.True(frames.Count == Vectors.Value.Count,
            $"expected {Vectors.Value.Count} frames after the banner, got {frames.Count}; dropped: {string.Join(" / ", dropped)}");
        Assert.True(dropped.Count == 1, $"the boot banner should be dropped as one block; dropped {dropped.Count}: {string.Join(" / ", dropped)}");
    }

    [Fact]
    public void A_flipped_bit_is_reported_as_a_crc_mismatch()
    {
        var wire = Messages.Ping(7).Encode();
        wire[2] ^= 0x10;
        bool ok = Frame.TryDecode(wire.AsSpan(0, wire.Length - 1), out _, out var error);
        Assert.False(ok, "a frame with a flipped bit decoded as valid.");
        Assert.True(error!.Contains("CRC mismatch", StringComparison.Ordinal), $"expected a CRC mismatch reason, got: {error}");
    }

    [Fact]
    public void Hello_reply_reads_board_and_variant()
    {
        var v = Vectors.Value.Single(x => x.Name == "hello_reply_debug_esp32");
        Frame.TryDecode(v.Wire.AsSpan(0, v.Wire.Length - 1), out var frame, out _);
        var hello = Messages.ParseHelloReply(frame!);
        Assert.True(hello is { BoardId: "esp32-devkitc", Variant: FirmwareVariant.Debug, ProtocolVersion: 0 },
            $"hello reply read as {hello}; expected board esp32-devkitc, debug, protocol 0.");
        Assert.True(hello.Firmware == new Version(0, 1, 0), $"firmware read as {hello.Firmware}; expected 0.1.0.");
    }

    [Fact]
    public void A_short_message_names_its_type_and_length()
    {
        var ex = Assert.Throws<FormatException>(() => Messages.ParseInput(new Frame(MessageType.Input, 3, [1, 1])));
        Assert.True(ex.Message.Contains("Input", StringComparison.Ordinal) && ex.Message.Contains("2 bytes", StringComparison.Ordinal),
            $"the error should name the message type and the length it got: {ex.Message}");
    }
}
