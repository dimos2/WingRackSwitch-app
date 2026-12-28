using WingRackSwitch.Config;
using WingRackSwitch.Osc;
using WingRackSwitch.Reaper;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Core;

/// <summary>
/// The link to REAPER: its OSC client, transport state, and the commands the console's buttons send.
/// Lighting the buttons on WING stays with <see cref="WingLabels"/>. Works on the UI thread.
/// </summary>
public sealed class ReaperLink : IDisposable
{
    readonly AppController _app;
    readonly ReaperClient _client = new();

    /// <summary>WING buttons for REAPER, one per command.</summary>
    internal static readonly (ReaperCommand Command, LearnTarget Target, Func<AppConfig, ControlBinding> Get, Action<AppConfig, ControlBinding> Set)[] Bindings =
    {
        (ReaperCommand.Play, LearnTarget.ReaperPlay, c => c.ReaperPlay, (c, b) => c.ReaperPlay = b),
        (ReaperCommand.Stop, LearnTarget.ReaperStop, c => c.ReaperStop, (c, b) => c.ReaperStop = b),
        (ReaperCommand.Record, LearnTarget.ReaperRecord, c => c.ReaperRecord, (c, b) => c.ReaperRecord = b),
        (ReaperCommand.Marker, LearnTarget.ReaperMarker, c => c.ReaperMarker, (c, b) => c.ReaperMarker = b),
        (ReaperCommand.PrevMarker, LearnTarget.ReaperPrevMarker, c => c.ReaperPrevMarker, (c, b) => c.ReaperPrevMarker = b),
        (ReaperCommand.NextMarker, LearnTarget.ReaperNextMarker, c => c.ReaperNextMarker, (c, b) => c.ReaperNextMarker = b),
    };

    /// <summary>Transport messages REAPER sends back; the rest (time, meters) would flood the monitor.</summary>
    static readonly HashSet<string> Transport = new(StringComparer.Ordinal) { "/play", "/stop", "/record", "/pause", "/repeat" };

    internal ReaperLink(AppController app)
    {
        _app = app;
        Status = L("выключено", "off");
        _client.StatusChanged += (s, state) =>
        {
            _app.File.Write("REAPER", "состояние: " + s);
            _app.Post(() =>
            {
                Status = s;
                State = state;
                Changed?.Invoke();
            });
        };
        _client.MessageReceived += m =>
        {
            if (!Transport.Contains(m.Address)) return;
            _app.LogTraffic("REAPER", m);
            _app.File.Write("REAPER", m.ToString());
            _app.Post(() => OnMessage(m));
        };
    }

    public string Status { get; private set; }
    public LinkState State { get; private set; }
    public bool Playing { get; private set; }
    public bool Recording { get; private set; }

    /// <summary>Status, playing or recording changed.</summary>
    public event Action? Changed;

    AppConfig Config => _app.Config;

    void OnMessage(OscMessage m)
    {
        bool on = AppController.IsPressed(m);
        switch (m.Address)
        {
            case "/play":
                Playing = on;
                _app.Labels.LightButton(Config.ReaperPlay, on);
                break;
            case "/record":
                Recording = on;
                _app.Labels.LightButton(Config.ReaperRecord, on);
                break;
            default:
                return;
        }
        Changed?.Invoke();
    }

    public void SetEnabled(bool on)
    {
        Config.ReaperEnabled = on;
        _app.Save();
        if (on) Restart();
        else _client.Stop();
    }

    public void Restart()
    {
        if (!Config.ReaperEnabled) return;
        if (Config.ReaperSendPort is < 1 or > 65535 || Config.ReaperListenPort is < 1 or > 65535)
        {
            _app.Report(L("REAPER: неверный порт", "REAPER: invalid port"), Tone.Error);
            return;
        }
        _client.Start(Config.ReaperIp.Trim(), Config.ReaperSendPort, Config.ReaperListenPort);
    }

    public void Command(ReaperCommand cmd)
    {
        if (!Config.ReaperEnabled)
        {
            _app.Report(L("REAPER: связь выключена", "REAPER: link is off"), Tone.Warning);
            return;
        }
        var (address, arg) = ReaperCommands.Message(cmd);
        _client.Send(OscMessage.Encode(address, arg));
        _app.Report("REAPER: " + ReaperCommands.Title(cmd), Tone.Info);
    }

    /// <summary>Takes record arm off every track (for the soundcheck).</summary>
    public void UnarmAll()
    {
        if (!Config.ReaperEnabled) return;
        _client.Send(OscMessage.Encode("/action", ReaperCommands.UnarmAll));
        _app.File.Write("REAPER", "снять запись со всех дорожек");
    }

    public void Dispose() => _client.Dispose();
}
