using Interpreter.Ir;
using Kmila.Frontend;
using Kmila.Hardware.Boards;
using Kmila.Shared.Services.Board;

namespace Kmila.Hardware.Bridge;

/// <summary>A design ready to run: its flat IR and the ports the map validation sees.</summary>
public sealed record LoadedDesign(string Path, string Top, IrDesign Ir, IReadOnlyList<DesignPort> Ports)
{
    /// <summary>
    /// What the front-end noticed but runs anyway (rule 26: execution is permissive; GHDL would reject the ones marked
    /// so), formatted as <c>kmila check</c> and GHDL write them: <c>file:line:col: warning [code]: reason</c>.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Loads an HDL design the way Kmila's Visual mode does (front-end chosen by the file, elaborated into one flat
/// design), so a board runs exactly what Kmila simulates. Consumes the front-end; never changes it (rule 37).
/// </summary>
public static class DesignLoader
{
    /// <summary>
    /// Loads <paramref name="files"/> (the first is the top file) with <paramref name="entity"/> as top, or the entity
    /// named like the top file. Throws <see cref="DesignLoadException"/> with the front-end's diagnostics.
    /// </summary>
    public static LoadedDesign Load(IReadOnlyList<string> files, string? entity = null)
    {
        if (files.Count == 0)
            throw new DesignLoadException("no design file given (pass --design path/to/top.vhdl).");
        var full = files.Select(Path.GetFullPath).ToList();
        foreach (var f in full.Where(f => !File.Exists(f)))
            throw new DesignLoadException($"design file not found: {f}");
        string top = full[0];

        DesignResult design;
        try
        {
            design = Frontends.ForPath(top).LoadDesign(new DesignRequest
            {
                Root = Path.GetDirectoryName(top),
                Files = full,
                Entry = entity ?? Path.GetFileNameWithoutExtension(top),
                EntryIsExplicit = entity is not null,
                ParseTarget = top,
                Elaborate = true,
                TextioDirectory = Path.GetDirectoryName(top),
            });
            design.ThrowIfFailed();
        }
        catch (Exception ex) when (ex is not DesignLoadException and not OutOfMemoryException)
        {
            // The front-end reports the design's own errors (file:line:column) in its message; keep it whole.
            throw new DesignLoadException($"{top}: the design does not load:\n{ex.Message}", ex);
        }

        var entry = design.Top
            ?? throw new DesignLoadException(
                $"{top}: no entity with an architecture{(entity is null ? "" : $" named '{entity}'")}; " +
                $"entities found: {(design.Entities.Count == 0 ? "none" : string.Join(", ", design.Entities.Select(e => e.Name)))}.");
        var ir = design.Unit!.IrOf(entry);
        var warnings = design.Diagnostics
            .Where(d => d.Severity >= Parser.Models.DiagnosticSeverity.Warning || d.GhdlRejects)
            .Select(d => d.Format(top) + (d.GhdlRejects ? " (GHDL rejects this; Kmila runs it)" : ""))
            .ToList();
        // Which IR port is what is Kmila's to say (BoardDesign.Of, the App's too); only its ports: this IR is flat, so the
        // instances BoardDesign also lists are gone.
        var ports = BoardDesign.Of(entry.Name, ir).Ports
            .Select(p => new DesignPort(p.Name, p.IsInput, p.IsOutput, p.Width, p.Low, p.High))
            .ToList();
        return new LoadedDesign(top, entry.Name, ir, ports) { Warnings = warnings };
    }
}

/// <summary>A design that cannot be loaded; the message carries the front-end's diagnostics.</summary>
public sealed class DesignLoadException(string message, Exception? inner = null) : Exception(message, inner);
