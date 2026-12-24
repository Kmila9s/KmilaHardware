using System.Globalization;

namespace Kmila.Hardware.Fpga;

/// <summary>A netlist the virtual FPGA cannot run, with the cell, net and cause (rule 25).</summary>
public sealed class FpgaCompileException(string message) : Exception(message);

/// <summary><see cref="Watches"/>: every named signal of the design becomes readable (debug); ports always are.</summary>
public sealed record FpgaCompileOptions(bool Watches = false);

public sealed record FpgaCompileResult(Bitstream Bitstream, IReadOnlyList<string> Warnings);

/// <summary>
/// Compiles a <see cref="Netlist"/> into a <see cref="Bitstream"/> (docs/KVFPGA.md): every cell output becomes a
/// vector; each cell becomes instructions with the operand extension yosys's cells define (Verilog's rules: signed
/// only when both operands are); flip-flops, latches and memories become registers and memories; the combinational
/// instructions are put in an order where each one runs after everything it reads (levelized), and a loop without a
/// register is refused naming its signals. A cell of the board's library (<see cref="HardBlocks"/>, a VHDL component
/// left as a black box) becomes a block: its ports become ports the host writes and reads at each edge (D-HW31). A
/// <c>$tribuf</c> on a port, or a 'z' bit of a port, gives the port an enable (format 4, D-HW38/D-HW39): an output
/// with an enable is <see cref="FpgaDirection.TriState"/>, and an inout is <see cref="FpgaDirection.Inout"/>, whose
/// pad the design reads.
/// </summary>
public static class BitstreamCompiler
{
    public static FpgaCompileResult Compile(Netlist netlist, FpgaCompileOptions? options = null) =>
        new Compilation(netlist, options ?? new FpgaCompileOptions()).Run();

    /// <summary>The combinational cells it runs (the oracle checks each against yosys eval, conformance/kvfpga/cells.txt).</summary>
    public static IReadOnlyCollection<string> CombinationalCells => Compilation.CombinationalCells;
}

internal sealed class Compilation(Netlist n, FpgaCompileOptions options)
{
    private enum Kind { Combinational, Register, Memory, TriState, Ignored }

    private static readonly Dictionary<string, Kind> Cells = new(StringComparer.Ordinal)
    {
        ["$not"] = Kind.Combinational, ["$pos"] = Kind.Combinational, ["$neg"] = Kind.Combinational,
        ["$and"] = Kind.Combinational, ["$or"] = Kind.Combinational, ["$xor"] = Kind.Combinational, ["$xnor"] = Kind.Combinational,
        ["$add"] = Kind.Combinational, ["$sub"] = Kind.Combinational, ["$mul"] = Kind.Combinational,
        ["$div"] = Kind.Combinational, ["$mod"] = Kind.Combinational, ["$divfloor"] = Kind.Combinational, ["$modfloor"] = Kind.Combinational,
        ["$eq"] = Kind.Combinational, ["$ne"] = Kind.Combinational, ["$eqx"] = Kind.Combinational, ["$nex"] = Kind.Combinational,
        ["$lt"] = Kind.Combinational, ["$le"] = Kind.Combinational, ["$gt"] = Kind.Combinational, ["$ge"] = Kind.Combinational,
        ["$reduce_and"] = Kind.Combinational, ["$reduce_or"] = Kind.Combinational, ["$reduce_bool"] = Kind.Combinational,
        ["$reduce_xor"] = Kind.Combinational, ["$reduce_xnor"] = Kind.Combinational,
        ["$logic_not"] = Kind.Combinational, ["$logic_and"] = Kind.Combinational, ["$logic_or"] = Kind.Combinational,
        ["$shl"] = Kind.Combinational, ["$sshl"] = Kind.Combinational, ["$shr"] = Kind.Combinational, ["$sshr"] = Kind.Combinational,
        ["$shift"] = Kind.Combinational, ["$shiftx"] = Kind.Combinational, ["$bmux"] = Kind.Combinational, ["$mux"] = Kind.Combinational,
        ["$dff"] = Kind.Register, ["$adff"] = Kind.Register, ["$aldff"] = Kind.Register, ["$dlatch"] = Kind.Register, ["$adlatch"] = Kind.Register,
        ["$mem_v2"] = Kind.Memory,
        ["$tribuf"] = Kind.TriState,
        ["$scopeinfo"] = Kind.Ignored,
    };

    public static IReadOnlyCollection<string> CombinationalCells { get; } =
        Cells.Where(c => c.Value == Kind.Combinational).Select(c => c.Key).Order(StringComparer.Ordinal).ToList();

