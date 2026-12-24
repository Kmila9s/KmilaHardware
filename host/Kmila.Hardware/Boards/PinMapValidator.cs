using Kmila.Hardware.Fpga;

namespace Kmila.Hardware.Boards;

/// <summary>
/// Every reason a <see cref="PinMap"/> cannot drive a board with a design, one line each, naming the map file, the
/// section (binding, clock, display, block), the port, the pin and why (rule 25). A board pin has one owner: a binding,
/// the clock (its pin or its echo), a display or a block (a UART's tx and rx may share one: a loopback; and an input
/// binding may read the pin a block drives, as the design reading its own PWM or TX).
/// </summary>
internal sealed class PinMapValidator(PinMap map, BoardModel board, IReadOnlyList<DesignPort> ports, IReadOnlyList<DesignBlock> blocks)
{
    /// <summary>The shortest time a digit may be on: the firmware refuses a faster scan (docs/PROTOCOLO.md, DISPLAY_CONFIG).</summary>
    public const int MinDisplaySlotMicros = 100;

    private static IReadOnlyList<string> SegmentNames => MapDisplay.SegmentNames;

    private readonly List<string> _problems = [];
    // Board pin → who uses it, as written in messages; binding owners keep the «binding #n» wording.
    private readonly Dictionary<string, string> _owner = new(StringComparer.OrdinalIgnoreCase);
    // Board pins of input bindings: a block may drive one of them, and the design reads it back.
    private readonly HashSet<string> _inputBindingPins = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Problems()
    {
        if (!string.Equals(map.Board, board.Id, StringComparison.OrdinalIgnoreCase))
            _problems.Add($"{map.Source}: the map is for board '{map.Board}' but the session uses '{board.Id}'.");
        if (board.WhyNoBridge is { } noBridge)
            _problems.Add($"{map.Source}: {noBridge}.");
        CheckBindings();
        if (map.Clock is { } clock)
            CheckClock(clock);
        for (int i = 0; i < map.Displays.Count; i++)
            CheckDisplay(map.Displays[i], i + 1);
        CheckBlocks();
        return _problems;
    }

