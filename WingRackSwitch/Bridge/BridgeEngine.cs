using System.Text;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Bridge;

/// <summary>A REAPER track and the SuperRack rack its Waves plugins go to or come from.</summary>
sealed record BridgePair(RppTrack? Track, SrRack? Rack)
{
    // Track null: a new track (towards REAPER). Rack null: nothing goes to SuperRack.
}

/// <summary>What a transfer did: a line per pair, then what went wrong along the way.</summary>
sealed class BridgeReport
{
    public List<string> Lines { get; } = new();
    public List<string> Warnings { get; } = new();

    public string Text
    {
        get
        {
            string t = string.Join("\n", Lines);
            if (Warnings.Count > 0) t += (t.Length == 0 ? "" : "\n\n") + L("Внимание:", "Warnings:") + "\n" + string.Join("\n", Warnings);
            return t;
        }
    }
}

/// <summary>
/// Moving Waves plugin states between a REAPER project (.rpp) and a SuperRack session (.sprk).
/// The plugin's XML state is the same in both and goes across unchanged.
/// </summary>
static class BridgeEngine
{
    public static string MissingHint => L("Установите плагин и сделайте в REAPER: Preferences → Plug-ins → VST → Re-scan.",
        "Install the plugin and in REAPER do Preferences → Plug-ins → VST → Re-scan.");

