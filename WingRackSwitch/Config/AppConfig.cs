using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WingRackSwitch.Core;
using WingRackSwitch.ProLink;
using WingRackSwitch.Soundcheck;

namespace WingRackSwitch.Config;

/// <summary>One dot in the patch grid: WING channel → SuperRack rack.</summary>
public sealed class PatchEntry
{
    public int Channel { get; set; }

    // A rack is matched by name first and by index second, so the patch survives racks being
    // reordered or renamed in SuperRack.
    public int RackIndex { get; set; }
    public string RackName { get; set; } = "";
}

/// <summary>A WING control learned from the OSC stream.</summary>
public sealed class ControlBinding
{
    public string Address { get; set; } = "";

    /// <summary>Value that triggers the action; empty means "any press" (non-zero / ON).</summary>
    public string Value { get; set; } = "";
}

/// <summary>What to do when a WING show is opened and SuperRack has no session with its name.</summary>
public enum MissingSession
{
    /// <summary>Leave SuperRack as it is.</summary>
    Keep,

    /// <summary>Save SuperRack's current state under the show's name.</summary>
    SaveCurrent,

    /// <summary>Load anyway: SuperRack starts an empty session, as with a DiGiCo console.</summary>
    LoadEmpty,
}

public enum ThemeMode
{
    System,
    Dark,
    Light,
}

public sealed class AppConfig
{
    public string WingIp { get; set; } = "";
    public int WingPort { get; set; } = 2223;
    public int RenewIntervalMs { get; set; } = 8000;
    public bool AutoConnect { get; set; } = true;
    public bool ShowWindowAtLaunch { get; set; } = true;

    /// <summary>Interface language; takes effect at the next launch.</summary>
    public Language Language { get; set; } = Language.Ru;

    /// <summary>Older versions' opposite of <see cref="ShowWindowAtLaunch"/>; read once by <see cref="Load"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StartMinimized { get; set; }

    /// <summary>OSC address WING updates when a channel is selected, and the value it sends for CH 1.</summary>
    /// <remarks>Defaults verified on WING FW 3.1: ",sfi" with the 0-based strip index as the integer.</remarks>
    public string SelectAddress { get; set; } = WingSelectAddress;
    public int SelectBaseValue { get; set; }

    public const string WingSelectAddress = "/$ctl/$stat/selidx";
    public const string WingSceneAddress = "/$ctl/lib/$active";

    /// <summary>The open show file ("I:/Tour.show"; "" when closed), FW 3.1.</summary>
    public const string WingShowAddress = "/$ctl/lib/$actshow";

    /// <summary>Input channels shown in the patch; aux, buses, mains and matrices follow them.</summary>
    public int ChannelCount { get; set; } = Strips.Inputs;

    public string ProLinkName { get; set; } = "WING Rack Switch";

