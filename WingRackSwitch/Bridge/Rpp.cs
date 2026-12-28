using System.Text;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Bridge;

/// <summary>One effect of an FXCHAIN. Line numbers are indices into the project's lines.</summary>
sealed class RppFx
{
    /// <summary>The BYPASS line.</summary>
    public int Start;
    /// <summary>The first line after the effect.</summary>
    public int End;
    public int VstLine;
    public int B64Start;
    /// <summary>The "&gt;" closing the &lt;VST block.</summary>
    public int B64End;
    public string Title = "";
    public WavesState? Waves;
    public Vst3Blob? Blob;
}

sealed class RppChain
{
    public int Open;
    public int Close;
    public List<RppFx> Fx = new();
    public IEnumerable<RppFx> WavesFx => Fx.Where(f => f.Waves != null);
}

sealed class RppTrack
{
    public Guid Id { get; } = Guid.NewGuid();
    /// <summary>REAPER's own "{GUID}" of the track, the same after it is moved or renamed; "" for the master.</summary>
    public string TrackGuid = "";
    public string Name;
    public bool IsMaster;
    /// <summary>The &lt;TRACK line (−1 for the master).</summary>
    public int Start;
    /// <summary>The track's closing "&gt;".</summary>
    public int End;
    public RppChain? Chain;
    /// <summary>The recording input is a stereo pair; null without an audio input or on input 0, which
    /// REAPER also gives to tracks that never record (buses, reverbs).</summary>
    public bool? StereoInput;

    public RppTrack(string name, bool isMaster, int start, int end)
    {
        Name = name;
        IsMaster = isMaster;
        Start = start;
        End = end;
    }

    public List<WavesState> WavesStates => Chain?.WavesFx.Select(f => f.Waves!).ToList() ?? new List<WavesState>();
}

/// <summary>Lines <see cref="Start"/>..<see cref="End"/> (end not included) replaced with <see cref="Lines"/>.</summary>
sealed record LineEdit(int Start, int End, List<string> Lines);

static class Rpp
{
    public static int BlockEnd(IReadOnlyList<string> lines, int i)
    {
        int depth = 0;
        for (int j = i; j < lines.Count; j++)
        {
            string s = lines[j].Trim();
            if (s.StartsWith('<')) depth++;
            else if (s == ">")
            {
                depth--;
                if (depth == 0) return j;
            }
        }
        return lines.Count - 1;
    }

    public static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == s[^1] && "\"'`".Contains(s[0])) return s[1..^1];
        return s;
    }

    public static string Quote(string s)
    {
        foreach (string q in new[] { "\"", "'", "`" })
            if (!s.Contains(q)) return q + s + q;
        return "\"" + s.Replace("\"", "'") + "\"";
    }

    static readonly HashSet<string> FxTags = new() { "<VST", "<AU", "<JS", "<DX", "<CLAP", "<LV2", "<CONTAINER", "<VIDEO_EFFECT" };

    static string[] Words(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The effects between <paramref name="open"/> (an &lt;FXCHAIN or &lt;MASTERFXLIST line) and <paramref name="close"/>.</summary>
    public static RppChain ParseChain(IReadOnlyList<string> lines, int open, int close, string owner, List<string> warnings)
    {
        var fx = new List<RppFx>();
        int? pendingBypass = null;
        int j = open + 1;
        while (j < close)
        {
            string s = lines[j].Trim();
            if (s.StartsWith("BYPASS ", StringComparison.Ordinal))
            {
                if (fx.Count > 0 && fx[^1].End == -1) fx[^1].End = j;
                pendingBypass = j;
            }
            else if (s.StartsWith('<'))
            {
                int e = BlockEnd(lines, j);
                int sp = s.IndexOf(' ');
                string tag = sp < 0 ? s : s[..sp];
                if (pendingBypass is int b && FxTags.Contains(tag))
                {
                    pendingBypass = null;
                    string title = Bytes.ReFirst("\"([^\"]*)\"", s) ?? s;
                    var f = new RppFx { Start = b, End = -1, VstLine = j, B64Start = j + 1, B64End = e, Title = title };
                    fx.Add(f);
                    if (s.StartsWith("<VST \"VST3:", StringComparison.Ordinal) && s.Contains("(Waves)"))
                    {
                        var b64 = new List<string>();
                        for (int k = j + 1; k < e; k++) b64.Add(lines[k].Trim());
                        if (Vst3Blob.Parse(b64) is { } blob && blob.Component is { } comp && WavesComponent.Parse(comp) is (var cc, var xml, var intByp))
                        {
                            bool byp = Words(lines[b].Trim()).Skip(1).FirstOrDefault() == "1";
                            f.Blob = blob;
                            f.Waves = new WavesState(cc, xml, byp || intByp, blob.PresetName);
                        }
                        else
                            warnings.Add(L($"{owner}: не прочитан {title}", $"{owner}: could not read {title}"));
                    }
                    else if (s.Contains("Waves"))
                        warnings.Add(L($"{owner}: {title} — нужна VST3-версия Waves, пропущено", $"{owner}: {title} — needs the Waves VST3 version, skipped"));
                }
                j = e;
            }
            j++;
        }
        // Effects followed by another BYPASS are closed already; the rest run to the end of the chain.
        foreach (var f in fx)
            if (f.End == -1) f.End = close;
        return new RppChain { Open = open, Close = close, Fx = fx };
    }

    /// <summary>The text's lines without "\r" and trailing empty lines.</summary>
    public static List<string> SplitLines(string text)
    {
        var ls = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        while (ls.Count > 0 && ls[^1].Trim().Length == 0) ls.RemoveAt(ls.Count - 1);
        return ls;
    }
}

