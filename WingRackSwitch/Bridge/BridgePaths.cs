namespace WingRackSwitch.Bridge;

/// <summary>
/// Where Waves, SuperRack and REAPER keep their files on Windows. The mac version uses
/// /Users/Shared/Waves/…, /Applications/Waves, ~/Library/Application Support/REAPER and
/// /Library/Audio/Plug-Ins/VST3. Each Windows place below is marked with how sure it is; the ones
/// "not checked on Windows" are guesses to be confirmed on a Windows machine with Waves and REAPER.
/// The first folder of a list that exists wins.
/// </summary>
public static class BridgePaths
{
    static string Env(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    static string PublicFolder => Path.GetDirectoryName(Env(Environment.SpecialFolder.CommonDocuments)) ?? @"C:\Users\Public";

    /// <summary>
    /// SuperRack session folders (mac: /Users/Shared/Waves/SuperRack SoundGrid|Performer/Sessions).
    /// Not checked on Windows: "C:\Users\Public\Waves Audio\…" and "Public Documents\Waves\…" are guesses.
    /// The tab first takes the folder SuperRack itself reports over ProLink or its last session.
    /// </summary>
    public static IReadOnlyList<string> SessionFolders => new[]
    {
        Path.Combine(PublicFolder, "Waves Audio", "SuperRack SoundGrid", "Sessions"),
        Path.Combine(PublicFolder, "Waves Audio", "SuperRack Performer", "Sessions"),
        Path.Combine(Env(Environment.SpecialFolder.CommonDocuments), "Waves", "SuperRack SoundGrid", "Sessions"),
        Path.Combine(Env(Environment.SpecialFolder.CommonDocuments), "Waves", "SuperRack Performer", "Sessions"),
    };

    /// <summary>Not checked on Windows: where the session dialog starts when none of <see cref="SessionFolders"/> exists.</summary>
    public static string WavesShared => Path.Combine(PublicFolder, "Waves Audio");

    /// <summary>
    /// Rack presets saved from SuperRack (mac: /Users/Shared/Waves/Plug-In Settings/Super-Rack Chainer User Presets).
    /// Not checked on Windows.
    /// </summary>
    public static IReadOnlyList<string> RackPresetFolders => new[]
    {
        Path.Combine(PublicFolder, "Waves Audio", "Plug-In Settings", "Super-Rack Chainer User Presets"),
        Path.Combine(Env(Environment.SpecialFolder.MyDocuments), "Waves", "Plug-In Settings", "Super-Rack Chainer User Presets"),
    };

    /// <summary>
    /// Installed Waves plugins, "Plug-Ins V…\*.bundle\Contents\Resources\AlgXML" inside (mac: /Applications/Waves).
    /// Not checked on Windows; only short names and mono/stereo variants come from here.
    /// </summary>
    public static IReadOnlyList<string> WavesRoots => new[]
    {
        Path.Combine(Env(Environment.SpecialFolder.ProgramFilesX86), "Waves"),
        Path.Combine(Env(Environment.SpecialFolder.ProgramFiles), "Waves"),
    };

    /// <summary>
    /// REAPER's resource folder with reaper-vstplugins64.ini and FXChains (mac: ~/Library/Application Support/REAPER).
    /// %APPDATA%\REAPER is REAPER's usual place for an ordinary install; a portable REAPER keeps it next to
    /// reaper.exe and is not found. Not checked on a Windows machine.
    /// </summary>
    public static string ReaperDir => Path.Combine(Env(Environment.SpecialFolder.ApplicationData), "REAPER");

    /// <summary>
    /// VST3 folders, for the WaveShell file name REAPER puts into a project (mac: /Library/Audio/Plug-Ins/VST3).
    /// "Common Files\VST3" is the standard VST3 place on Windows; whether Waves puts its WaveShells
    /// there is not checked.
    /// </summary>
    public static IReadOnlyList<string> Vst3Folders => new[]
    {
        Path.Combine(Env(Environment.SpecialFolder.CommonProgramFiles), "VST3"),
        Path.Combine(Env(Environment.SpecialFolder.LocalApplicationData), "Programs", "Common", "VST3"),
    };

    /// <summary>
    /// SuperRack's process names start with this (mac: bundle ids com.WavesAudio.SuperRack-SoundGrid|Performer).
    /// Not checked on Windows: "SuperRack SoundGrid.exe" and "SuperRack Performer.exe" are expected.
    /// </summary>
    public const string SuperRackProcessPrefix = "SuperRack";

    public static string FirstExisting(IReadOnlyList<string> folders) => folders.FirstOrDefault(Directory.Exists) ?? folders[0];

    public static string RackPresetFolder => FirstExisting(RackPresetFolders);
    public static string FxChainFolder => Path.Combine(ReaperDir, "FXChains", "SuperRack");
}
