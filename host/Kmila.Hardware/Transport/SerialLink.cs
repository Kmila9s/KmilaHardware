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
    /// control lines (the hardware tests press BOOT through DTR, as esptool does). Opening does not restart the board.
    /// </summary>
    public static SerialPort OpenPort(string port, int baud = DefaultBaud)
    {
        if (!OperatingSystem.IsWindows() && !File.Exists(port))
            throw new BoardException($"serial port {port} does not exist. {Available()}");
        // The ESP32's auto-reset circuit pulls EN (reset) low while RTS is asserted and DTR is not. Linux and macOS
        // assert both lines when a port opens; releasing DTR first would pass through that state and restart the board,
        // which drops its Wi-Fi and any session over it. So the port opens with both lines as the system left them, and
        // RTS is released before DTR (DTR alone only touches GPIO0, the BOOT pin, which nobody reads outside a session).
        // Windows leaves both released when told so: nothing to undo there (untested, docs/PLATAFORMAS.md).
        bool unix = !OperatingSystem.IsWindows();
        var serial = new SerialPort(port, baud, Parity.None, 8, StopBits.One)
        {
            DtrEnable = unix,
            RtsEnable = unix,
            Handshake = Handshake.None,
        };
        try
        {
            serial.Open();
            serial.RtsEnable = false;
            serial.DtrEnable = false;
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
