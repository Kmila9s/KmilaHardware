using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Kmila.Hardware.Discovery;

/// <summary>The DNS record types the board's mDNS answers carry (RFC 1035, RFC 2782 for SRV).</summary>
public enum DnsType : ushort
{
    A = 1,
    Ptr = 12,
    Txt = 16,
    Aaaa = 28,
    Srv = 33,
}

/// <summary>One answer record, with what the browser uses of it; <see cref="From"/> is the address that sent it.</summary>
public sealed record DnsRecord(string Name, DnsType Type)
{
    public string? Target { get; init; }
    public int Port { get; init; }
    public IPAddress? Address { get; init; }
    public IReadOnlyDictionary<string, string>? Txt { get; init; }
    public IPAddress? From { get; init; }
}

/// <summary>
/// The few pieces of the DNS wire format (RFC 1035) mDNS needs here: a one-question query, and the records of an
/// answer (compressed names included). Malformed packets throw <see cref="FormatException"/> saying where.
/// </summary>
public static class DnsMessage
{
    private const int HeaderBytes = 12;

    /// <summary>A standard query for <paramref name="name"/> of <paramref name="type"/>, class IN.</summary>
    public static byte[] Query(ushort id, string name, DnsType type)
    {
        var bytes = new List<byte>(HeaderBytes + name.Length + 6);
        Span<byte> header = stackalloc byte[HeaderBytes];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], 1); // one question
        bytes.AddRange(header.ToArray());
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var l = Encoding.UTF8.GetBytes(label);
            if (l.Length is 0 or > 63)
                throw new ArgumentException($"DNS name {name}: each label has 1–63 bytes; «{label}» has {l.Length}.", nameof(name));
            bytes.Add((byte)l.Length);
            bytes.AddRange(l);
        }
        bytes.Add(0);
        bytes.Add((byte)((ushort)type >> 8));
        bytes.Add((byte)type);
        bytes.Add(0);
        bytes.Add(1); // IN
        return [.. bytes];
    }

    /// <summary>The answer, authority and additional records of a response; questions are skipped.</summary>
    public static IReadOnlyList<DnsRecord> Parse(ReadOnlySpan<byte> packet, IPAddress? from = null)
    {
        if (packet.Length < HeaderBytes)
            throw new FormatException($"DNS packet of {packet.Length} bytes; the header alone has {HeaderBytes}");
        if ((packet[2] & 0x80) == 0)
            throw new FormatException("DNS packet is a query, not a response");
        int questions = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        int records = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) + BinaryPrimitives.ReadUInt16BigEndian(packet[8..]) +
                      BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
        int at = HeaderBytes;
        for (int q = 0; q < questions; q++)
        {
            ReadName(packet, ref at);
            Need(packet, at, 4, $"question {q + 1}");
            at += 4;
        }
        var result = new List<DnsRecord>(records);
        for (int r = 0; r < records; r++)
        {
            string name = ReadName(packet, ref at);
            Need(packet, at, 10, $"record {r + 1} ({name})");
            var type = (DnsType)BinaryPrimitives.ReadUInt16BigEndian(packet[at..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(packet[(at + 8)..]);
            at += 10;
            Need(packet, at, length, $"the data of record {r + 1} ({name}, type {(ushort)type})");
            int end = at + length;
            var data = packet[at..end];
            DnsRecord? record = type switch
            {
                DnsType.A when length == 4 => new DnsRecord(name, type) { Address = new IPAddress(data) },
                DnsType.Ptr => new DnsRecord(name, type) { Target = ReadName(packet, ref at) },
                DnsType.Srv when length >= 7 => Srv(packet, name, at),
                DnsType.Txt => new DnsRecord(name, type) { Txt = ReadTxt(data, name) },
                _ => null, // AAAA, NSEC and others: not used here
            };
            if (record is not null)
                result.Add(record with { From = from });
            at = end;
        }
        return result;
    }

    private static DnsRecord Srv(ReadOnlySpan<byte> packet, string name, int at)
    {
        int port = BinaryPrimitives.ReadUInt16BigEndian(packet[(at + 4)..]);
        int target = at + 6;
        return new DnsRecord(name, DnsType.Srv) { Port = port, Target = ReadName(packet, ref target) };
    }

    private static Dictionary<string, string> ReadTxt(ReadOnlySpan<byte> data, string name)
    {
        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < data.Length;)
        {
            int n = data[i++];
            if (i + n > data.Length)
                throw new FormatException($"TXT of {name}: a string of {n} bytes runs past its record ({data.Length - i} left)");
            var entry = Encoding.UTF8.GetString(data.Slice(i, n));
            i += n;
            if (entry.Length == 0)
                continue;
            int eq = entry.IndexOf('=');
            txt[eq < 0 ? entry : entry[..eq]] = eq < 0 ? "" : entry[(eq + 1)..];
        }
        return txt;
    }

    // A name at `at` (labels, or a pointer to an earlier name, RFC 1035 §4.1.4); `at` ends after it in the packet.
    private static string ReadName(ReadOnlySpan<byte> packet, ref int at)
    {
        var labels = new StringBuilder();
        int position = at;
        int? resume = null;
        for (int jumps = 0; ; )
        {
            Need(packet, position, 1, "a name");
            byte length = packet[position];
            if (length == 0)
            {
                position++;
                break;
            }
            if ((length & 0xC0) == 0xC0)
            {
                Need(packet, position, 2, "a name's pointer");
                int target = BinaryPrimitives.ReadUInt16BigEndian(packet[position..]) & 0x3FFF;
                if (++jumps > 32 || target >= position)
                    throw new FormatException($"DNS name at byte {at}: its pointer to byte {target} loops or points forward");
                resume ??= position + 2;
                position = target;
                continue;
            }
            if ((length & 0xC0) != 0)
                throw new FormatException($"DNS name at byte {at}: label type 0x{length & 0xC0:x2} is not defined");
            Need(packet, position + 1, length, "a name's label");
            if (labels.Length > 0)
                labels.Append('.');
            labels.Append(Encoding.UTF8.GetString(packet.Slice(position + 1, length)));
            if (labels.Length > 255)
                throw new FormatException($"DNS name at byte {at} is longer than 255 characters");
            position += 1 + length;
        }
        at = resume ?? position;
        return labels.ToString();
    }

    private static void Need(ReadOnlySpan<byte> packet, int at, int count, string what)
    {
        if (at + count > packet.Length)
            throw new FormatException($"DNS packet ends at byte {packet.Length} inside {what} (needs bytes {at}–{at + count - 1})");
    }
}
