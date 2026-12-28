using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace WingRackSwitch.Osc;

/// <summary>Array brackets inside an OSC argument list (type tags '[' and ']').</summary>
public enum OscArrayMarker
{
    Open,
    Close,
}

/// <summary>Minimal OSC 1.0 message codec. WING and ProLink send single messages; REAPER packs its feedback in bundles, which <see cref="DecodePacket"/> unpacks.</summary>
public sealed class OscMessage
{
    public OscMessage(string address, IReadOnlyList<object> args)
    {
        Address = address;
        Args = args;
    }

    public string Address { get; }
    public IReadOnlyList<object> Args { get; }

    /// <summary>
    /// The value used for display and learning. WING replies with ",s", ",sff" or ",sfi",
    /// so the first argument is always the textual form of the value.
    /// </summary>
    public string? PrimaryValue => Args.Count == 0 ? null : FormatValue(Args[0]);

    public static byte[] Encode(string address, params object[] args) => Encode(address, true, args);

    /// <summary>Address only, no type tag string — the form WING documents for "/?" and "/*s".</summary>
    public static byte[] EncodeBare(string address) => Encode(address, false, Array.Empty<object>());

    static byte[] Encode(string address, bool withTypeTag, object[] args)
    {
        using var ms = new MemoryStream();
        WriteString(ms, address);
        if (!withTypeTag)
            return ms.ToArray();

        var tags = new StringBuilder(",");
        foreach (var a in args)
        {
            tags.Append(a switch
            {
                int => 'i',
                float => 'f',
                string => 's',
                byte[] => 'b',
                bool b => b ? 'T' : 'F',
                _ => throw new ArgumentException($"Unsupported OSC argument type {a.GetType()}"),
            });
        }
        WriteString(ms, tags.ToString());

        Span<byte> word = stackalloc byte[4];
        foreach (var a in args)
        {
            switch (a)
            {
                case int i:
                    BinaryPrimitives.WriteInt32BigEndian(word, i);
                    ms.Write(word);
                    break;
                case float f:
                    BinaryPrimitives.WriteSingleBigEndian(word, f);
                    ms.Write(word);
                    break;
                case string s:
                    WriteString(ms, s);
                    break;
                case byte[] b:
                    BinaryPrimitives.WriteInt32BigEndian(word, b.Length);
                    ms.Write(word);
                    ms.Write(b);
                    Pad(ms);
                    break;
                // T and F carry no data bytes.
            }
        }
        return ms.ToArray();
    }

    public static OscMessage? TryDecode(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        // SuperRack sends "waves.com/remote/GiveOperationMode" without the leading slash, so any
        // non-empty address is accepted.
        if (!TryReadString(data, ref pos, out var address) || address.Length == 0)
            return null;

        var args = new List<object>();
        if (pos >= data.Length || data[pos] != (byte)',')
            return new OscMessage(address, args);

        if (!TryReadString(data, ref pos, out var tags))
            return null;

        foreach (char t in tags.AsSpan(1))
        {
            switch (t)
            {
                case 'i':
                    if (pos + 4 > data.Length) return null;
                    args.Add(BinaryPrimitives.ReadInt32BigEndian(data[pos..]));
                    pos += 4;
                    break;
                case 'f':
                    if (pos + 4 > data.Length) return null;
                    args.Add(BinaryPrimitives.ReadSingleBigEndian(data[pos..]));
                    pos += 4;
                    break;
                case 'h':
                    if (pos + 8 > data.Length) return null;
                    args.Add(BinaryPrimitives.ReadInt64BigEndian(data[pos..]));
                    pos += 8;
                    break;
                case 'd':
                    if (pos + 8 > data.Length) return null;
                    args.Add(BinaryPrimitives.ReadDoubleBigEndian(data[pos..]));
                    pos += 8;
                    break;
                case 's':
                    if (!TryReadString(data, ref pos, out var s)) return null;
                    args.Add(s);
                    break;
                case 'b':
                    if (pos + 4 > data.Length) return null;
                    int len = BinaryPrimitives.ReadInt32BigEndian(data[pos..]);
                    if (len < 0 || pos + 4 + len > data.Length) return null;
                    args.Add(data.Slice(pos + 4, len).ToArray());
                    pos += 4 + Align(len);
                    break;
                case 'T':
                    args.Add(true);
                    break;
                case 'F':
                    args.Add(false);
                    break;
                case '[':
                    args.Add(OscArrayMarker.Open);
                    break;
                case ']':
                    args.Add(OscArrayMarker.Close);
                    break;
                default:
                    // Unknown tag: we cannot know its size, keep what was parsed so far.
                    return new OscMessage(address, args);
            }
        }
        return new OscMessage(address, args);
    }

    /// <summary>The messages in a packet: one message, or every message of a bundle (nested bundles too).</summary>
    public static List<OscMessage> DecodePacket(ReadOnlySpan<byte> data)
    {
        var result = new List<OscMessage>();
        ReadOnlySpan<byte> bundle = "#bundle\0"u8;
        if (!data.StartsWith(bundle))
        {
            if (TryDecode(data) is { } single) result.Add(single);
            return result;
        }
        // "#bundle", then an 8-byte time tag, then size-prefixed elements.
        int pos = 16;
        while (pos + 4 <= data.Length)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(data[pos..]);
            pos += 4;
            if (size <= 0 || pos + size > data.Length) break;
            result.AddRange(DecodePacket(data.Slice(pos, size)));
            pos += size;
        }
        return result;
    }

    public static string FormatValue(object a) => a switch
    {
        string s => s,
        float f => f.ToString("0.####", CultureInfo.InvariantCulture),
        double d => d.ToString("0.####", CultureInfo.InvariantCulture),
        bool b => b ? "T" : "F",
        OscArrayMarker m => m == OscArrayMarker.Open ? "[" : "]",
        byte[] b => Convert.ToHexString(b),
        _ => Convert.ToString(a, CultureInfo.InvariantCulture) ?? "",
    };

    public string FormatArgs() => string.Join("  ", Args.Select(a => a switch
    {
        string s => $"\"{s}\"",
        byte[] b => $"<blob {b.Length} B>",
        _ => FormatValue(a),
    }));

    public override string ToString() => $"{Address}  {FormatArgs()}";

    static bool TryReadString(ReadOnlySpan<byte> data, ref int pos, out string value)
    {
        value = "";
        if (pos >= data.Length) return false;
        int end = data[pos..].IndexOf((byte)0);
        if (end < 0) return false;
        value = Encoding.UTF8.GetString(data.Slice(pos, end));
        pos += Align(end + 1);
        return true;
    }

    static void WriteString(MemoryStream ms, string s)
    {
        ms.Write(Encoding.UTF8.GetBytes(s));
        ms.WriteByte(0);
        Pad(ms);
    }

    static void Pad(MemoryStream ms)
    {
        while (ms.Length % 4 != 0) ms.WriteByte(0);
    }

    static int Align(int n) => (n + 3) & ~3;
}
