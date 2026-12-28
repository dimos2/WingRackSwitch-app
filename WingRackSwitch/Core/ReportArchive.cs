using System.Globalization;
using System.IO.Compression;
using WingRackSwitch.Config;

namespace WingRackSwitch.Core;

/// <summary>
/// A zip to send after a gig: the logs of the last two days (a show may run past midnight),
/// config.json and info.txt with the versions and the state of both links.
/// </summary>
public static class ReportArchive
{
    const int LogFiles = 2;

    /// <summary>Writes the zip to the desktop and returns its path.</summary>
    public static string Create(string info)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string path = Path.Combine(desktop, $"WingRackSwitch-report-{DateTime.Now:yyyy-MM-dd-HHmm}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string log in LatestLogs())
            Add(zip, log, "logs/" + Path.GetFileName(log));
        if (File.Exists(AppConfig.FilePath)) Add(zip, AppConfig.FilePath, "config.json");
        using (var w = new StreamWriter(zip.CreateEntry("info.txt").Open()))
            w.Write(info);
        return path;
    }

    static IEnumerable<string> LatestLogs() => Directory.Exists(FileLog.Folder)
        ? Directory.GetFiles(FileLog.Folder, "*.log").OrderByDescending(f => f, StringComparer.Ordinal).Take(LogFiles)
        : Enumerable.Empty<string>();

    /// <summary>Copies a file the app may still be writing (today's log is open for appending).</summary>
    static void Add(ZipArchive zip, string file, string name)
    {
        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        source.CopyTo(target);
    }

    /// <summary>"Ключ: значение" lines for info.txt; empty values are left out.</summary>
    public static string Info(IEnumerable<(string Key, string? Value)> lines) => string.Join(Environment.NewLine,
        lines.Where(l => !string.IsNullOrEmpty(l.Value)).Select(l => $"{l.Key}: {l.Value}")) + Environment.NewLine;

    internal static string Now => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
