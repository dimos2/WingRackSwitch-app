using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using WingRackSwitch.Config;
using WingRackSwitch.Osc;
using WingRackSwitch.ProLink;
using WingRackSwitch.Reaper;
using WingRackSwitch.Soundcheck;
using WingRackSwitch.Wing;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Core;

public enum LearnTarget
{
    None,
    Select,
    PrevPlugin,
    NextPlugin,
    Encoder,
    PrevSnapshot,
    NextSnapshot,
    StoreSnapshot,
    SaveSession,
    TapTempo,
    TempoEncoder,
    ReaperPlay,
    ReaperStop,
    ReaperRecord,
    ReaperMarker,
    ReaperPrevMarker,
    ReaperNextMarker,
    Soundcheck,
}

public enum Tone
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>A rack taken from other channels by a patch click, and the patch before it for undo.</summary>
public sealed record RackMove(string RackName, List<int> FromChannels, List<PatchEntry> Before, string? Session);

public sealed record LogEntry(DateTime Time, string Source, string Address, string Value)
{
    public string TimeText => Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
}

/// <summary>
/// Glue between WING (OSC) and SuperRack (ProLink): channel select → rack, buttons → plugin
/// navigation, encoder → Touch &amp; Turn. Works on the UI thread: network callbacks are posted to
/// it, except <see cref="Logged"/>, which fires on the network thread at fader speed.
/// </summary>
public sealed partial class AppController : IDisposable
{
    // A Custom Controls encoder in MIDI CC mode reports 0..127 and stops at the ends,
    // so it is put back in the middle; a jump larger than this is a recall, not a turn.
    internal const int EncoderCenter = 64;
    const double MaxEncoderJump = 0.25;
    // A scene load sends the encoder value stored in the scene right after "$active"; for this long
    // the encoder is not turned by it.
    const int SceneLoadMs = 500;
    /// <summary>What WING sent lately: tells a scene save from a load.</summary>
    readonly SceneTraffic _sceneTraffic = new();
    /// <summary>"$active" and what came after it, held until it is clear whether it was a save or a load.</summary>
    HeldScene? _heldScene;

    sealed record HeldScene(OscMessage Active, double At)
    {
        public List<(OscMessage Message, double At)> Rest { get; } = new();
    }

    readonly WingClient _wing = new();
    readonly object _gate = new();
    readonly string?[] _channelNames = new string?[Strips.Count + 1];
    readonly FileLog _file;
    readonly SynchronizationContext _ui;
    readonly Timer _learnTimer;
    readonly Timer _sceneLoadTimer;
    readonly Timer _sessionTimer;
    /// <summary>Used under <see cref="_gate"/>.</summary>
    readonly SessionPatch _sessionPatch;
    /// <summary>Created by <see cref="Start"/> on the UI thread: it needs a window.</summary>
    HotkeyCenter? _hotkeys;
    /// <summary>Set while a WING scene is loading: its encoder value is not a turn.</summary>
    bool _sceneLoading;
    ProLinkServer _proLink;
    double? _lastEncoderValue;
    long _lastTurnTicks;
    bool _superRackWasOnline;
    /// <summary>Used on the network thread only.</summary>
    readonly RepeatFilter _repeats = new();

    public AppController(AppConfig config, SynchronizationContext ui)
    {
        Config = config;
        _ui = ui;
        _file = new FileLog(config.LogToFile, config.LogRetentionDays);
        _newDeviceId = config.DeviceIdReplaced;
        _file.Write("утилита", $"запуск, версия {typeof(AppController).Assembly.GetName().Version}");
        _sessionPatch = new SessionPatch(config);
        _sessionTimer = new Timer(_ => WatchSession());
        ShowSync = new ShowSync(this);
        Labels = new WingLabels(this);
        TempoControl = new TempoControl(this);
        Soundcheck = new SoundcheckSwitch(this);
        Reaper = new ReaperLink(this);
        _sceneLoadTimer = new Timer(_ => Post(() =>
        {
            _sceneLoading = false;
            CenterEncoder();
            TempoControl.CenterTempoEncoder();
        }));
        _learnTimer = new Timer(_ => Post(() => CancelLearning(L($"пульт молчал {LearnTimeoutMs / 1000} с", $"no signal from the console for {LearnTimeoutMs / 1000} s"))));
        _proLink = CreateProLink();
        _wing.MessageReceived += m =>
        {
            var at = DateTime.Now;
            double arrived = SceneTraffic.Now;
            string args = m.FormatArgs();
            Logged?.Invoke(new LogEntry(at, "WING", m.Address, args));
            bool repeat = _repeats.IsRepeat(m.Address, args, Environment.TickCount64);
            string line = $"{m.Address}  {args}" + (repeat ? "  (повтор, пропущен)" : "");
            bool verbose = Config.VerboseLog;
            if (verbose) _file.Write("WING", line, at);
            Post(() =>
            {
                if (!verbose && LogsToFile(m.Address)) _file.Write("WING", line, at);
                Soundcheck.Tap(m);
                if (!repeat) OnWingMessage(m, arrived);
            });
        };
        _wing.Diagnostic += text => _file.Write("WING", text);
        _wing.StatusChanged += s =>
        {
            _file.Write("WING", "состояние: " + s);
            Post(() =>
            {
                if (!WingOnline) CancelLearning(L("связь с WING потеряна", "connection to WING lost"));
                WingStatusChanged?.Invoke(s);
            });
        };
        _wing.Connected += info => Post(() =>
        {
            WingName = info?.Name ?? "";
            WingStatusChanged?.Invoke(_wing.Status);
            ShowSync.QueryShowAndScene();
            RequestChannelNames();
            // The console may hold other Custom Controls than when it was last seen.
            Labels.ForgetConsoleControls();
            RelabelControls();
            _ = Soundcheck.RefreshAsync();
        });
    }

    internal void Post(Action action) => _ui.Post(_ => action(), null);

    /// <summary>Show → session, scene → snapshot, channel names → rack names.</summary>
    public ShowSync ShowSync { get; }

    /// <summary>Rack name on the encoder and snapshot names on the buttons, written on WING.</summary>
    public WingLabels Labels { get; }

    /// <summary>Tap tempo and the tempo encoder.</summary>
    public TempoControl TempoControl { get; }

    /// <summary>Live ⇄ Soundcheck on the console.</summary>
    public SoundcheckSwitch Soundcheck { get; }

    /// <summary>REAPER's transport from the console's buttons.</summary>
    public ReaperLink Reaper { get; }

    /// <summary>Set while a WING scene is loading: its encoder values are not turns.</summary>
    internal bool SceneLoading => _sceneLoading;

    internal WingClient Wing => _wing;
    internal ProLinkServer ProLink => _proLink;
    internal FileLog File => _file;

    /// <summary>Daily debug log; see <see cref="FileLog.Folder"/>.</summary>
    public bool LogToFile
    {
        get => Config.LogToFile;
        set
        {
            Config.LogToFile = value;
            _file.Enabled = value;
            Save();
        }
    }

    /// <summary>Every WING message and SuperRack reply goes to the file, for debugging.</summary>
    public bool VerboseLog
    {
        get => Config.VerboseLog;
        set
        {
            Config.VerboseLog = value;
            Save();
        }
    }

    /// <summary>
    /// Whether a WING message goes to the file without the verbose log: what the app acts on or may
    /// learn (controls, select, show, scene, names, a delay's tap), not faders, EQ and sends.
    /// </summary>
    bool LogsToFile(string address) =>
        Learning != LearnTarget.None
        || address == Config.SelectAddress
        || address == Config.SceneAddress
        || address == AppConfig.WingSceneAddress
        || address == AppConfig.WingShowAddress
        || IsControlAddress(address)
        || Strips.FromNameAddress(address) != null
        || Bindings.Any(b => b.Get(Config).Address == address);