    /// <summary>Kept stable: SuperRack remembers the Assign by this id.</summary>
    public Guid ProLinkDeviceId { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Vendor this device id was announced with. Configs from before the switch to WAVES lack it and
    /// read as DiGiCo; <see cref="Load"/> gives them a fresh id, since SuperRack keeps the vendor from the Assign.
    /// </summary>
    public int ProLinkVendorId { get; set; } = LegacyVendor;

    const int LegacyVendor = 1;

    /// <summary>Set by <see cref="Load"/> when the device id was replaced; SuperRack needs a new Assign.</summary>
    [JsonIgnore]
    public bool DeviceIdReplaced { get; private set; }

    public ControlBinding PrevPlugin { get; set; } = new();
    public ControlBinding NextPlugin { get; set; } = new();
    public ControlBinding Encoder { get; set; } = new();
    public ControlBinding PrevSnapshot { get; set; } = new();
    public ControlBinding NextSnapshot { get; set; } = new();

    /// <summary>
    /// OSC address where WING reports the file of the recalled scene ("I:/Verse.snap", FW 3.1).
    /// "$actidx" next to it is the library cursor, not the recalled scene, so scenes go by name.
    /// </summary>
    public string SceneAddress { get; set; } = WingSceneAddress;

    /// <summary>Recall the SuperRack snapshot with the same name when a WING scene is recalled.</summary>
    public bool FollowScenes { get; set; }

    /// <summary>Create that snapshot from SuperRack's current state when there is none (e.g. a scene just added on WING).</summary>
    public bool CreateMissingSnapshots { get; set; }

    public ControlBinding StoreSnapshot { get; set; } = new();

    /// <summary>Load the SuperRack session with the same name when a show is opened on WING.</summary>
    public bool FollowShows { get; set; }
    public MissingSession MissingSession { get; set; } = MissingSession.Keep;
    public ControlBinding SaveSession { get; set; } = new();

    /// <summary>Name each patched rack after its WING channel.</summary>
    public bool SyncRackNames { get; set; }
    public ControlBinding TapTempo { get; set; } = new();
    /// <summary>A second Custom Controls encoder that turns SuperRack's tempo.</summary>
    public ControlBinding TempoEncoder { get; set; } = new();
    public int EncoderStep { get; set; } = 1;
    public bool EncoderAcceleration { get; set; } = true;

    /// <summary>Steps per full 0..1 travel when a WING encoder reports an absolute position.</summary>
    public double EncoderScale { get; set; } = 100;

    /// <summary>Write the open rack's name to the Custom Controls encoder label on WING (not verified live).</summary>
    public bool EncoderRackLabel { get; set; }

    /// <summary>
    /// The encoder label WING had before the rack name was written over it ("…/enc/name" and the text),
    /// given back when the rack label is turned off; null when nothing was written.
    /// </summary>
    public ControlBinding? EncoderLabelBackup { get; set; }

    /// <summary>Write the neighbouring snapshot names to the labels of the previous/next snapshot buttons on WING.</summary>
    public bool SnapshotButtonLabels { get; set; }

    /// <summary>
    /// The labels those buttons had before the snapshot names went over them ("…/bu/name" and the
    /// text), given back when the names are turned off.
    /// </summary>
    public List<ControlBinding> SnapshotLabelBackup { get; set; } = new();

    /// <summary>
    /// The MIDI message ("…/$fname", e.g. "CC 5:0") each learned Custom Controls element sent when
    /// it was learned, by "/$ctl/user/U/N/bu|bd|enc": the same place in another scene with another
    /// message is someone else's and is left alone.
    /// </summary>
    public Dictionary<string, string> ControlFnames { get; set; } = new();

    /// <summary>Soundcheck tab: the scene file last read, the SoundGrid group ("" = found by itself) and whether new project tracks are armed.</summary>
    public string SoundcheckScene { get; set; } = "";
    public string SoundcheckGroup { get; set; } = "";
    public bool SoundcheckArm { get; set; } = true;

    /// <summary>REAPER mix project last made into a soundcheck copy; its folder opens next time.</summary>
    public string SoundcheckProject { get; set; } = "";

    /// <summary>REAPER ⇄ SuperRack tab: the project and session open last; they open again next time if still there.</summary>
    public string BridgeProject { get; set; } = "";
    public string BridgeSession { get; set; } = "";

    /// <summary>First playback input X of the module and card (64 inputs, rack returns first) and of USB: 1,
    /// every track back on the number it was recorded from, unless Performer returns take those inputs.</summary>
    public int SoundcheckFirstPlayback { get; set; } = 33;
    public int SoundcheckFirstPlaybackUsb { get; set; } = 1;

    public int FirstPlayback(string group) => group == "USB" ? SoundcheckFirstPlaybackUsb : SoundcheckFirstPlayback;

    public void SetFirstPlayback(string group, int x)
    {
        x = Math.Clamp(x, 1, WingPatch.OutputCount(group));
        if (group == "USB") SoundcheckFirstPlaybackUsb = x;
        else SoundcheckFirstPlayback = x;
    }

    /// <summary>The soundcheck in progress (null: live), with the live patch it replaced.</summary>
    public SoundcheckState? Soundcheck { get; set; }
    public ControlBinding SoundcheckButton { get; set; } = new();

    /// <summary>Take record arm off all REAPER tracks on entering the soundcheck.</summary>
    public bool ReaperUnarmOnSoundcheck { get; set; } = true;

    /// <summary>REAPER's OSC control surface: on/off, its address, the port it listens on and ours.</summary>
    public bool ReaperEnabled { get; set; }
    public string ReaperIp { get; set; } = "127.0.0.1";
    public int ReaperSendPort { get; set; } = 8000;
    public int ReaperListenPort { get; set; } = 9000;
    public ControlBinding ReaperPlay { get; set; } = new();
    public ControlBinding ReaperStop { get; set; } = new();
    public ControlBinding ReaperRecord { get; set; } = new();
    public ControlBinding ReaperMarker { get; set; } = new();
    public ControlBinding ReaperPrevMarker { get; set; } = new();
    public ControlBinding ReaperNextMarker { get; set; } = new();

    public ThemeMode Theme { get; set; } = ThemeMode.System;

    /// <summary>Computer hotkeys by <see cref="HotkeyAction"/> name; they work while another program is in front.</summary>
    public Dictionary<string, Hotkey> Hotkeys { get; set; } = new();

    /// <summary>Daily debug log in %APPDATA%\WingRackSwitch\logs.</summary>
    public bool LogToFile { get; set; } = true;

    /// <summary>Every message from WING and every SuperRack reply goes to the file, not only what the app acts on.</summary>
    public bool VerboseLog { get; set; }
    public int LogRetentionDays { get; set; } = 14;

    /// <summary>The patch of <see cref="PatchSession"/>; those of other SuperRack sessions are in <see cref="SessionPatches"/>.</summary>
    public List<PatchEntry> Patch { get; set; } = new();

    /// <summary>Path of the session's .sprk, "" for one not saved yet; null until a session has been seen.</summary>
    public string? PatchSession { get; set; }
    public Dictionary<string, List<PatchEntry>> SessionPatches { get; set; } = new();

    /// <summary>Last rack list from SuperRack, so the grid can be edited while it is offline.</summary>
    public List<RackInfo> KnownRacks { get; set; } = new();

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WingRackSwitch", "config.json");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppConfig Load()
    {
        if (!File.Exists(FilePath))
        {
            // Save right away so the generated ProLink device id survives a crash before exit.
            var fresh = new AppConfig { ProLinkVendorId = ProLinkServer.WavesVendor };
            TrySave(fresh);
            return fresh;
        }
        try
        {
            var c = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json)
                    ?? new AppConfig { ProLinkVendorId = ProLinkServer.WavesVendor };
            // Before FW 3.x was known the select address had to be learned; fill in the verified one.
            if (c.SelectAddress.Length == 0)
            {
                c.SelectAddress = WingSelectAddress;
                c.SelectBaseValue = 0;
            }
            // Scenes went by "$actidx" number before they went by name.
            if (c.SceneAddress.Length == 0 || c.SceneAddress == "/$ctl/lib/$actidx")
                c.SceneAddress = WingSceneAddress;
            if (c.StartMinimized == true) c.ShowWindowAtLaunch = false;
            c.StartMinimized = null;
            // Up to 64 "channels" used to be allowed; past CH 40 they were aux and bus strips, now rows of their own.
            c.ChannelCount = Math.Clamp(c.ChannelCount, 1, Strips.Inputs);
            // Older versions could learn WING's "/*" liveness reply as a button; it is never a control.
            c.SoundcheckFirstPlayback = Math.Clamp(c.SoundcheckFirstPlayback, 1, WingPatch.OutputsPerGroup);
            c.SoundcheckFirstPlaybackUsb = Math.Clamp(c.SoundcheckFirstPlaybackUsb, 1, WingPatch.OutputCount("USB"));
            foreach (var b in new[] { c.PrevPlugin, c.NextPlugin, c.Encoder, c.PrevSnapshot, c.NextSnapshot,
                                      c.StoreSnapshot, c.SaveSession, c.TapTempo, c.TempoEncoder })
            {
                if (b.Address != "/*") continue;
                b.Address = "";
                b.Value = "";
            }
            if (c.ProLinkVendorId != ProLinkServer.WavesVendor)
            {
                c.ProLinkDeviceId = Guid.NewGuid();
                c.ProLinkVendorId = ProLinkServer.WavesVendor;
                c.DeviceIdReplaced = true;
                TrySave(c);
            }
            return c;
        }
        catch (Exception)
        {
            // Keep the broken file for inspection. SuperRack knows the utility by its device id, so
            // keep that too if the broken file still shows it; otherwise the Assign would be lost.
            var fresh = new AppConfig { ProLinkVendorId = ProLinkServer.WavesVendor };
            try
            {
                if (SalvageDeviceId(File.ReadAllText(FilePath)) is Guid id) fresh.ProLinkDeviceId = id;
                File.Copy(FilePath, FilePath + ".bad", overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            TrySave(fresh);
            return fresh;
        }
    }

    /// <summary>The ProLink device id from a config file that no longer parses as a whole.</summary>
    internal static Guid? SalvageDeviceId(string text) =>
        Regex.Match(text, @"""ProLinkDeviceId""\s*:\s*""([0-9a-fA-F-]{36})""") is { Success: true } m
        && Guid.TryParse(m.Groups[1].Value, out var id)
            ? id
            : null;

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        // Written next to the config and moved over it: a crash mid-write must not leave a broken
        // file, since that would cost the ProLink device id.
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, FilePath, overwrite: true);
    }

    static void TrySave(AppConfig c)
    {
        try
        {
            c.Save();
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
