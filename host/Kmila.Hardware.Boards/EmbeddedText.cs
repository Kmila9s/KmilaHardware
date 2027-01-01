namespace Kmila.Hardware.Boards;

/// <summary>The text files built into this assembly (its .csproj's EmbeddedResource items).</summary>
internal static class EmbeddedText
{
    /// <summary>The text of <paramref name="name"/> (its LogicalName), or null when the assembly was built without it.</summary>
    public static string? Read(string name)
    {
        using var stream = typeof(EmbeddedText).Assembly.GetManifestResourceStream(name);
        if (stream is null)
            return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