    /// <summary>Custom Controls, GPIO and an effect's delay time (its TAP), the controls a button is learned from.</summary>
    internal static bool IsControlAddress(string address) =>
        address.StartsWith("/$ctl/user/", StringComparison.Ordinal)
        || address.StartsWith("/$ctl/gpio/", StringComparison.Ordinal)
        || (address.StartsWith("/fx/", StringComparison.Ordinal) && address.EndsWith("/time", StringComparison.Ordinal));

    /// <summary>"ResultCommand id 0 …": a SuperRack command succeeded.</summary>
    internal static bool IsSuccess(OscMessage m) =>
        m.Address.EndsWith("/ResultCommand", StringComparison.Ordinal) && m.Args is [_, int code, ..] && code == 0;

    public AppConfig Config { get; }
    public LearnTarget Learning { get; private set; }
    public int SelectedChannel { get; private set; }
    public int ActiveRackIndex { get; private set; } = -1;
    public bool WingRunning => _wing.IsRunning;
    public LinkState WingState => _wing.State;
    public bool WingOnline => _wing.State == LinkState.Online;
    /// <summary>The console's name from its "/?" reply; "" until it answers.</summary>
    public string WingName { get; private set; } = "";
    /// <summary>Top bar and tray: the console's name while connected, otherwise the state. Firmware stays in the log.</summary>
    public string WingTitle => WingOnline && WingName.Length > 0 ? WingName : _wing.Status;
    /// <summary>Top bar and tray: SoundGrid or Performer while connected, otherwise the state. The version stays in the log.</summary>
    public string SuperRackTitle => SuperRackOnline ? WingRackSwitch.Bridge.BridgeModel.SuperRackEdition() ?? L("подключён", "connected") : ProLinkStatus;
    public bool SuperRackOnline => _proLink.IsConnected;
    public string ProLinkStatus => _proLink.Status;
    public LinkState ProLinkState => _proLink.State;
    public SuperRackStatus SuperRackSystem => _proLink.SystemStatus;

    /// <summary>Live list while SuperRack is connected, otherwise the last one seen.</summary>
    public IReadOnlyList<RackInfo> Racks => _proLink.IsConnected ? _proLink.Racks : Config.KnownRacks;

    public event Action<string>? WingStatusChanged;
    public event Action<string>? ProLinkStatusChanged;
    public event Action<SuperRackStatus>? SuperRackStatusChanged;
    public event Action? RacksChanged;
    public event Action? ChannelNamesChanged;
    public event Action? ChannelSelected;

    /// <summary>The WING show or scene changed; see <see cref="ShowSync.SceneSummary"/>.</summary>
    public event Action? SceneChanged;

    /// <summary>
    /// Show sync state changed: <see cref="ShowSync.LoadedSession"/>, <see cref="ShowSync.SessionSyncPending"/>,
    /// <see cref="TempoControl.Tempo"/> or <see cref="AssignedVendor"/>.
    /// </summary>
    public event Action? SyncChanged;

    internal void RaiseSceneChanged() => SceneChanged?.Invoke();
    internal void RaiseSyncChanged() => SyncChanged?.Invoke();

    /// <summary>
    /// Vendor SuperRack on this computer stored with this utility's Assign (1 = DiGiCo, from the
    /// snapshot lock of earlier versions); null when unknown.
    /// </summary>
    public int? AssignedVendor { get; private set; }

    /// <summary>The ProLink device id was replaced at launch, so SuperRack has not seen it yet.</summary>
    bool _newDeviceId;

    /// <summary>
    /// SuperRack needs a new Assign: the device id is new, or SuperRack still holds this utility as a
    /// DiGiCo console (and locks snapshots in its window).
    /// </summary>
    public bool NeedsAssign => _newDeviceId || (_proLink.IsConnected && AssignedVendor == ProLinkServer.DigicoVendor);

    public event Action<LearnTarget>? LearningChanged;

    /// <summary>Result of the last action, for the status line.</summary>
    public event Action<string, Tone>? Notice;

    public event Action<string, Tone>? Toast;

    /// <summary>A toast for a reversible action: text, tone and what "Вернуть" does.</summary>
    public event Action<string, Tone, Action>? UndoToast;
    public event Action<LogEntry>? Logged;

    public void Start()
    {
        _hotkeys = new HotkeyCenter();
        _hotkeys.Pressed += HotkeyPressed;
        RegisterHotkeys();
        DedupePatch();
        _proLink.Start();
        _sessionTimer.Change(1000, Timeout.Infinite);
        if (Config.AutoConnect && IPAddress.TryParse(Config.WingIp, out _))
            ConnectWing();
        if (Config.ReaperEnabled) Reaper.Restart();
    }

    // ---------------------------------------------------------------- connections

    ProLinkServer CreateProLink()
    {
        var p = new ProLinkServer(Config.ProLinkName, Config.ProLinkDeviceId);
        // Callbacks of a server replaced by RestartProLink may still be on their way.
        void FromCurrent(Action action) => Post(() =>
        {
            if (ReferenceEquals(p, _proLink)) action();
        });
        p.StatusChanged += s =>
        {
            _file.Write("SuperRack", "состояние: " + s);
            FromCurrent(() =>
            {
                bool online = p.IsConnected;
                if (online && !_superRackWasOnline) SuperRackConnected();
                _superRackWasOnline = online;
                Labels.LabelSnapshotButtons();
                ProLinkStatusChanged?.Invoke(s);
            });
        };
        p.RacksChanged += racks => FromCurrent(() => OnRacksChanged(racks));
        p.CommandFailed += f =>
        {
            // Claiming Touch & Turn fails while a previous session still holds it; turning works anyway.
            // LoadSession of the session already open (8), or of a missing one when an empty session was wanted (39).
            if (f.Command == "OwnTouchAndTurnControl" || (f.Command == "LoadSession" && f.Code is 8 or 39))
                _file.Write("SuperRack", "отказ: " + f.Message);
            else
                FromCurrent(() => Report(L("SuperRack отклонил команду: ", "SuperRack rejected a command: ") + f.Message, Tone.Error));
        };
        SuperRackStatus last = SuperRackStatus.Unknown;
        p.SystemStatusChanged += s => FromCurrent(() =>
        {
            // Only changes are logged; the first answer after connecting is just the current state.
            if (s.SessionDirty is bool dirty && last.SessionDirty is bool wasDirty && dirty != wasDirty)
                _file.Write("SuperRack", dirty ? "сессия изменена, не сохранена" : "сессия сохранена");
            var previous = last;
            last = s;
            SystemStatusChanged(previous, s);
            Labels.LabelSnapshotButtons();
            SuperRackStatusChanged?.Invoke(s);
        });
        p.Traffic += (m, outgoing) =>
        {
            if (m.Address.EndsWith("NotifyProgress", StringComparison.Ordinal)) return;
            var at = DateTime.Now;
            string source = outgoing ? "→ SuperRack" : "← SuperRack";
            string args = m.FormatArgs();
            Logged?.Invoke(new LogEntry(at, source, m.Address, args));
            // A command is logged when sent; its "succeeded" adds nothing but size.
            if (Config.VerboseLog || outgoing || !IsSuccess(m)) _file.Write(source, $"{m.Address}  {args}", at);
        };
        return p;
    }

    /// <summary>Applies a new ProLink device name; SuperRack sees the same device id.</summary>
    public void RestartProLink()
    {
        _proLink.Dispose();
        _proLink = CreateProLink();
        _superRackWasOnline = false;
        _proLink.Start();
        RacksChanged?.Invoke();
    }

