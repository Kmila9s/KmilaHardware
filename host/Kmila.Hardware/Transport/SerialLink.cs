using System.IO.Ports;

namespace Kmila.Hardware.Transport;

/// <summary>Opens a board's serial port with errors that say what to do (rule 25).</summary>
public static class SerialLink
{
    /// <summary>Default baud rate of the bridge firmware (docs/PROTOCOLO.md).</summary>
    public const int DefaultBaud = 115_200;

    /// <summary>The serial ports this machine shows.</summary>
    public static IReadOnlyList<string> Ports()
    {
        var names = new SortedSet<string>(SerialPort.GetPortNames(), StringComparer.Ordinal);
        // macOS lists /dev/tty.* only; the call-out devices (/dev/cu.*) are the ones to open without carrier detect.
        if (OperatingSystem.IsMacOS() && Directory.Exists("/dev"))
            foreach (var cu in Directory.EnumerateFiles("/dev", "cu.*"))
                names.Add(cu);
        return [.. names];
    }

    /// <summary>Opens <paramref name="port"/> and returns its stream.</summary>
    public static Stream Open(string port, int baud = DefaultBaud) => OpenPort(port, baud).BaseStream;

    /// <summary>
    /// Opens <paramref name="port"/> with DTR and RTS released and returns the port itself, for callers that drive the
    /// control lines (the hardware tests press BOOT through DTR, as esptool does).
    /// </summary>
    public static SerialPort OpenPort(string port, int baud = DefaultBaud)
    {
        if (!OperatingSystem.IsWindows() && !File.Exists(port))
            throw new BoardException($"serial port {port} does not exist. {Available()}");
        var serial = new SerialPort(port, baud, Parity.None, 8, StopBits.One)
        {
            // Do not hold the ESP32 in reset or bootloader: both control lines released.
            DtrEnable = false,
            RtsEnable = false,
            Handshake = Handshake.None,
        };
        try
        {
            serial.Open();
        }
        catch (UnauthorizedAccessException ex)
        {
            serial.Dispose();
            string hint = OperatingSystem.IsLinux()
                ? " On Linux, add your user to the 'dialout' group (sudo usermod -aG dialout $USER) and log in again."
                : "";
            throw new BoardException($"serial port {port}: access denied. Another program (a serial monitor, the Arduino IDE, " +
                $"another kmila-board) may have it open.{hint}", ex);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            serial.Dispose();
            throw new BoardException($"serial port {port}: could not open it at {baud} baud ({ex.Message}). {Available()}", ex);
        }
        return serial;
    }

    private static string Available()
    {
        var ports = Ports();
        return ports.Count == 0
            ? "This machine shows no serial ports: is the board plugged in with a data USB cable (not a charge-only one)?"
            : "Ports on this machine: " + string.Join(", ", ports) + ".";
    }
}
