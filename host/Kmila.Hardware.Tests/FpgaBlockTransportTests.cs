using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Kmila.Hardware.Fpga;
using Kmila.Hardware.Fpga.Yosys;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>
/// The board's blocks on the PC (HW-E6 E6.4): the native edge logic with the PC's transports, real sockets on the
/// loopback included. Each design is a netlist as GHDL + yosys leave it.
/// </summary>
public class FpgaBlockTransportTests
{
    private static NativeFpga Design(string json, string top) =>
        NativeFpga.Open(BitstreamCompiler.Compile(new YosysJsonSource(json, top + ".json").Read(top)).Bitstream.ToBytes(), top + ".kbit");

    private static string Bits(long value, int width) =>
        string.Join(", ", Enumerable.Range(0, width).Select(i => (value >> i & 1) == 1 ? "\"1\"" : "\"0\""));

    // One clock cycle of each design, until `done` or the time runs out (the transports are real: their packets take
    // real time).
    private static void Run(Func<bool> done, TimeSpan limit, params (NativeBlocks Blocks, NativeFpga Fpga)[] designs)
    {
        uint[] low = [0], high = [1];
        var watch = Stopwatch.StartNew();
        while (!done() && watch.Elapsed < limit)
            foreach (var (blocks, fpga) in designs)
            {
                var clock = fpga.Port("clk");
                blocks.RisingEdge(clock, high);
                fpga.Set(clock, low);
                fpga.Settle();
            }
    }

    [Fact]
    public void A_udp_echo_answers_a_real_datagram_from_this_pc()
    {
        const string echo = """
            {"modules": {"udp_eco": {
              "ports": {"clk": {"direction": "input", "bits": [2]}},
              "cells": {"u_udp": {"type": "kmila_udp", "parameters": {},
                        "connections": {"clk": [2], "tx_data": [10, 11, 12, 13, 14, 15, 16, 17], "tx_last": [18], "tx_valid": [19],
                                        "tx_ready": [20], "rx_data": [10, 11, 12, 13, 14, 15, 16, 17], "rx_last": [18],
                                        "rx_valid": [19], "rx_ready": [20], "link_up": []}}},
              "netnames": {}
            }}}
            """;
        using var fpga = Design(echo, "udp_eco");
        var udp = new UdpBlockTransport(0, 0);
        using var blocks = new NativeBlocks(fpga, new Dictionary<string, IBlockTransport> { ["u_udp"] = udp });
        fpga.Set(fpga.Port("clk"), [0]);
        fpga.PowerUp();
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Send("hola"u8.ToArray(), new IPEndPoint(IPAddress.Loopback, udp.Port));
        Run(() => client.Available > 0, TimeSpan.FromSeconds(5), (blocks, fpga));
        Assert.True(client.Available > 0, "the design did not answer the datagram in 5 s.");
        IPEndPoint? from = null;
        string got = System.Text.Encoding.ASCII.GetString(client.Receive(ref from));
        Assert.True(got == "hola" && from!.Port == udp.Port, $"expected \"hola\" back from port {udp.Port}, got \"{got}\" from {from}.");
    }

    // An ESP-NOW block that keeps sending 'K' to DEST, and shows what it receives on rx_data / rx_valid / rx_src and how
    // its sends end on tx_done / tx_ok.
    private static string Radio(long dest) => """
        {"modules": {"radio": {
          "ports": {"clk": {"direction": "input", "bits": [2]},
                    "got": {"direction": "output", "bits": [30, 31, 32, 33, 34, 35, 36, 37]}, "valid": {"direction": "output", "bits": [38]},
                    "src": {"direction": "output", "bits": [SRC]}, "done": {"direction": "output", "bits": [40]}, "ok": {"direction": "output", "bits": [41]}},
          "cells": {"u_now": {"type": "kmila_espnow", "parameters": {},
                    "connections": {"clk": [2], "tx_dest": [DEST], "tx_data": [DATA], "tx_last": ["1"], "tx_valid": ["1"], "tx_ready": [],
                                    "tx_done": [40], "tx_ok": [41], "rx_src": [SRC], "rx_data": [30, 31, 32, 33, 34, 35, 36, 37],
                                    "rx_last": [], "rx_valid": [38], "rx_ready": ["1"]}}},
          "netnames": {}
        }}}
        """.Replace("DEST", Bits(dest, 48), StringComparison.Ordinal).Replace("DATA", Bits('K', 8), StringComparison.Ordinal)
           .Replace("SRC", string.Join(", ", Enumerable.Range(100, 48)), StringComparison.Ordinal);

