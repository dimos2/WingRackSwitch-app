using System.Text;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Soundcheck;

/// <summary>What a file write did, for the toast: a summary, the track by track details and how to undo it.</summary>
public sealed record FileResult(string Summary, string Details, bool Warning, Action? Undo);

/// <summary>What became of one track in the soundcheck copy; <see cref="Output"/> is null when it got none.</summary>
public sealed record CopyLine(string Track, string? Output, string Note, bool Warning);

/// <summary>
/// REAPER projects made from the WING patch: a new recording project, and the soundcheck copy of
/// a mix project in which every track plays to its own driver output instead of the master.
/// </summary>
public static class ReaperBuild
{
    /// <summary>REAPER's input number for SoundGrid output <paramref name="k"/>: mono k−1, a stereo pair 1024+k−1.</summary>
    public static int Input(int k, bool stereo) => (stereo ? 1024 : 0) + k - 1;

    /// <summary>The other way round; null for MIDI and multichannel inputs.</summary>
    public static (int Output, bool Stereo)? Output(int input) => input switch
    {
        >= 0 and < 1024 => (input + 1, false),
        >= 1024 and < 2048 => (input - 1024 + 1, true),
        _ => null,
    };

    /// <summary>
    /// Hardware output for driver output <paramref name="k"/>: a stereo pair k−1, a mono output 1024+k−1.
    /// The same layout as the inputs; not yet checked against a project saved by REAPER.
    /// </summary>
    public static int HardwareOutput(int k, bool stereo) => (stereo ? 0 : 1024) + k - 1;

    /// <summary>WING colours 1…12 as RGB.</summary>
    static readonly Dictionary<int, (int R, int G, int B)> WingColors = new()
    {
        [1] = (103, 135, 180), [2] = (30, 110, 220), [3] = (40, 60, 170), [4] = (0, 190, 190),
        [5] = (40, 180, 60), [6] = (140, 170, 40), [7] = (230, 200, 30), [8] = (240, 140, 20),
        [9] = (220, 40, 40), [10] = (240, 110, 100), [11] = (230, 90, 180), [12] = (150, 90, 200),
    };

    /// <summary>REAPER's PEAKCOL for a WING colour, or null for none.</summary>
    internal static int? PeakColor(int wing) =>
        WingColors.TryGetValue(wing, out var c) ? 0x100_0000 | c.R | c.G << 8 | c.B << 16 : null;