    public bool ConnectWing()
    {
        if (!IPAddress.TryParse(Config.WingIp.Trim(), out var ip))
        {
            Announce(L("Укажите IP-адрес WING, например 192.168.1.62", "Enter the WING IP address, e.g. 192.168.1.62"), Tone.Error);
            return false;
        }
        _lastEncoderValue = null;
        TempoControl.Reset();
        Labels.Reset();
        _wing.Start(ip, Config.WingPort, Config.RenewIntervalMs);
        _connectedWing = WingTarget;
        return true;
    }

    public void DisconnectWing()
    {
        _wing.Stop();
        _connectedWing = null;
    }

    /// <summary>"ip:port" the running WING link was started with.</summary>
    string? _connectedWing;

    string WingTarget => $"{Config.WingIp.Trim()}:{Config.WingPort}";

    /// <summary>While the link runs, a changed address or port starts it again on the new one; returns whether it did.</summary>
    public bool ReconnectWingIfMoved()
    {
        if (!WingRunning || !IPAddress.TryParse(Config.WingIp.Trim(), out _) || WingTarget == _connectedWing) return false;
        _file.Write("WING", $"адрес изменён: {_connectedWing ?? "—"} → {WingTarget}");
        return ConnectWing();
    }

    public Task<List<WingInfo>> DiscoverWingAsync() => WingClient.DiscoverAsync(TimeSpan.FromSeconds(1.5));

    void RequestChannelNames()
    {
        foreach (int strip in Strips.Rows(Config.ChannelCount))
            _wing.Send(OscMessage.EncodeBare(Strips.NameAddress(strip)));
    }

    /// <summary>Strip rows of the patch grid: the input channels in use, then aux, buses, mains and matrices.</summary>
    public IReadOnlyList<int> PatchRows => Strips.Rows(Config.ChannelCount);

    public string? ChannelName(int ch) => ch >= 1 && ch <= Strips.Count ? _channelNames[ch] : null;

    /// <summary>"BUS 2" or "BUS 2 «Drums»".</summary>
    public string StripLabel(int ch) => ChannelName(ch) is { Length: > 0 } n ? $"{Strips.Label(ch)} {Quoted(n)}" : Strips.Label(ch);

    // ---------------------------------------------------------------- WING input

    /// <param name="at">When it arrived (<see cref="SceneTraffic.Now"/>), on the network thread: the UI thread may lag.</param>
    void OnWingMessage(OscMessage message, double at)
    {
        if (message.Address == AppConfig.WingSceneAddress)
        {
            SettleScene(final: true);
            _heldScene = new HeldScene(message, at);
            _ = SettleSceneLaterAsync(_heldScene);
            SettleScene(final: false);
            return;
        }
        _sceneTraffic.Add(message, at);
        if (_heldScene is not { } held)
        {
            HandleWingMessage(message, at);
            return;
        }
        // Kept in order: a loaded scene must be known before its encoder values are looked at.
        held.Rest.Add((message, at));
        SettleScene(final: false);
    }

    async Task SettleSceneLaterAsync(HeldScene held)
    {
        await Task.Delay(TimeSpan.FromSeconds(SceneTraffic.After)).ConfigureAwait(false);
        // Posted behind the messages that have arrived by now.
        Post(() =>
        {
            if (ReferenceEquals(_heldScene, held)) SettleScene(final: true);
        });
    }

    /// <summary>Passes the held "$active" on, and what came after it, once it is known what it was.</summary>
    void SettleScene(bool final)
    {
        if (_heldScene is not { } held || _sceneTraffic.Decide(held.At, final) is not { } verdict) return;
        _heldScene = null;
        HandleWingMessage(held.Active, held.At, verdict);
        foreach (var (message, at) in held.Rest) HandleWingMessage(message, at);
    }

    /// <param name="scene">What "$active" was; of no meaning for other messages.</param>
    void HandleWingMessage(OscMessage message, double at, SceneTraffic.Verdict scene = SceneTraffic.Verdict.Loaded)
    {
        if (Labels.OnElementSetup(message)) return;
        if (Labels.LitButtonMessage(message, at) is not { } msg) return;
        if (Labels.OnButtonLabel(msg.Address, msg.PrimaryValue ?? "")) return;
        if (msg.Address == EncoderNameAddress(Config.Encoder.Address))
        {
            Labels.OnEncoderLabel(msg.Address, msg.PrimaryValue ?? "");
            return;
        }
        if (msg.Address == EncoderNameAddress(Config.TempoEncoder.Address))
        {
            TempoControl.OnLabel(msg.PrimaryValue ?? "");
            return;
        }
        if (Strips.FromNameAddress(msg.Address) is int strip)
        {
            _channelNames[strip] = msg.PrimaryValue;
            ChannelNamesChanged?.Invoke();
            ShowSync.ScheduleRackNames();
            return;
        }
        if (msg.Address == AppConfig.WingShowAddress)
        {
            ShowSync.OnShowMessage(msg);
            return;
        }
        if (Soundcheck.OnValue(msg)) return;
        if (msg.Address == AppConfig.WingSceneAddress && scene != SceneTraffic.Verdict.Saved)
        {
            // The scene brings its own Custom Controls: what is learned may be gone or elsewhere.
            Labels.ForgetConsoleControls();
            RelabelControls(center: false);
            HoldEncoder();
            // A scene brings back the patch and ALT it was stored with.
            if (Config.Soundcheck != null) _ = RefreshSoundcheckAfterScene();
        }

        // Learning takes only the message it learns; everything else keeps working meanwhile.
        if (Learning != LearnTarget.None && Learn(msg)) return;

        // The same place in this scene holds someone else's button or encoder.
        if (msg.Address.EndsWith("/val", StringComparison.Ordinal) && Labels.IsForeign(msg.Address))
        {
            _file.Write("контрол", $"{msg.Address}: чужой, нажатие пропущено");
            return;
        }

        if (Config.SelectAddress.Length > 0 && msg.Address == Config.SelectAddress)
            OnSelectMessage(msg);
        else if (Matches(Config.PrevPlugin, msg))
            NavigatePlugin(next: false);
        else if (Matches(Config.NextPlugin, msg))
            NavigatePlugin(next: true);
        else if (Config.Encoder.Address.Length > 0 && msg.Address == Config.Encoder.Address)
            OnEncoderMessage(msg);
        else if (Config.TempoEncoder.Address.Length > 0 && msg.Address == Config.TempoEncoder.Address)
            TempoControl.OnTempoEncoderMessage(msg);
        else if (Matches(Config.PrevSnapshot, msg))
            StepSnapshot(-1);
        else if (Matches(Config.NextSnapshot, msg))
            StepSnapshot(1);
        else if (Matches(Config.StoreSnapshot, msg))
            StoreSnapshot();
        else if (Matches(Config.SaveSession, msg))
            ShowSync.SaveSession();
        else if (Matches(Config.TapTempo, msg))
            TempoControl.OnTapMessage(msg);
        else if (Config.SceneAddress.Length > 0 && msg.Address == Config.SceneAddress)
            ShowSync.OnSceneMessage(msg, scene);
        else if (ReaperLink.Bindings.FirstOrDefault(b => Matches(b.Get(Config), msg)) is { Get: not null } reaper)
            Reaper.Command(reaper.Command);
        else if (Matches(Config.SoundcheckButton, msg))
            Soundcheck.Toggle();
    }

    async Task RefreshSoundcheckAfterScene()
    {
        await Task.Delay(700);
        await Soundcheck.RefreshAsync();
    }

    void OnSelectMessage(OscMessage msg)
    {
        if (!TryGetNumber(msg, out int n)) return;
        int ch = n - Config.SelectBaseValue + 1;
        if (!Strips.InPatch(ch, Config.ChannelCount))
        {
            SelectedChannel = 0;
            ChannelSelected?.Invoke();
            Report(L($"На пульте выбрана полоса {n}, её нет в патче", $"Strip {n} selected on the console is not in the patch"), Tone.Info);
            return;
        }
        SelectChannel(ch);
    }

