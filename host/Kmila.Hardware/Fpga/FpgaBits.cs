namespace Kmila.Hardware.Fpga;

/// <summary>A vector's value as the core holds it (bit 0 in bit 0 of the first word) and as text, most significant bit first.</summary>
public static class FpgaBits
{
    /// <summary>Bit <paramref name="bit"/> of <paramref name="words"/>.</summary>
    public static bool Bit(uint[] words, int bit) => (words[bit / 32] >> (bit % 32) & 1) != 0;

    /// <summary><paramref name="width"/> bits of <paramref name="words"/> as 0/1 text, most significant first.</summary>
    public static string ToText(uint[] words, int width) => ToText(words, null, width);

    /// <summary>
    /// A port with an enable as text, most significant first: 'Z' where <paramref name="enable"/> releases the bit, its
    /// <paramref name="data"/> bit where it drives it (D-HW38); without an enable, every bit is driven.
    /// </summary>
    public static string ToText(uint[] data, uint[]? enable, int width) =>
        string.Create(width, (data, enable), (s, w) => Write(s, w.data, w.enable, s.Length, 'Z'));

    /// <summary>
    /// The text of <see cref="ToText(uint[], uint[], int)"/> into <paramref name="to"/> (its first
    /// <paramref name="width"/> characters), with <paramref name="released"/> for a released bit: the VCD writes 'z'.
    /// </summary>
    public static void Write(Span<char> to, uint[] data, uint[]? enable, int width, char released)
    {
        for (int i = 0; i < width; i++)
        {
            int bit = width - 1 - i;
            to[i] = enable is not null && !Bit(enable, bit) ? released : Bit(data, bit) ? '1' : '0';
        }
    }

    /// <summary>Whether a value character reads as a known bit: 0, 1, L or H (the others are U, X, Z, W or -).</summary>
    public static bool IsBinary(char c) => c is '0' or '1' or 'L' or 'H' or 'l' or 'h';

    /// <summary>
    /// The last <paramref name="width"/> characters of <paramref name="msbFirst"/> as words (missing ones on the left are
    /// 0): 1 and H are 1, 0 and L are 0, and any other value (U, X, Z, -) is 0 and sets <paramref name="unknown"/>, as a
    /// pin reads only 0 or 1.
    /// </summary>
    public static uint[] FromText(string msbFirst, int width, out bool unknown)
    {
        var words = new uint[Bitstream.WordsOf(width)];
        unknown = false;
        for (int i = 0; i < width && i < msbFirst.Length; i++)
        {
            char c = msbFirst[msbFirst.Length - 1 - i];
            if (c is '1' or 'H' or 'h') words[i / 32] |= 1u << (i % 32);
            else if (c is not ('0' or 'L' or 'l')) unknown = true;
        }
        return words;
    }
}
