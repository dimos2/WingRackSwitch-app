using System.Text;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Soundcheck;

/// <summary>
/// The Soundcheck tab: the WING patch read from a scene file or the console, and the REAPER
/// projects made from it. Works on the UI thread.
/// </summary>
public sealed class SoundcheckModel
{
    public WingPatch? Patch { get; private set; }

    /// <summary>Where the patch came from: a scene file name, or the console.</summary>
    public string? Source { get; private set; }

    /// <summary>SoundGrid output group chosen by hand; null: the one the patch uses.</summary>
    public string? ChosenGroup { get; set; }

    /// <summary>Track by track result of the last soundcheck copy.</summary>
    public IReadOnlyList<CopyLine> CopyLines { get; private set; } = Array.Empty<CopyLine>();

    public string? Group => ChosenGroup ?? Patch?.OutputGroup;

    public IReadOnlyList<WingTrack> Tracks => Patch != null && Group is { } g ? Patch.Tracks(g) : Array.Empty<WingTrack>();

    public void OpenScene(string path)
    {
        Patch = WingPatch.Scene(File.ReadAllText(path));
        Source = Path.GetFileName(path);
        CopyLines = Array.Empty<CopyLine>();
    }

    /// <summary>Forgets the patch, its source, the chosen group and the last copy.</summary>
    public void Reset()
    {
        Patch = null;
        Source = null;
        ChosenGroup = null;
        CopyLines = Array.Empty<CopyLine>();
    }

    public void SetFromConsole(WingPatch p)
    {
        Patch = p;
        Source = L("пульт", "console");
        CopyLines = Array.Empty<CopyLine>();
    }

    /// <summary>Writes a new project with a track per SoundGrid output.</summary>
    public FileResult NewProject(string path, bool armed)
    {
        var t = Tracks;
        if (t.Count == 0) throw new SoundcheckException(L("В патче нет выходов SoundGrid с источником", "No SoundGrid outputs with a source in the patch"));
        bool existed = File.Exists(path);
        ReaperBuild.WriteWithBackup(ReaperBuild.NewProject(t, armed), path);
        string file = Path.GetFileName(path);
        return new FileResult(L($"Проект {Quoted(file)}: дорожек {t.Count}", $"Project {Quoted(file)}: {t.Count} tracks"),
            string.Join("\n", t.Select(x => $"{x.OutputLabel}  {x.Name}")), false, ReaperBuild.UndoWrite(path, existed));
    }

    /// <summary>
    /// Writes "&lt;name&gt; Soundcheck.rpp" next to the mix project, checked against the patch if there is one.
    /// <paramref name="shift"/> = X−1 for USB, where nothing between REAPER and the console moves the outputs.
    /// </summary>
    public (FileResult Result, string File) SoundcheckCopy(string project, int shift = 0, string group = "MOD")
    {
        string text = File.ReadAllText(project, Encoding.UTF8);
        var (copy, lines) = ReaperBuild.SoundcheckCopy(text, Patch == null ? null : Tracks, shift, group);
        string output = ReaperBuild.SoundcheckPath(project);
        bool existed = File.Exists(output);
        ReaperBuild.WriteWithBackup(copy, output);
        CopyLines = lines;
        int outputs = lines.Count(l => l.Output != null);
        int warnings = lines.Count(l => l.Warning);
        string file = Path.GetFileName(output);
        string summary = L($"Копия {Quoted(file)}: дорожек с выходом {outputs}", $"Copy {Quoted(file)}: {outputs} tracks with an output")
                         + (warnings == 0 ? "" : L($", замечаний: {warnings}", $", warnings: {warnings}"));
        string details = string.Join("\n", lines.Select(l => $"{l.Track} → {l.Output ?? "—"}" + (l.Note.Length == 0 ? "" : "  " + l.Note)));
        return (new FileResult(summary, details, warnings > 0, ReaperBuild.UndoWrite(output, existed)), output);
    }
}