    [Fact]
    public void Two_simulations_talk_espnow_and_a_broadcast_is_confirmed()
    {
        using var a = Design(Radio(0xFFFF_FFFF_FFFF), "radio");
        using var b = Design(Radio(0xFFFF_FFFF_FFFF), "radio");
        var airA = new AirTransport(201);
        var airB = new AirTransport(201);
        using var ba = new NativeBlocks(a, new Dictionary<string, IBlockTransport> { ["u_now"] = airA });
        using var bb = new NativeBlocks(b, new Dictionary<string, IBlockTransport> { ["u_now"] = airB });
        bool confirmed = false;
        Run(() => (confirmed |= a.Read(a.Port("done"))[0] == 1 && a.Read(a.Port("ok"))[0] == 1) && b.Read(b.Port("valid"))[0] == 1,
            TimeSpan.FromSeconds(5), (ba, a), (bb, b));
        uint got = b.Read(b.Port("got"))[0];
        var src = b.Read(b.Port("src"));
        ulong mac = src[0] | (ulong)src[1] << 32, expected = airA.Mac.Aggregate(0UL, (v, x) => v << 8 | x);
        Assert.True(confirmed, "a's broadcast was never confirmed (tx_done and tx_ok 1).");
        Assert.True(got == 'K' && mac == expected, $"b received 0x{got:X2} from {mac:X12}; expected 'K' from a, {expected:X12}.");
    }

    [Fact]
    public void A_unicast_to_a_mac_nobody_has_ends_unconfirmed()
    {
        using var a = Design(Radio(0x02_00_00_00_CA_0F), "radio");  // group 202, place 15: nobody
        using var blocks = new NativeBlocks(a, new Dictionary<string, IBlockTransport> { ["u_now"] = new AirTransport(202) });
        bool done = false, ok = false;
        Run(() =>
        {
            done = a.Read(a.Port("done"))[0] == 1;
            ok = a.Read(a.Port("ok"))[0] == 1;
            return done;
        }, AirTransport.AckTimeout * 20, (blocks, a));
        Assert.True(done && !ok, $"after the acknowledgement's time, tx_done 1 and tx_ok 0; got done {done}, ok {ok}.");
    }

    [Theory]
    [InlineData("uart_probe", "u_uart")]
    [InlineData("uart_probe_fast", "probe.u_uart")]
    public void The_uart_probe_hears_its_thousand_bytes_in_order_on_a_loop(string probe, string block)
    {
        // conformance/kvfpga/blocks: GHDL + yosys's netlist of the design the board's test runs (tools/oracle.sh blocks).
        string path = Path.Combine(AppContext.BaseDirectory, "conformance", "kvfpga", "blocks", probe + ".json.gz");
        using var fpga = NativeFpga.Open(BitstreamCompiler.Compile(new YosysJsonSource(FpgaFiles.ReadText(path), path).Read(probe))
            .Bitstream.ToBytes(), probe + ".kbit");
        using var blocks = new NativeBlocks(fpga, new Dictionary<string, IBlockTransport> { [block] = new LoopTransport() });
        fpga.Set(fpga.Port("clk"), [0]);
        fpga.PowerUp();
        uint Read(string port) => fpga.Read(fpga.Port(port))[0];
        Run(() => Read("good") + Read("bad") >= 1000, TimeSpan.FromSeconds(10), (blocks, fpga));
        Assert.True(Read("sent") == 1000 && Read("good") == 1000 && Read("bad") == 0,
            $"{probe}: sent {Read("sent")}, good {Read("good")}, bad {Read("bad")}; expected 1000, 1000, 0.");
    }

    [Fact]
    public void A_transport_the_design_has_no_block_for_is_refused_naming_its_blocks()
    {
        using var a = Design(Radio(0xFFFF_FFFF_FFFF), "radio");
        var e = Assert.Throws<KvfpgaException>(() => new NativeBlocks(a, new Dictionary<string, IBlockTransport> { ["u_uart"] = new LoopTransport() }));
        Assert.True(e.Message.Contains("the design has no block u_uart; its blocks are u_now (kmila_espnow).", StringComparison.Ordinal), e.Message);
    }
}