    private readonly Bitstream _k = new();
    private readonly Dictionary<int, (int Vector, int Bit)> _driver = [];
    private readonly Dictionary<int, string> _drivenBy = [];
    // A block cell's generics and parameters, checked once when its outputs are made (BlockOutputs) and used by Block.
    private readonly Dictionary<NetCell, (Dictionary<string, long> Generics, List<FpgaBlockParam> Parameters)> _blockGenerics = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _operands = new(StringComparer.Ordinal);
    private readonly Dictionary<(int, int, bool), int> _extended = [];
    private readonly Dictionary<string, int> _constants = new(StringComparer.Ordinal);
    private readonly List<string> _origin = [];
    private readonly HashSet<int> _registerQ = [];
    private readonly HashSet<int> _undriven = [];
    private readonly HashSet<string> _zRead = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];
    private readonly List<FpgaInstruction> _comb = [];
    private readonly Dictionary<int, string> _netName = NetNames(n);
    private readonly Dictionary<string, string> _wholeName = WholeNames(n);
    private readonly HashSet<int> _fixed = [];  // vectors no instruction writes: they keep their initial words
    private Dictionary<int, (NetBit Data, NetBit Enable, NetCell Cell)> _triState = [];  // each net a $tribuf drives
    private readonly HashSet<int> _padNets = [];  // the nets an inout's pad drives: what the design reads of it

    public FpgaCompileResult Run()
    {
        foreach (var p in n.Ports.Where(p => p.Direction == PortDirection.Input))
        {
            if (p.Bits.Count == 0) { _warnings.Add($"input {p.Name} has no bits: left out"); continue; }
            int v = New(p.Bits.Count, $"input {p.Name}");
            for (int i = 0; i < p.Bits.Count; i++)
                Drive(p.Bits[i], v, i, $"input {p.Name}");
            _k.Ports.Add(new FpgaSignal(p.Name, v, 0));
        }
        // Vectors are ordered whole: a bitwise cell that loops only at the word level is split bit by bit first.
        var cells = BitwiseLoops.Split(n.Cells, c => Cells.TryGetValue(c.Type, out var kind) && kind == Kind.Combinational);
        _triState = TriStateBits(cells);
        var outputs = new Dictionary<NetCell, int[]>(ReferenceEqualityComparer.Instance);
        foreach (var c in cells)
            outputs[c] = Outputs(c);
        var inouts = InoutPorts();
        foreach (var (port, index, outside, pad) in inouts)
            InoutPad(port, index, outside, pad);
        var released = TriStateOutputs();
        foreach (var c in cells)
            Lower(c, outputs[c]);
        foreach (var p in n.Ports.Where(p => p.Direction == PortDirection.Output))
        {
            if (p.Bits.Count == 0) { _warnings.Add($"output {p.Name} has no bits: left out"); continue; }
            if (released.TryGetValue(p, out var driver))
            {
                _k.TriStates.Add(driver with { Port = _k.Ports.Count });
                _k.Ports.Add(new FpgaSignal(p.Name, driver.Data, FpgaDirection.TriState));
                continue;
            }
            _k.Ports.Add(new FpgaSignal(p.Name, Operand(p.Bits, $"output {p.Name}"), FpgaDirection.Output));
        }
        if (options.Watches)
            foreach (var w in n.Names.Where(w => !w.Hidden && w.Bits.Count > 0 && w.Bits.Any(b => !b.IsConstant)))
                _k.Watches.Add(new FpgaSignal(w.Name, Operand(w.Bits, w.Name), 2));
        InitialValues();
        _k.Code.AddRange(Levelize());
        return new FpgaCompileResult(_k, _warnings);
    }

    // ---- The board's blocks (HW-E6, docs/BLOQUES.md) ----

    /// <summary>The block's generics: each one the cell gives, checked against its range, or its default.</summary>
    private Dictionary<string, long> Generics(NetCell c, HardBlock block, out List<FpgaBlockParam> parameters)
    {
        foreach (var given in c.Parameters.Keys.Where(k => block.Generics.All(g => g.Name != k)))
            throw new FpgaCompileException($"{n.Origin}: {c.Where}: {block.Type} has no generic {given}; its generics are " +
                                           $"{(block.Generics.Count == 0 ? "none" : string.Join(", ", block.Generics.Select(g => g.Name)))} (docs/BLOQUES.md).");
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        parameters = [];
        foreach (var g in block.Generics)
        {
            var p = c.Parameters.GetValueOrDefault(g.Name);
            if (g.IsText)
            {
                string text = p is null ? g.TextDefault ?? "" : p.Text ?? throw new FpgaCompileException(
                    $"{n.Origin}: {c.Where}: generic {g.Name} must be a text; it is {p}.");
                if (System.Text.Encoding.UTF8.GetByteCount(text) > g.Max)
                    throw new FpgaCompileException($"{n.Origin}: {c.Where}: generic {g.Name} = \"{text}\" has {System.Text.Encoding.UTF8.GetByteCount(text)} bytes; " +
                                                   $"{block.Type} takes at most {g.Max} (docs/BLOQUES.md).");
                parameters.Add(FpgaBlockParam.Of(g.Name, text));
                continue;
            }
            long value = p is null ? g.Default : p.AsInt($"{c.Where}, generic {g.Name}");
            if (value < g.Min || value > g.Max)
                throw new FpgaCompileException($"{n.Origin}: {c.Where}: generic {g.Name} = {value} is outside {g.Min}..{g.Max}, " +
                                               $"what {block.Type} takes (docs/BLOQUES.md).");
            if (g.Reserved?.GetValueOrDefault(value) is { } kept)
                throw new FpgaCompileException($"{n.Origin}: {c.Where}: generic {g.Name} = {value} is Kmila's: {kept} (D-HW34). " +
                                               "Choose another; the rest are the design's (docs/BLOQUES.md).");
            values[g.Name] = value;
            parameters.Add(FpgaBlockParam.Of(g.Name, value));
        }
        return values;
    }

    /// <summary>
    /// A port's connection with the width the block's generics give it; null when it is left open (no connection, or
    /// none of its bits: GHDL writes an <c>open</c> output so).
    /// </summary>
    private IReadOnlyList<NetBit>? Connection(NetCell c, HardBlock block, BlockPort port, IReadOnlyDictionary<string, long> generics)
    {
        if (!c.Connections.TryGetValue(port.Name, out var bits) || bits.Count == 0) return null;
        int width = port.WidthWith(generics);
        if (bits.Count != width)
            throw new FpgaCompileException($"{n.Origin}: {c.Where}: port {port.Name} has {bits.Count} bits; {block.Type} gives it {width}" +
                                           $"{(port.WidthGeneric is { } g ? $" ({g} = {width})" : "")} (docs/BLOQUES.md).");
        return bits;
    }

    /// <summary>What the block drives into the design: a vector for each of its out ports, in the library's order.</summary>
    private int[] BlockOutputs(NetCell c, HardBlock block)
    {
        var generics = Generics(c, block, out var parameters);
        _blockGenerics[c] = (generics, parameters);
        var outs = block.Ports.Where(p => p.Direction == BlockPortDirection.Out).ToList();
        var vectors = new int[outs.Count];
        for (int k = 0; k < outs.Count; k++)
        {
            var port = outs[k];
            vectors[k] = New(port.WidthWith(generics), $"{c.Name}.{port.Name} ({c.Where})");
            if (Connection(c, block, port, generics) is { } bits)
                for (int i = 0; i < bits.Count; i++)
                    Drive(bits[i], vectors[k], i, $"{c.Name}.{port.Name}");
        }
        return vectors;
    }

    /// <summary>
    /// The block: its ports in the library's order (what the design drives into it, and <paramref name="outputs"/>), its
    /// generics, and its clock, which must be one of the design's 1-bit inputs: the clock FPGA_RUN gives (D-HW31).
    /// </summary>
    private void Block(NetCell c, HardBlock block, int[] outputs)
    {
        var (generics, parameters) = _blockGenerics[c];
        foreach (var name in c.Connections.Keys.Where(k => k != HardBlock.Clock && block.Ports.All(p => p.Name != k)))
            throw new FpgaCompileException($"{n.Origin}: {c.Where}: {block.Type} has no port {name}; its ports are " +
                                           $"{HardBlock.Clock}, {string.Join(", ", block.Ports.Select(p => p.Name))} (docs/BLOQUES.md).");
        parameters.Add(FpgaBlockParam.Of(HardBlock.Clock, ClockPort(c, block)));
        int first = _k.Ports.Count, outIndex = 0;
        var ports = new List<FpgaSignal>();
        foreach (var port in block.Ports)
        {
            string name = $"{c.Name}.{port.Name}";
            if (port.Direction == BlockPortDirection.Out)
            {
                ports.Add(new FpgaSignal(name, outputs[outIndex++], FpgaDirection.FromBlock));
                continue;
            }
            var bits = Connection(c, block, port, generics) ?? throw new FpgaCompileException(
                $"{n.Origin}: {c.Where}: port {port.Name} of {block.Type} is not connected: the block reads it at every edge. " +
                $"Connect it, to '0' (or (others => '0')) when the design does not use it.");
            ports.Add(new FpgaSignal(name, Operand(bits, $"{c.Where} {port.Name}"), FpgaDirection.ToBlock));
        }
        _k.Ports.AddRange(ports);
        _k.Blocks.Add(new FpgaBlock(c.Type, c.Name, first, ports.Count, parameters));
    }

    /// <summary>The design input (its index among the ports) the block's clk is: a block runs on the design's clock edges.</summary>
    private int ClockPort(NetCell c, HardBlock block)
    {
        string why = $"Board blocks run on the edges of the design's clock (D-HW31): connect {HardBlock.Clock} to the design's clock input, " +
                     "the one FPGA_RUN clocks.";
        if (!c.Connections.TryGetValue(HardBlock.Clock, out var clk) || clk.Count != 1)
            throw new FpgaCompileException($"{n.Origin}: {c.Where}: {block.Type} needs its {HardBlock.Clock}, one bit. {why}");
        if (clk[0].IsConstant || !_driver.TryGetValue(clk[0].Value, out var d))
            throw new FpgaCompileException($"{n.Origin}: {c.Where}: its {HardBlock.Clock} is {(clk[0].IsConstant ? "a constant" : "undriven")}. {why}");
        int port = _k.Ports.FindIndex(p => p.Direction == FpgaDirection.Input && p.Vector == d.Vector && _k.Width(p.Vector) == 1);
        return port >= 0 ? port : throw new FpgaCompileException(
            $"{n.Origin}: {c.Where}: its {HardBlock.Clock} is {_drivenBy[clk[0].Value]}, not one of the design's 1-bit inputs. {why}");
    }

    // ---- Tri-state and inout ports (D-HW38) ----

    /// <summary>
    /// The nets $tribuf cells drive, with the buffer's data bit and enable. yosys's <c>tribuf -logic</c> leaves them
    /// only on output and inout ports (an FPGA has tri-state buffers only on its pins), and <c>tribuf -merge</c> one per
    /// net (docs/KVFPGA.md «Red de referencia»); a netlist made without them is refused with that cause.
    /// </summary>
    private Dictionary<int, (NetBit Data, NetBit Enable, NetCell Cell)> TriStateBits(IEnumerable<NetCell> cells)
    {
        var bits = new Dictionary<int, (NetBit, NetBit, NetCell)>();
        var portNets = n.Ports.Where(p => p.Direction != PortDirection.Input).SelectMany(p => p.Bits).Where(b => !b.IsConstant)
            .Select(b => b.Value).ToHashSet();
        foreach (var c in cells.Where(c => c.Type == "$tribuf"))
        {
            var a = In(c, "A", "WIDTH");
            var y = c.Pin("Y");
            Expect(c, "Y", y, a.Count);
            var en = c.Pin("EN");
            Expect(c, "EN", en, 1);
            for (int i = 0; i < y.Count; i++)
            {
                if (y[i].IsConstant) continue;
                if (!portNets.Contains(y[i].Value))
                    throw new FpgaCompileException($"{n.Origin}: {c.Where}: a tri-state buffer drives {Name(y[i].Value)}, which is not an output or " +
                                                   "inout port. An FPGA has tri-state buffers only on its pins, and synthesis turns an inner one into " +
                                                   "logic (yosys's tribuf -logic, docs/KVFPGA.md «Red de referencia»): this netlist was made without it.");
                if (!bits.TryAdd(y[i].Value, (a[i], en[0], c)))
                    throw new FpgaCompileException($"{n.Origin}: net {Name(y[i].Value)} is driven by two tri-state buffers, {bits[y[i].Value].Item3.Where} " +
                                                   $"and {c.Where}; yosys's tribuf -merge makes them one (docs/KVFPGA.md «Red de referencia»): this netlist was made without it.");
            }
        }
        return bits;
    }

    /// <summary>
    /// Each inout port, after the inputs: an outside vector the host writes (the pin's level, the circuit's, or the
    /// testbench's) and the pad the design reads, which drives every bit of the port that a tri-state buffer drives or
    /// that nothing drives. A bit the design always drives keeps its driver.
    /// </summary>
    private List<(NetPort Port, int Index, int Outside, int Pad)> InoutPorts()
    {
        var inouts = new List<(NetPort, int, int, int)>();
        foreach (var p in n.Ports.Where(p => p.Direction == PortDirection.Inout))
        {
            if (p.Bits.Count == 0) { _warnings.Add($"inout {p.Name} has no bits: left out"); continue; }
            int outside = New(p.Bits.Count, $"inout {p.Name} (outside)");
            int pad = New(p.Bits.Count, $"inout {p.Name} (pad)");
            for (int i = 0; i < p.Bits.Count; i++)
            {
                var b = p.Bits[i];
                if (b.IsConstant || (_driver.ContainsKey(b.Value) && !_triState.ContainsKey(b.Value))) continue;
                Drive(b, pad, i, $"inout {p.Name}");
                _padNets.Add(b.Value);
            }
            inouts.Add((p, _k.Ports.Count, outside, pad));
            _k.Ports.Add(new FpgaSignal(p.Name, outside, FpgaDirection.Inout));
        }
        return inouts;
    }

    /// <summary>The pad of an inout, bit by bit enable ? data : outside, with AND, NOT and OR (D-HW39: no new operation).</summary>
    private void InoutPad(NetPort p, int index, int outside, int pad)
    {
        var (data, enable) = DataAndEnable(p, $"inout {p.Name}");
        int width = p.Bits.Count;
        int released = New(width, $"inout {p.Name}: not enable");
        int driven = New(width, $"inout {p.Name}: data and enable");
        int from = New(width, $"inout {p.Name}: outside and not enable");
        _comb.Add(new FpgaInstruction(FpgaOp.Not, FpgaOpFlags.None, released, enable));
        _comb.Add(new FpgaInstruction(FpgaOp.And, FpgaOpFlags.None, driven, data, enable));
        _comb.Add(new FpgaInstruction(FpgaOp.And, FpgaOpFlags.None, from, outside, released));
        _comb.Add(new FpgaInstruction(FpgaOp.Or, FpgaOpFlags.None, pad, driven, from));
        _k.TriStates.Add(new FpgaTriState(index, data, enable));
    }

    /// <summary>
    /// The outputs with an enable: a bit a tri-state buffer drives, or a 'z' bit. A buffer's net is driven here by the
    /// output's data, so the design reads what it drives (VHDL-2008 reads an out port); the ports are added at the end,
    /// in their order.
    /// </summary>
    private Dictionary<NetPort, FpgaTriState> TriStateOutputs()
    {
        var released = new Dictionary<NetPort, FpgaTriState>(ReferenceEqualityComparer.Instance);
        foreach (var p in n.Ports.Where(p => p.Direction == PortDirection.Output && p.Bits.Any(IsReleasable)))
        {
            var (data, enable) = DataAndEnable(p, $"output {p.Name}");
            for (int i = 0; i < p.Bits.Count; i++)
                if (!p.Bits[i].IsConstant && _triState.ContainsKey(p.Bits[i].Value) && !_driver.ContainsKey(p.Bits[i].Value))
                    Drive(p.Bits[i], data, i, $"output {p.Name}");
            released[p] = new FpgaTriState(-1, data, enable);
        }
        return released;
    }

    /// <summary>A port bit with an enable: 'z', or a net a tri-state buffer drives that is not an inout's pad.</summary>
    private bool IsReleasable(NetBit b) => b == NetBit.Z || (!b.IsConstant && _triState.ContainsKey(b.Value) && !_padNets.Contains(b.Value));

    /// <summary>
    /// A port's data and enable, bit by bit: a buffer's data and enable; 'z', or an inout bit nothing drives, 0 and 0
    /// (released); an output bit that shows an inout's pad, and any other bit, itself and 1 (always driven).
    /// </summary>
    private (int Data, int Enable) DataAndEnable(NetPort p, string what)
    {
        var data = new NetBit[p.Bits.Count];
        var enable = new NetBit[p.Bits.Count];
        for (int i = 0; i < p.Bits.Count; i++)
        {
            var b = p.Bits[i];
            bool pad = !b.IsConstant && _padNets.Contains(b.Value), inout = p.Direction == PortDirection.Inout;
            if (b == NetBit.Z)
                (data[i], enable[i]) = (NetBit.Zero, NetBit.Zero);
            else if (!b.IsConstant && (inout || !pad) && _triState.TryGetValue(b.Value, out var t))
                (data[i], enable[i]) = (t.Data, t.Enable);
            else if (pad && inout)
                (data[i], enable[i]) = (NetBit.Zero, NetBit.Zero);
            else
                (data[i], enable[i]) = (b, NetBit.One);
        }
        return (Operand(data, $"{what} data"), Operand(enable, $"{what} enable"));
    }

    // ---- Vectors, drivers and operands ----

    private int New(int width, string origin)
    {
        _origin.Add(origin);
        return _k.AddVector(width);
    }

    private void Drive(NetBit b, int vector, int bit, string by)
    {
        if (b.IsConstant) return;  // an output tied to a constant drives nothing
        if (!_driver.TryAdd(b.Value, (vector, bit)))
            throw new FpgaCompileException($"{n.Origin}: net {Name(b.Value)} is driven by both {_drivenBy[b.Value]} and {by}.");
        _drivenBy[b.Value] = by;
    }

    private int[] Outputs(NetCell c)
    {
        if (HardBlocks.Find(c.Type) is { } block)
            return BlockOutputs(c, block);
        if (!Cells.TryGetValue(c.Type, out var kind))
            throw new FpgaCompileException($"{n.Origin}: {c.Where}: the virtual FPGA has no {c.Type} cell. It runs the cells of docs/KVFPGA.md, " +
                                           "the ones yosys leaves with the scripts there ($pow and gate-level cells are not among them). " +
                                           (c.Type.StartsWith('$') ? "" : $"A component whose entity was not analyzed stays a black box, and only the board's blocks may be one ({HardBlocks.Names}; docs/BLOQUES.md): analyze {c.Type}'s entity with the design."));
        switch (kind)
        {
            case Kind.Ignored or Kind.TriState:  // a $tribuf is its port's data and enable (TriStateBits)
                return [];
            case Kind.Memory:
            {
                int width = c.Int("WIDTH"), ports = c.Int("RD_PORTS");
                var data = c.Pin("RD_DATA");
                Expect(c, "RD_DATA", data, width * ports);
                var vectors = new int[ports];
                for (int p = 0; p < ports; p++)
                {
                    vectors[p] = New(width, $"{Label(data.Skip(p * width).Take(width).ToList())} (read port {p} of {c.Where})");
                    for (int i = 0; i < width; i++)
                        Drive(data[p * width + i], vectors[p], i, $"read port {p} of {c.Where}");
                }
                return vectors;
            }
            default:
            {
                string pin = kind == Kind.Register ? "Q" : "Y";
                var bits = c.Pin(pin);
                if (bits.Count == 0) return [];
                int v = New(bits.Count, $"{Label(bits)} ({c.Where})");
                for (int i = 0; i < bits.Count; i++)
                    Drive(bits[i], v, i, c.Where);
                if (kind == Kind.Register) _registerQ.Add(v);
                return [v];
            }
        }
    }

    /// <summary>The vector holding these bits: the driver's own when they are all of it in order; otherwise a new one
    /// with the constants in its initial value and a COPY for each run of bits from one driver.</summary>
    private int Operand(IReadOnlyList<NetBit> bits, string what)
    {
        if (bits.Count == 0)
            throw new FpgaCompileException($"{n.Origin}: {what}: a connection of no bits.");
        string key = BitsKey(bits);
        if (_operands.TryGetValue(key, out int known)) return known;
        if (WholeVector(bits) is int whole) return _operands[key] = whole;
        int t = New(bits.Count, $"{Label(bits)} (assembled for {what})");
        int copies = _comb.Count;
        for (int i = 0; i < bits.Count;)
        {
            var b = bits[i];
            if (b.IsConstant) { _k.SetInitialBit(t, i, IsOne(b, what)); i++; continue; }
            if (!_driver.TryGetValue(b.Value, out var d)) { Undriven(b.Value, what); i++; continue; }
            int j = i + 1;
            while (j < bits.Count && !bits[j].IsConstant && _driver.TryGetValue(bits[j].Value, out var dj) && dj.Vector == d.Vector && dj.Bit == d.Bit + (j - i))
                j++;
            _comb.Add(new FpgaInstruction(FpgaOp.Copy, FpgaOpFlags.None, t, d.Vector, P0: (uint)i, P1: (uint)d.Bit, P2: (uint)(j - i)));
            i = j;
        }
        if (_comb.Count == copies) _fixed.Add(t);  // constants (and undriven bits, 0) only
        return _operands[key] = t;
    }

    private int? WholeVector(IReadOnlyList<NetBit> bits)
    {
        if (bits[0].IsConstant || !_driver.TryGetValue(bits[0].Value, out var d0) || d0.Bit != 0 || _k.Width(d0.Vector) != bits.Count)
            return null;
        for (int i = 1; i < bits.Count; i++)
            if (bits[i].IsConstant || !_driver.TryGetValue(bits[i].Value, out var d) || d != (d0.Vector, i))
                return null;
        return d0.Vector;
    }

    /// <summary>One bit as (vector, bit): a clock, an enable or a reset.</summary>
    private (int Vector, int Bit) BitOf(NetBit b, string what)
    {
        if (b.IsConstant) return (Constant(CellParam.FromBits(IsOne(b, what) ? "1" : "0"), 1), 0);
        if (_driver.TryGetValue(b.Value, out var d)) return d;
        Undriven(b.Value, what);
        return (Constant(CellParam.FromBits("0"), 1), 0);
    }

    private int Constant(CellParam value, int width)
    {
        string key = width.ToString(CultureInfo.InvariantCulture) + ":" + value;
        if (_constants.TryGetValue(key, out int v)) return v;
        _origin.Add($"the constant {value}");
        v = _k.AddVector(width, value.Words);
        _fixed.Add(v);
        return _constants[key] = v;
    }

    private int Ext(int v, int width, bool signed, string what)
    {
        if (_k.Width(v) == width) return v;
        if (_extended.TryGetValue((v, width, signed), out int t)) return t;
        if (_fixed.Contains(v))
        {
            // A constant is extended here, once, rather than by an EXT on every pass.
            int from = _k.Width(v);
            var words = new uint[Bitstream.WordsOf(width)];
            Array.Copy(_k.InitialWords(v), words, Math.Min(words.Length, Bitstream.WordsOf(from)));
            if (signed && from < width && (words[(from - 1) / 32] >> ((from - 1) % 32) & 1) != 0)
                for (int i = from; i < width; i++) words[i / 32] |= 1u << (i % 32);
            _origin.Add($"{_origin[v]} extended to {width} bits for {what}");
            t = _k.AddVector(width, words);
            _fixed.Add(t);
            return _extended[(v, width, signed)] = t;
        }
        t = New(width, $"{_origin[v]} extended to {width} bits for {what}");
        _comb.Add(new FpgaInstruction(FpgaOp.Ext, signed ? FpgaOpFlags.Signed : FpgaOpFlags.None, t, v));
        return _extended[(v, width, signed)] = t;
    }

    /// <summary>Emits an operation whose result has <paramref name="width"/> bits into <paramref name="y"/>,
    /// through a temporary and an unsigned EXT when y is wider or narrower.</summary>
    private void Result(int y, int width, string what, Func<int, FpgaInstruction> make)
    {
        if (_k.Width(y) == width) { _comb.Add(make(y)); return; }
        int t = New(width, $"a temporary of {what}");
        _comb.Add(make(t));
        _comb.Add(new FpgaInstruction(FpgaOp.Ext, FpgaOpFlags.None, y, t));
    }

    /// <summary>A constant bit's value; a 'z' that is not on a port reads as 0, as an 'x' does (D-HW24), and says so (D-HW38).</summary>
    private bool IsOne(NetBit b, string what)
    {
        if (b == NetBit.Z && _zRead.Add(what))
            _warnings.Add($"{what} reads a 'z' that no tri-state buffer carries to a pin: it reads as 0 (D-HW38). yosys's tribuf makes a " +
                          "buffer only of a branch that is 'Z' whole; a vector partly 'Z' stays a plain value");
        return b == NetBit.One;
    }

    private void Undriven(int net, string what)
    {
        if (_undriven.Add(net))
            _warnings.Add($"net {Name(net)}, read by {what}, has no driver: it reads as 0 (D-HW24)");
    }

    private static void Expect(NetCell c, string pin, IReadOnlyList<NetBit> bits, int width)
    {
        if (bits.Count != width)
            throw new FpgaCompileException($"{c.Where}: connection {pin} has {bits.Count} bits; its parameters say {width}.");
    }

    private IReadOnlyList<NetBit> In(NetCell c, string pin, string widthParam)
    {
        var bits = c.Pin(pin);
        Expect(c, pin, bits, c.Int(widthParam));
        return bits;
    }

    // ---- Cells ----

    private void Lower(NetCell c, int[] outputs)
    {
        if (HardBlocks.Find(c.Type) is { } block)
        {
            Block(c, block, outputs);
            return;
        }
        switch (Cells[c.Type])
        {
            case Kind.Ignored or Kind.TriState:
                return;
            case Kind.Memory:
                Memory(c, outputs);
                return;
            case Kind.Register:
                if (outputs.Length > 0) Register(c, outputs[0]);
                return;
        }
        if (outputs.Length == 0) return;  // no output bits: nothing reads it
        int y = outputs[0], wy = _k.Width(y);
        string what = c.Where;
        bool As() => c.Flag("A_SIGNED");
        bool Bs() => c.Flag("B_SIGNED");
        int A(int width, bool signed) => Ext(Operand(In(c, "A", "A_WIDTH"), $"{what} A"), width, signed, what);
        int B(int width, bool signed) => Ext(Operand(In(c, "B", "B_WIDTH"), $"{what} B"), width, signed, what);
        int WA() => c.Int("A_WIDTH");
        int WB() => c.Int("B_WIDTH");
        switch (c.Type)
        {
            case "$not" or "$pos" or "$neg":
            {
                int a = A(wy, As());
                _comb.Add(new FpgaInstruction(c.Type switch { "$not" => FpgaOp.Not, "$neg" => FpgaOp.Neg, _ => FpgaOp.Ext }, FpgaOpFlags.None, y, a));
                return;
            }
            case "$and" or "$or" or "$xor" or "$xnor" or "$add" or "$sub" or "$mul":
            {
                bool s = As() && Bs();
                var op = c.Type switch
                {
                    "$and" => FpgaOp.And, "$or" => FpgaOp.Or, "$xor" => FpgaOp.Xor, "$xnor" => FpgaOp.Xnor,
                    "$add" => FpgaOp.Add, "$sub" => FpgaOp.Sub, _ => FpgaOp.Mul,
                };
                _comb.Add(new FpgaInstruction(op, FpgaOpFlags.None, y, A(wy, s), B(wy, s)));
                return;
            }
            case "$div" or "$mod" or "$divfloor" or "$modfloor":
            {
                // Division does not keep low bits: it runs at the widest of A, B and Y, then Y takes its low bits.
                bool s = As() && Bs();
                int w = Math.Max(Math.Max(WA(), WB()), wy);
                var op = (c.Type, s) switch
                {
                    ("$div", true) => FpgaOp.DivS, ("$mod", true) => FpgaOp.ModS,
                    ("$divfloor", true) => FpgaOp.DivFloor, ("$modfloor", true) => FpgaOp.ModFloor,
                    ("$div" or "$divfloor", false) => FpgaOp.DivU, _ => FpgaOp.ModU,
                };
                int a = A(w, s), b = B(w, s);
                Result(y, w, what, t => new FpgaInstruction(op, FpgaOpFlags.None, t, a, b));
                return;
            }
            case "$eq" or "$ne" or "$eqx" or "$nex" or "$lt" or "$le" or "$gt" or "$ge":
            {
                bool s = As() && Bs();
                int w = Math.Max(WA(), WB());
                int a = A(w, s), b = B(w, s);
                bool swap = c.Type is "$gt" or "$ge";
                var op = c.Type switch
                {
                    "$eq" or "$eqx" => FpgaOp.Eq, "$ne" or "$nex" => FpgaOp.Ne,
                    "$lt" or "$gt" => s ? FpgaOp.LtS : FpgaOp.LtU, _ => s ? FpgaOp.LeS : FpgaOp.LeU,
                };
                Result(y, 1, what, t => new FpgaInstruction(op, FpgaOpFlags.None, t, swap ? b : a, swap ? a : b));
                return;
            }
            case "$reduce_and" or "$reduce_or" or "$reduce_bool" or "$reduce_xor":
            {
                int a = A(WA(), false);
                var op = c.Type switch { "$reduce_and" => FpgaOp.RedAnd, "$reduce_xor" => FpgaOp.RedXor, _ => FpgaOp.RedOr };
                Result(y, 1, what, t => new FpgaInstruction(op, FpgaOpFlags.None, t, a));
                return;
            }
            case "$reduce_xnor" or "$logic_not":
            {
                int r = New(1, $"a temporary of {what}");
                _comb.Add(new FpgaInstruction(c.Type == "$reduce_xnor" ? FpgaOp.RedXor : FpgaOp.RedOr, FpgaOpFlags.None, r, A(WA(), false)));
                Result(y, 1, what, t => new FpgaInstruction(FpgaOp.Not, FpgaOpFlags.None, t, r));
                return;
            }
            case "$logic_and" or "$logic_or":
            {
                int ra = New(1, $"a temporary of {what}"), rb = New(1, $"a temporary of {what}");
                _comb.Add(new FpgaInstruction(FpgaOp.RedOr, FpgaOpFlags.None, ra, A(WA(), false)));
                _comb.Add(new FpgaInstruction(FpgaOp.RedOr, FpgaOpFlags.None, rb, B(WB(), false)));
                Result(y, 1, what, t => new FpgaInstruction(c.Type == "$logic_and" ? FpgaOp.And : FpgaOp.Or, FpgaOpFlags.None, t, ra, rb));
                return;
            }
            case "$shl" or "$sshl":
                // Left shifts keep low bits: they run at Y's width.
                _comb.Add(new FpgaInstruction(FpgaOp.Shl, FpgaOpFlags.None, y, A(wy, As()), B(WB(), false)));
                return;
            case "$shr" or "$sshr" or "$shift":
            {
                // Right shifts bring bits down from above Y: they run at the wider of A and Y.
                int w = Math.Max(WA(), wy);
                int a = A(w, As()), b = B(WB(), false);
                var (op, flags) = c.Type switch
                {
                    "$shr" => (FpgaOp.ShrU, FpgaOpFlags.None),
                    "$sshr" => (As() ? FpgaOp.ShrS : FpgaOp.ShrU, FpgaOpFlags.None),
                    _ => (FpgaOp.Shift, Bs() ? FpgaOpFlags.Signed : FpgaOpFlags.None),
                };
                Result(y, w, what, t => new FpgaInstruction(op, flags, t, a, b));
                return;
            }
            case "$shiftx":
                _comb.Add(new FpgaInstruction(FpgaOp.Sel, Bs() ? FpgaOpFlags.Signed : FpgaOpFlags.None, y, A(WA(), false), B(WB(), false), P0: 1));
                return;
            case "$bmux":
            {
                int width = c.Int("WIDTH"), s = c.Int("S_WIDTH");
                var a = c.Pin("A");
                Expect(c, "A", a, width << s);
                _comb.Add(new FpgaInstruction(FpgaOp.Sel, FpgaOpFlags.None, y, Operand(a, $"{what} A"), Operand(In(c, "S", "S_WIDTH"), $"{what} S"), P0: (uint)width));
                return;
            }
            case "$mux":
            {
                int a = Operand(In(c, "A", "WIDTH"), $"{what} A"), b = Operand(In(c, "B", "WIDTH"), $"{what} B");
                var s = c.Pin("S");
                Expect(c, "S", s, 1);
                _comb.Add(new FpgaInstruction(FpgaOp.Mux, FpgaOpFlags.None, y, a, b, Operand(s, $"{what} S")));
                return;
            }
        }
        throw new FpgaCompileException($"{n.Origin}: {c.Where}: no lowering for {c.Type} (a bug of the compiler: its table lists it).");
    }

    private void Register(NetCell c, int q)
    {
        string what = c.Where;
        int width = c.Int("WIDTH");
        Expect(c, "Q", c.Pin("Q"), width);
        (int Vector, int Bit) One(string pin)
        {
            var bits = c.Pin(pin);
            Expect(c, pin, bits, 1);
            return BitOf(bits[0], $"{what} {pin}");
        }
        int D(string pin) => Operand(In(c, pin, "WIDTH"), $"{what} {pin}");
        var flags = RegisterFlags.None;
        (int Vector, int Bit) trigger, reset = (0, 0);
        int d, value = 0;
        switch (c.Type)
        {
            case "$dlatch" or "$adlatch":
                trigger = One("EN");
                flags |= RegisterFlags.Latch | (c.Flag("EN_POLARITY") ? RegisterFlags.Rising : 0);
                break;
            default:
                trigger = One("CLK");
                flags |= c.Flag("CLK_POLARITY") ? RegisterFlags.Rising : 0;
                break;
        }
        d = D("D");
        switch (c.Type)
        {
            case "$adff" or "$adlatch":
                reset = One("ARST");
                flags |= RegisterFlags.AsyncReset | (c.Flag("ARST_POLARITY") ? RegisterFlags.ResetHigh : 0);
                value = Constant(c.Param("ARST_VALUE"), width);
                break;
            case "$aldff":
                reset = One("ALOAD");
                flags |= RegisterFlags.AsyncReset | (c.Flag("ALOAD_POLARITY") ? RegisterFlags.ResetHigh : 0);
                value = D("AD");
                break;
        }
        _k.Registers.Add(new FpgaRegister(trigger.Vector, trigger.Bit, d, q, flags, reset.Vector, reset.Bit, value));
    }

    private void Memory(NetCell c, int[] reads)
    {
        string what = c.Where;
        int width = c.Int("WIDTH"), rows = c.Int("SIZE"), abits = c.Int("ABITS"), offset = c.Int("OFFSET");
        int rdPorts = c.Int("RD_PORTS"), wrPorts = c.Int("WR_PORTS");
        var init = c.Param("INIT");
        int mem = _k.AddMemory(width, rows, unchecked((uint)offset), (r, b) => init.Bit(r * width + b));
        var rdClk = c.Param("RD_CLK_ENABLE");
        var rdWide = c.Param("RD_WIDE_CONTINUATION");
        var rdAddr = c.Pin("RD_ADDR");
        Expect(c, "RD_ADDR", rdAddr, rdPorts * abits);
        for (int p = 0; p < rdPorts; p++)
        {
            if (rdClk.Bit(p))
                throw new FpgaCompileException($"{n.Origin}: {what}: read port {p} is synchronous. The virtual FPGA reads memories at once " +
                                               "and keeps the read register as a flip-flop: synthesize with 'memory -nomap -nordff' (docs/KVFPGA.md).");
            if (rdWide.Bit(p))
                throw new FpgaCompileException($"{n.Origin}: {what}: read port {p} is part of a wide port; the virtual FPGA reads one row per port.");
            int addr = Operand(rdAddr.Skip(p * abits).Take(abits).ToList(), $"{what} RD_ADDR[{p}]");
            _comb.Add(new FpgaInstruction(FpgaOp.MemRead, FpgaOpFlags.None, reads[p], addr, P0: (uint)mem));
        }
        var wrClkEnable = c.Param("WR_CLK_ENABLE");
        var wrPolarity = c.Param("WR_CLK_POLARITY");
        var wrWide = c.Param("WR_WIDE_CONTINUATION");
        var wrPriority = c.Param("WR_PRIORITY_MASK");
        var wrClk = c.Pin("WR_CLK");
        var wrEn = c.Pin("WR_EN");
        var wrAddr = c.Pin("WR_ADDR");
        var wrData = c.Pin("WR_DATA");
        Expect(c, "WR_EN", wrEn, wrPorts * width);
        Expect(c, "WR_DATA", wrData, wrPorts * width);
        Expect(c, "WR_ADDR", wrAddr, wrPorts * abits);
        Expect(c, "WR_CLK", wrClk, wrPorts);
        for (int p = 0; p < wrPorts; p++)
        {
            if (!wrClkEnable.Bit(p))
                throw new FpgaCompileException($"{n.Origin}: {what}: write port {p} has no clock. The virtual FPGA writes memories on a clock edge.");
            if (wrWide.Bit(p))
                throw new FpgaCompileException($"{n.Origin}: {what}: write port {p} is part of a wide port; the virtual FPGA writes one row per port.");
            for (int earlier = 0; earlier < p; earlier++)
                if (wrPriority.Bit(earlier * wrPorts + p))
                    throw new FpgaCompileException($"{n.Origin}: {what}: write port {earlier} has priority over the later port {p}; " +
                                                   "the virtual FPGA applies writes to the same row in port order (the last one wins).");
            var clock = BitOf(wrClk[p], $"{what} WR_CLK[{p}]");
            int en = Operand(wrEn.Skip(p * width).Take(width).ToList(), $"{what} WR_EN[{p}]");
            int addr = Operand(wrAddr.Skip(p * abits).Take(abits).ToList(), $"{what} WR_ADDR[{p}]");
            int data = Operand(wrData.Skip(p * width).Take(width).ToList(), $"{what} WR_DATA[{p}]");
            _k.WritePorts.Add(new FpgaWritePort(mem, clock.Vector, clock.Bit, wrPolarity.Bit(p), en, addr, data));
        }
    }

    // ---- Initial values ----

    private void InitialValues()
    {
        foreach (var w in n.Names.Where(w => w.Init is not null))
            for (int i = 0; i < w.Bits.Count; i++)
            {
                if (!w.Init!.Bit(i) || w.Bits[i].IsConstant || !_driver.TryGetValue(w.Bits[i].Value, out var d)) continue;
                if (_registerQ.Contains(d.Vector))
                    _k.SetInitialBit(d.Vector, d.Bit, true);
                else
                    _warnings.Add($"{w.Name}[{i}] has an initial value but is not a register: an FPGA gives it none (ignored)");
            }
    }

    // ---- Order ----

    /// <summary>Each instruction after every instruction that writes what it reads (Kahn's algorithm, the original order
    /// among the ready ones); a loop is refused naming its signals.</summary>
    private List<FpgaInstruction> Levelize()
    {
        int count = _comb.Count;
        var writers = new Dictionary<int, List<int>>();
        for (int i = 0; i < count; i++)
        {
            if (!writers.TryGetValue(_comb[i].Y, out var list)) writers[_comb[i].Y] = list = [];
            list.Add(i);
        }
        var next = new List<int>[count];
        var pending = new int[count];
        for (int i = 0; i < count; i++) next[i] = [];
        for (int i = 0; i < count; i++)
            foreach (int r in Reads(_comb[i]))
                if (writers.TryGetValue(r, out var ws))
                    foreach (int w in ws)
                    {
                        next[w].Add(i);
                        pending[i]++;
                    }
        var ready = new PriorityQueue<int, int>();
        for (int i = 0; i < count; i++)
            if (pending[i] == 0) ready.Enqueue(i, i);
        var order = new List<FpgaInstruction>(count);
        while (ready.TryDequeue(out int i, out _))
        {
            order.Add(_comb[i]);
            foreach (int j in next[i])
                if (--pending[j] == 0) ready.Enqueue(j, j);
        }
        if (order.Count < count)
            throw new FpgaCompileException($"{n.Origin}: a combinational loop: {Loop(pending, writers)}. Without a register the loop has no " +
                                           "stable value in an FPGA: break it with a flip-flop (a clocked process), or check the process's sensitivity list.");
        return order;
    }

    private string Loop(int[] pending, Dictionary<int, List<int>> writers)
    {
        // Walk back from an instruction still waiting along what it reads, through instructions still waiting, until
        // a vector repeats: that stretch is the loop.
        int at = Array.FindIndex(pending, p => p > 0);
        var seen = new List<int>();
        while (true)
        {
            int v = _comb[at].Y;
            int index = seen.IndexOf(v);
            if (index >= 0)
            {
                var loop = seen.Skip(index).Reverse().Select(x => _origin[x]).ToList();
                loop.Add(loop[0]);
                return string.Join(" → ", loop);
            }
            seen.Add(v);
            at = Reads(_comb[at]).Where(writers.ContainsKey).SelectMany(r => writers[r]).First(i => pending[i] > 0);
        }
    }

    private static IEnumerable<int> Reads(FpgaInstruction i)
    {
        yield return i.A;
        if (i.Op.ReadsB()) yield return i.B;
        if (i.Op.ReadsC()) yield return i.C;
    }

    // ---- Names ----

    private static Dictionary<int, string> NetNames(Netlist n)
    {
        var names = new Dictionary<int, string>();
        foreach (var w in n.Names.OrderBy(w => w.Hidden))
            for (int i = 0; i < w.Bits.Count; i++)
                if (!w.Bits[i].IsConstant)
                    names.TryAdd(w.Bits[i].Value, w.Bits.Count == 1 ? w.Name : $"{w.Name}[{i}]");
        return names;
    }

    private string Name(int net) => _netName.GetValueOrDefault(net) ?? $"n{net.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Each visible name by its bits (<see cref="BitsKey"/>); the first name wins, as in the netlist.</summary>
    private static Dictionary<string, string> WholeNames(Netlist n)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var w in n.Names.Where(w => !w.Hidden))
            names.TryAdd(BitsKey(w.Bits), w.Name);
        return names;
    }

    private static string BitsKey(IReadOnlyList<NetBit> bits) =>
        string.Join(',', bits.Select(b => b.Value.ToString(CultureInfo.InvariantCulture)));

    private string Label(IReadOnlyList<NetBit> bits)
    {
        var first = bits.FirstOrDefault(b => !b.IsConstant);
        if (first == default) return "constant";
        return _wholeName.GetValueOrDefault(BitsKey(bits)) ?? (bits.Count == 1 ? Name(first.Value) : $"{Name(first.Value)}… ({bits.Count} bits)");
    }
}
