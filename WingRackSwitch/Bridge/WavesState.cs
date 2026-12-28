using System.Text;

namespace WingRackSwitch.Bridge;

/// <summary>The full state of one Waves plugin: its XML (PresetChunkXMLTree) and bypass. Same in REAPER and SuperRack.</summary>
public sealed record WavesState
{
    /// <summary>The component's 4CC, e.g. "SCHM".</summary>
    public string Cc { get; init; }
    public string Xml { get; init; }
    public bool Bypass { get; init; }
    public string PresetName { get; init; }

    public WavesState(string cc, string xml, bool bypass, string? presetName = null)
    {
        Cc = cc;
        Xml = CleanXml(xml);
        Bypass = bypass;
        PresetName = presetName ?? Bytes.ReFirst("<Preset Name=\"([^\"]*)\"", xml) ?? "";
    }

    public string ActiveSetup => Bytes.ReFirst("<ActiveSetup>SETUP_([A-Z])</ActiveSetup>", Xml) ?? "A";

    /// <summary>The same settings for another component of the plugin (its mono or stereo version).</summary>
    public WavesState WithCc(string newCc) => newCc == Cc ? this : this with
    {
        Cc = newCc,
        Xml = Bytes.ReReplaceFirst("<PluginSubComp>[^<]*</PluginSubComp>", Xml, $"<PluginSubComp>{newCc}</PluginSubComp>"),
    };

    /// <summary>Without the trailing zeros and whitespace the chunk carries.</summary>
    public static string CleanXml(string s)
    {
        int n = s.Length;
        while (n > 0 && (s[n - 1] == '\0' || char.IsWhiteSpace(s[n - 1]))) n--;
        return s[..n];
    }
}

/// <summary>The Waves component state inside a VST3 chunk: a header, the XML and a bypass tail.</summary>
static class WavesComponent
{
    public const string BypassTail = "<Bypass Version=\"1\" Bypass=\"0\" />\n";

    /// <summary>The 4CC, the XML and the plugin's own bypass; null when this is not a Waves state.</summary>
    public static (string Cc, string Xml, bool Bypass)? Parse(byte[] c)
    {
        if (c.Length < 28 || !c.Sub(24, 28).SameBytes(Encoding.ASCII.GetBytes("XPst")) || c.BE32(20) is not uint xl) return null;
        string cc = Bytes.Latin1(c.Sub(12, 16));
        int end = (int)Math.Min(28L + xl, int.MaxValue);
        string xml = Bytes.Utf8(c.Sub(28, end));
        string tail = Bytes.Utf8(c.Sub(end, c.Length));
        return (cc, WavesState.CleanXml(xml), tail.Contains("Bypass=\"1\""));
    }

    public static byte[] Build(WavesState st)
    {
        byte[] xml = Encoding.UTF8.GetBytes(st.Xml + "\n");
        var out_ = new List<byte>();
        out_.AppendBE32((uint)(28 + xml.Length));
        out_.AppendBE32(3);
        out_.AppendBE32(1);
        out_.AddRange(Bytes.Latin1Bytes(st.Cc));
        out_.AddRange(Encoding.UTF8.GetBytes("set" + st.ActiveSetup));
        out_.AppendBE32((uint)xml.Length);
        out_.AddRange(Encoding.ASCII.GetBytes("XPst"));
        out_.AddRange(xml);
        out_.AddRange(Encoding.UTF8.GetBytes(BypassTail));
        return out_.ToArray();
    }
}

/// <summary>A VST3 block of a REAPER project (base64 lines): header with pins, the component data, the preset name.</summary>
sealed class Vst3Blob
{
    public uint Uid { get; }
    public ulong[] Ins { get; }
    public ulong[] Outs { get; }
    public byte[] Tail { get; }
    public byte[] Data { get; }
    public byte[] Footer { get; }

    public const uint Magic = 0xFEED5EEE;

    Vst3Blob(uint uid, ulong[] ins, ulong[] outs, byte[] tail, byte[] data, byte[] footer)
    {
        Uid = uid;
        Ins = ins;
        Outs = outs;
        Tail = tail;
        Data = data;
        Footer = footer;
    }

    /// <summary>From the base64 lines of a &lt;VST block; null when they do not make one.</summary>
    public static Vst3Blob? Parse(IReadOnlyList<string> lines)
    {
        if (lines.Count < 3) return null;
        var parts = lines.Select(Bytes.B64Decode).ToArray();
        var h = parts[0];
        if (h.LE32(0) is not uint uid || h.LE32(8) is not uint nin || nin >= 64) return null;
        int p = 12;
        var ins = new List<ulong>();
        for (int i = 0; i < nin; i++)
        {
            if (h.LE64(p) is not ulong v) return null;
            ins.Add(v);
            p += 8;
        }
        if (h.LE32(p) is not uint nout || nout >= 64) return null;
        p += 4;
        var outs = new List<ulong>();
        for (int i = 0; i < nout; i++)
        {
            if (h.LE64(p) is not ulong v) return null;
            outs.Add(v);
            p += 8;
        }
        byte[] tail = h.Sub(Math.Max(0, h.Length - 4), h.Length);
        byte[] data = parts[1..^1].SelectMany(x => x).ToArray();
        return new Vst3Blob(uid, ins.ToArray(), outs.ToArray(), tail, data, parts[^1]);
    }

    public Vst3Blob(uint uid, ulong[] ins, ulong[] outs, byte[] component, string presetName, byte[]? tail = null)
    {
        Uid = uid;
        Ins = ins;
        Outs = outs;
        Tail = tail ?? new byte[4];
        var d = new List<byte>();
        d.AppendLE32((uint)component.Length);
        d.AppendLE32(1);
        d.AddRange(component);
        d.AddRange(new byte[8]);
        Data = d.ToArray();
        var f = new List<byte> { 0 };
        f.AddRange(Encoding.UTF8.GetBytes(presetName));
        f.AddRange(new byte[5]);
        Footer = f.ToArray();
    }

    public byte[]? Component => Data.LE32(0) is uint cs ? Data.Sub(8, (int)Math.Min(8L + cs, int.MaxValue)) : null;

    public string PresetName => Bytes.Utf8(Footer.Skip(1).TakeWhile(b => b != 0).ToArray());

    public Vst3Blob WithComponent(byte[] component, string presetName) => new(Uid, Ins, Outs, component, presetName, Tail);

    public List<string> Lines()
    {
        var h = new List<byte>();
        h.AppendLE32(Uid);
        h.AppendLE32(Magic);
        h.AppendLE32((uint)Ins.Length);
        foreach (var x in Ins) h.AppendLE64(x);
        h.AppendLE32((uint)Outs.Length);
        foreach (var x in Outs) h.AppendLE64(x);
        h.AppendLE32((uint)Data.Length);
        h.AppendLE32(1);
        h.AddRange(Tail);
        var out_ = new List<string> { Bytes.B64Encode(h.ToArray()) };
        for (int i = 0; i < Data.Length; i += 96) out_.Add(Bytes.B64Encode(Data.Sub(i, i + 96)));
        out_.Add(Bytes.B64Encode(Footer));
        return out_;
    }
}
