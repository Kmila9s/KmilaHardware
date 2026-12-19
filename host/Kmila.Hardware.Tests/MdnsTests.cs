using System.Net;
using System.Text;
using Kmila.Hardware.Discovery;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The own mDNS client: the query it sends, and answers written byte by byte here as RFC 1035 lays them out (names
/// compressed with pointers, as ESP-IDF's responder sends them), independent of the parser under test.
/// </summary>
public class MdnsTests
{
    [Fact]
    public void The_query_asks_for_the_kmila_service_once()
    {
        var q = DnsMessage.Query(0x1234, "_kmila._tcp.local", DnsType.Ptr);
        byte[] expected =
        [
            0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
            6, .. "_kmila"u8, 4, .. "_tcp"u8, 5, .. "local"u8, 0,
            0, 12, 0, 1,
        ];
        Assert.True(q.SequenceEqual(expected), $"PTR query bytes\n expected {Convert.ToHexString(expected)}\n got      {Convert.ToHexString(q)}");
    }

    // A response like ESP-IDF's to the PTR query: the PTR answer, then SRV, TXT and A as additional records.
    private static byte[] BoardAnswer(bool withA = true)
    {
        var p = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, (byte)(withA ? 3 : 2) };
        // Answer: _kmila._tcp.local PTR kmila-a1b2c3._kmila._tcp.local
        int service = p.Count; // 12
        p.AddRange([6, .. "_kmila"u8, 4, .. "_tcp"u8, 5, .. "local"u8, 0]);
        int local = service + 1 + 6 + 1 + 4; // where "local" starts
        p.AddRange([0, 12, 0, 1, 0, 0, 0, 120]);
        var rdata = new List<byte> { 12 };
        rdata.AddRange("kmila-a1b2c3"u8.ToArray());
        rdata.AddRange([0xC0, (byte)service]);
        p.AddRange([0, (byte)rdata.Count]);
        int instance = p.Count;
        p.AddRange(rdata);
        // SRV of the instance: priority 0, weight 0, port 7269, target kmila-a1b2c3.local
        p.AddRange([0xC0, (byte)instance, 0, 33, 0x80, 1, 0, 0, 0, 120]);
        var srv = new List<byte> { 0, 0, 0, 0, 0x1C, 0x65, 12 };
        srv.AddRange("kmila-a1b2c3"u8.ToArray());
        srv.AddRange([0xC0, (byte)local]);
        p.AddRange([0, (byte)srv.Count]);
        int target = p.Count + 6;
        p.AddRange(srv);
        // TXT of the instance
        p.AddRange([0xC0, (byte)instance, 0, 16, 0x80, 1, 0, 0, 0, 120]);
        var txt = new List<byte>();
        foreach (var entry in new[] { "id=esp32-devkitc", "fw=0.3.0", "var=debug", "busy=0" })
        {
            txt.Add((byte)entry.Length);
            txt.AddRange(Encoding.ASCII.GetBytes(entry));
        }
        p.AddRange([0, (byte)txt.Count]);
        p.AddRange(txt);
        if (withA)
            p.AddRange([0xC0, (byte)target, 0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4, 192, 168, 0, 57]);
        return [.. p];
    }

    [Fact]
    public void A_board_answer_becomes_a_board_with_its_name_address_and_firmware()
    {
        var records = DnsMessage.Parse(BoardAnswer(), IPAddress.Parse("192.168.0.57"));
        var result = MdnsBrowser.Assemble(records, []);
        var b = Assert.Single(result.Boards);
        Assert.True(b.BoardName == "kmila-a1b2c3" && b.Address.ToString() == "192.168.0.57" && b.Port == 7269,
            $"expected kmila-a1b2c3 at 192.168.0.57:7269; got {b.BoardName} at {b.Address}:{b.Port}.");
        Assert.True(b.Model == "esp32-devkitc" && b.Firmware == "0.3.0" && b.Variant == "debug" && !b.Busy,
            $"TXT read as model {b.Model}, fw {b.Firmware}, var {b.Variant}, busy {b.Busy}.");
        Assert.True(result.Problems.Count == 0, $"a complete answer has no problems; got: {string.Join("; ", result.Problems)}");
    }

    [Fact]
    public void Without_an_A_record_the_sender_is_the_address()
    {
        var records = DnsMessage.Parse(BoardAnswer(withA: false), IPAddress.Parse("192.168.4.1"));
        var b = Assert.Single(MdnsBrowser.Assemble(records, []).Boards);
        Assert.True(b.Address.ToString() == "192.168.4.1", $"the board answers for itself: its address is the sender's; got {b.Address}.");
    }

    [Fact]
    public void A_cut_packet_says_where_it_ends()
    {
        var packet = BoardAnswer();
        var ex = Assert.Throws<FormatException>(() => DnsMessage.Parse(packet.AsSpan(0, 60)));
        Assert.True(ex.Message.Contains("ends at byte 60", StringComparison.Ordinal), $"a packet cut at 60 bytes must say so; got: {ex.Message}");
    }

    [Fact]
    public void A_pointer_loop_is_refused_not_followed()
    {
        byte[] packet = [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1, 0, 0, 0, 1, 0, 0];
        var ex = Assert.Throws<FormatException>(() => DnsMessage.Parse(packet));
        Assert.True(ex.Message.Contains("loops or points forward", StringComparison.Ordinal), $"a name pointing at itself must be refused; got: {ex.Message}");
    }

    [Fact]
    public void A_query_is_not_taken_for_an_answer()
    {
        var ex = Assert.Throws<FormatException>(() => DnsMessage.Parse(DnsMessage.Query(1, "_kmila._tcp.local", DnsType.Ptr)));
        Assert.True(ex.Message.Contains("is a query", StringComparison.Ordinal), $"another PC's query must not be read as an answer; got: {ex.Message}");
    }

    [Fact]
    public void An_instance_without_its_srv_is_reported_not_dropped_silently()
    {
        var ptrOnly = DnsMessage.Parse(BoardAnswer()).Where(r => r.Type == DnsType.Ptr).ToList();
        var result = MdnsBrowser.Assemble(ptrOnly, []);
        Assert.True(result.Boards.Count == 0 && result.Problems.Single().Contains("without its address record (SRV)", StringComparison.Ordinal),
            $"a PTR alone gives no board and says why; problems: {string.Join("; ", result.Problems)}");
    }
}