    void OnEncoderMessage(OscMessage msg)
    {
        if (TryGetPosition(msg) is not double v) return;
        if (_sceneLoading)
        {
            _lastEncoderValue = v;
            return;
        }
        double? last = _lastEncoderValue;
        _lastEncoderValue = v;
        bool custom = IsCustomEncoder(Config.Encoder.Address);
        if (custom && OffCenter(v, last)) CenterEncoder();
        Turn(EncoderSteps(v, last, custom, Config.EncoderScale));
    }

    /// <summary>
    /// A WING control reports an absolute position; its change since <paramref name="last"/> as relative steps.
    /// A Custom Controls encoder jumping further than a turn could is a recall: no steps.
    /// </summary>
    internal static int EncoderSteps(double v, double? last, bool custom, double scale)
    {
        if (last is not double prev) return 0;
        double d = v - prev;
        if (custom && Math.Abs(d) > MaxEncoderJump) return 0;
        int steps = (int)Math.Round(d * scale);
        return steps == 0 && d != 0 ? Math.Sign(d) : steps;
    }

    /// <summary>A Custom Controls encoder near an end, or not seen yet, goes back to the middle.</summary>
    internal static bool OffCenter(double v, double? last) => v < 0.25 || v > 0.75 || last == null;

    /// <summary>Steps per click for a turn <paramref name="dt"/> ms after the previous one.</summary>
    internal static int Acceleration(long dt) => dt < 30 ? 4 : dt < 80 ? 2 : 1;

    internal static bool IsCustomEncoder(string address) =>
        address.StartsWith("/$ctl/user/", StringComparison.Ordinal) && address.EndsWith("/enc/val", StringComparison.Ordinal);

    /// <summary>
    /// A scene load also restores the encoder value stored in the scene, which is not a turn;
    /// once the scene is in, the encoder goes back to the middle.
    /// </summary>
    void HoldEncoder()
    {
        _sceneLoading = true;
        _sceneLoadTimer.Change(SceneLoadMs, Timeout.Infinite);
    }

    /// <summary>
    /// Everything the utility shows on WING's Custom Controls, again: labels, lights, the encoders
    /// in the middle. Each goes out once WING has said its element is the learned one.
    /// </summary>
    internal void RelabelControls() => RelabelControls(center: true);

    internal void RelabelControls(bool center)
    {
        if (center && !_sceneLoading)
        {
            CenterEncoder();
            TempoControl.CenterTempoEncoder();
        }
        // Every learned place, not only the labelled ones: a press of someone else's button is skipped.
        foreach (string address in LearnedAddresses(Config)) Labels.Owned(address);
        TempoControl.LabelTempoEncoder();
        if (Config.EncoderRackLabel) Labels.LabelEncoder(); else Labels.RestoreEncoderLabel();
        Labels.LabelSnapshotButtons();
        Labels.RelightButtons();
    }

    /// <summary>Sets a Custom Controls encoder to the middle so it can turn both ways; WING does not echo the change.</summary>
    void CenterEncoder()
    {
        if (Center(Config.Encoder.Address)) _lastEncoderValue = EncoderCenter / 127.0;
    }

    internal bool Center(string address)
    {
        if (!IsCustomEncoder(address) || !_wing.IsRunning || Labels.Owned(address) != true) return false;
        _wing.Send(OscMessage.Encode(address, EncoderCenter));
        return true;
    }

    /// <summary>"/$ctl/user/3/1/enc/name" for a Custom Controls encoder; null for any other address.</summary>
    internal static string? EncoderNameAddress(string address) => IsCustomEncoder(address) ? address[..^"val".Length] + "name" : null;

    // ---------------------------------------------------------------- computer hotkeys

    /// <summary>Hotkey id for RegisterHotKey: 1-based position of the action.</summary>
    static int HotkeyId(HotkeyAction action) => (int)action + 1;

    /// <summary>Registers the hotkeys from the settings and returns those Windows refused; <paramref name="reportRefused"/> says so.</summary>
    List<HotkeyAction> RegisterHotkeys(bool reportRefused = true)
    {
        if (_hotkeys == null) return new List<HotkeyAction>();
        var keys = Enum.GetValues<HotkeyAction>()
            .Where(a => Config.Hotkeys.ContainsKey(a.ToString()))
            .Select(a => (HotkeyId(a), Config.Hotkeys[a.ToString()]));
        var refused = _hotkeys.Register(keys).Select(id => (HotkeyAction)(id - 1)).ToList();
        if (reportRefused)
            foreach (var a in refused)
                Report(L($"Сочетание {Config.Hotkeys[a.ToString()].Text} занято другой программой: «{Hotkey.Title(a)}» не работает",
                         $"{Config.Hotkeys[a.ToString()].Text} is taken by another program: “{Hotkey.Title(a)}” does not work"), Tone.Warning);
        return refused;
    }

    /// <summary>Assigns <paramref name="key"/> to <paramref name="action"/> (null clears it); another action that had the same keys loses them.</summary>
    public void SetHotkey(HotkeyAction action, Hotkey? key)
    {
        if (key != null)
            foreach (var name in Config.Hotkeys.Where(kv => kv.Value.SameKeys(key)).Select(kv => kv.Key).ToList())
                Config.Hotkeys.Remove(name);
        if (key != null) Config.Hotkeys[action.ToString()] = key;
        else Config.Hotkeys.Remove(action.ToString());
        Save();
        _file.Write("клавиши", $"{Hotkey.Title(action)}: {key?.Text ?? "не назначено"}");
        var refused = RegisterHotkeys(reportRefused: false);
        if (key != null && refused.Contains(action))
        {
            Config.Hotkeys.Remove(action.ToString());
            Save();
            RegisterHotkeys();
            Report(L($"Сочетание {key.Text} занято другой программой", $"{key.Text} is taken by another program"), Tone.Warning);
        }
        else if (key != null)
            Report($"{Hotkey.Title(action)}: {key.Text}", Tone.Success);
    }

    /// <summary>While a combination is being recorded the hotkeys are off, so pressing one records it instead.</summary>
    public void SuspendHotkeys() => _hotkeys?.UnregisterAll();
    public void ResumeHotkeys() => RegisterHotkeys();

    void HotkeyPressed(int id)
    {
        var action = (HotkeyAction)(id - 1);
        if (!Enum.IsDefined(action)) return;
        _file.Write("клавиши", $"{(Config.Hotkeys.TryGetValue(action.ToString(), out var k) ? k.Text : "?")}: {Hotkey.Title(action)}");
        switch (action)
        {
            case HotkeyAction.PrevSnapshot: StepSnapshot(-1); break;
            case HotkeyAction.NextSnapshot: StepSnapshot(1); break;
            case HotkeyAction.StoreSnapshot: StoreSnapshot(); break;
            case HotkeyAction.SaveSession: ShowSync.SaveSession(); break;
        }
    }

    static bool Matches(ControlBinding b, OscMessage msg)
    {
        if (b.Address.Length == 0 || msg.Address != b.Address) return false;
        if (b.Value.Length > 0)
            return msg.Args.Any(a => string.Equals(OscMessage.FormatValue(a), b.Value, StringComparison.OrdinalIgnoreCase));
        return IsPressed(msg);
    }