    /// <summary>
    /// A new project with a track per SoundGrid output: its name and colour from the console,
    /// recording from the driver input of the same number. Input monitoring stays off.
    /// </summary>
    public static string NewProject(IEnumerable<WingTrack> tracks, bool armed)
    {
        var lines = new List<string> { "<REAPER_PROJECT 0.1 \"7.0\" 0", "  SAMPLERATE 48000 0 0", "  MASTER_NCH 2 2", "  MASTERHWOUT 0 0 1 0 0 0 0 -1" };
        foreach (var t in tracks)
        {
            lines.Add($"  <TRACK {{{Guid.NewGuid().ToString().ToUpperInvariant()}}}");
            lines.Add("    NAME " + Quote(t.Name));
            if (PeakColor(t.Color) is int c) lines.Add($"    PEAKCOL {c}");
            lines.Add($"    REC {(armed ? 1 : 0)} {Input(t.Output, t.Stereo)} 0 0 0 0 0 0");
            lines.Add("    NCHAN 2");
            lines.Add("    MAINSEND 1 0");
            lines.Add($"    TRACKID {{{Guid.NewGuid().ToString().ToUpperInvariant()}}}");
            lines.Add("  >");
        }
        lines.Add(">");
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// The soundcheck copy of a mix project: every track with recorded items plays to the driver
    /// output of the number it records from, nothing goes to the master, the master has no output,
    /// input monitoring and record arm are off. With a patch, each track's input is checked against it.
    /// <paramref name="shift"/> moves every output by X−1: USB has no SuperRack between REAPER and the console to do it.
    /// An output past the group's last input (48 on USB) is left out.
    /// </summary>
    public static (string Text, List<CopyLine> Lines) SoundcheckCopy(string text, IReadOnlyList<WingTrack>? patch, int shift = 0, string group = "MOD")
    {
        var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        var result = new List<string>();
        var report = new List<CopyLine>();
        var used = new Dictionary<int, string>();
        Dictionary<int, WingTrack>? byOutput = null;
        if (patch != null)
        {
            byOutput = new Dictionary<int, WingTrack>();
            foreach (var t in patch) byOutput.TryAdd(t.Output, t);
        }
        int i = 0, depth = 0;
        while (i < lines.Count)
        {
            string s = lines[i].Trim();
            if (depth == 1 && s.StartsWith("MASTERHWOUT", StringComparison.Ordinal))
            {
                // No master output: REAPER writes the bare keyword.
                if (!result.Any(l => l.Trim() == "MASTERHWOUT")) result.Add(Indent(lines[i]) + "MASTERHWOUT");
                i++;
                continue;
            }
            if (depth == 1 && s.StartsWith("<TRACK", StringComparison.Ordinal))
            {
                int end = BlockEnd(lines, i);
                var (block, line) = SoundcheckTrack(lines.GetRange(i, end - i + 1), byOutput, shift, group, used);
                result.AddRange(block);
                report.Add(line);
                i = end + 1;
                continue;
            }
            if (s.StartsWith('<')) depth++;
            else if (s == ">") depth--;
            result.Add(lines[i]);
            i++;
        }
        string eol = text.Contains("\r\n") ? "\r\n" : "\n";
        return (string.Join(eol, result) + eol, report);
    }

    static (List<string>, CopyLine) SoundcheckTrack(List<string> block, Dictionary<int, WingTrack>? byOutput, int shift, string group, Dictionary<int, string> used)
    {
        var lines = new List<string>(block);
        string name = "";
        int? input = null;
        bool hasItems = false;
        int? mainSend = null;
        int depth = 0;
        var drop = new HashSet<int>();
        for (int j = 0; j < lines.Count; j++)
        {
            string raw = lines[j];
            string s = raw.Trim();
            if (depth == 1)
            {
                var f = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                switch (f.FirstOrDefault())
                {
                    case "NAME":
                        name = Unquote(s.Length > 5 ? s[5..] : "");
                        break;
                    case "REC" when f.Length >= 4:
                        input = int.TryParse(f[2], out int inp) ? inp : null;
                        f[1] = "0";
                        f[3] = "0";
                        lines[j] = Indent(raw) + string.Join(' ', f);
                        break;
                    case "MAINSEND" when f.Length >= 2:
                        f[1] = "0";
                        lines[j] = Indent(raw) + string.Join(' ', f);
                        mainSend = j;
                        break;
                    case "HWOUT":
                        drop.Add(j);
                        break;
                }
                if (s.StartsWith("<ITEM", StringComparison.Ordinal)) hasItems = true;
            }
            if (s.StartsWith('<')) depth++;
            else if (s == ">") depth--;
        }
        if (name.Length == 0) name = L("Без имени", "Untitled");
        string indent = lines.Count > 1 ? Indent(lines[1]) : "    ";
        var kept = lines.Where((_, j) => !drop.Contains(j)).ToList();
        int at = mainSend is int m ? m + 1 - drop.Count(d => d < m) : kept.Count - 1;

        if (!hasItems)
        {
            if (mainSend == null) kept.Insert(kept.Count - 1, indent + "MAINSEND 0 0");
            return (kept, new CopyLine(name, null, L("нет записи, без выхода", "no recording, no output"), false));
        }
        if (input is not int recInput || Output(recInput) is not var (k, stereo))
            return (kept, new CopyLine(name, null, L("вход не аудио, без выхода", "input is not audio, no output"), true));

        var notes = new List<string>();
        bool warning = false;
        if (byOutput != null)
        {
            if (byOutput.TryGetValue(k, out var t))
            {
                if (t.Stereo != stereo)
                {
                    notes.Add(t.Stereo ? L("на пульте стерео", "stereo on the console") : L("на пульте моно", "mono on the console"));
                    warning = true;
                }
                if (PairKey(t.Name) != PairKey(name))
                {
                    // Another name is most likely another channel: the project was recorded with a different patch.
                    notes.Add(L($"на пульте {Quoted(t.Name)}", $"on the console {Quoted(t.Name)}"));
                    warning = true;
                }
            }
            else
            {
                string place = group == "USB" ? "USB" : "SoundGrid";
                notes.Add(L($"выход {place} {k} без источника", $"{place} output {k} has no source"));
                warning = true;
            }
        }
        int played = k + shift;
        string label = stereo ? $"{played}/{played + 1}" : $"{played}";
        int count = WingPatch.OutputCount(group);
        if (played + (stereo ? 1 : 0) > count)
        {
            if (mainSend == null) kept.Insert(kept.Count - 1, indent + "MAINSEND 0 0");
            notes.Add(L($"выход {label} за пределами 1…{count}, без выхода", $"output {label} is outside 1…{count}, no output"));
            return (kept, new CopyLine(name, null, string.Join(", ", notes), true));
        }
        if (used.TryGetValue(k, out var other))
        {
            notes.Add(L($"тот же выход, что у {Quoted(other)}", $"same output as {Quoted(other)}"));
            warning = true;
        }
        else
            used[k] = name;
        string hw = indent + $"HWOUT {HardwareOutput(played, stereo)} 0 1 0 0 0 0 -1:U -1";
        if (mainSend == null)
            kept.InsertRange(kept.Count - 1, new[] { indent + "MAINSEND 0 0", hw });
        else
            kept.Insert(at, hw);
        return (kept, new CopyLine(name, label, string.Join(", ", notes), warning));
    }

    /// <summary>"1.11.rpp" → "1.11 Soundcheck.rpp" next to it.</summary>
    public static string SoundcheckPath(string project)
    {
        string ext = Path.GetExtension(project);
        string name = Path.GetFileNameWithoutExtension(project) + L(" Soundcheck", " soundcheck") + (ext.Length == 0 ? ".rpp" : ext);
        return Path.Combine(Path.GetDirectoryName(project) ?? "", name);
    }

    // ---------------------------------------------------------------- .rpp text

    static string Indent(string s) => new(s.TakeWhile(c => c is ' ' or '\t').ToArray());

    /// <summary>Line index of the "&gt;" closing the block that opens at <paramref name="i"/>.</summary>
    internal static int BlockEnd(IReadOnlyList<string> lines, int i)
    {
        int depth = 0;
        for (int j = i; j < lines.Count; j++)
        {
            string s = lines[j].Trim();
            if (s.StartsWith('<')) depth++;
            else if (s == ">" && --depth == 0) return j;
        }
        return lines.Count - 1;
    }

    internal static string Unquote(string s)
    {
        s = s.Trim();
        return s.Length >= 2 && s[0] == s[^1] && "\"'`".Contains(s[0]) ? s[1..^1] : s;
    }

    internal static string Quote(string s)
    {
        foreach (string q in new[] { "\"", "'", "`" })
            if (!s.Contains(q)) return q + s + q;
        return "\"" + s.Replace("\"", "'") + "\"";
    }

    /// <summary>A name for matching: lower case, letters and digits only, without a trailing W or WSG word.</summary>
    internal static string PairKey(string s)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        foreach (char c in s.ToLowerInvariant() + " ")
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
            else if (sb.Length > 0)
            {
                tokens.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (tokens.Count > 1 && tokens[^1] is "w" or "wsg") tokens.RemoveAt(tokens.Count - 1);
        return string.Concat(tokens);
    }

    // ---------------------------------------------------------------- files

    /// <summary>Writes <paramref name="text"/> to <paramref name="path"/>, keeping what was there as ".bak".</summary>
    public static void WriteWithBackup(string text, string path)
    {
        if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
        string temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Puts the ".bak" written by the last write back in place of <paramref name="path"/>.</summary>
    public static void RestoreBackup(string path)
    {
        string bak = path + ".bak";
        if (!File.Exists(bak)) throw new SoundcheckException(L($"Нет копии {Quoted(Path.GetFileName(bak))}", $"No copy {Quoted(Path.GetFileName(bak))}"));
        File.Copy(bak, path, overwrite: true);
    }

    /// <summary>Undo for a file write: the old version back, or the new file gone.</summary>
    public static Action UndoWrite(string path, bool existed) => () =>
    {
        if (existed) RestoreBackup(path);
        else File.Delete(path);
    };
}