    /// <summary>
    /// Name for pairing: no case, spaces or punctuation, and without the "W"/"WSG" a rack-return
    /// channel often carries: "El.Gtr 1 W" and "Elgtr1" are both "elgtr1".
    /// </summary>
    public static string PairKey(string s)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        foreach (var r in s.ToLowerInvariant().EnumerateRunes())
        {
            // Letters, marks and numbers, as Foundation's CharacterSet.alphanumerics on mac.
            if (Rune.IsLetterOrDigit(r) || Rune.IsNumber(r) || Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.NonSpacingMark
                    or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark)
                cur.Append(r.ToString());
            else if (cur.Length > 0)
            {
                tokens.Add(cur.ToString());
                cur.Clear();
            }
        }
        if (cur.Length > 0) tokens.Add(cur.ToString());
        if (tokens.Count > 1 && tokens[^1] is "w" or "wsg") tokens.RemoveAt(tokens.Count - 1);
        return string.Concat(tokens);
    }

    /// <summary>
    /// Track and rack indices paired by name: equal keys first, then a key that is the start of
    /// exactly one other ("snareb" → "snarebot"), at least three letters long.
    /// </summary>
    public static List<(int Track, int Rack)> AutoPairs(IReadOnlyList<string> tracks, IReadOnlyList<string> racks)
    {
        var tk = tracks.Select(PairKey).ToList();
        var rk = racks.Select(PairKey).ToList();
        var freeT = new HashSet<int>(Enumerable.Range(0, tracks.Count));
        var freeR = new HashSet<int>(Enumerable.Range(0, racks.Count));
        var out_ = new List<(int Track, int Rack)>();
        void Pair(int i, int j)
        {
            out_.Add((i, j));
            freeT.Remove(i);
            freeR.Remove(j);
        }
        for (int i = 0; i < tracks.Count; i++)
        {
            if (tk[i].Length == 0) continue;
            int j = Enumerable.Range(0, racks.Count).FirstOrDefault(x => freeR.Contains(x) && rk[x] == tk[i], -1);
            if (j >= 0) Pair(i, j);
        }
        static bool Prefixed(string a, string b) =>
            a.Length >= 3 && b.Length >= 3 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));
        for (int i = 0; i < tracks.Count; i++)
        {
            if (!freeT.Contains(i)) continue;
            var rs = Enumerable.Range(0, racks.Count).Where(x => freeR.Contains(x) && Prefixed(tk[i], rk[x])).ToList();
            if (rs.Count != 1) continue;
            int j = rs[0];
            var ts = Enumerable.Range(0, tracks.Count).Where(x => freeT.Contains(x) && Prefixed(tk[x], rk[j])).ToList();
            if (ts.Count == 1 && ts[0] == i) Pair(i, j);
        }
        return out_.OrderBy(p => p.Track).ToList();
    }

    /// <summary>
    /// Tracks left without a pair → free racks, both in order; true is stereo. A track takes the first
    /// free rack of its width, or the first free one if none is left.
    /// </summary>
    public static List<(int Track, int Rack)> OrderPairs(IReadOnlyList<bool> tracks, IReadOnlyList<bool> racks)
    {
        var free = Enumerable.Range(0, racks.Count).ToList();
        var out_ = new List<(int Track, int Rack)>();
        for (int i = 0; i < tracks.Count && free.Count > 0; i++)
        {
            int at = Math.Max(0, free.FindIndex(r => racks[r] == tracks[i]));
            out_.Add((i, free[at]));
            free.RemoveAt(at);
        }
        return out_;
    }

    /// <summary>The track's plugins in the width of the rack: a stereo plugin goes into a mono rack as its mono version.</summary>
    public static (List<WavesState> States, List<string> Unfit) Fit(IEnumerable<WavesState> states, SrRack rack, WavesCatalog catalog)
    {
        var want = rack.IsMono ? WavesCatalog.Width.Mono : WavesCatalog.Width.Stereo;
        var out_ = new List<WavesState>();
        var unfit = new List<string>();
        foreach (var st in states)
        {
            string nc = catalog.Variant(st.Cc, want);
            if (catalog.WidthOf(nc) is { } wd && wd != want && wd != WavesCatalog.Width.MonoToStereo) unfit.Add(catalog.DisplayName(st.Cc));
            out_.Add(st.WithCc(nc));
        }
        return (out_, unfit);
    }

    // ---------------------------------------------------------------- REAPER → SuperRack

    public static BridgeReport PushToSuperRack(IEnumerable<BridgePair> pairs, SrSession session, WavesCatalog catalog, string output)
    {
        var rep = new BridgeReport();
        var w = new SrWriter(session.Path, catalog);
        var done = new HashSet<long>();
        try
        {
            foreach (var p in pairs)
            {
                if (p.Track is not { } t || p.Rack is not { } rack || t.WavesStates.Count == 0) continue;
                if (!done.Add(rack.Id))
                {
                    rep.Warnings.Add(L($"{t.Name}: Rack {Quoted(rack.Label)} уже занят другой дорожкой, пропущено", $"{t.Name}: rack {Quoted(rack.Label)} is already taken by another track, skipped"));
                    continue;
                }
                var (states, unfit) = Fit(t.WavesStates, rack, catalog);
                string width = rack.IsMono ? "mono" : "stereo";
                foreach (string u in unfit)
                    rep.Warnings.Add(L($"{t.Name}: {u} — нет {width}-версии", $"{t.Name}: {u} has no {width} version"));
                bool same = rack.Plugs.Count == states.Count && rack.Plugs.Zip(states).All(x => x.First.Cc == x.Second.Cc);
                if (same) w.UpdateSettings(rack, states);
                else w.Rebuild(rack, states);
                string newName = rack.Label;
                if (rack.HasDefaultName)
                {
                    newName = Bytes.Prefix(t.Name, 31);
                    w.Rename(rack, newName);
                }
                rep.Lines.Add($"{t.Name} → {newName}: " + (same ? L("настройки", "settings") : L("новая цепочка", "new chain")) + $" ({states.Count})");
            }
            if (rep.Lines.Count == 0) throw new BridgeException(L("Нечего переносить", "Nothing to transfer"));
            w.Finish(output);
        }
        catch
        {
            w.Cancel();
            throw;
        }
        return rep;
    }

    // ---------------------------------------------------------------- SuperRack → REAPER

    public static BridgeReport PullToReaper(IEnumerable<BridgePair> pairs, RppProject project, WavesCatalog catalog, string output)
    {
        var rep = new BridgeReport();
        var edits = new List<LineEdit>();
        var newTracks = new List<List<string>>();
        var missing = new List<string>();
        var usedTracks = new HashSet<Guid>();
        foreach (var p in pairs)
        {
            if (p.Rack is not { } rack || rack.Plugs.Count == 0) continue;
            var states = new List<WavesState>();
            foreach (var pl in rack.Plugs)
            {
                if (catalog.Vst3.ContainsKey(pl.Cc)) states.Add(pl.State);
                else missing.Add($"{rack.Label}: {pl.Short} ({pl.Cc})");
            }
            if (p.Track is { } t)
            {
                if (!usedTracks.Add(t.Id))
                {
                    rep.Warnings.Add(L($"{rack.Label}: дорожка {Quoted(t.Name)} уже занята, пропущено", $"{rack.Label}: track {Quoted(t.Name)} is already taken, skipped"));
                    continue;
                }
                var (e, onlySettings) = project.Edits(t, states, catalog);
                edits.AddRange(e);
                rep.Lines.Add($"{rack.Label} → {t.Name}: " + (onlySettings ? L("настройки", "settings") : L("плагины Waves заменены", "Waves plugins replaced")) + $" ({states.Count})");
            }
            else
            {
                newTracks.Add(project.NewTrackLines(rack.Label, states, catalog));
                rep.Lines.Add($"{rack.Label} → " + L("новая дорожка", "new track") + $" ({states.Count})");
            }
        }
        if (rep.Lines.Count == 0) throw new BridgeException(L("Нечего переносить", "Nothing to transfer"));
        if (missing.Count > 0)
            rep.Warnings.Add(L("Нет в REAPER (VST3), пропущены:", "Not in REAPER (VST3), skipped:") + "\n" + string.Join("\n", missing) + "\n" + MissingHint);
        string text = project.Render(edits, newTracks);
        if (project.ChangedOnDisk()) throw Changed(project.Path!);
        WriteWithBackup(text, output);
        return rep;
    }

    /// <summary>The file was written by REAPER or SuperRack since it was read.</summary>
    public static BridgeException Changed(string path)
    {
        string name = Quoted(Path.GetFileName(path));
        return new(L($"Файл {name} изменён после открытия, нажмите «Перечитать»", $"File {name} was changed since it was opened, press “Reread”"));
    }

    /// <summary>Writes <paramref name="text"/> to <paramref name="path"/>; an existing file stays next to it as ".bak".</summary>
    public static void WriteWithBackup(string text, string path)
    {
        if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
        string temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Puts the ".bak" written by the last transfer back in place of <paramref name="path"/>.</summary>
    public static void RestoreBackup(string path)
    {
        string bak = path + ".bak";
        if (!File.Exists(bak)) throw new BridgeException(L($"Нет копии {Quoted(Path.GetFileName(bak))}", $"No copy {Quoted(Path.GetFileName(bak))}"));
        string staging = path + ".restoring";
        File.Copy(bak, staging, overwrite: true);
        File.Move(staging, path, overwrite: true);
    }

    // ---------------------------------------------------------------- rack presets

    public static string PresetFilePath(string folder, string name) => Path.Combine(folder, Bytes.SafeFileName(name) + ".xps");

    public static string SavePresetFile(string folder, string name, IReadOnlyList<WavesState> states, WavesCatalog catalog)
    {
        Directory.CreateDirectory(folder);
        string path = PresetFilePath(folder, name);
        string xml = "<?xml version=\"1.0\"?>\n" + ChainerXml.Build(name, states, catalog, forSession: false);
        WriteAtomically(xml, path);
        return path;
    }

    public static void SavePresetIntoSession(string name, IReadOnlyList<WavesState> states, string session, WavesCatalog catalog)
    {
        var w = new SrWriter(session, catalog);
        try
        {
            w.UpsertUserPreset(name, ChainerXml.Build("", states, catalog, forSession: true));
            w.Finish(session);
        }
        catch
        {
            w.Cancel();
            throw;
        }
    }

    /// <summary>Files the presets would become, one per preset with plugins; equal names get " (2)", " (3)"…</summary>
    public static List<string> FxChainTargets(string folder, IEnumerable<(string Name, List<WavesState> States)> items)
    {
        var taken = new HashSet<string>();
        var out_ = new List<string>();
        foreach (var it in items)
        {
            if (it.States.Count == 0) continue;
            string b = Bytes.SafeFileName(it.Name);
            string nm = b;
            int n = 1;
            while (taken.Contains(nm.ToLowerInvariant()))
            {
                n++;
                nm = $"{b} ({n})";
            }
            taken.Add(nm.ToLowerInvariant());
            out_.Add(Path.Combine(folder, nm + ".RfxChain"));
        }
        return out_;
    }

    /// <summary>Presets or racks → .RfxChain files in REAPER's FXChains/SuperRack. Returns the files written.</summary>
    public static List<string> ExportFxChains(string folder, IReadOnlyList<(string Name, List<WavesState> States)> items, WavesCatalog catalog)
    {
        Directory.CreateDirectory(folder);
        var withPlugins = items.Where(i => i.States.Count > 0).ToList();
        var targets = FxChainTargets(folder, withPlugins);
        foreach (var (it, path) in withPlugins.Zip(targets)) WriteAtomically(RfxChain.Text(it.States, catalog), path);
        return targets;
    }

    static void WriteAtomically(string text, string path)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