    /// <summary>A button sends a value on press and on release; act only on the press.</summary>
    internal static bool IsPressed(OscMessage msg) => msg.Args.Count == 0 || msg.Args.Any(a => a switch
    {
        int i => i != 0,
        float f => f != 0,
        bool b => b,
        string s => s.Length > 0 && s != "0"
                    && !s.Equals("OFF", StringComparison.OrdinalIgnoreCase)
                    && !s.Equals("false", StringComparison.OrdinalIgnoreCase),
        _ => false,
    });

    static bool TryGetNumber(OscMessage msg, out int n)
    {
        foreach (var a in msg.Args)
        {
            if (a is int i)
            {
                n = i;
                return true;
            }
        }
        foreach (var a in msg.Args)
        {
            if (a is string s && FirstNumber().Match(s) is { Success: true } m)
            {
                n = int.Parse(m.Value, CultureInfo.InvariantCulture);
                return true;
            }
        }
        foreach (var a in msg.Args)
        {
            if (a is float f)
            {
                n = (int)Math.Round(f);
                return true;
            }
        }
        n = 0;
        return false;
    }

    internal static double? TryGetPosition(OscMessage msg)
    {
        // ",sff"/",sfi" replies carry the 0..1 position as the first float.
        foreach (var a in msg.Args)
            if (a is float f) return f;
        foreach (var a in msg.Args)
            if (a is int i) return i;
        return null;
    }

    [GeneratedRegex(@"-?\d+")]
    private static partial Regex FirstNumber();

    // ---------------------------------------------------------------- learning

    /// <summary>Learning gives up when the console stays silent this long.</summary>
    const int LearnTimeoutMs = 15000;

    /// <summary>What is being learned, for the banner and the result.</summary>
    public static string LearnTitle(LearnTarget target) => target switch
    {
        LearnTarget.Select => L("Select на пульте", "Select on the console"),
        LearnTarget.PrevPlugin => L("кнопка «Предыдущий плагин»", "“Previous plugin” button"),
        LearnTarget.NextPlugin => L("кнопка «Следующий плагин»", "“Next plugin” button"),
        LearnTarget.Encoder => L("энкодер", "encoder"),
        LearnTarget.PrevSnapshot => L("кнопка «Предыдущий снапшот»", "“Previous snapshot” button"),
        LearnTarget.NextSnapshot => L("кнопка «Следующий снапшот»", "“Next snapshot” button"),
        LearnTarget.StoreSnapshot => L("кнопка «Сохранить снапшот»", "“Store snapshot” button"),
        LearnTarget.SaveSession => L("кнопка «Сохранить сессию»", "“Save session” button"),
        LearnTarget.TapTempo => L("кнопка «Тап темпа»", "“Tap tempo” button"),
        LearnTarget.TempoEncoder => L("энкодер темпа", "tempo encoder"),
        LearnTarget.ReaperPlay => L("кнопка «REAPER Play»", "“REAPER Play” button"),
        LearnTarget.ReaperStop => L("кнопка «REAPER Stop»", "“REAPER Stop” button"),
        LearnTarget.ReaperRecord => L("кнопка «REAPER Record»", "“REAPER Record” button"),
        LearnTarget.ReaperMarker => L("кнопка «REAPER маркер»", "“REAPER marker” button"),
        LearnTarget.ReaperPrevMarker => L("кнопка «REAPER предыдущий маркер»", "“REAPER previous marker” button"),
        LearnTarget.ReaperNextMarker => L("кнопка «REAPER следующий маркер»", "“REAPER next marker” button"),
        LearnTarget.Soundcheck => L("кнопка «Живой звук ⇄ Soundcheck»", "“Live ⇄ Soundcheck” button"),
        _ => "",
    };

    /// <summary>What to do on the console while learning.</summary>
    public static string LearnPrompt(LearnTarget target) => target switch
    {
        LearnTarget.Select => L("Нажмите Select на CH 1 пульта…", "Press Select on CH 1 of the console…"),
        LearnTarget.PrevPlugin => L("Нажмите кнопку «предыдущий плагин» на пульте…", "Press the “previous plugin” button on the console…"),
        LearnTarget.NextPlugin => L("Нажмите кнопку «следующий плагин» на пульте…", "Press the “next plugin” button on the console…"),
        LearnTarget.Encoder => L("Поверните энкодер на пульте…", "Turn the encoder on the console…"),
        LearnTarget.PrevSnapshot => L("Нажмите кнопку «предыдущий снапшот» на пульте…", "Press the “previous snapshot” button on the console…"),
        LearnTarget.NextSnapshot => L("Нажмите кнопку «следующий снапшот» на пульте…", "Press the “next snapshot” button on the console…"),
        LearnTarget.StoreSnapshot => L("Нажмите кнопку «сохранить снапшот» на пульте…", "Press the “store snapshot” button on the console…"),
        LearnTarget.SaveSession => L("Нажмите кнопку «сохранить сессию» на пульте…", "Press the “save session” button on the console…"),
        LearnTarget.TapTempo => L("Нажмите кнопку «тап темпа» на пульте…", "Press the “tap tempo” button on the console…"),
        LearnTarget.TempoEncoder => L("Поверните энкодер темпа на пульте…", "Turn the tempo encoder on the console…"),
        LearnTarget.Soundcheck => L("Нажмите кнопку «Живой звук ⇄ Soundcheck» на пульте…", "Press the “Live ⇄ Soundcheck” button on the console…"),
        _ => L($"Нажмите на пульте: {LearnTitle(target)}…", $"Press on the console: {LearnTitle(target)}…"),
    };

    public void SetLearning(LearnTarget target)
    {
        Learning = target;
        _learnTimer.Change(target == LearnTarget.None ? Timeout.Infinite : LearnTimeoutMs, Timeout.Infinite);
        LearningChanged?.Invoke(target);
        if (target != LearnTarget.None) Report(LearnPrompt(target), Tone.Info);
    }

    /// <summary>Stops learning without a result; <paramref name="reason"/> says why when it was not the user.</summary>
    public void CancelLearning(string? reason = null)
    {
        if (Learning == LearnTarget.None) return;
        SetLearning(LearnTarget.None);
        Report(reason != null ? L("Обучение отменено: ", "Learning cancelled: ") + reason : L("Обучение отменено", "Learning cancelled"), Tone.Info);
    }

    /// <summary>Learns <paramref name="msg"/> for the current target; false when it is not a control to learn, so it is handled as usual.</summary>
    bool Learn(OscMessage msg)
    {
        // While learning a button, ignore the channel-select and scene streams so a stray Select
        // or scene change is not taken.
        if (Learning != LearnTarget.Select && msg.Address == Config.SelectAddress) return false;
        if (msg.Address == Config.SceneAddress || msg.Address == AppConfig.WingShowAddress) return false;
        // WING also reports setup edits as text (".../bu/mode \"MIDINT\""); a control carries a number.
        if (!msg.Args.Any(a => a is int or float or long or double)) return false;
        // A button is learned on its press, not on the release that may arrive first.
        if (Learning is not (LearnTarget.Select or LearnTarget.Encoder or LearnTarget.TempoEncoder) && !IsPressed(msg)) return false;

        var target = Learning;
        if (target == LearnTarget.Select)
        {
            if (!TryGetNumber(msg, out int n)) return false; // wait for a message that carries a number
            Config.SelectAddress = msg.Address;
            Config.SelectBaseValue = n;
            Save();
            FinishLearning(target, msg.Address);
            SelectChannel(1);
            return true;
        }
        if (Bindings.FirstOrDefault(b => b.Target == target) is not { Get: not null } binding) return false;
        // The encoder is learned only from an encoder, so a fader or knob moved meanwhile is not taken.
        if (target is LearnTarget.Encoder or LearnTarget.TempoEncoder && !msg.Address.EndsWith("/enc/val", StringComparison.Ordinal)) return false;

        // A control does one thing: learning it here takes it from whatever it did before.
        var taken = Bindings.Where(b => b.Target != target && b.Get(Config).Address == msg.Address).ToList();
        var before = new[] { binding }.Concat(taken).Select(b => (b.Set, Value: b.Get(Config))).ToList();
        binding.Set(Config, new ControlBinding { Address = msg.Address });
        foreach (var b in taken) b.Set(Config, new ControlBinding());
        Save();
        Labels.Relearned(msg.Address);
        Labels.Owned(msg.Address);
        // A button that no longer does what it was lit for goes dark.
        foreach (var (_, old) in before)
            if (old.Address != msg.Address) Labels.ForgetButtonLight(old);
        Labels.LabelSnapshotButtons();
        if (target == LearnTarget.Encoder)
        {
            _lastEncoderValue = TryGetPosition(msg);
            CenterEncoder();
            Labels.RelabelEncoder();
        }
        if (target == LearnTarget.TempoEncoder)
        {
            // The rack-name label of an encoder taken here is not given back over the tempo.
            if (Config.EncoderLabelBackup?.Address == EncoderNameAddress(msg.Address))
            {
                Config.EncoderLabelBackup = null;
                Save();
            }
            TempoControl.EncoderLearned(TryGetPosition(msg));
        }
        if (taken.Count == 0)
        {
            FinishLearning(target, msg.Address);
            return true;
        }
        FinishLearning(target, msg.Address, taken.Select(b => b.Target).ToList(), () =>
        {
            foreach (var (set, value) in before) set(Config, value);
            Save();
            Labels.LabelSnapshotButtons();
            Report(L("Назначения возвращены", "Assignments restored"), Tone.Success);
        });
        return true;
    }

