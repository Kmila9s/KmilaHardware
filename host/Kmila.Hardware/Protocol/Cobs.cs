namespace Kmila.Hardware.Protocol;

/// <summary>Consistent Overhead Byte Stuffing: removes every zero byte so 0x00 can delimit frames (docs/PROTOCOLO.md).</summary>
public static class Cobs
{
    /// <summary><paramref name="data"/> encoded, without the trailing 0x00 delimiter.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> data)
    {
        var output = new List<byte>(data.Length + data.Length / 254 + 2) { 0 };
        int codeAt = 0;
        byte code = 1;
        foreach (byte b in data)
        {
            if (b == 0)
            {
                output[codeAt] = code;
                codeAt = output.Count;
                code = 1;
                output.Add(0);
                continue;
            }
            output.Add(b);
            if (++code == 0xFF)
            {
                output[codeAt] = code;
                codeAt = output.Count;
                code = 1;
                output.Add(0);
            }
        }
        output[codeAt] = code;
        return [.. output];
    }

    /// <summary>
    /// Decodes <paramref name="encoded"/> (one frame, without its 0x00 delimiter). False, with the reason in
    /// <paramref name="error"/>, when it is not valid COBS.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> encoded, out byte[] decoded, out string? error)
    {
        var output = new List<byte>(encoded.Length);
        int i = 0;
        while (i < encoded.Length)
        {
            byte code = encoded[i];
            if (code == 0)
            {
                decoded = [];
                error = $"zero byte inside an encoded frame at offset {i} (COBS never emits 0x00 before the delimiter)";
                return false;
            }
            if (i + code > encoded.Length)
            {
                decoded = [];
                error = $"block at offset {i} announces {code - 1} data bytes but only {encoded.Length - i - 1} remain";
                return false;
            }
            for (int j = 1; j < code; j++)
            {
                if (encoded[i + j] == 0)
                {
                    decoded = [];
                    error = $"zero byte inside the block at offset {i} (offset {i + j})";
                    return false;
                }
                output.Add(encoded[i + j]);
            }
            i += code;
            if (code != 0xFF && i < encoded.Length)
                output.Add(0);
        }
        decoded = [.. output];
        error = null;
        return true;
    }
}
