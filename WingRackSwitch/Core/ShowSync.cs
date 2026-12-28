using System.Globalization;
using WingRackSwitch.Config;
using WingRackSwitch.Osc;
using WingRackSwitch.ProLink;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Core;

/// <summary>
/// Show sync: what a DiGiCo console does with SuperRack over ProLink, built from what WING reports:
/// show → session, scene → snapshot, channel names → rack names. Nothing here writes to WING.
/// Works on the UI thread, like <see cref="AppController"/>.
/// </summary>
public sealed class ShowSync : IDisposable
{
    readonly AppController _app;
    readonly Timer _rackNameTimer;
    /// <summary>A WING scene that arrived while SuperRack's snapshot list was being (re)read.</summary>
    string? _pendingScene;
    /// <summary>The scene was asked for after (re)connecting to WING and its answer is still due.</summary>
    bool _sceneQueried;
    /// <summary>
    /// Rack names sent to SuperRack and not yet seen in its rack list, so a burst of channel names
    /// does not rename the same rack twice.
    /// </summary>
    Dictionary<int, string> _sentRackNames = new();
    internal IReadOnlyDictionary<int, string> SentRackNames => _sentRackNames;
    /// <summary>When this app last told SuperRack to load or save a session (UTC).</summary>
    DateTime _sessionCommandAt = DateTime.MinValue;

    internal ShowSync(AppController app)
    {
        _app = app;
        // Channel names come in bursts (a request for each channel): rename once they have settled.
        _rackNameTimer = new Timer(_ => _app.Post(SyncRackNames));
    }

    AppConfig Config => _app.Config;
    ProLinkServer ProLink => _app.ProLink;
    FileLog File => _app.File;

    /// <summary>Scene recalled on WING last (file name without ".snap"); null until WING reports one.</summary>
    public string? CurrentScene { get; private set; }

    /// <summary>Show open on WING (file name without ".show"); null when none is open or not yet reported.</summary>
    public string? CurrentShow { get; private set; }

    /// <summary>SuperRack session this app loaded or saved last; null until it has done either.</summary>
    public string? LoadedSession { get; private set; }

    /// <summary>Waiting for SuperRack to become ready (or saved) to load the session of <see cref="CurrentShow"/>.</summary>
    public bool SessionSyncPending { get; private set; }

    /// <summary>Show whose session waits to be loaded (SuperRack unsaved or not yet connected).</summary>
    public string? SessionWaiting => SessionSyncPending ? CurrentShow : null;

    /// <summary>Status line, right side: the WING show and scene and the SuperRack snapshot, whichever are known.</summary>
    public string SceneSummary
    {
        get
        {
            var parts = new List<string>();
            if (CurrentShow != null) parts.Add(L($"Шоу «{CurrentShow}»", $"Show “{CurrentShow}”"));
            if (CurrentScene != null) parts.Add(L($"сцена «{CurrentScene}»", $"scene “{CurrentScene}”"));
            if (_app.SnapshotSummary is { } s) parts.Add(ProLink.SystemStatus.Snapshots is { Count: 0 } ? s : L($"снапшот {s}", $"snapshot {s}"));
            string text = string.Join(" · ", parts);
            return text.Length > 0 ? char.ToUpper(text[0], CultureInfo.CurrentCulture) + text[1..] : "";
        }
    }

    // ---------------------------------------------------------------- WING and SuperRack events

    /// <summary>WING has just connected: asks for the open show, then the recalled scene.</summary>
    internal void QueryShowAndScene()
    {
        // The show first: its session is loaded before racks are renamed after the channels.
        _app.Wing.Send(OscMessage.EncodeBare(AppConfig.WingShowAddress));
        if (Config.SceneAddress.Length > 0)
        {
            _sceneQueried = true;
            _app.Wing.Send(OscMessage.EncodeBare(Config.SceneAddress));
        }
    }

    /// <summary>SuperRack has just connected: the session it holds is not known yet.</summary>
    internal void SuperRackConnected()
    {
        LoadedSession = null;
        _sessionCommandAt = DateTime.MinValue;
        _sentRackNames = new Dictionary<int, string>();
        if (Config.FollowShows && CurrentShow != null) SessionSyncPending = true;
    }