/// <summary>A REAPER project (.rpp), or an empty new one.</summary>
sealed class RppProject
{
    public string? Path { get; }
    /// <summary>The text as read, to notice that REAPER has saved the file since.</summary>
    public string Source { get; }
    public List<string> Lines { get; }
    public List<RppTrack> Tracks { get; } = new();
    public List<string> Warnings { get; } = new();

    public RppProject(string? path, string text)
    {
        Path = path;
        Source = text;
        Lines = Rpp.SplitLines(text);
        Parse();
    }

    public static RppProject Empty() => new(null, "<REAPER_PROJECT 0.1 \"7.0\" 0\n  SAMPLERATE 48000 0 0\n>\n");

    public static RppProject Load(string path) => new(path, Read(path));

    static string Read(string path) => File.ReadAllText(path, Encoding.UTF8);

    /// <summary>The file on disk is no longer the one read: writing this project would drop what was saved since.</summary>
    public bool ChangedOnDisk() => Path != null && File.Exists(Path) && Read(Path) != Source;

    public RppTrack Master => Tracks.First(t => t.IsMaster);
    public IEnumerable<RppTrack> NormalTracks => Tracks.Where(t => !t.IsMaster);

    void Parse()
    {
        var lines = Lines;
        var master = new RppTrack("MASTER", true, -1, -1);
        int depth = 0;
        int i = 0;
        while (i < lines.Count)
        {
            string s = lines[i].Trim();
            if (depth == 1 && s.StartsWith("<TRACK", StringComparison.Ordinal))
            {
                int end = Rpp.BlockEnd(lines, i);
                var t = new RppTrack("", false, i, end) { TrackGuid = s["<TRACK".Length..].Trim() };
                int d = 0;
                int j = i;
                while (j <= end)
                {
                    string x = lines[j].Trim();
                    if (d == 1 && x.StartsWith("NAME ", StringComparison.Ordinal) && t.Name.Length == 0) t.Name = Rpp.Unquote(x[5..]);
                    if (d == 1 && x.StartsWith("REC ", StringComparison.Ordinal))
                    {
                        var f = x.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (f.Length > 2 && int.TryParse(f[2], out int input) && input != 0) t.StereoInput = Soundcheck.ReaperBuild.Output(input)?.Stereo;
                    }
                    if (d == 1 && x == "<FXCHAIN")
                    {
                        int ce = Rpp.BlockEnd(lines, j);
                        t.Chain = Rpp.ParseChain(lines, j, ce, t.Name.Length == 0 ? L("Дорожка", "Track") : t.Name, Warnings);
                        j = ce + 1;
                        continue;
                    }
                    if (x.StartsWith('<')) d++;
                    else if (x == ">") d--;
                    j++;
                }
                if (t.Name.Length == 0) t.Name = $"Track {Tracks.Count + 1}";
                Tracks.Add(t);
                i = end + 1;
                continue;
            }
            if (depth == 1 && s == "<MASTERFXLIST")
            {
                int end = Rpp.BlockEnd(lines, i);
                master.Chain = Rpp.ParseChain(lines, i, end, "MASTER", Warnings);
                i = end + 1;
                continue;
            }
            if (s.StartsWith('<')) depth++;
            else if (s == ">") depth--;
            i++;
        }
        Tracks.Insert(0, master);
    }

    static List<string> ChainBlock(string open, List<string> fx)
    {
        var block = new List<string> { open, "SHOW 0", "LASTSEL 0", "DOCKED 0" };
        block.AddRange(fx);
        block.Add(">");
        return block;
    }

