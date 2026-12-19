using Kmila.Hardware.Transport;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>What --board takes.</summary>
public class BoardAddressTests
{
    [Theory]
    [InlineData("/dev/ttyUSB0", "/dev/ttyUSB0", null, null, 0)]
    [InlineData("COM3", "COM3", null, null, 0)]
    [InlineData("kmila-a1b2c3", null, "kmila-a1b2c3", "kmila-a1b2c3", 7269)]
    [InlineData("kmila-A1B2C3.local", null, "kmila-A1B2C3.local", "kmila-a1b2c3", 7269)]
    [InlineData("tcp:192.168.0.57", null, "192.168.0.57", null, 7269)]
    [InlineData("tcp:192.168.0.57:8000", null, "192.168.0.57", null, 8000)]
    [InlineData("192.168.4.1", null, "192.168.4.1", null, 7269)]
    public void Addresses_read_as_serial_or_tcp(string text, string? serial, string? host, string? name, int port)
    {
        var a = BoardAddress.Parse(text);
        Assert.True(a.SerialPort == serial && a.Host == host && a.BoardName == name && (serial is not null || a.Port == port),
            $"--board {text}: expected serial {serial}, host {host}, name {name}, port {port}; got serial {a.SerialPort}, host {a.Host}, name {a.BoardName}, port {a.Port}.");
    }

    [Theory]
    [InlineData("printer", "not a serial port")]
    [InlineData("tcp:kmila-a1b2c3:70000", "1–65535")]
    [InlineData("tcp:", "no host")]
    public void Wrong_addresses_say_which_forms_exist(string text, string expected)
    {
        var ex = Assert.Throws<FormatException>(() => BoardAddress.Parse(text));
        Assert.True(ex.Message.Contains(expected, StringComparison.Ordinal), $"--board {text} must say «{expected}»; got: {ex.Message}");
    }
}
