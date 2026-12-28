using System.Text;
using System.Text.RegularExpressions;

namespace WingRackSwitch.Bridge;

/// <summary>A Waves VST3 as REAPER knows it.</summary>
sealed record Vst3Info(uint Uid, string Guid, string Name, string Shell, int Version);

/// <summary>Which Waves plugins REAPER knows, their short names in SuperRack and their mono/stereo versions.</summary>
sealed class WavesCatalog
{
    public enum Width { Mono, Stereo, MonoToStereo }

    readonly Dictionary<string, Vst3Info> _vst3 = new();
    readonly Dictionary<string, List<string>> _groups = new();

    public IReadOnlyDictionary<string, Vst3Info> Vst3 => _vst3;
    public Dictionary<string, string> ShortNames { get; } = new();
    public bool ReaperIniFound { get; private set; }

    /// <summary>From the files of this computer (<see cref="BridgePaths"/>).</summary>
    public WavesCatalog() : this(Path.Combine(BridgePaths.ReaperDir, "reaper-vstplugins64.ini"), BridgePaths.Vst3Folders, BridgePaths.WavesRoots) { }

    public WavesCatalog(string reaperIni, IEnumerable<string> vst3Folders, IEnumerable<string> wavesRoots)
    {
        LoadReaper(reaperIni, vst3Folders);
        foreach (string root in wavesRoots) LoadAlgXml(root);
    }

    static string Norm(string s) => Regex.Replace(s.ToLowerInvariant(), "[ _\\-]", "");

