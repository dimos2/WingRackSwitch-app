using System.Text;

namespace WingRackSwitch.ProLink;

/// <summary>
/// What SuperRack on this computer remembers about the Assign of this utility and its open session.
/// SuperRack keeps the console vendor with the Assign, so a device once assigned as DiGiCo stays
/// DiGiCo (and locks snapshot and session saving in SuperRack's window) whatever the utility
/// announces later.
/// </summary>
public static class SuperRackPrefs
{
    // On macOS the file sits in ~/Library/Preferences/Waves Preferences; on Windows Waves keeps its
    // preferences under %APPDATA%, so both likely folders are searched.
    static IEnumerable<string> Folders()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(appData, "Waves Audio");
        yield return Path.Combine(appData, "Waves Preferences");
    }

    /// <summary>
    /// Vendor code SuperRack stored with the Assign of <paramref name="deviceId"/> (0 WAVES, 1 DiGiCo, …);
    /// null when this device is not assigned here or the preferences cannot be read.
    /// </summary>
    public static int? AssignedVendor(byte[] deviceId)
    {
        foreach (string file in Files())
        {
            if (Read(file) is { } text && AssignedVendor(deviceId, text) is int vendor) return vendor;
        }
        return null;
    }

    /// <summary>
    /// Session file SuperRack on this computer opened or saved last ("" for a new session) and when its
    /// preferences were written; null when they cannot be read. SuperRack updates it on every load and
    /// save, from its own window or over ProLink. SoundGrid and Performer keep a file each:
    /// <paramref name="edition"/> picks one, null takes the one written last.
    /// </summary>
    public static (string Path, DateTime Written)? LastSession(string? edition = null)
    {
        // A file of unknown edition counts for both: the names on Windows are not checked.
        string? file = Files()
            .Where(f => edition == null || (Edition(Path.GetFileName(f)) ?? edition) == edition)
            .MaxBy(File.GetLastWriteTimeUtc);
        if (file == null || Read(file) is not { } text || ParseLastSession(text) is not { } path) return null;
        return (path, File.GetLastWriteTimeUtc(file));
    }

    internal static string? ParseLastSession(string preferences)
    {
        int a = preferences.IndexOf("<LastSessionName>", StringComparison.Ordinal);
        int b = a < 0 ? -1 : preferences.IndexOf("</LastSessionName>", a, StringComparison.Ordinal);
        return b < 0 ? null : System.Net.WebUtility.HtmlDecode(preferences[(a + "<LastSessionName>".Length)..b]);
    }

    /// <summary>Session name for <paramref name="path"/> when it lies in SuperRack's session folder <paramref name="directory"/>; null otherwise.</summary>
    public static string? SessionName(string path, string directory)
    {
        try
        {
            if (!path.EndsWith(".sprk", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFullPath(Path.GetDirectoryName(path) ?? "").TrimEnd('\\', '/'),
                    Path.GetFullPath(directory).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>"SPRK.Mixer SoundGrid.preferences", "SPRKP.Mixer.preferences" (names seen on mac).</summary>
    internal static string? Edition(string fileName) =>
        !fileName.Contains(".Mixer", StringComparison.OrdinalIgnoreCase) ? null
        : fileName.StartsWith("SPRKP.", StringComparison.OrdinalIgnoreCase) ? "Performer"
        : fileName.StartsWith("SPRK.", StringComparison.OrdinalIgnoreCase) ? "SoundGrid"
        : null;

    static readonly object FilesGate = new();
    static List<string> _files = new();
    static long _filesReadMs = long.MinValue / 2;

    /// <summary>The preferences files; the open session is asked for every second, so the folders are searched every 15 s at most.</summary>
    static List<string> Files()
    {
        lock (FilesGate)
        {
            if (Environment.TickCount64 - _filesReadMs < 15_000) return _files;
            _files = FindFiles();
            _filesReadMs = Environment.TickCount64;
            return _files;
        }
    }

    static List<string> FindFiles()
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 };
        return Folders().Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*.Mixer*.preferences", options)).ToList();
    }

    static string? Read(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The ProLink settings sit in the preferences as a hex-encoded XML preset.</summary>
    internal static int? AssignedVendor(byte[] deviceId, string preferences)
    {
        string uuid = string.Concat(deviceId.Select(b => b.ToString("x2") + ":"));
        int pos = 0;
        while (true)
        {
            int open = preferences.IndexOf("<Preset>", pos, StringComparison.Ordinal);
            if (open < 0) return null;
            int start = open + "<Preset>".Length;
            int close = preferences.IndexOf("</Preset>", start, StringComparison.Ordinal);
            if (close < 0) return null;
            pos = close + "</Preset>".Length;

            string hex = string.Concat(preferences[start..close].Where(Uri.IsHexDigit));
            if (hex.Length % 2 != 0) continue;
            string xml = Encoding.UTF8.GetString(Convert.FromHexString(hex));
            foreach (string console in xml.Split("<Console>").Skip(1))
            {
                if (!console.Contains($"<consoleuuid>{uuid}</consoleuuid>", StringComparison.OrdinalIgnoreCase)) continue;
                int a = console.IndexOf("<ConsoleVendorId>", StringComparison.Ordinal);
                int b = a < 0 ? -1 : console.IndexOf("</ConsoleVendorId>", a, StringComparison.Ordinal);
                if (b < 0) continue;
                return int.TryParse(console[(a + "<ConsoleVendorId>".Length)..b].Trim(), out int vendor) ? vendor : null;
            }
        }
    }
}