    /// <summary>Controls learned as a <see cref="ControlBinding"/>, one per target.</summary>
    static readonly (LearnTarget Target, Func<AppConfig, ControlBinding> Get, Action<AppConfig, ControlBinding> Set)[] Bindings =
    {
        (LearnTarget.PrevPlugin, c => c.PrevPlugin, (c, b) => c.PrevPlugin = b),
        (LearnTarget.NextPlugin, c => c.NextPlugin, (c, b) => c.NextPlugin = b),
        (LearnTarget.Encoder, c => c.Encoder, (c, b) => c.Encoder = b),
        (LearnTarget.PrevSnapshot, c => c.PrevSnapshot, (c, b) => c.PrevSnapshot = b),
        (LearnTarget.NextSnapshot, c => c.NextSnapshot, (c, b) => c.NextSnapshot = b),
        (LearnTarget.StoreSnapshot, c => c.StoreSnapshot, (c, b) => c.StoreSnapshot = b),
        (LearnTarget.SaveSession, c => c.SaveSession, (c, b) => c.SaveSession = b),
        (LearnTarget.TapTempo, c => c.TapTempo, (c, b) => c.TapTempo = b),
        (LearnTarget.TempoEncoder, c => c.TempoEncoder, (c, b) => c.TempoEncoder = b),
        (LearnTarget.ReaperPlay, c => c.ReaperPlay, (c, b) => c.ReaperPlay = b),
        (LearnTarget.ReaperStop, c => c.ReaperStop, (c, b) => c.ReaperStop = b),
        (LearnTarget.ReaperRecord, c => c.ReaperRecord, (c, b) => c.ReaperRecord = b),
        (LearnTarget.ReaperMarker, c => c.ReaperMarker, (c, b) => c.ReaperMarker = b),
        (LearnTarget.ReaperPrevMarker, c => c.ReaperPrevMarker, (c, b) => c.ReaperPrevMarker = b),
        (LearnTarget.ReaperNextMarker, c => c.ReaperNextMarker, (c, b) => c.ReaperNextMarker = b),
        (LearnTarget.Soundcheck, c => c.SoundcheckButton, (c, b) => c.SoundcheckButton = b),
    };

    /// <summary>Addresses of everything learned, whether the utility labels it or not.</summary>
    internal static IEnumerable<string> LearnedAddresses(AppConfig config) =>
        Bindings.Select(b => b.Get(config).Address).Where(a => a.Length > 0);

    /// <summary>Clears a learned button; one the utility lit goes dark first.</summary>
    public void ResetBinding(ControlBinding binding)
    {
        Labels.ForgetButtonLight(binding);
        binding.Address = "";
        binding.Value = "";
        Save();
        Labels.LabelSnapshotButtons();
    }

    /// <summary>Where a learned control sits on WING, from its address; null for an address not known to be a control.</summary>
    internal static string? ControlPlace(string address)
    {
        var p = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // "/$ctl/user/1/3/bu/val": Custom Controls layer 1, control 3, upper button.
        if (p is ["$ctl", "user", var layer, var n, var kind, "val"])
        {
            string? what = kind switch
            {
                "bu" => L("верхняя кнопка", "upper button"),
                "bd" => L("нижняя кнопка", "lower button"),
                "enc" => L("энкодер", "encoder"),
                _ => null,
            };
            return what != null ? L($"Custom Controls, слой {layer}, {what} {n}", $"Custom Controls, layer {layer}, {what} {n}") : null;
        }
        return p is ["$ctl", "gpio", var gpio, "gpstate"] ? $"GPIO {gpio}" : null;
    }

    void FinishLearning(LearnTarget target, string address, List<LearnTarget>? takenFrom = null, Action? undo = null)
    {
        SetLearning(LearnTarget.None);
        string text = L("Запомнил: ", "Learned: ") + LearnTitle(target);
        if (ControlPlace(address) is { } place) text += " — " + place;
        if (takenFrom is { Count: > 0 })
        {
            text += L(". Снято назначение: ", ". Unassigned: ") + string.Join(", ", takenFrom.Select(LearnTitle));
            _file.Write("событие", $"[{Tone.Info}] {text}");
            if (undo != null) UndoToast?.Invoke(text, Tone.Info, undo);
            return;
        }
        Announce(text, Tone.Success);
    }

    // ---------------------------------------------------------------- actions

    public void SelectChannel(int ch)
    {
        SelectedChannel = ch;
        var (text, tone) = OpenRackFor(ch);
        ChannelSelected?.Invoke();
        Report(text, tone);
    }

    (string, Tone) OpenRackFor(int ch)
    {
        string label = StripLabel(ch);
        PatchEntry? entry;
        lock (_gate) entry = Config.Patch.FirstOrDefault(p => p.Channel == ch);
        if (entry == null)
            return (L($"{label}: Rack не назначен", $"{label}: no rack assigned"), Tone.Info);
        if (!_proLink.IsConnected)
            return (L($"{label}: SuperRack не подключён", $"{label}: SuperRack not connected"), Tone.Warning);
        var rack = Resolve(entry, _proLink.Racks);
        if (rack == null)
            return (L($"{label}: Rack «{entry.RackName}» не найден в SuperRack", $"{label}: rack “{entry.RackName}” not found in SuperRack"), Tone.Warning);
        if (!rack.HasInput)
            return (L($"{label}: у Rack «{rack.Name}» нет входа", $"{label}: rack “{rack.Name}” has no input"), Tone.Warning);

        _proLink.OpenRack(rack.FirstInput);
        ActiveRackIndex = rack.Index;
        Labels.LabelEncoder();
        return ($"{label} → {rack.Name}", Tone.Success);
    }

    public void NavigatePlugin(bool next)
    {
        if (!_proLink.NavigatePlugin(next))
            Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
        else
            Report(next ? L("Следующий плагин", "Next plugin") : L("Предыдущий плагин", "Previous plugin"), Tone.Info);
    }