    static IEnumerable<string> Names(string dir)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).OfType<string>().ToList() : Enumerable.Empty<string>();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Enumerable.Empty<string>();
        }
    }

    static string? ReadText(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            byte[] data = File.ReadAllBytes(path);
            try
            {
                return new UTF8Encoding(false, true).GetString(data);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.Latin1.GetString(data);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A WaveShell line of reaper-vstplugins64.ini: shell<sub=…,uid{GUID,Name (Waves)
    static readonly Regex IniLine = new(@"^(WaveShell[^<=]*\.vst3)<\d+=[^,]*,(\d+)\{([0-9A-Fa-f]{32}),(.*)$");
    // "16.0.vst3" on mac; Windows shells may end in "_x64.vst3" (not checked on Windows).
    static readonly Regex ShellVersion = new(@"(\d+)\.(\d+)(?:_x64)?\.vst3$", RegexOptions.IgnoreCase);

    void LoadReaper(string ini, IEnumerable<string> vst3Folders)
    {
        var shells = new Dictionary<string, string>();
        foreach (string d in vst3Folders)
            foreach (string f in Names(d))
                shells[Norm(f)] = f;
        if (ReadText(ini) is not { } text) return;
        ReaperIniFound = true;
        foreach (string raw in text.Split('\n'))
        {
            var m = IniLine.Match(raw.Trim());
            if (!m.Success || !uint.TryParse(m.Groups[2].Value, out uint uid)) continue;
            string shell = m.Groups[1].Value;
            string guid = m.Groups[3].Value.ToUpperInvariant();
            string name = m.Groups[4].Value.Trim();
            string cc = Bytes.Latin1(Bytes.HexBytes(guid).Sub(3, 7));
            int ver = 0;
            var v = ShellVersion.Match(shell);
            if (v.Success) ver = int.Parse(v.Groups[1].Value) * 1000 + int.Parse(v.Groups[2].Value);
            if (_vst3.TryGetValue(cc, out var cur) && cur.Version >= ver) continue;
            _vst3[cc] = new Vst3Info(uid, guid, name,
                shells.TryGetValue(Norm(shell), out var file) ? file : shell.Replace("_VST3_", "-VST3 "), ver);
        }
    }

    static readonly Regex Algorithm = new("<cALGORITHM SubComp=\"([^\"]*)\">(.*?)</cALGORITHM>", RegexOptions.Singleline);

    void LoadAlgXml(string root)
    {
        foreach (string v in Names(root).Where(n => n.StartsWith("Plug-Ins V", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal))
        {
            string vdir = Path.Combine(root, v);
            foreach (string b in Names(vdir).Where(n => n.EndsWith(".bundle", StringComparison.Ordinal)))
            {
                string ad = Path.Combine(vdir, b, "Contents", "Resources", "AlgXML");
                foreach (string x in Names(ad).Where(n => n.EndsWith(".xml", StringComparison.Ordinal)))
                {
                    string? t;
                    try
                    {
                        t = File.ReadAllText(Path.Combine(ad, x), Encoding.UTF8);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    AddAlgorithms(t);
                }
            }
        }
    }

    /// <summary>Components of one plugin (mono, stereo, …) and its name, from an AlgXML file.</summary>
    internal void AddAlgorithms(string algXml)
    {
        foreach (Match m in Algorithm.Matches(algXml))
        {
            var comps = m.Groups[1].Value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            string? name = Bytes.ReFirst("<Name[^>]*>([^<]*)</Name>", m.Groups[2].Value);
            foreach (string c in comps)
            {
                _groups[c] = comps;
                if (name != null && !ShortNames.ContainsKey(c)) ShortNames[c] = name;
            }
        }
    }

    /// <summary>Adds a plugin by hand, as the ini would (tests).</summary>
    internal void AddVst3(string cc, Vst3Info info) => _vst3[cc] = info;

    public Width? WidthOf(string cc)
    {
        if (!_vst3.TryGetValue(cc, out var info)) return null;
        string n = info.Name;
        if (n.Contains("Mono/Stereo") || n.Contains("Mono To Stereo")) return Width.MonoToStereo;
        if (n.Contains(" Mono")) return Width.Mono;
        if (n.Contains(" Stereo")) return Width.Stereo;
        return null;
    }

    /// <summary>The component of the same plugin in the wanted width, or <paramref name="cc"/> itself.</summary>
    public string Variant(string cc, Width want)
    {
        if (WidthOf(cc) is not { } w || w == want) return cc;
        foreach (string c in _groups.GetValueOrDefault(cc) ?? new List<string>())
            if (WidthOf(c) == want) return c;
        return cc;
    }

    public string ShortName(string cc)
    {
        if (ShortNames.TryGetValue(cc, out var s)) return s;
        if (_vst3.TryGetValue(cc, out var info))
        {
            string n = info.Name.Replace(" (Waves)", "");
            int i = n.IndexOf(" Mono", StringComparison.Ordinal);
            if (i < 0) i = n.IndexOf(" Stereo", StringComparison.Ordinal);
            if (i >= 0) n = n[..i];
            return Bytes.Prefix(n, 7);
        }
        return cc;
    }

    public string DisplayName(string cc) =>
        _vst3.TryGetValue(cc, out var info) ? info.Name.Replace(" (Waves)", "") : ShortNames.GetValueOrDefault(cc) ?? cc;

    /// <summary>FX lines of an FXCHAIN or .RfxChain for the state; null when REAPER does not know the plugin.</summary>
    public List<string>? FxLines(WavesState st)
    {
        if (!_vst3.TryGetValue(st.Cc, out var v)) return null;
        var w = WidthOf(st.Cc);
        bool mono = w == Width.Mono || w == Width.MonoToStereo;
        var blob = new Vst3Blob(v.Uid, mono ? new ulong[] { 1 } : new ulong[] { 1, 2 }, mono ? new ulong[] { 3, 2 } : new ulong[] { 1, 2 },
            WavesComponent.Build(st), st.PresetName);
        var out_ = new List<string>
        {
            $"BYPASS {(st.Bypass ? 1 : 0)} 0 0",
            $"<VST \"VST3: {v.Name}\" \"{v.Shell}\" 0 \"\" {v.Uid}{{{v.Guid}}} \"\"",
        };
        out_.AddRange(blob.Lines());
        out_.AddRange(new[]
        {
            ">", $"PRESETNAME \"{st.PresetName.Replace("\"", "'")}\"",
            "FLOATPOS 0 0 0 0", $"FXID {{{Guid.NewGuid().ToString().ToUpperInvariant()}}}", "WAK 0 0",
        });
        return out_;
    }
}