    /// <summary>Puts the plugins onto the track: with the same plugins only their settings, otherwise the Waves plugins are replaced.</summary>
    public (List<LineEdit> Edits, bool OnlySettings) Edits(RppTrack track, IReadOnlyList<WavesState> states, WavesCatalog catalog)
    {
        var wf = track.Chain?.WavesFx.ToList() ?? new List<RppFx>();
        if (wf.Count == states.Count && wf.Count > 0 && wf.Zip(states).All(p => p.First.Waves!.Cc == p.Second.Cc))
        {
            var e = new List<LineEdit>();
            foreach (var (f, st) in wf.Zip(states))
            {
                if (f.Blob is not { } blob) continue;
                string ind = Bytes.LeadingWhitespace(Lines[f.B64Start]);
                var nb = blob.WithComponent(WavesComponent.Build(st), st.PresetName);
                e.Add(new LineEdit(f.B64Start, f.B64End, nb.Lines().Select(l => ind + l).ToList()));
                var parts = Lines[f.Start].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1) parts[1] = st.Bypass ? "1" : "0";
                e.Add(new LineEdit(f.Start, f.Start + 1, new List<string> { Bytes.LeadingWhitespace(Lines[f.Start]) + string.Join(" ", parts) }));
            }
            return (e, true);
        }
        var fresh = new List<string>();
        foreach (var st in states) fresh.AddRange(catalog.FxLines(st) ?? new List<string>());
        if (track.Chain is { } ch)
        {
            if (wf.Count > 0)
            {
                var e = new List<LineEdit> { new(wf[0].Start, wf[0].End, fresh) };
                foreach (var f in wf.Skip(1)) e.Add(new LineEdit(f.Start, f.End, new List<string>()));
                return (e, false);
            }
            return (new List<LineEdit> { new(ch.Close, ch.Close, fresh) }, false);
        }
        if (track.IsMaster)
        {
            int idx = Lines.FindIndex(l => l.Trim().StartsWith("<TRACK", StringComparison.Ordinal));
            int at = idx >= 0 ? idx : Lines.Count - 1;
            return (new List<LineEdit> { new(at, at, ChainBlock("<MASTERFXLIST", fresh)) }, false);
        }
        int pos = track.End;
        int d = 0;
        for (int j = track.Start; j <= track.End; j++)
        {
            string x = Lines[j].Trim();
            if (d == 1 && x.StartsWith("<ITEM", StringComparison.Ordinal))
            {
                pos = j;
                break;
            }
            if (x.StartsWith('<')) d++;
            else if (x == ">") d--;
        }
        return (new List<LineEdit> { new(pos, pos, ChainBlock("<FXCHAIN", fresh)) }, false);
    }

    static string NewGuid() => "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";

    public List<string> NewTrackLines(string name, IReadOnlyList<WavesState> states, WavesCatalog catalog)
    {
        var out_ = new List<string>
        {
            "<TRACK " + NewGuid(), "NAME " + Rpp.Quote(name), "NCHAN 2",
            "TRACKID " + NewGuid(), "<FXCHAIN", "SHOW 0", "LASTSEL 0", "DOCKED 0",
        };
        foreach (var st in states) out_.AddRange(catalog.FxLines(st) ?? new List<string>());
        out_.Add(">");
        out_.Add(">");
        return out_;
    }

    /// <summary>The text with the edits and new tracks applied. The project itself stays as it is.</summary>
    public string Render(IEnumerable<LineEdit> edits, IReadOnlyList<List<string>> newTracks)
    {
        var ls = new List<string>(Lines);
        foreach (var e in edits.OrderByDescending(e => e.Start))
        {
            ls.RemoveRange(e.Start, Math.Max(e.Start, e.End) - e.Start);
            ls.InsertRange(e.Start, e.Lines);
        }
        if (newTracks.Count > 0)
        {
            int at = ls.FindLastIndex(l => l.Trim() == ">");
            if (at < 0) at = ls.Count;
            ls.InsertRange(at, newTracks.SelectMany(t => t));
        }
        return string.Join("\n", ls) + "\n";
    }
}

/// <summary>A REAPER FX chain file (.RfxChain): the FX lines of an FXCHAIN on their own.</summary>
static class RfxChain
{
    public static List<WavesState> Parse(string text, string name, List<string> warnings)
    {
        var ls = new List<string> { "<TRACK", "<FXCHAIN" };
        ls.AddRange(text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).Where(l => l.Trim().Length > 0));
        ls.Add(">");
        ls.Add(">");
        var ch = Rpp.ParseChain(ls, 1, ls.Count - 2, name, warnings);
        return ch.WavesFx.Select(f => f.Waves!).ToList();
    }

    public static string Text(IEnumerable<WavesState> states, WavesCatalog catalog) =>
        string.Join("\n", states.SelectMany(st => catalog.FxLines(st) ?? new List<string>())) + "\n";
}