    /// <summary>
    /// Index of the snapshot "previous" (-1) or "next" (1) goes to; null when it would stay. With
    /// nothing recalled yet, "next" starts at the first snapshot and "previous" at the last.
    /// </summary>
    internal static int? SnapshotTarget(int count, int? current, int step)
    {
        if (count == 0) return null;
        int from = current ?? -1;
        int target = from < 0 ? (step > 0 ? 0 : count - 1) : Math.Clamp(from + step, 0, count - 1);
        return target == from ? null : target;
    }

    /// <summary>The previous or next SuperRack snapshot relative to the current one.</summary>
    public void StepSnapshot(int step)
    {
        if (!_proLink.IsConnected)
        {
            Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
            return;
        }
        var status = _proLink.SystemStatus;
        if (status.Snapshots is not { Count: > 0 } list)
        {
            Report(L("В сессии SuperRack нет снапшотов", "The SuperRack session has no snapshots"), Tone.Warning);
            return;
        }
        if (SnapshotTarget(list.Count, status.CurrentSnapshot, step) is not int target)
        {
            Report(step > 0 ? L("Это последний снапшот", "This is the last snapshot") : L("Это первый снапшот", "This is the first snapshot"), Tone.Info);
            return;
        }
        RecallSnapshot(target, step > 0 ? L("следующий", "next") : L("предыдущий", "previous"));
    }

    public void RecallSnapshot(int index, string reason)
    {
        if (!_proLink.RecallSnapshot(index))
        {
            Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
            return;
        }
        string? name = _proLink.SystemStatus.Snapshots?.FirstOrDefault(s => s.Index == index)?.Name;
        Report(L($"Снапшот {index + 1}{(name != null ? $" «{name}»" : "")} ({reason})", $"Snapshot {index + 1}{(name != null ? $" “{name}”" : "")} ({reason})"), Tone.Success);
    }

    /// <summary>"2 «Verse» из 5", or null when SuperRack has not reported its snapshots yet.</summary>
    public string? SnapshotSummary
    {
        get
        {
            var status = _proLink.SystemStatus;
            if (!_proLink.IsConnected || status.Snapshots is not { } list) return null;
            if (list.Count == 0) return L("снапшотов нет", "no snapshots");
            var current = list.FirstOrDefault(s => s.Index == status.CurrentSnapshot);
            return current == null ? L($"не выбран, всего {list.Count}", $"none selected, {list.Count} in all") : L($"{current.Index + 1} «{current.Name}» из {list.Count}", $"{current.Index + 1} “{current.Name}” of {list.Count}");
        }
    }

    /// <summary>Touch &amp; Turn: turns the control focused in SuperRack by encoder detents.</summary>
    public void Turn(int steps)
    {
        if (steps == 0) return;
        long now = Environment.TickCount64;
        long dt = now - _lastTurnTicks;
        _lastTurnTicks = now;
        int factor = Config.EncoderAcceleration ? Acceleration(dt) : 1;
        if (!_proLink.ChangeControllerValue(steps * Math.Max(1, Config.EncoderStep) * factor))
            Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
    }

    // ---------------------------------------------------------------- SuperRack state
    // Show sync is in ShowSync; here are the Assign, the I/O and server health.

    void SuperRackConnected()
    {
        var s = _proLink.SystemStatus;
        AssignedVendor = s.IsLocal ? SuperRackPrefs.AssignedVendor(Config.ProLinkDeviceId.ToByteArray()) : null;
        if (AssignedVendor is int v)
            _file.Write("SuperRack", "привязка утилиты записана в SuperRack как " + (v == ProLinkServer.DigicoVendor ? "DiGiCo (снапшоты и сессия в его окне заблокированы, нужен новый Assign)" : "WAVES"));
        _newDeviceId = false;
        ShowSync.SuperRackConnected();
        SyncChanged?.Invoke();
    }

    void SystemStatusChanged(SuperRackStatus old, SuperRackStatus s)
    {
        if (s.IoBoxOk == false && old.IoBoxOk != false)
            Announce(L("SuperRack: ошибка Waves I/O — I/O не назначен или отключён", "SuperRack: Waves I/O error — the I/O is not assigned or is offline"), Tone.Error);
        if (s.ServerOk == false && old.ServerOk != false)
            Announce(L("SuperRack: ошибка сервера SoundGrid — сервер не назначен или отключён", "SuperRack: SoundGrid server error — the server is not assigned or is offline"), Tone.Error);
        ShowSync.SystemStatusChanged(old, s);
    }

    /// <summary>Stores SuperRack's current state into its current snapshot.</summary>
    public void StoreSnapshot()
    {
        if (!_proLink.IsConnected)
        {
            Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
            return;
        }
        if (_proLink.SystemStatus.CurrentSnapshot is not (int i and >= 0))
        {
            Report(L("В SuperRack не выбран снапшот — сохранять некуда", "No snapshot selected in SuperRack — nowhere to store"), Tone.Warning);
            return;
        }
        _proLink.StoreSnapshot();
        string? name = _proLink.SystemStatus.Snapshots?.FirstOrDefault(s => s.Index == i)?.Name;
        Report(L($"Снапшот {i + 1}{(name != null ? $" «{name}»" : "")} сохранён", $"Snapshot {i + 1}{(name != null ? $" “{name}”" : "")} stored"), Tone.Success);
    }

    // ---------------------------------------------------------------- patch

    internal static RackInfo? Resolve(PatchEntry e, IReadOnlyList<RackInfo> racks)
    {
        RackInfo? byName = null;
        int sameName = 0;
        foreach (var r in racks)
        {
            if (r.Name != e.RackName) continue;
            byName = r;
            sameName++;
        }
        if (sameName == 1) return byName;
        foreach (var r in racks)
            if (r.Index == e.RackIndex) return r;
        return null;
    }

    /// <summary>Rack index patched to a channel, resolved against the current rack list.</summary>
    public int? RowState(int ch)
    {
        lock (_gate)
        {
            var e = Config.Patch.FirstOrDefault(p => p.Channel == ch);
            return e != null && Resolve(e, Racks) is { } r ? r.Index : null;
        }
    }

    public int AssignedCount
    {
        get
        {
            lock (_gate)
                return Config.Patch.Count(e => Strips.InPatch(e.Channel, Config.ChannelCount) && Resolve(e, Racks) != null);
        }
    }

    /// <summary>
    /// Left click: patch the channel to this rack, or unpatch it if it already is. A rack belongs to
    /// one channel, so it is taken from any other; the result says from which, with the patch before it.
    /// </summary>
    public RackMove? ToggleCell(int ch, RackInfo rack)
    {
        RackMove? move = null;
        lock (_gate)
        {
            _sessionPatch.BeginEdit();
            var before = CopyPatch();
            var e = Config.Patch.FirstOrDefault(p => p.Channel == ch);
            bool same = e != null && Resolve(e, Racks)?.Index == rack.Index;
            Config.Patch.RemoveAll(p => p.Channel == ch);
            if (!same)
            {
                move = TakeRack(rack, ch, before);
                Config.Patch.Add(new PatchEntry { Channel = ch, RackIndex = rack.Index, RackName = rack.Name });
            }
            _file.Write("патч", same ? $"{Strips.Label(ch)}: снят «{rack.Name}»" : $"{Strips.Label(ch)} → «{rack.Name}» (вход {rack.FirstInput})");
        }
        Save();
        ShowSync.ScheduleRackNames();
        return move;
    }

    /// <summary>Removes the rack from every channel but <paramref name="ch"/>; null when no other had it.</summary>
    RackMove? TakeRack(RackInfo rack, int ch, List<PatchEntry> before)
    {
        var from = Config.Patch.Where(p => p.Channel != ch && Resolve(p, Racks)?.Index == rack.Index).Select(p => p.Channel).ToList();
        if (from.Count == 0) return null;
        Config.Patch.RemoveAll(p => from.Contains(p.Channel));
        _file.Write("патч", $"«{rack.Name}» перенесён с {string.Join(", ", from.Select(Strips.Label))} на {Strips.Label(ch)}");
        return new RackMove(rack.Name, from, before, Config.PatchSession);
    }

