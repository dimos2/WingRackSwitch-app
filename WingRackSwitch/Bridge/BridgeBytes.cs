using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Bridge;

/// <summary>A failed read or write of a project, session or preset; the message is for the status line.</summary>
public sealed class BridgeException : Exception
{
    public BridgeException(string message) : base(message) { }
}

/// <summary>Byte packing, text helpers and SHA3-256 for the REAPER ⇄ SuperRack files.</summary>
static class Bytes
{
    public static void AppendLE32(this List<byte> b, uint v)
    {
        for (int i = 0; i < 4; i++) b.Add((byte)(v >> (8 * i)));
    }

    public static void AppendBE32(this List<byte> b, uint v)
    {
        for (int i = 3; i >= 0; i--) b.Add((byte)(v >> (8 * i)));
    }

    public static void AppendLE64(this List<byte> b, ulong v)
    {
        for (int i = 0; i < 8; i++) b.Add((byte)(v >> (8 * i)));
    }

    public static uint? LE32(this IReadOnlyList<byte> b, int o)
    {
        if (o < 0 || o + 4 > b.Count) return null;
        return b[o] | (uint)b[o + 1] << 8 | (uint)b[o + 2] << 16 | (uint)b[o + 3] << 24;
    }

    public static uint? BE32(this IReadOnlyList<byte> b, int o)
    {
        if (o < 0 || o + 4 > b.Count) return null;
        return (uint)b[o] << 24 | (uint)b[o + 1] << 16 | (uint)b[o + 2] << 8 | b[o + 3];
    }

    public static ulong? LE64(this IReadOnlyList<byte> b, int o)
    {
        if (o < 0 || o + 8 > b.Count) return null;
        ulong v = 0;
        for (int i = 0; i < 8; i++) v |= (ulong)b[o + i] << (8 * i);
        return v;
    }

    /// <summary>Bytes from..to, clamped to the array.</summary>
    public static byte[] Sub(this IReadOnlyList<byte> b, int from, int to)
    {
        int a = Math.Max(0, Math.Min(from, b.Count));
        int e = Math.Max(a, Math.Min(to, b.Count));
        var r = new byte[e - a];
        for (int i = a; i < e; i++) r[i - a] = b[i];
        return r;
    }

    public static bool SameBytes(this IReadOnlyList<byte> a, IReadOnlyList<byte> b) => a.Count == b.Count && a.SequenceEqual(b);

    public static string Latin1(byte[] b) => Encoding.Latin1.GetString(b);
    public static byte[] Latin1Bytes(string s) => Encoding.Latin1.GetBytes(s);
    public static string Utf8(byte[] b) => Encoding.UTF8.GetString(b);

    public static string B64Encode(byte[] b) => Convert.ToBase64String(b);

    /// <summary>Base64 with stray characters ignored; empty when it does not decode.</summary>
    public static byte[] B64Decode(string s)
    {
        var clean = new StringBuilder(s.Length);
        foreach (char c in s)
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '=') clean.Append(c);
        try
        {
            return Convert.FromBase64String(clean.ToString());
        }
        catch (FormatException)
        {
            return Array.Empty<byte>();
        }
    }

    public static byte[] HexBytes(string s)
    {
        var out_ = new List<byte>();
        for (int i = 0; i + 1 < s.Length; i += 2)
            if (byte.TryParse(s.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte v)) out_.Add(v);
        return out_.ToArray();
    }

    // ---------------------------------------------------------------- regular expressions

    public static string? ReFirst(string pattern, string s, int group = 1, RegexOptions options = RegexOptions.None)
    {
        var m = Regex.Match(s, pattern, options);
        return m.Success && m.Groups.Count > group && m.Groups[group].Success ? m.Groups[group].Value : null;
    }

    public static string ReReplaceFirst(string pattern, string s, string replacement)
    {
        var m = Regex.Match(s, pattern);
        return m.Success ? s[..m.Index] + replacement + s[(m.Index + m.Length)..] : s;
    }

    // ---------------------------------------------------------------- text

    /// <summary>Key for matching names: no case, no extra spaces.</summary>
    public static string MatchKey(string s) =>
        string.Join(" ", s.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string LeadingWhitespace(string s)
    {
        int i = 0;
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t')) i++;
        return s[..i];
    }

    /// <summary>The first <paramref name="n"/> characters, never splitting a surrogate pair or a combined letter.</summary>
    public static string Prefix(string s, int n)
    {
        var e = StringInfo.GetTextElementEnumerator(s);
        int count = 0;
        while (e.MoveNext())
        {
            if (count == n) return s[..e.ElementIndex];
            count++;
        }
        return s;
    }

    public static string SafeFileName(string s)
    {
        var r = new StringBuilder();
        foreach (char c in s.Trim()) r.Append("/:\\*?\"<>|".Contains(c) ? '_' : c);
        return r.Length == 0 ? L("Без имени", "Untitled") : r.ToString();
    }
}

/// <summary>SHA3-256: SuperRack keys stored presets by it.</summary>
static class Sha3
{
    static readonly ulong[] Rc =
    {
        0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
        0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
        0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
        0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
        0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
        0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008,
    };
    static readonly int[] Rotc = { 1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14, 27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44 };
    static readonly int[] Piln = { 10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4, 15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1 };

    static ulong Rotl(ulong x, int n) => (x << n) | (x >> (64 - n));

    static void KeccakF(ulong[] st)
    {
        var bc = new ulong[5];
        for (int round = 0; round < 24; round++)
        {
            for (int i = 0; i < 5; i++) bc[i] = st[i] ^ st[i + 5] ^ st[i + 10] ^ st[i + 15] ^ st[i + 20];
            for (int i = 0; i < 5; i++)
            {
                ulong t = bc[(i + 4) % 5] ^ Rotl(bc[(i + 1) % 5], 1);
                for (int j = 0; j < 25; j += 5) st[j + i] ^= t;
            }
            ulong u = st[1];
            for (int i = 0; i < 24; i++)
            {
                int j = Piln[i];
                ulong tmp = st[j];
                st[j] = Rotl(u, Rotc[i]);
                u = tmp;
            }
            for (int j = 0; j < 25; j += 5)
            {
                for (int i = 0; i < 5; i++) bc[i] = st[j + i];
                for (int i = 0; i < 5; i++) st[j + i] ^= ~bc[(i + 1) % 5] & bc[(i + 2) % 5];
            }
            st[0] ^= Rc[round];
        }
    }

    public static string Hex256(byte[] data)
    {
        const int rate = 136;
        var msg = new List<byte>(data) { 0x06 };
        while (msg.Count % rate != 0) msg.Add(0);
        msg[^1] |= 0x80;
        var st = new ulong[25];
        for (int blk = 0; blk < msg.Count; blk += rate)
        {
            for (int i = 0; i < rate / 8; i++) st[i] ^= msg.LE64(blk + i * 8)!.Value;
            KeccakF(st);
        }
        var out_ = new List<byte>();
        for (int i = 0; i < 4; i++) out_.AppendLE64(st[i]);
        return Convert.ToHexString(out_.ToArray()).ToLowerInvariant();
    }

    public static string Hex256(string s) => Hex256(Encoding.UTF8.GetBytes(s));
}