    internal void SystemStatusChanged(SuperRackStatus old, SuperRackStatus s)
    {
        if (_pendingScene is { } scene && s.Snapshots != null)
        {
            _pendingScene = null;
            FollowScene(scene);
        }
        // Status just became known, or the session was just saved: the show opened meanwhile can be loaded now.
        bool ready = s.SessionDirty != null && s.SessionDirectory != null;
        bool wasReady = old.SessionDirty != null && old.SessionDirectory != null;
        if (SessionSyncPending && ready && (!wasReady || (old.SessionDirty == true && s.SessionDirty == false)))
            SyncSession();
    }

    /// <summary>Renames that SuperRack's rack list now shows are done.</summary>
    internal void RacksSeen(IReadOnlyList<RackInfo> racks)
    {
        _sentRackNames = _sentRackNames
            .Where(kv => racks.FirstOrDefault(r => r.Index == kv.Key)?.Name != kv.Value)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    // ---------------------------------------------------------------- scenes

    /// <param name="what">Whether WING loaded the scene or saved it.</param>
    internal void OnSceneMessage(OscMessage msg, SceneTraffic.Verdict what)
    {
        bool reply = _sceneQueried;
        _sceneQueried = false;
        if (FileStem(msg, ".snap") is not { } name) return;
        // After a dropout WING repeats the scene it had; recalling its snapshot again would throw
        // away what was changed in SuperRack since.
        if (reply && name == CurrentScene) return;
        CurrentScene = name;
        _app.RaiseSceneChanged();
        if (!Config.FollowScenes) return;
        if (reply || what == SceneTraffic.Verdict.Loaded)
            FollowScene(name);
        else if (what == SceneTraffic.Verdict.Saved)
            StoreScene(name);
        else
            // Either guess could throw away SuperRack's state or a snapshot.
            _app.Report(L($"Сцена WING «{name}»: непонятно, загружена или сохранена, снапшот не тронут", $"WING scene “{name}”: loaded or saved is unclear, snapshot left alone"), Tone.Warning);
    }

    /// <summary>
    /// A scene saved on WING: SuperRack's current state goes into the snapshot of the same name,
    /// which keeps its place in the list; a scene with no such snapshot gets one at the end.
    /// </summary>
    void StoreScene(string name)
    {
        if (!ProLink.IsConnected)
        {
            _app.Report(L($"Сцена WING «{name}» сохранена, SuperRack не подключён", $"WING scene “{name}” saved, SuperRack not connected"), Tone.Warning);
            return;
        }
        // SuperRack still holds the previous show's session, which may have a snapshot of this name.
        if (SessionSyncPending)
        {
            _app.Report(L($"Сцена WING «{name}» сохранена, снапшот не сохранён: сессия шоу ещё не загружена", $"WING scene “{name}” saved, snapshot not stored: the show's session is not loaded yet"), Tone.Warning);
            return;
        }
        if (ProLink.SystemStatus.Snapshots is not { } list)
        {
            _app.Report(L($"Сцена WING «{name}» сохранена, список снапшотов SuperRack ещё не прочитан — снапшот не сохранён", $"WING scene “{name}” saved, the SuperRack snapshot list is not read yet — snapshot not stored"), Tone.Warning);
            return;
        }
        if (list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.CurrentCultureIgnoreCase)) is { } snapshot)
        {
            if (snapshot.Index == ProLink.SystemStatus.CurrentSnapshot) ProLink.StoreSnapshot();
            else ProLink.ReplaceSnapshot(snapshot.Index, snapshot.Name);
            _app.Report(L($"Снапшот {snapshot.Index + 1} «{snapshot.Name}» сохранён (сцена WING сохранена)", $"Snapshot {snapshot.Index + 1} “{snapshot.Name}” stored (WING scene saved)"), Tone.Success);
            return;
        }
        ProLink.InsertSnapshot(name, list.Count);
        _app.Report(L($"Создан снапшот {list.Count + 1} «{name}» (сцена WING сохранена)", $"Created snapshot {list.Count + 1} “{name}” (WING scene saved)"), Tone.Success);
    }

    void FollowScene(string name)
    {
        if (ProLink.SystemStatus.Snapshots is not { } list)
        {
            // Right after connecting or loading a session: recall once the list arrives.
            _pendingScene = name;
            _app.Report(L($"Сцена WING «{name}»: жду список снапшотов SuperRack", $"WING scene “{name}”: waiting for the SuperRack snapshot list"), Tone.Info);
            return;
        }
        if (list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.CurrentCultureIgnoreCase)) is { } snapshot)
        {
            _app.RecallSnapshot(snapshot.Index, L($"сцена WING «{name}»", $"WING scene “{name}”"));
            return;
        }
        if (!Config.CreateMissingSnapshots)
        {
            _app.Report(L($"Сцена WING «{name}»: в SuperRack нет снапшота с таким именем", $"WING scene “{name}”: SuperRack has no snapshot with that name"), Tone.Warning);
            return;
        }
        if (!ProLink.InsertSnapshot(name, list.Count))
        {
            _app.Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
            return;
        }
        _app.Report(L($"Создан снапшот {list.Count + 1} «{name}» (сцена WING)", $"Created snapshot {list.Count + 1} “{name}” (WING scene)"), Tone.Success);
    }

    /// <summary>"I:/DIMOS/Verse.snap" → "Verse": WING names the recalled scene and the open show by their files.</summary>
    internal static string? FileStem(OscMessage msg, string ext)
    {
        if (msg.Args.Count == 0 || msg.Args[0] is not string path || !path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            return null;
        string file = path.Split('/')[^1];
        string name = file[..^ext.Length].Trim();
        return name.Length > 0 ? name : null;
    }

    // ---------------------------------------------------------------- shows and sessions

    internal void OnShowMessage(OscMessage msg)
    {
        string? name = FileStem(msg, ".show");
        if (name == CurrentShow) return;
        CurrentShow = name;
        File.Write("WING", name != null ? $"открыто шоу «{name}»" : "шоу закрыто");
        _app.RaiseSceneChanged();
        // Closing the show leaves SuperRack as it is.
        if (name != null) SyncSession();
    }

    /// <summary>Whether SuperRack has <c>&lt;name&gt;.sprk</c>; null when it runs on another computer and cannot be checked.</summary>
    bool? SessionExists(string name)
    {
        var s = ProLink.SystemStatus;
        if (!s.IsLocal || s.SessionDirectory is not { } dir) return null;
        try
        {
            return System.IO.File.Exists(Path.Combine(dir, name + ".sprk"));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Takes over the session opened or saved in SuperRack's own window since this app last loaded or
    /// saved one. SuperRack on this computer records its open session in its preferences; the newest
    /// .sprk in the folder would not tell, since opening a session leaves its file untouched.
    /// Returns true when SuperRack has a session open that has no name in its session folder.
    /// </summary>
    bool FollowSuperRackSession()
    {
        var s = ProLink.SystemStatus;
        if (!s.IsLocal || s.SessionDirectory is not { } dir || SuperRackPrefs.LastSession(_app.SuperRackEdition) is not { } last
            || last.Written <= _sessionCommandAt) return false;
        string? name = SuperRackPrefs.SessionName(last.Path, dir);
        // The new session this app started for a show without one has no file yet either.
        if (name == null && LoadedSession is { } loaded && SessionExists(loaded) == false) return false;
        if (name != LoadedSession)
        {
            File.Write("SuperRack", name != null ? $"открыта сессия «{name}»" : "открыта сессия без имени" + (last.Path.Length > 0 ? $" ({last.Path})" : ""));
            LoadedSession = name;
            _app.RaiseSyncChanged();
        }
        return name == null;
    }

    /// <summary>Loads the SuperRack session named after the WING show, as a DiGiCo console does with its own session.</summary>
    void SyncSession()
    {
        SessionSyncPending = false;
        try
        {
            TrySyncSession();
        }
        finally
        {
            if (!SessionSyncPending) ScheduleRackNames();
            _app.RaiseSyncChanged();
        }
    }

    void TrySyncSession()
    {
        if (!Config.FollowShows || CurrentShow is not { } show) return;
        var status = ProLink.SystemStatus;
        if (!ProLink.IsConnected || status.SessionDirty is not bool dirty || status.SessionDirectory == null)
        {
            SessionSyncPending = true;
            return;
        }
        FollowSuperRackSession();
        if (show == LoadedSession) return;

        bool? exists = SessionExists(show);
        if (exists != true)
        {
            switch (Config.MissingSession)
            {
                case MissingSession.Keep:
                    _app.Report(exists == null
                        ? L($"Шоу «{show}»: SuperRack на другом компьютере, наличие сессии не проверить — не загружаю", $"Show “{show}”: SuperRack is on another computer and the session cannot be checked — not loading")
                        : L($"Шоу «{show}»: в SuperRack нет сессии с таким именем", $"Show “{show}”: SuperRack has no session with that name"), Tone.Warning);
                    return;
                case MissingSession.SaveCurrent:
                    if (exists != false)
                    {
                        _app.Report(L($"Шоу «{show}»: SuperRack на другом компьютере — не сохраняю, чтобы не затереть его сессию", $"Show “{show}”: SuperRack is on another computer — not saving, so as not to overwrite its session"), Tone.Warning);
                        return;
                    }
                    ProLink.SaveSession(show);
                    LoadedSession = show;
                    _sessionCommandAt = DateTime.UtcNow;
                    _app.Announce(L($"Шоу «{show}»: текущее состояние SuperRack сохранено как сессия «{show}»", $"Show “{show}”: SuperRack's current state saved as session “{show}”"), Tone.Success);
                    return;
            }
        }
        // LoadSession drops unsaved changes without asking; wait until they are saved.
        if (dirty)
        {
            SessionSyncPending = true;
            _app.Announce(L($"Шоу «{show}»: загрузка сессии ждёт сохранения SuperRack", $"Show “{show}”: loading the session waits for SuperRack to be saved"), Tone.Warning);
            return;
        }

        // Scenes arriving with the show wait for the new session's snapshots (LoadSession clears them).
        ProLink.LoadSession(show);
        LoadedSession = show;
        _sessionCommandAt = DateTime.UtcNow;
        _app.Report(exists == true ? L($"Шоу «{show}» → сессия SuperRack «{show}»", $"Show “{show}” → SuperRack session “{show}”") : L($"Шоу «{show}»: сессии не было, SuperRack начал новую", $"Show “{show}”: no session, SuperRack started a new one"), Tone.Success);
    }

    /// <summary>Saves the SuperRack session under the name of the session open in SuperRack, or of the open show.</summary>
    public void SaveSession()
    {
        if (!ProLink.IsConnected)
        {
            _app.Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
            return;
        }
        bool unnamed = FollowSuperRackSession();
        // While a show waits to be loaded, SuperRack still holds some other session: saving it under
        // the new show's name would overwrite that show's session.
        if ((LoadedSession ?? (SessionSyncPending ? null : CurrentShow)) is not { } name)
        {
            _app.Report(SessionSyncPending
                ? L("Сессия не сохранена: какая сессия открыта в SuperRack, неизвестно", "Session not saved: it is not known which session SuperRack has open")
                : L("Сессия не сохранена: шоу на WING не открыто", "Session not saved: no show is open on WING"), Tone.Warning);
            return;
        }
        // A new session opened in SuperRack's window would overwrite the show's own session.
        if (unnamed && SessionExists(name) == true)
        {
            _app.Report(L($"Сессия не сохранена: в SuperRack открыта новая сессия, а сессия «{name}» уже есть", $"Session not saved: SuperRack has a new session open, and session “{name}” already exists"), Tone.Warning);
            return;
        }
        ProLink.SaveSession(name);
        LoadedSession = name;
        _sessionCommandAt = DateTime.UtcNow;
        _app.RaiseSyncChanged();
        _app.Report(L($"Сессия SuperRack «{name}» сохранена", $"SuperRack session “{name}” saved"), Tone.Success);
    }

    /// <summary>What turning "load the show's session" on would do right now; null when it would do nothing yet.</summary>
    public string? FollowShowsPreview
    {
        get
        {
            if (Config.FollowShows || !ProLink.IsConnected || CurrentShow is not { } show || show == LoadedSession) return null;
            bool? exists = SessionExists(show);
            if (exists == true) return L($"Будет загружена сессия SuperRack «{show}».", $"SuperRack session “{show}” will be loaded.");
            return Config.MissingSession switch
            {
                MissingSession.SaveCurrent when exists == false => L($"Текущее состояние SuperRack будет сохранено как сессия «{show}».", $"SuperRack's current state will be saved as session “{show}”."),
                MissingSession.LoadEmpty => L($"SuperRack начнёт новую сессию «{show}».", $"SuperRack will start a new session “{show}”."),
                _ => null,
            };
        }
    }

    public void SetFollowShows(bool on)
    {
        Config.FollowShows = on;
        _app.Save();
        if (on)
        {
            SyncSession();
        }
        else
        {
            SessionSyncPending = false;
            _app.RaiseSyncChanged();
        }
    }

    // ---------------------------------------------------------------- rack names

    /// <summary>Turns rack naming on or off; returns the renames made right away, for undo.</summary>
    public List<(RackInfo Rack, string Name)> SetSyncRackNames(bool on)
    {
        var renames = on ? RackRenames() : new List<(RackInfo Rack, string Name)>();
        Config.SyncRackNames = on;
        _app.Save();
        if (renames.Count > 0) SyncRackNames();
        else ScheduleRackNames();
        return renames;
    }

    /// <summary>Turns rack naming off and gives the racks back the names they had before <paramref name="renames"/>.</summary>
    public void UndoRackNames(List<(RackInfo Rack, string Name)> renames)
    {
        Config.SyncRackNames = false;
        _app.Save();
        _rackNameTimer.Change(Timeout.Infinite, Timeout.Infinite);
        foreach (var (rack, _) in renames)
            RenameRack(rack.Index, rack.Name, $"Rack {rack.Index + 1} → «{rack.Name}» (возврат)");
        File.Write("SuperRack", $"имена Rack возвращены ({renames.Count})");
        _app.Report(L("Имена Rack возвращены", "Rack names restored"), Tone.Success);
    }

    /// <summary>Racks that would be renamed after their channels now, with the new names.</summary>
    public List<(RackInfo Rack, string Name)> RackRenames()
    {
        var result = new List<(RackInfo Rack, string Name)>();
        // Renaming marks the session unsaved, which would hold up loading the show's session.
        // Nor while it is not settled which session's patch applies: racks would get another one's names.
        if (!ProLink.IsConnected || SessionSyncPending || _app.PatchUnsettled) return result;
        foreach (var e in _app.PatchCopy())
        {
            if (!Strips.InPatch(e.Channel, Config.ChannelCount) || _app.ChannelName(e.Channel)?.Trim() is not { Length: > 0 } name) continue;
            if (AppController.Resolve(e, ProLink.Racks) is { } rack && rack.Name != name) result.Add((rack, name));
        }
        return result;
    }

    /// <summary>"Rack 1 → Kick, Rack 2 → Snare и ещё 3".</summary>
    public static string RenameSummary(IReadOnlyList<(RackInfo Rack, string Name)> renames)
    {
        string shown = string.Join(", ", renames.Take(5).Select(r => $"{r.Rack.Name} → {r.Name}"));
        return renames.Count > 5 ? L($"{shown} и ещё {renames.Count - 5}", $"{shown} and {renames.Count - 5} more") : shown;
    }

    internal void ScheduleRackNames()
    {
        if (Config.SyncRackNames) _rackNameTimer.Change(300, Timeout.Infinite);
    }

    /// <summary>Names each patched rack after its WING channel; an unnamed channel leaves the rack alone.</summary>
    void SyncRackNames()
    {
        if (!Config.SyncRackNames) return;
        foreach (var (rack, name) in RackRenames())
        {
            if (_sentRackNames.TryGetValue(rack.Index, out var sent) && sent == name) continue;
            if (!RenameRack(rack.Index, name, $"Rack {rack.Index + 1} «{rack.Name}» → «{name}»")) return;
        }
    }

    /// <summary>
    /// Sends SetRackName and logs <paramref name="what"/> once SuperRack has answered: a rename
    /// queued as SuperRack goes away is dropped and must not be logged as done.
    /// </summary>
    bool RenameRack(int index, string name, string what)
    {
        var server = ProLink;
        bool queued = server.SetRackName(index, name, ok => _app.Post(() =>
        {
            if (ok == true)
            {
                File.Write("SuperRack", what);
                return;
            }
            // Failed or never sent: may be sent again once SuperRack is back.
            if (ReferenceEquals(server, ProLink) && _sentRackNames.TryGetValue(index, out var sent) && sent == name)
                _sentRackNames.Remove(index);
            File.Write("SuperRack", what + (ok == false ? ": SuperRack отказал" : ": не выполнено, SuperRack не ответил"));
        }));
        if (queued) _sentRackNames[index] = name;
        return queued;
    }

    public void Dispose() => _rackNameTimer.Dispose();
}