    /// <summary>A copy of the patch, taken under the lock.</summary>
    internal List<PatchEntry> PatchCopy()
    {
        lock (_gate) return CopyPatch();
    }

    List<PatchEntry> CopyPatch() => SessionPatch.Copy(Config.Patch);

    /// <summary>Keeps each rack on one channel, the lowest one; older versions allowed several.</summary>
    void DedupePatch()
    {
        lock (_gate)
        {
            var seen = new HashSet<int>();
            foreach (var e in Config.Patch.OrderBy(p => p.Channel).ToList())
            {
                // An entry whose rack is only guessed by its number is not a second one.
                if (Resolve(e, Racks) is not { } r || r.Name != e.RackName || seen.Add(r.Index)) continue;
                Config.Patch.Remove(e);
                _file.Write("патч", $"{Strips.Label(e.Channel)}: снят «{e.RackName}» — Rack уже назначен каналу с меньшим номером");
            }
        }
    }

    public List<PatchEntry> ClearPatch()
    {
        List<PatchEntry> removed;
        lock (_gate)
        {
            _sessionPatch.BeginEdit();
            removed = Config.Patch.ToList();
            Config.Patch.Clear();
        }
        _file.Write("патч", $"сняты все назначения ({removed.Count})");
        Save();
        return removed;
    }

    /// <summary>Undo: gives the patch back to the session it was taken from.</summary>
    public void RestorePatch(List<PatchEntry> entries, string? session)
    {
        lock (_gate) _sessionPatch.Restore(entries, session);
        _file.Write("патч", $"назначения возвращены ({entries.Count})");
        Save();
    }

    void OnRacksChanged(IReadOnlyList<RackInfo> racks)
    {
        // Before the renames now done are forgotten: the patch must know them for its own.
        if (racks.Count > 0) FitPatch(OpenSession(), racks);
        ShowSync.RacksSeen(racks);
        _file.Write("SuperRack", racks.Count == 0
            ? "Rack нет"
            : "Rack: " + string.Join(", ", racks.Select(r => $"{r.Index}:«{r.Name}» вход {r.FirstInput}")));
        ShowSync.ScheduleRackNames();
        Labels.LabelEncoder();
        RacksChanged?.Invoke();
    }

    // ---------------------------------------------------------------- patch per SuperRack session

    /// <summary>Session whose patch is shown: its file name, "" for one not saved yet, null when not known.</summary>
    public string? PatchSessionName => Config.PatchSession is { } s && s != SessionPatch.Remote ? SessionFileName(s) : null;

    internal static string SessionFileName(string path)
    {
        string file = path[(path.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];
        return file.EndsWith(".sprk", StringComparison.OrdinalIgnoreCase) ? file[..^5] : file;
    }

    internal bool PatchUnsettled
    {
        get { lock (_gate) return _sessionPatch.Unsettled; }
    }

    /// <summary>The connected SuperRack: "SoundGrid" or "Performer". Its session folder names it.</summary>
    internal string? SuperRackEdition
    {
        get
        {
            string? dir = _proLink.SystemStatus.SessionDirectory;
            foreach (string e in new[] { "SoundGrid", "Performer" })
                if (dir?.Contains("SuperRack " + e, StringComparison.OrdinalIgnoreCase) == true) return e;
            return WingRackSwitch.Bridge.BridgeModel.SuperRackEdition();
        }
    }

    /// <summary>Path of the session SuperRack has open, "" for a new one, null when it cannot be read.</summary>
    string? OpenSession() => _proLink.SystemStatus.IsLocal ? SuperRackPrefs.LastSession(SuperRackEdition)?.Path : SessionPatch.Remote;

    /// <summary>
    /// SuperRack does not tell when another session is opened or saved under a new name, so its
    /// preferences are read every second, off the UI thread.
    /// </summary>
    void WatchSession()
    {
        var server = _proLink;
        try
        {
            string? session = server.IsConnected ? OpenSession() : null;
            Post(() =>
            {
                if (ReferenceEquals(server, _proLink) && server.IsConnected && session != null) FitPatch(session, server.Racks);
                bool settled;
                lock (_gate) settled = _sessionPatch.Settle(DateTime.UtcNow);
                if (!settled) return;
                DedupePatch();
                Save();
                ShowSync.ScheduleRackNames();
                RacksChanged?.Invoke();
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is being written or a folder is gone: asked again in a second.
        }
        finally
        {
            try
            {
                _sessionTimer.Change(1000, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    void FitPatch(string? session, IReadOnlyList<RackInfo> racks)
    {
        string? before, after;
        int count;
        lock (_gate)
        {
            before = Config.PatchSession;
            if (!_sessionPatch.Fit(session, racks, DateTime.UtcNow, ShowSync.SentRackNames)) return;
            after = Config.PatchSession;
            count = Config.Patch.Count;
        }
        Save();
        if (after != before)
            _file.Write("патч", $"сессия SuperRack: {(after == null ? "неизвестна" : after.Length == 0 ? "новая, без файла" : after)}; назначений {count}");
        RacksChanged?.Invoke();
    }

    // ---------------------------------------------------------------- misc

    /// <summary>Zips the recent logs, the settings and the state of both links to the desktop; returns the zip.</summary>
    public string CreateReport()
    {
        _file.Write("утилита", "собран отчёт");
        string info = ReportArchive.Info(new (string, string?)[]
        {
            ("Собран", ReportArchive.Now),
            ("Утилита", typeof(AppController).Assembly.GetName().Version?.ToString()),
            ("Система", System.Runtime.InteropServices.RuntimeInformation.OSDescription),
            ("WING", $"{Config.WingIp} — {_wing.Status}"),
            ("SuperRack", _proLink.Status),
            ("Шоу", ShowSync.CurrentShow),
            ("Сцена", ShowSync.CurrentScene),
            ("Сессия SuperRack", ShowSync.LoadedSession),
            ("Снапшот", SnapshotSummary),
            ("Темп", TempoControl.Tempo?.ToString(CultureInfo.InvariantCulture)),
            ("Soundcheck", Soundcheck.Active ? $"{Soundcheck.Look}, {Config.Soundcheck?.Group}" : "нет"),
            ("REAPER", Config.ReaperEnabled ? Reaper.Status : "выключен"),
        });
        return ReportArchive.Create(info);
    }

    public void Save()
    {
        try
        {
            lock (_gate) Config.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Announce(L("Не удалось сохранить настройки: ", "Could not save settings: ") + ex.Message, Tone.Error);
        }
    }

    /// <summary>A message from another link (REAPER) for the monitor.</summary>
    internal void LogTraffic(string source, OscMessage m) => Logged?.Invoke(new LogEntry(DateTime.Now, source, m.Address, m.FormatArgs()));

    /// <summary>Status-line message, also written to the debug log.</summary>
    internal void Report(string text, Tone tone)
    {
        _file.Write("событие", $"[{tone}] {text}");
        Notice?.Invoke(text, tone);
    }

    internal void Announce(string text, Tone tone)
    {
        _file.Write("событие", $"[{tone}] {text}");
        Toast?.Invoke(text, tone);
    }

    public void Dispose()
    {
        ShowSync.Dispose();
        _learnTimer.Dispose();
        _sceneLoadTimer.Dispose();
        _sessionTimer.Dispose();
        Labels.Dispose();
        Reaper.Dispose();
        _hotkeys?.Dispose();
        _wing.Dispose();
        _proLink.Dispose();
        Save();
        _file.Write("утилита", "выход");
        _file.Dispose();
    }
}
