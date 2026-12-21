namespace Kmila.Hardware.Fpga;

/// <summary>
/// Word-level loops that are not loops bit by bit (docs/KVFPGA.md «Lazos de palabra»): a cell whose output feeds other
/// bits of its own input, as a Gray-to-binary converter's <c>b(i) = b(i+1) xor g(i)</c>, which yosys keeps as one
/// <c>$xor</c>. The compiler orders whole vectors, so it would see a loop an FPGA does not have. Every bitwise cell
/// (<c>$not $pos $and $or $xor $xnor $mux</c>) inside a group of cells that reach each other through combinational
/// logic is split into one cell per output bit; a loop that remains is a real one and the compiler refuses it naming
/// its signals.
/// </summary>
internal static class BitwiseLoops
{
    private static readonly HashSet<string> Bitwise = new(StringComparer.Ordinal) { "$not", "$pos", "$and", "$or", "$xor", "$xnor", "$mux" };

    /// <summary>The netlist's cells, with the bitwise cells of every combinational loop split bit by bit.</summary>
    public static IReadOnlyList<NetCell> Split(IReadOnlyList<NetCell> cells, Func<NetCell, bool> combinational)
    {
        var inLoop = CellsInLoops(cells, combinational);
        if (inLoop.Count == 0) return cells;
        var result = new List<NetCell>(cells.Count);
        foreach (var c in cells)
        {
            // A one-bit cell is already as fine as it gets: it stays as it is, with its own name in a loop's message.
            if (inLoop.Contains(c) && Bitwise.Contains(c.Type) && c.Pin("Y").Count > 1) result.AddRange(PerBit(c));
            else result.Add(c);
        }
        return result;
    }

    /// <summary>The cells of every strongly connected group of more than one cell, or of one cell that reads its own output (Tarjan, without recursion).</summary>
    private static HashSet<NetCell> CellsInLoops(IReadOnlyList<NetCell> cells, Func<NetCell, bool> combinational)
    {
        var comb = cells.Where(combinational).ToList();
        var driver = new Dictionary<int, int>();
        // A cell without Y drives nothing here; the compiler refuses it right after, saying which (NetCell.Pin).
        for (int i = 0; i < comb.Count; i++)
            foreach (var b in comb[i].Connections.GetValueOrDefault("Y") ?? [])
                if (!b.IsConstant) driver[b.Value] = i;
        var next = comb.Select(c => c.Connections.Where(p => p.Key != "Y").SelectMany(p => p.Value)
            .Where(b => !b.IsConstant && driver.ContainsKey(b.Value)).Select(b => driver[b.Value]).Distinct().ToArray()).ToArray();

        int count = comb.Count, counter = 0;
        var index = new int[count];
        var low = new int[count];
        var onStack = new bool[count];
        Array.Fill(index, -1);
        var stack = new Stack<int>();
        var result = new HashSet<NetCell>(ReferenceEqualityComparer.Instance);
        var work = new Stack<(int Node, int Edge)>();
        for (int root = 0; root < count; root++)
        {
            if (index[root] >= 0) continue;
            work.Push((root, 0));
            while (work.Count > 0)
            {
                var (v, e) = work.Pop();
                if (e == 0)
                {
                    index[v] = low[v] = counter++;
                    stack.Push(v);
                    onStack[v] = true;
                }
                if (e < next[v].Length)
                {
                    work.Push((v, e + 1));
                    int w = next[v][e];
                    if (index[w] < 0) work.Push((w, 0));
                    else if (onStack[w]) low[v] = Math.Min(low[v], index[w]);
                    continue;
                }
                // Every edge of v is done: close its group if it is a root, then hand its low link to its caller.
                if (low[v] == index[v])
                {
                    var group = new List<int>();
                    int w;
                    do
                    {
                        w = stack.Pop();
                        onStack[w] = false;
                        group.Add(w);
                    } while (w != v);
                    if (group.Count > 1 || next[v].Contains(v))
                        foreach (int g in group) result.Add(comb[g]);
                }
                if (work.Count > 0)
                {
                    int caller = work.Peek().Node;
                    low[caller] = Math.Min(low[caller], low[v]);
                }
            }
        }
        return result;
    }

    /// <summary>One cell per output bit, each reading the bits of its inputs at that position (extended as the cell's signedness says).</summary>
    private static IEnumerable<NetCell> PerBit(NetCell c)
    {
        var y = c.Pin("Y");
        bool mux = c.Type == "$mux";
        bool binary = !mux && c.Type is not ("$not" or "$pos");
        bool signedA = !mux && c.Flag("A_SIGNED") && (!binary || c.Flag("B_SIGNED"));
        var one = CellParam.FromInt(1);
        var zero = CellParam.FromInt(0);
        for (int i = 0; i < y.Count; i++)
        {
            var connections = new Dictionary<string, IReadOnlyList<NetBit>>(StringComparer.Ordinal) { ["Y"] = [y[i]] };
            var parameters = new Dictionary<string, CellParam>(StringComparer.Ordinal);
            if (mux)
            {
                connections["A"] = [c.Pin("A")[i]];
                connections["B"] = [c.Pin("B")[i]];
                connections["S"] = c.Pin("S");
                parameters["WIDTH"] = one;
            }
            else
            {
                connections["A"] = [At(c.Pin("A"), i, signedA)];
                parameters["A_SIGNED"] = zero;
                parameters["A_WIDTH"] = one;
                if (binary)
                {
                    connections["B"] = [At(c.Pin("B"), i, signedA)];
                    parameters["B_SIGNED"] = zero;
                    parameters["B_WIDTH"] = one;
                }
                parameters["Y_WIDTH"] = one;
            }
            yield return new NetCell($"{c.Name}[{i}]", c.Type, parameters, connections, c.Source);
        }
    }

    /// <summary>Bit <paramref name="i"/> of an operand extended to any width: past its top, its sign bit or 0.</summary>
    private static NetBit At(IReadOnlyList<NetBit> bits, int i, bool signed) =>
        i < bits.Count ? bits[i] : signed && bits.Count > 0 ? bits[^1] : NetBit.Zero;
}
