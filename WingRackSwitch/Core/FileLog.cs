using System.Text;
using System.Threading.Channels;

namespace WingRackSwitch.Core;

/// <summary>
/// Daily text log for debugging sessions at the console: app events and the messages the app acts
/// on (everything the monitor shows with the verbose log). Stays on this computer, nothing is sent anywhere.
/// </summary>
public sealed class FileLog : IDisposable
{
    // A day of fader moves must not fill the disk.
    const long MaxFileBytes = 50L * 1024 * 1024;

    readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    readonly Task _writer;
    volatile bool _enabled;

    public FileLog(bool enabled, int retentionDays)
    {
        _enabled = enabled;
        _writer = Task.Run(WriteLoopAsync);
        Task.Run(() => DeleteOld(retentionDays));
    }

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WingRackSwitch", "logs");

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>A line stamped <paramref name="at"/> (when the message arrived), or now.</summary>
    public void Write(string source, string text, DateTime? at = null)
    {
        if (!_enabled) return;
        _lines.Writer.TryWrite($"{at ?? DateTime.Now:HH:mm:ss.fff}  {source,-12}  {text}");
    }

    async Task WriteLoopAsync()
    {
        StreamWriter? writer = null;
        DateTime day = default;
        long size = 0;
        bool capped = false;
        while (await _lines.Reader.WaitToReadAsync())
        {
            while (_lines.Reader.TryRead(out var line))
            {
                try
                {
                    if (writer == null || DateTime.Today != day)
                    {
                        writer?.Dispose();
                        day = DateTime.Today;
                        (writer, size) = Open(day);
                        capped = false;
                    }
                    if (size > MaxFileBytes)
                    {
                        if (!capped) writer.WriteLine("… журнал за день достиг 50 МБ, дальше сегодня не пишется");
                        capped = true;
                        continue;
                    }
                    writer.WriteLine(line);
                    size += Encoding.UTF8.GetByteCount(line) + 2;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Disk full or file locked: drop this line and reopen on the next one.
                    writer?.Dispose();
                    writer = null;
                }
            }
            try
            {
                writer?.Flush();
            }
            catch (IOException)
            {
                writer = null;
            }
        }
        writer?.Dispose();
    }

    static (StreamWriter, long) Open(DateTime day)
    {
        Directory.CreateDirectory(Folder);
        var fs = new FileStream(Path.Combine(Folder, $"{day:yyyy-MM-dd}.log"), FileMode.Append, FileAccess.Write, FileShare.Read);
        return (new StreamWriter(fs, new UTF8Encoding(false)), fs.Length);
    }

    static void DeleteOld(int retentionDays)
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            var cutoff = DateTime.Now.AddDays(-retentionDays);
            foreach (var file in Directory.GetFiles(Folder, "*.log"))
                if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        _lines.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(2));
    }
}
