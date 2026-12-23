using System.Buffers.Binary;

namespace Kmila.Hardware.Fpga;

/// <summary>
/// A .krec file (docs/GRABACION.md «Archivo»): «KREC», its version (1) and three zero bytes, then the recording's stream
/// in chunks as they arrived, each <c>length:u32, crc32:u32, bytes</c>. Each chunk is written and flushed as it comes, so
/// a transfer cut short leaves every chunk before the cut readable; a reader stops at the first chunk that is not whole
/// and says where and why.
/// </summary>
public static class KrecFile
{
    public const string Extension = ".krec";
    public const byte Version = 1;
    private const int HeaderBytes = 8, ChunkHeaderBytes = 8;

    /// <summary>What a .krec holds: the stream of its whole chunks, and where the file stopped being whole (null: it is).</summary>
    public sealed record Contents(byte[] Stream, int Chunks, string? Damage);

    /// <summary>
    /// Writes a .krec chunk by chunk: each one goes to the system as it comes (a program that dies leaves it), and to the
    /// disk at least every <see cref="SyncEvery"/> and at the end (a power cut leaves what was synced; every chunk is whole
    /// or ignored by its length and CRC32).
    /// </summary>
    public sealed class Writer : IDisposable
    {
        public static readonly TimeSpan SyncEvery = TimeSpan.FromSeconds(1);

        private readonly FileStream _file;
        private readonly byte[] _head = new byte[ChunkHeaderBytes];
        private long _synced = System.Diagnostics.Stopwatch.GetTimestamp();

        public Writer(string path)
        {
            Path = path;
            _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            _file.Write([.. "KREC"u8, Version, 0, 0, 0]);
            _file.Flush(flushToDisk: true);
        }

        public string Path { get; }

        /// <summary>The stream's bytes so far (the chunks' total).</summary>
        public long Bytes { get; private set; }

        public void Append(ReadOnlySpan<byte> chunk)
        {
            if (chunk.IsEmpty) return;
            BinaryPrimitives.WriteUInt32LittleEndian(_head, (uint)chunk.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(_head.AsSpan(4), Crc32.Compute(chunk));
            _file.Write(_head);
            _file.Write(chunk);
            bool sync = System.Diagnostics.Stopwatch.GetElapsedTime(_synced) >= SyncEvery;
            _file.Flush(flushToDisk: sync);
            if (sync) _synced = System.Diagnostics.Stopwatch.GetTimestamp();
            Bytes += chunk.Length;
        }

        public void Dispose()
        {
            _file.Flush(flushToDisk: true);
            _file.Dispose();
        }
    }

    public static Contents Read(string path)
    {
        byte[] file;
        try
        {
            file = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"{path}: the recording cannot be read: {ex.Message}", ex);
        }
        return Parse(file, path);
    }

    /// <summary>The contents of <paramref name="file"/>, a .krec's bytes (<paramref name="origin"/> names it in messages).</summary>
    public static Contents Parse(ReadOnlySpan<byte> file, string origin)
    {
        if (file.Length < HeaderBytes || !file[..4].SequenceEqual("KREC"u8))
            throw new InvalidDataException($"{origin}: not a Kmila recording (.krec): it does not start with KREC (kmila-board fpga record writes one).");
        if (file[4] != Version)
            throw new InvalidDataException($"{origin}: the recording file is version {file[4]}; this Kmila reads version {Version}: read it with the Kmila that wrote it.");
        var stream = new MemoryStream();
        int at = HeaderBytes, chunks = 0;
        string? damage = null;
        while (at < file.Length)
        {
            if (file.Length - at < ChunkHeaderBytes)
            {
                damage = $"it ends at byte {file.Length} inside the head of chunk {chunks + 1} (byte {at}): the transfer was cut there";
                break;
            }
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(file[at..]), crc = BinaryPrimitives.ReadUInt32LittleEndian(file[(at + 4)..]);
            if (length > file.Length - at - ChunkHeaderBytes)
            {
                damage = $"chunk {chunks + 1} (byte {at}) announces {length} bytes, and the file has {file.Length - at - ChunkHeaderBytes} after its head: the transfer was cut there";
                break;
            }
            var bytes = file.Slice(at + ChunkHeaderBytes, (int)length);
            uint actual = Crc32.Compute(bytes);
            if (actual != crc)
            {
                damage = $"chunk {chunks + 1} (byte {at}, {length} bytes) is damaged: its CRC32 is {actual:x8}, the file says {crc:x8}";
                break;
            }
            stream.Write(bytes);
            at += ChunkHeaderBytes + (int)length;
            chunks++;
        }
        return new Contents(stream.ToArray(), chunks, damage is null ? null : $"{origin}: {damage}");
    }
}