    /// <summary>Each block of the design has a usable pin for each of its roles, and the map names no other block or role.</summary>
    private void CheckBlocks()
    {
        foreach (var name in map.Blocks.Keys.Where(k => !blocks.Any(b => string.Equals(b.Name, k, StringComparison.OrdinalIgnoreCase))))
            _problems.Add($"{map.Source}: blocks: the design has no block '{name}'; " +
                          (blocks.Count == 0 ? "it has none (only the board's FPGA runs blocks: kmila-board fpga build --map)." : $"its blocks are {string.Join(", ", blocks.Select(b => b.Name))}."));
        foreach (var b in blocks)
        {
            var block = HardBlocks.Find(b.Type);
            if (block is null) continue;  // the compiler refused it already
            var given = map.Blocks.GetValueOrDefault(b.Name) ?? new Dictionary<string, string>();
            string at = $"{map.Source}: blocks: {b.Name} ({b.Type})";
            foreach (var role in given.Keys.Where(r => !block.Pins.Any(p => string.Equals(p.Role, r, StringComparison.OrdinalIgnoreCase))))
                _problems.Add($"{at}: {b.Type} has no pin '{role}'; its pins are " +
                              (block.Pins.Count == 0 ? "none (it uses the radio)." : $"{string.Join(", ", block.Pins.Select(p => p.Role))}."));
            string? shared = null;
            foreach (var role in block.Pins)
            {
                if (given.GetValueOrDefault(role.Role) is not { } name)
                {
                    _problems.Add($"{at}: its pin '{role.Role}' is missing: add \"{role.Role}\": \"GPIOn\" (or a part, like LED) to \"blocks\".\"{b.Name}\".");
                    continue;
                }
                if (BoardPinFor($"{at}: {role.Role} ({name})", name) is not { } pin)
                    continue;
                var need = role.Output ? PinCapability.Out : PinCapability.In;
                if (!pin.Can(need))
                    _problems.Add($"{at}: {role.Role} uses pin {pin.Name} of {board.Name}, which cannot be an {(role.Output ? "output" : "input")} ({DescribeCaps(pin)}).");
                // A block's own pins on one pad (a UART's tx and rx: the loopback the board's tests use), as the board
                // allows it (kmila_fpga plan_block_pins).
                if (shared is not null && string.Equals(shared, pin.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                shared = pin.Name;
                // The design reads the pad its block drives (an input binding on it): the pad stays the block's output.
                if (role.Output && _inputBindingPins.Contains(pin.Name))
                    continue;
                Claim(at, pin, $"block {b.Name} ({role.Role})");
            }
        }
    }

    private void CheckBindings()
    {
        var drivenPorts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < map.Bindings.Count; i++)
        {
            var b = map.Bindings[i];
            string at = $"{map.Source}: binding #{i + 1} ({b.Port} → {b.Pin})";
            var (portName, bit) = PinMap.SplitPort(b.Port);
            var port = Port(portName);
            if (port is null)
                _problems.Add($"{at}: the design has no port '{portName}'; its ports are {PortList}.");
            else
            {
                if (bit == -1)
                    _problems.Add($"{at}: '{b.Port}' does not select one bit; a pin carries one, so write {port.Name}[n] with n in {port.IndexRange}.");
                else if (bit is { } k && (k < port.Low || k > port.High || port.Width == 1))
                    _problems.Add($"{at}: port '{port.Name}' has {port.IndexRange}; bit {k} does not exist.");
                if (bit is null && port.Width != 1)
                    _problems.Add($"{at}: port '{port.Name}' has {port.Width} bits; a pin carries one, so name the bit ({port.Name}[{port.Low}]…{port.Name}[{port.High}]).");
                if (b.Dir == BindingDirection.Out && !port.IsOutput)
                    _problems.Add($"{at}: 'out' drives a board pin from the design, but '{port.Name}' is an input of the design; use \"dir\": \"in\".");
                if (b.Dir == BindingDirection.In && !port.IsInput)
                    _problems.Add($"{at}: 'in' feeds the design from a board pin, but '{port.Name}' is an output of the design; use \"dir\": \"out\".");
                if (b.Dir == BindingDirection.Inout && !port.IsFpgaInout)
                    _problems.Add($"{at}: 'inout' drives a board pin while the design enables it and reads it always, which only an inout port of " +
                                  $"the board's FPGA does (kmila-board fpga build --map); '{port.Name}' is {NotAnFpgaInout(port)}.");
                if (b.Dir != BindingDirection.Inout && port.IsFpgaInout)
                    _problems.Add($"{at}: '{port.Name}' is an inout of the design: on the board's FPGA its pin is driven while the design enables it and " +
                                  "read always (D-HW38); use \"dir\": \"inout\".");
                if (b.Dir != BindingDirection.Out && drivenPorts.TryGetValue(b.Port, out int first))
                    _problems.Add($"{at}: '{b.Port}' is already fed by binding #{first}; one input bit has one source.");
                else if (b.Dir != BindingDirection.Out)
                    drivenPorts[b.Port] = i + 1;
            }

            var pin = board.Pin(b.Pin);
            if (pin is null)
            {
                _problems.Add(NoPin(at, b.Pin));
                continue;
            }
            if (pin.Reserved is { } why)
                _problems.Add($"{at}: pin {pin.Name} is reserved on {board.Name}: {why}.");
            else if (b.Dir == BindingDirection.Out && !pin.Can(PinCapability.Out))
                _problems.Add($"{at}: pin {pin.Name} of {board.Name} cannot be an output ({DescribeCaps(pin)}).");
            else if (b.Dir == BindingDirection.In && !pin.Can(PinCapability.In))
                _problems.Add($"{at}: pin {pin.Name} of {board.Name} cannot be an input ({DescribeCaps(pin)}).");
            else if (b.Dir == BindingDirection.Inout && !(pin.Can(PinCapability.In) && pin.Can(PinCapability.Out)))
                _problems.Add($"{at}: pin {pin.Name} of {board.Name} cannot be both an input and an output, as an inout needs ({DescribeCaps(pin)}).");
            // A pin the design releases (a tri-state output's) is an input meanwhile, with its pull.
            if (b.Dir != BindingDirection.Out || port is { HasEnable: true })
                CheckPull(at, pin, b.Pull);
            else if (b.Pull != Pull.None)
                _problems.Add($"{at}: \"pull\" applies to inputs, and to a pin the design releases (a tri-state output or an inout of the board's FPGA); '{b.Port}' always drives its pin.");
            if (_owner.TryGetValue(pin.Name, out string? other))
                _problems.Add($"{at}: pin {pin.Name} is already used by {other}; one pin, one binding.");
            else
                _owner[pin.Name] = $"binding #{i + 1}";
            if (b.Dir != BindingDirection.Out)
                _inputBindingPins.Add(pin.Name);
        }
    }

    private void CheckClock(MapClock c)
    {
        string at = $"{map.Source}: clock ({c.Port})";
        var (portName, bit) = PinMap.SplitPort(c.Port);
        var port = Port(portName);
        if (port is null)
            _problems.Add($"{at}: the design has no port '{portName}'; its ports are {PortList}.");
        else
        {
            if (!port.IsInput)
                _problems.Add($"{at}: '{port.Name}' is an output of the design; the board clock feeds an input.");
            if (bit is not null || port.Width != 1)
                _problems.Add($"{at}: a clock is one bit, but '{c.Port}' is {(bit is null ? $"a {port.Width}-bit port" : "a bit of a vector port")}; name a one-bit input port.");
            int fed = map.InputBindingFor(port.Name);
            if (fed >= 0)
                _problems.Add($"{at}: '{port.Name}' is also fed by binding #{fed + 1}; one input has one source, so remove that binding or the clock.");
        }
        if (c.Source == ClockKind.Timer)
        {
            if (c.Hz is { } hz && !(hz > 0 && double.IsFinite(hz)))
                _problems.Add($"{at}: \"hz\" is {hz}; a timer needs a frequency above 0 (the board's range is checked when it answers).");
            if (c.Pin is not null)
                _problems.Add($"{at}: \"pin\" applies to \"source\": \"pin\"; this clock is the board's timer. Remove \"pin\" or use \"source\": \"pin\".");
        }
        else
        {
            if (c.Hz is { } hz && !(hz > 0 && double.IsFinite(hz)))
                _problems.Add($"{at}: \"hz\" (the expected frequency of the pin) is {hz}; it must be above 0, or left out.");
            if (c.DebounceMs < 0 || !double.IsFinite(c.DebounceMs))
                _problems.Add($"{at}: \"debounceMs\" is {c.DebounceMs}; it must be 0 (an oscillator) or more (a button).");
            if (c.Pin is null)
                _problems.Add($"{at}: \"source\": \"pin\" needs \"pin\": the board pin the clock comes from.");
            else if (BoardPinFor($"{at}: pin {c.Pin}", c.Pin) is { } pin)
            {
                if (!pin.Can(PinCapability.In))
                    _problems.Add($"{at}: pin {pin.Name} of {board.Name} cannot be an input ({DescribeCaps(pin)}).");
                CheckPull(at, pin, c.Pull);
                Claim(at, pin, "the clock");
            }
        }
        if (!(c.MaxLagMs > 0 && double.IsFinite(c.MaxLagMs)))
            _problems.Add($"{at}: \"maxLagMs\" is {c.MaxLagMs}; the host needs some time to follow the board, so give more than 0 (default {MapClock.DefaultMaxLagMs}).");
        if (c.DesignHz is { } dhz && !(dhz > 0 && double.IsFinite(dhz)))
            _problems.Add($"{at}: \"designHz\" is {dhz}; it is the frequency the design was written for, above 0, or left out.");
        if (c.EchoPin is { } echoName && BoardPinFor($"{at}: echo pin {echoName}", echoName) is { } echo)
        {
            if (!echo.Can(PinCapability.Out))
                _problems.Add($"{at}: echo pin {echo.Name} of {board.Name} cannot be an output ({DescribeCaps(echo)}).");
            Claim(at, echo, "the clock's echo");
        }
    }

    private void CheckDisplay(MapDisplay d, int n)
    {
        string at = $"{map.Source}: display #{n} ({d.Type})";
        var cfg = d.Config;
        if (d.Type is not ("seven-seg" or "seven-seg-bank"))
        {
            _problems.Add($"{at}: unknown type; a board drives \"seven-seg\" or \"seven-seg-bank\" (the names of Visual mode's widgets).");
            return;
        }
        if (d.IsBank && cfg.Digits is < 2 or > 8)
            _problems.Add($"{at}: \"digits\" is {cfg.Digits}; a seven-seg-bank has 2 to 8 (use \"seven-seg\" for one).");
        string[] modes = d.IsBank ? ["raw", "hex", "dec", "mux"] : ["raw", "hex", "dec"];
        if (!modes.Contains(cfg.Mode, StringComparer.Ordinal))
            _problems.Add($"{at}: mode '{cfg.Mode}' is not one of {string.Join(", ", modes)}.");
        if (d.IsMux && cfg.Wiring is not ("packed" or "explicit"))
            _problems.Add($"{at}: wiring '{cfg.Wiring}' is not packed (seg + sel) or explicit (a…g + an0…).");
        if (cfg.Polarity is not ("cathode" or "anode"))
            _problems.Add($"{at}: polarity '{cfg.Polarity}' is not cathode ('1' lights a segment) or anode ('0' lights it).");

        foreach (var (pinName, width) in RequiredBindings(d))
        {
            if (!d.Bindings.TryGetValue(pinName, out string? binding) || string.IsNullOrWhiteSpace(binding))
            {
                _problems.Add($"{at}: \"bindings\" has no \"{pinName}\"; mode {cfg.Mode}{(d.IsMux ? $" ({cfg.Wiring})" : "")} needs it" +
                              (width == 1 ? " (one bit of an output of the design)." : $" ({width} bits of an output of the design)."));
                continue;
            }
            CheckDisplayBinding($"{at}: \"{pinName}\": \"{binding}\"", binding, width);
        }
        if (d.Bindings.TryGetValue("dp", out string? dp) && !string.IsNullOrWhiteSpace(dp))
            CheckDisplayBinding($"{at}: \"dp\": \"{dp}\"", dp, 1);

        if (d.SegmentPins.Count is not (7 or 8))
            _problems.Add($"{at}: \"segmentPins\" has {d.SegmentPins.Count} pin(s); give a…g (7), and dp as an 8th if it is wired.");
        int expectedDigits = d.Digits;
        if (d.IsBank ? d.DigitPins.Count != expectedDigits : d.DigitPins.Count > 1)
            _problems.Add($"{at}: \"digitPins\" has {d.DigitPins.Count} pin(s); this display has {expectedDigits} digit(s)" +
                          (d.IsBank ? ", one common pin each, digit 0 first." : ": one common pin, or none if it is tied to VCC/GND."));
        for (int i = 0; i < d.SegmentPins.Count; i++)
            CheckDisplayPin(at, d.SegmentPins[i], $"display #{n} segment {(i < 7 ? SegmentNames[i] : "dp")}");
        for (int i = 0; i < d.DigitPins.Count; i++)
            CheckDisplayPin(at, d.DigitPins[i], $"display #{n} digit {i}");

        if (d.RefreshHz < 1 || 1_000_000L / ((long)d.RefreshHz * Math.Max(1, expectedDigits)) < MinDisplaySlotMicros)
            _problems.Add($"{at}: \"refreshHz\" is {d.RefreshHz}; with {expectedDigits} digit(s) each one would be on " +
                          $"{(d.RefreshHz < 1 ? "forever" : $"{1_000_000.0 / (d.RefreshHz * Math.Max(1, expectedDigits)):0} µs")}; " +
                          $"the board needs 1 to {1_000_000 / (MinDisplaySlotMicros * Math.Max(1, expectedDigits))} full scans per second.");
    }

    /// <summary>The widget pins a display's mode needs bound, and how many bits each carries.</summary>
    public static IEnumerable<(string Pin, int Width)> RequiredBindings(MapDisplay d)
    {
        var cfg = d.Config;
        if (d.IsMux && cfg.Wiring == "explicit")
            return SegmentNames.Select(s => (s, 1)).Concat(Enumerable.Range(0, cfg.Digits).Select(i => ($"an{i}", 1)));
        if (d.IsMux)
            return [("seg", 7), ("sel", cfg.Digits)];
        if (cfg.Mode is "hex" or "dec")
            return [("value", 4 * d.Digits)];
        if (!d.IsBank)
            return SegmentNames.Select(s => (s, 1));
        return [("value", 7 * d.Digits)];
    }

    private void CheckDisplayBinding(string at, string binding, int width)
    {
        var (portName, bit) = PinMap.SplitPort(binding);
        var port = Port(portName);
        if (port is null)
        {
            _problems.Add($"{at}: the design has no port '{portName}'; its ports are {PortList}.");
            return;
        }
        if (!port.IsOutput)
            _problems.Add($"{at}: '{port.Name}' is an input of the design; a display shows outputs.");
        if (width == 1)
        {
            if (bit is null && port.Width != 1)
                _problems.Add($"{at}: port '{port.Name}' has {port.Width} bits; this pin shows one, so name the bit ({port.Name}[{port.Low}]…{port.Name}[{port.High}]).");
            else if (bit is { } k && k >= 0 && (k < port.Low || k > port.High || port.Width == 1))
                _problems.Add($"{at}: port '{port.Name}' has {port.IndexRange}; bit {k} does not exist.");
        }
        else if (bit is null && port.Width != width)
            _problems.Add($"{at}: port '{port.Name}' has {port.Width} bits; this pin needs {width} (select them with a slice such as {port.Name}[{port.Low + width - 1}:{port.Low}]).");
        else if (bit is >= 0)
            _problems.Add($"{at}: '{binding}' is one bit; this pin needs {width} (the whole port, or a slice such as {port.Name}[{port.Low + width - 1}:{port.Low}]).");
        // A slice (q[7:4]) is read by Visual mode's own slicing at run time; its width is not checked here.
    }

    private void CheckDisplayPin(string at, string name, string who)
    {
        if (BoardPinFor($"{at}: {who} ({name})", name) is not { } pin)
            return;
        if (!pin.Can(PinCapability.Out))
            _problems.Add($"{at}: {who} uses pin {pin.Name} of {board.Name}, which cannot be an output ({DescribeCaps(pin)}).");
        Claim(at, pin, who);
    }

    // What a port bound "inout" is when it is not an inout of the board's FPGA, and what to do.
    private static string NotAnFpgaInout(DesignPort port) =>
        port.IsInput && port.IsOutput
            ? "an inout of a design the bridge runs, which does not handle 'Z' yet: bind it as \"in\" or \"out\", or run it on the board's FPGA"
            : port.IsInput ? "an input of the design; use \"dir\": \"in\"" : "an output of the design; use \"dir\": \"out\"";

    private void CheckPull(string at, BoardPin pin, Pull pull)
    {
        if (pull == Pull.Up && !pin.Can(PinCapability.PullUp))
            _problems.Add($"{at}: pin {pin.Name} has no internal pull-up; use an external resistor and \"pull\": \"none\".");
        if (pull == Pull.Down && !pin.Can(PinCapability.PullDown))
            _problems.Add($"{at}: pin {pin.Name} has no internal pull-down; use an external resistor and \"pull\": \"none\".");
    }

    /// <summary>The board pin <paramref name="name"/>, or null after reporting why it cannot be used.</summary>
    private BoardPin? BoardPinFor(string at, string name)
    {
        var pin = board.Pin(name);
        if (pin is null)
            _problems.Add(NoPin(at, name));
        else if (pin.Reserved is { } why)
        {
            _problems.Add($"{at}: pin {pin.Name} is reserved on {board.Name}: {why}.");
            return null;
        }
        return pin;
    }

    private void Claim(string at, BoardPin pin, string who)
    {
        if (_owner.TryGetValue(pin.Name, out string? other))
            _problems.Add($"{at}: pin {pin.Name} is already used by {other}; a pin has one use (a binding, the clock or a display).");
        else
            _owner[pin.Name] = who;
    }

    private DesignPort? Port(string name) =>
        ports.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private string PortList => string.Join(", ", ports.Select(p => p.Name));

    // The on-board parts a map may name instead of a GPIO, for the «no such pin» message.
    // A pin the board does not have, or none chosen yet (a map just written by kmila-board map new).
    private string NoPin(string at, string name) => string.IsNullOrWhiteSpace(name)
        ? $"{at}: no pin chosen yet: give it one of {board.Id}'s pins ({string.Join(", ", board.Pins.Where(p => p.Reserved is null).Take(3).Select(p => p.Name))}{(board.Pins.Count(p => p.Reserved is null) > 3 ? "…" : "")}" +
          $"{(board.Onboard.Count == 0 ? "" : ", or a part: " + string.Join(", ", board.Onboard.Select(p => p.Name)))}; boards/{board.Id}.json lists them)."
        : $"{at}: board '{board.Id}' has no pin '{name}'{PartList} (boards/{board.Id}.json).";

    private string PartList => board.Onboard.Count == 0 ? "" : $" nor a part named so (its parts: {string.Join(", ", board.Onboard.Select(p => $"{p.Name} on {p.Pin}"))})";

    private static string DescribeCaps(BoardPin pin) =>
        pin.Caps.Count == 0 ? "no capabilities listed" : "it can: " + string.Join(", ", pin.Caps).ToLowerInvariant();
}
