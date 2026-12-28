using System.Diagnostics;
using WingRackSwitch.Soundcheck;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Bridge;

/// <summary>Which way the plugins go.</summary>
enum BridgeDirection { ToSuperRack, ToReaper }

/// <summary>One line of the pair list: where the plugins come from, where they go and what will happen.</summary>
/// <param name="TargetPlugins">Waves plugins the target has now, which the transfer replaces.</param>
/// <param name="Status">What the transfer does here, in a word or two.</param>
/// <param name="Note">What else happens or goes wrong: a rename, plugins with no mono/stereo or VST3 version.</param>
/// <param name="Rebuild">The target's plugins change, not only their settings.</param>
/// <param name="Warning">Something will not go as asked: no target, a plugin missing in REAPER, no mono version.</param>
/// <param name="Active">There is something to move and somewhere to put it.</param>
sealed record BridgeRow(string Id, string Source, string Plugins, string Target, string TargetPlugins, string Status, string Note,
    bool Rebuild, bool Warning, bool Included, bool Active);

/// <summary>A rack or track a row can be paired with: a tile in the target picker, a line in a menu.</summary>
/// <param name="Number">Its place in the session or project; "M" for the master track.</param>
/// <param name="Owner">The other row that goes here now.</param>
/// <param name="Filled">It has plugins already.</param>
sealed record BridgeTarget(string Id, string Number, string Title, string Detail, bool Selected, string? Owner, bool Filled, bool Stereo);

enum BridgePresetGroup { Folder, Session, Rack }

/// <summary>A rack preset from the Waves folder or the session, or a session rack used as one.</summary>
sealed record BridgePreset(string Id, BridgePresetGroup Group, string Name, string Plugins);

/// <summary>Where a new rack preset comes from: a track of the open project or an .RfxChain file.</summary>
abstract record BridgePresetSource
{
    public sealed record Track(string Id) : BridgePresetSource;
    public sealed record FxChain(string Path) : BridgePresetSource;
}

/// <summary>
/// The REAPER ⇄ SuperRack tab: an open project and session, the pairs for each direction and the
/// writes. It works on files, so SuperRack must be closed while it writes a session.
/// Works on the UI thread.
/// </summary>
sealed class BridgeModel
{
    public BridgeDirection Direction { get; set; } = BridgeDirection.ToSuperRack;
    /// <summary>Grows on every open, close and reread, so views built from the files can start afresh.</summary>
    public int Generation { get; private set; }
    public bool SuperRackRunning { get; private set; }

    RppProject? _project;
    SrSession? _session;
    List<RackPreset> _folderPresets = new();
    /// <summary>Towards SuperRack: track index in the project → rack id. A track not here goes nowhere.</summary>
    Dictionary<int, long> _rackFor = new();
    /// <summary>Towards REAPER: rack id → track index. A rack not here becomes a new track.</summary>
    Dictionary<long, int> _trackFor = new();
    readonly Dictionary<BridgeDirection, HashSet<string>> _excluded = new();

    readonly Func<bool> _isSuperRackRunning;
    readonly Func<WavesCatalog> _makeCatalog;
    WavesCatalog? _catalog;

    /// <summary>Folder of the Waves rack presets (.xps).</summary>
    public string PresetFolder { get; }
    /// <summary>REAPER's FXChains/SuperRack.</summary>
    public string FxChainFolder { get; }

    public BridgeModel(Func<bool>? isSuperRackRunning = null, Func<WavesCatalog>? catalog = null, string? presetFolder = null, string? fxChainFolder = null)
    {
        _isSuperRackRunning = isSuperRackRunning ?? IsSuperRackRunning;
        _makeCatalog = catalog ?? (() => new WavesCatalog());
        PresetFolder = presetFolder ?? BridgePaths.RackPresetFolder;
        FxChainFolder = fxChainFolder ?? BridgePaths.FxChainFolder;
        SuperRackRunning = _isSuperRackRunning();
    }

    internal WavesCatalog Catalog => _catalog ??= _makeCatalog();

    /// <summary>"SoundGrid" or "Performer" for the SuperRack running on this computer; null when it runs elsewhere.</summary>
    public static string? SuperRackEdition()
    {
        string? found = null;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var name = p.ProcessName;
                if (name.StartsWith(BridgePaths.SuperRackProcessPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (name.Contains("Performer", StringComparison.OrdinalIgnoreCase)) found = "Performer";
                    else if (name.Contains("SoundGrid", StringComparison.OrdinalIgnoreCase)) found = "SoundGrid";
                }
            }
            catch (InvalidOperationException)
            {
                // The process has just ended.
            }
            finally
            {
                p.Dispose();
            }
        }
        return found;
    }

    /// <summary>Whether a SuperRack process runs on this computer (not checked on Windows: see <see cref="BridgePaths.SuperRackProcessPrefix"/>).</summary>
    public static bool IsSuperRackRunning()
    {
        bool found = false;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.ProcessName.StartsWith(BridgePaths.SuperRackProcessPrefix, StringComparison.OrdinalIgnoreCase)) found = true;
            }
            catch (InvalidOperationException)
            {
                // The process has just ended.
            }
            finally
            {
                p.Dispose();
            }
        }
        return found;
    }

    /// <summary>
    /// Looks at the running processes again; true when that changed anything. SuperRack may have saved
    /// the open session before it quit: with SuperRack closed, a changed session is read again, also
    /// when SuperRack was started and closed between two looks.
    /// </summary>
    public bool UpdateSuperRackRunning()
    {
        bool now = _isSuperRackRunning();
        bool changed = now != SuperRackRunning;
        SuperRackRunning = now;
        if (now || _session is not { ChangedOnDisk: true } s) return changed;
        try
        {
            ReplaceFiles(_project, SrSession.Load(s.Path, Catalog));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BridgeException or Microsoft.Data.Sqlite.SqliteException)
        {
            // It cannot be read now: tried again at the next look, and a transfer refuses meanwhile.
            return changed;
        }
    }

    // ---------------------------------------------------------------- files

    public string? ProjectPath => _project?.Path;
    public string? SessionPath => _session?.Path;
    public bool HasProject => _project != null;
    public bool HasSession => _session != null;

    /// <summary>
    /// Where the session dialog starts: the folder SuperRack itself names (<paramref name="known"/>: from
    /// ProLink or its last session), else the first of the guessed Windows folders that exists.
    /// </summary>
    public static string SessionsFolder(string? known)
    {
        if (known != null && Directory.Exists(known)) return known;
        return BridgePaths.SessionFolders.FirstOrDefault(Directory.Exists) ?? BridgePaths.WavesShared;
    }

    public void OpenProject(string path)
    {
        _project = RppProject.Load(path);
        Remap();
        Generation++;
    }

    public void OpenSession(string path)
    {
        if (!Path.GetExtension(path).Equals(".sprk", StringComparison.OrdinalIgnoreCase))
            throw new BridgeException(L("Нужна сохранённая сессия .sprk", "A saved .sprk session is needed"));
        _session = SrSession.Load(path, Catalog);
        Remap();
        Generation++;
    }

    public void CloseProject()
    {
        _project = null;
        Remap();
        Generation++;
    }

    public void CloseSession()
    {
        _session = null;
        Remap();
        Generation++;
    }

    /// <summary>Reads both files again, keeping the pairs that still make sense.</summary>
    public void Reload()
    {
        // Both are read before either is replaced: the pairs belong to the two together.
        var p = _project?.Path is { } path ? RppProject.Load(path) : _project;
        var s = _session == null ? null : SrSession.Load(_session.Path, Catalog);
        RefreshPresets();
        ReplaceFiles(p, s);
    }

    /// <summary>The same files read again: the pairs and the unchecked rows stay with their tracks and racks.</summary>
    void ReplaceFiles(RppProject? project, SrSession? session)
    {
        var trackAt = SameTracks(Tracks, project?.Tracks ?? new List<RppTrack>());
        var rackAt = SameRacks(Racks, session?.Racks ?? new List<SrRack>());
        _project = project;
        _session = session;
        var toRack = new Dictionary<int, long>();
        foreach (var (t, r) in _rackFor)
            if (trackAt.TryGetValue(t, out int nt) && rackAt.TryGetValue(r, out long nr)) toRack[nt] = nr;
        _rackFor = toRack;
        var toTrack = new Dictionary<long, int>();
        foreach (var (r, t) in _trackFor)
            if (trackAt.TryGetValue(t, out int nt) && rackAt.TryGetValue(r, out long nr)) toTrack[nr] = nt;
        _trackFor = toTrack;
        if (_excluded.TryGetValue(BridgeDirection.ToSuperRack, out var exTracks))
            _excluded[BridgeDirection.ToSuperRack] = trackAt.Where(kv => exTracks.Contains("t" + kv.Key)).Select(kv => "t" + kv.Value).ToHashSet();
        if (_excluded.TryGetValue(BridgeDirection.ToReaper, out var exRacks))
            _excluded[BridgeDirection.ToReaper] = rackAt.Where(kv => exRacks.Contains("r" + kv.Key)).Select(kv => "r" + kv.Value).ToHashSet();
        Reconcile();
        Generation++;
    }

    /// <summary>Where each track is after a reread: by its GUID, else by a name only one track has.</summary>
    static Dictionary<int, int> SameTracks(List<RppTrack> old, List<RppTrack> now)
    {
        static int Only(List<RppTrack> list, Predicate<RppTrack> same)
        {
            int i = list.FindIndex(same);
            return i >= 0 && list.FindLastIndex(same) == i ? i : -1;
        }
        var result = new Dictionary<int, int>();
        for (int i = 0; i < old.Count; i++)
        {
            var t = old[i];
            int n;
            if (t.IsMaster)
                n = Only(now, x => x.IsMaster);
            else
            {
                n = t.TrackGuid.Length == 0 ? -1 : Only(now, x => x.TrackGuid == t.TrackGuid);
                if (n < 0 && Only(old, x => !x.IsMaster && x.Name == t.Name) >= 0)
                {
                    n = Only(now, x => !x.IsMaster && x.Name == t.Name);
                    // That one is another old track, renamed.
                    if (n >= 0 && now[n].TrackGuid.Length > 0 && old.Any(x => x.TrackGuid == now[n].TrackGuid)) n = -1;
                }
            }
            if (n >= 0) result[i] = n;
        }
        return result;
    }

    /// <summary>
    /// Which rack each one is after a reread: the same id in the same place or with the same name,
    /// else a name only one rack has.
    /// </summary>
    static Dictionary<long, long> SameRacks(List<SrRack> old, List<SrRack> now)
    {
        var result = new Dictionary<long, long>();
        foreach (var r in old)
        {
            if (now.FirstOrDefault(x => x.Id == r.Id) is { } n && (n.ObjIndex == r.ObjIndex || n.Label == r.Label))
                result[r.Id] = n.Id;
            else if (!r.HasDefaultName && old.Count(x => x.Label == r.Label) == 1)
            {
                var named = now.Where(x => x.Label == r.Label).ToList();
                if (named.Count == 1) result[r.Id] = named[0].Id;
            }
        }
        return result;
    }

    public void SwapDirection() => Direction = Direction == BridgeDirection.ToSuperRack ? BridgeDirection.ToReaper : BridgeDirection.ToSuperRack;

    public void RefreshPresets() => _folderPresets = RackPreset.LoadFolder(PresetFolder);

    /// <summary>Pairs from scratch, by name. In a new session, with no plugins in any rack, the other
    /// tracks take the unnamed racks in order.</summary>
    public void Remap()
    {
        _rackFor = new();
        _trackFor = new();
        _excluded.Clear();
        var racks = Racks;
        foreach (var (t, r) in BridgeEngine.AutoPairs(Tracks.Select(x => x.Name).ToList(), racks.Select(x => x.Label).ToList()))
        {
            _rackFor[t] = racks[r].Id;
            _trackFor[racks[r].Id] = t;
        }
        if (racks.All(r => r.Plugs.Count == 0)) PairInOrder();
        RefreshPresets();
    }

    /// <summary>Checked tracks without a rack → empty unnamed racks nobody took, both in order.</summary>
    List<(int Track, SrRack Rack)> OrderPairs()
    {
        var tracks = Tracks;
        var ex = _excluded.GetValueOrDefault(BridgeDirection.ToSuperRack);
        var ts = Enumerable.Range(0, tracks.Count).Where(i => !tracks[i].IsMaster && tracks[i].WavesStates.Count > 0
            && !_rackFor.ContainsKey(i) && ex?.Contains("t" + i) != true).ToList();
        var taken = _rackFor.Values.ToHashSet();
        var rs = Racks.Where(r => r.IsInput && r.Plugs.Count == 0 && r.HasDefaultName && !taken.Contains(r.Id)).ToList();
        return BridgeEngine.OrderPairs(ts.Select(i => IsStereo(tracks[i])).ToList(), rs.Select(r => !r.IsMono).ToList())
            .Select(p => (ts[p.Track], rs[p.Rack])).ToList();
    }

    /// <summary>By the recording input; without one, by the plugins.</summary>
    bool IsStereo(RppTrack t) => t.StereoInput ?? t.WavesStates.Any(s => Catalog.WidthOf(s.Cc) == WavesCatalog.Width.Stereo);

    public bool CanPairInOrder => Direction == BridgeDirection.ToSuperRack && OrderPairs().Count > 0;

    public void PairInOrder()
    {
        foreach (var (t, r) in OrderPairs()) _rackFor[t] = r.Id;
    }

    /// <summary>
    /// After a reread: drops pairs whose track or rack is gone; a rack still headed for a new track
    /// takes the track of its name, which a transfer to REAPER has just created.
    /// </summary>
    internal void Reconcile()
    {
        var tracks = Tracks;
        var rackIds = Racks.Select(r => r.Id).ToHashSet();
        _rackFor = _rackFor.Where(kv => kv.Key >= 0 && kv.Key < tracks.Count && rackIds.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        _trackFor = _trackFor.Where(kv => rackIds.Contains(kv.Key) && kv.Value >= 0 && kv.Value < tracks.Count).ToDictionary(kv => kv.Key, kv => kv.Value);
        var used = _trackFor.Values.ToHashSet();
        foreach (var r in Racks)
        {
            if (r.Plugs.Count == 0 || _trackFor.ContainsKey(r.Id)) continue;
            int i = Enumerable.Range(0, tracks.Count).FirstOrDefault(x => !used.Contains(x) && !tracks[x].IsMaster && Bytes.MatchKey(tracks[x].Name) == Bytes.MatchKey(r.Label), -1);
            if (i >= 0) _trackFor[r.Id] = i;
        }
    }

    // ---------------------------------------------------------------- rows

    internal List<RppTrack> Tracks => _project?.Tracks ?? new List<RppTrack>();
    internal List<SrRack> Racks => _session?.Racks ?? new List<SrRack>();

    SrRack? Rack(long? id) => id is long v ? Racks.FirstOrDefault(r => r.Id == v) : null;

    string Names(IEnumerable<string> ccs) => string.Join(", ", ccs.Select(Catalog.ShortName));

    HashSet<string> Excluded => _excluded.TryGetValue(Direction, out var ex) ? ex : new HashSet<string>();

    public List<BridgeRow> Rows => Direction == BridgeDirection.ToSuperRack ? RowsToSuperRack() : RowsToReaper();

    List<BridgeRow> RowsToSuperRack()
    {
        var ex = Excluded;
        var tracks = Tracks;
        var rows = new List<BridgeRow>();
        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            var states = t.WavesStates;
            if (states.Count == 0) continue;
            string id = "t" + i;
            var r = Rack(_rackFor.TryGetValue(i, out long rid) ? rid : null);
            string status;
            var notes = new List<string>();
            bool warning = false, rebuild = false;
            if (r != null)
            {
                var (fit, unfit) = BridgeEngine.Fit(states, r, Catalog);
                bool same = r.Plugs.Select(p => p.Cc).SequenceEqual(fit.Select(s => s.Cc));
                rebuild = !same;
                status = same ? L("настройки", "settings")
                    : r.Plugs.Count == 0 ? L("новая цепочка", "new chain")
                    : L("замена цепочки", "chain replaced");
                if (r.HasDefaultName)
                {
                    string nm = Quoted(Bytes.Prefix(t.Name, 31));
                    notes.Add(L($"Rack станет {nm}", $"rack becomes {nm}"));
                }
                if (unfit.Count > 0)
                {
                    warning = true;
                    string width = r.IsMono ? "mono" : "stereo";
                    notes.Add(L($"нет {width}-версии: ", $"no {width} version: ") + string.Join(", ", unfit));
                }
            }
            else
            {
                status = _session == null ? L("сессия не открыта", "no session open") : L("нет пары", "no pair");
                warning = true;
            }
            rows.Add(new BridgeRow(id, t.Name, Names(states.Select(s => s.Cc)), r?.Label ?? "—",
                r == null ? "" : Names(r.Plugs.Select(p => p.Cc)), status, string.Join(" · ", notes),
                rebuild, warning, !ex.Contains(id), r != null));
        }
        return rows;
    }

    List<BridgeRow> RowsToReaper()
    {
        var ex = Excluded;
        var tracks = Tracks;
        var rows = new List<BridgeRow>();
        foreach (var r in Racks.Where(x => x.Plugs.Count > 0))
        {
            string id = "r" + r.Id;
            RppTrack? t = _trackFor.TryGetValue(r.Id, out int ti) ? tracks[ti] : null;
            var ccs = r.Plugs.Select(p => p.Cc).ToList();
            var missing = r.Plugs.Where(p => !Catalog.Vst3.ContainsKey(p.Cc)).Select(p => p.Short).ToList();
            var kept = ccs.Where(Catalog.Vst3.ContainsKey).ToList();
            string status;
            var have = t?.WavesStates.Select(s => s.Cc).ToList();
            if (have != null)
                status = have.SequenceEqual(kept) ? L("настройки", "settings")
                    : have.Count == 0 ? L("добавит плагины", "adds plugins")
                    : L("замена Waves", "Waves replaced");
            else
                status = _project == null ? L("новый проект", "new project") : L("новая дорожка", "new track");
            string note = missing.Count == 0 ? "" : L("нет в REAPER: ", "not in REAPER: ") + string.Join(", ", missing);
            rows.Add(new BridgeRow(id, r.Label, Names(ccs), t?.Name ?? L("Новая дорожка", "New track"),
                have == null ? "" : Names(have), status, note, have == null || !have.SequenceEqual(kept),
                missing.Count > 0, !ex.Contains(id), kept.Count > 0));
        }
        return rows;
    }

    public void Toggle(string rowId)
    {
        var ex = Excluded;
        if (!ex.Remove(rowId)) ex.Add(rowId);
        _excluded[Direction] = ex;
    }

    public void SetAll(bool on) => _excluded[Direction] = on ? new HashSet<string>() : Rows.Select(r => r.Id).ToHashSet();

    /// <summary>The tiles a click on the row's target offers; no pair at all is <c>SetTarget(rowId, "")</c>.</summary>
    public List<BridgeTarget> Targets(string rowId)
    {
        var tracks = Tracks;
        if (Direction == BridgeDirection.ToSuperRack)
        {
            if (!int.TryParse(rowId[1..], out int i)) return new();
            long? current = _rackFor.TryGetValue(i, out long c) ? c : null;
            var owner = new Dictionary<long, int>();
            foreach (var (k, v) in _rackFor.OrderBy(kv => kv.Key)) owner.TryAdd(v, k);
            return Racks.Where(x => x.IsInput).Select(r => new BridgeTarget(r.Id.ToString(), (r.ObjIndex + 1).ToString(), r.Label,
                (r.IsMono ? "mono" : "stereo") + " · " + (r.Plugs.Count == 0 ? L("пусто", "empty") : Names(r.Plugs.Select(p => p.Cc))),
                current == r.Id, owner.TryGetValue(r.Id, out int o) && o != i ? tracks[o].Name : null, r.Plugs.Count > 0, !r.IsMono)).ToList();
        }
        else
        {
            if (!long.TryParse(rowId[1..], out long rid)) return new();
            int? current = _trackFor.TryGetValue(rid, out int c) ? c : null;
            var owner = new Dictionary<int, long>();
            foreach (var (k, v) in _trackFor.OrderBy(kv => kv.Key)) owner.TryAdd(v, k);
            return tracks.Select((_, i) => TrackTarget(i, current == i, owner.TryGetValue(i, out long o) && o != rid ? Rack(o)?.Label : null)).ToList();
        }
    }

    BridgeTarget TrackTarget(int i, bool selected, string? owner)
    {
        var t = Tracks[i];
        return new BridgeTarget(i.ToString(), t.IsMaster ? "M" : Tracks.Take(i + 1).Count(x => !x.IsMaster).ToString(), t.Name,
            t.WavesStates.Count == 0 ? L("без Waves", "no Waves") : Names(t.WavesStates.Select(s => s.Cc)),
            selected, owner, t.WavesStates.Count > 0, t.StereoInput == true);
    }

    /// <summary>Pairs the row with the chosen target; the row that had it gets this row's old one.</summary>
    public void SetTarget(string rowId, string targetId)
    {
        if (Direction == BridgeDirection.ToSuperRack)
        {
            if (!int.TryParse(rowId[1..], out int i)) return;
            if (long.TryParse(targetId, out long r))
            {
                bool had = _rackFor.TryGetValue(i, out long old);
                foreach (int k in _rackFor.Where(kv => kv.Value == r && kv.Key != i).Select(kv => kv.Key).ToList())
                {
                    if (had) _rackFor[k] = old;
                    else _rackFor.Remove(k);
                }
                _rackFor[i] = r;
            }
            else
                _rackFor.Remove(i);
        }
        else
        {
            if (!long.TryParse(rowId[1..], out long rid)) return;
            if (int.TryParse(targetId, out int t))
            {
                bool had = _trackFor.TryGetValue(rid, out int old);
                foreach (long k in _trackFor.Where(kv => kv.Value == t && kv.Key != rid).Select(kv => kv.Key).ToList())
                {
                    if (had) _trackFor[k] = old;
                    else _trackFor.Remove(k);
                }
                _trackFor[rid] = t;
            }
            else
                _trackFor.Remove(rid);
        }
    }

    HashSet<string> ActiveRowIds => Rows.Where(r => r.Included && r.Active).Select(r => r.Id).ToHashSet();

    /// <summary>How many checked pairs "Transfer" would write.</summary>
    public int TransferCount => ActiveRowIds.Count;

    /// <summary>Whether "Transfer" has anything to do.</summary>
    public bool CanTransfer =>
        !SuperRackRunning && ActiveRowIds.Count > 0 && (Direction == BridgeDirection.ToReaper || (_project != null && _session != null));

    // ---------------------------------------------------------------- transfer

    BridgeException Running() => new(L("SuperRack запущен", "SuperRack is running"));

    /// <summary>
    /// Writes the checked pairs into the session or the project, in place, keeping the old file as
    /// ".bak". Towards REAPER without an open project, <paramref name="newProject"/> is the file to create.
    /// </summary>
    public FileResult Transfer(string? newProject = null)
    {
        // Checked again here: SuperRack may have started since the tab last looked. Only the process:
        // a session read again now would be written without the user having seen its pairs.
        SuperRackRunning = _isSuperRackRunning();
        if (SuperRackRunning) throw Running();
        // Pairs, chains and settings on the screen come from the files as they were read.
        if (_session is { ChangedOnDisk: true } stale) throw BridgeEngine.Changed(stale.Path);
        if (_project is { Path: { } opened } project && project.ChangedOnDisk()) throw BridgeEngine.Changed(opened);
        var ids = ActiveRowIds;
        var tracks = Tracks;
        if (Direction == BridgeDirection.ToSuperRack)
        {
            if (_session is not { } s || _project == null) throw new BridgeException(L("Откройте проект и сессию", "Open a project and a session"));
            var pairs = new List<BridgePair>();
            for (int i = 0; i < tracks.Count; i++)
                if (ids.Contains("t" + i)) pairs.Add(new BridgePair(tracks[i], Rack(_rackFor.TryGetValue(i, out long r) ? r : null)));
            var rep = BridgeEngine.PushToSuperRack(pairs, s, Catalog, s.Path);
            Reload();
            return Result(rep, s.Path, existed: true);
        }
        else
        {
            if (_session is not { } s) throw new BridgeException(L("Откройте сессию", "Open a session"));
            RppProject p;
            string output;
            if (_project is { Path: { } path } open)
            {
                p = open;
                output = path;
            }
            else if (newProject != null)
            {
                p = RppProject.Empty();
                output = newProject;
            }
            else
                throw new BridgeException(L("Не выбран файл проекта", "No project file chosen"));
            bool existed = File.Exists(output);
            var pairs = new List<BridgePair>();
            foreach (var r in s.Racks.Where(x => ids.Contains("r" + x.Id)))
                pairs.Add(new BridgePair(_trackFor.TryGetValue(r.Id, out int t) ? tracks[t] : null, r));
            var rep = BridgeEngine.PullToReaper(pairs, p, Catalog, output);
            if (_project == null)
            {
                _project = RppProject.Load(output);
                Reconcile();
                Generation++;
            }
            else
                Reload();
            return Result(rep, output, existed);
        }
    }

    FileResult Result(BridgeReport rep, string file, bool existed)
    {
        string name = Quoted(Path.GetFileName(file));
        string summary = L($"Перенесено в {name}: {rep.Lines.Count}", $"Transferred to {name}: {rep.Lines.Count}")
                         + (rep.Warnings.Count == 0 ? "" : L($", замечаний: {rep.Warnings.Count}", $", warnings: {rep.Warnings.Count}"));
        return new FileResult(summary, rep.Text, rep.Warnings.Count > 0, UndoWrite(file, existed));
    }

    /// <summary>Puts back the file as it was before a write: from ".bak", or removes a file the write created.</summary>
    internal Action UndoWrite(string file, bool existed) => () =>
    {
        // SuperRack may have been started since, with this very session open.
        SuperRackRunning = _isSuperRackRunning();
        if (SuperRackRunning && Path.GetExtension(file).Equals(".sprk", StringComparison.OrdinalIgnoreCase)) throw Running();
        if (existed)
            BridgeEngine.RestoreBackup(file);
        else
        {
            File.Delete(file);
            if (_project?.Path == file) _project = null;
        }
        Reload();
    };

    // ---------------------------------------------------------------- presets

    public List<BridgePreset> Presets
    {
        get
        {
            var out_ = new List<BridgePreset>();
            for (int i = 0; i < _folderPresets.Count; i++)
                out_.Add(new BridgePreset("f" + i, BridgePresetGroup.Folder, _folderPresets[i].Name, string.Join(", ", _folderPresets[i].PluginNames)));
            var sp = SessionPresets;
            for (int i = 0; i < sp.Count; i++)
                out_.Add(new BridgePreset("s" + i, BridgePresetGroup.Session, sp[i].Name, string.Join(", ", sp[i].PluginNames)));
            foreach (var r in Racks.Where(x => x.Plugs.Count > 0))
                out_.Add(new BridgePreset("r" + r.Id, BridgePresetGroup.Rack, r.Label, string.Join(", ", r.Plugs.Select(p => p.Short))));
            return out_;
        }
    }

    List<RackPreset> SessionPresets
    {
        get
        {
            var out_ = new List<RackPreset>();
            if (_session == null) return out_;
            foreach (var up in _session.UserPresets)
            {
                if (ChainerXml.Parse(up.Xml).FirstOrDefault() is not { } p) continue;
                p.Name = up.Name;
                out_.Add(p);
            }
            return out_;
        }
    }

    RackPreset? RackPresetOf(string id)
    {
        if (id.Length < 2) return null;
        string key = id[1..];
        switch (id[0])
        {
            case 'f':
                return int.TryParse(key, out int f) && f >= 0 && f < _folderPresets.Count ? _folderPresets[f] : null;
            case 's':
                var sp = SessionPresets;
                return int.TryParse(key, out int s) && s >= 0 && s < sp.Count ? sp[s] : null;
            case 'r':
                if (!long.TryParse(key, out long rid) || Rack(rid) is not { } r) return null;
                return new RackPreset(r.Label, r.Plugs.Select(p => new RackPreset.Slot(p.Slot, p.Cc, p.Short, p.State.Bypass, p.State.Xml)).ToList());
            default:
                return null;
        }
    }

    /// <summary>Tracks of the open project, for "preset → track" and "track → preset".</summary>
    public List<BridgeTarget> TrackChoices =>
        Tracks.Select((_, i) => TrackTarget(i, false, null)).ToList();

    List<(string Name, List<WavesState> States)> Items(IEnumerable<string> ids, List<string> missing) =>
        ids.Select(RackPresetOf).OfType<RackPreset>().Select(p => (p.Name, p.States(Catalog, missing))).ToList();

    /// <summary>FX Chain files the chosen presets would overwrite.</summary>
    public List<string> FxChainConflicts(IEnumerable<string> ids) =>
        BridgeEngine.FxChainTargets(FxChainFolder, Items(ids, new List<string>())).Where(File.Exists).Select(f => Path.GetFileName(f)).ToList();

    /// <summary>Chosen presets or racks → REAPER FX Chain files in FXChains/SuperRack.</summary>
    public (FileResult Result, List<string> Files) ExportFxChains(IEnumerable<string> ids)
    {
        var missing = new List<string>();
        var files = BridgeEngine.ExportFxChains(FxChainFolder, Items(ids, missing), Catalog);
        if (files.Count == 0)
            throw new BridgeException(L("Ни одного плагина нет в REAPER", "None of the plugins is in REAPER") + (missing.Count == 0 ? "" : ": " + string.Join(", ", missing)));
        string details = string.Join("\n", files.Select(f => Path.GetFileName(f)));
        if (missing.Count > 0) details += "\n\n" + L("Нет в REAPER (VST3), пропущены:", "Not in REAPER (VST3), skipped:") + "\n" + string.Join("\n", missing);
        return (new FileResult(L($"FX Chain сохранено: {files.Count}", $"FX Chains saved: {files.Count}"), details, missing.Count > 0, null), files);
    }

    /// <summary>A preset or rack onto a track of the open project (<paramref name="trackId"/> null: a new track), written in place.</summary>
    public FileResult PresetToTrack(string presetId, string? trackId)
    {
        if (_project is not { Path: { } path } p) throw new BridgeException(L("Откройте проект REAPER", "Open a REAPER project"));
        if (RackPresetOf(presetId) is not { } preset) throw new BridgeException(L("Пресет не найден", "Preset not found"));
        var missing = new List<string>();
        var states = preset.States(Catalog, missing);
        if (states.Count == 0) throw new BridgeException(L("Ни одного плагина пресета нет в REAPER", "None of the preset's plugins is in REAPER"));
        var rack = new SrRack(-1, 0, 0, preset.Name, 2)
        {
            Plugs = states.Select((st, i) => new SrPlug(-1, i, st.Cc, st.Cc, st)).ToList(),
        };
        var tracks = Tracks;
        RppTrack? track = int.TryParse(trackId, out int ti) && ti >= 0 && ti < tracks.Count ? tracks[ti] : null;
        var rep = BridgeEngine.PullToReaper(new[] { new BridgePair(track, rack) }, p, Catalog, path);
        if (missing.Count > 0) rep.Warnings.Add(L("Нет в REAPER (VST3), пропущены:", "Not in REAPER (VST3), skipped:") + "\n" + string.Join("\n", missing));
        Reload();
        return Result(rep, path, existed: true);
    }

    /// <summary>Plugins of a track or an FX Chain file, with the name a preset made from them would get.</summary>
    public (string Name, string Plugins) PresetPlugins(BridgePresetSource source)
    {
        var (name, states, _) = StatesOf(source);
        return (name, string.Join(", ", states.Select(s => Catalog.DisplayName(s.Cc))));
    }

    (string Name, List<WavesState> States, List<string> Warnings) StatesOf(BridgePresetSource source)
    {
        switch (source)
        {
            case BridgePresetSource.Track(var id):
                var tracks = Tracks;
                if (!int.TryParse(id, out int i) || i < 0 || i >= tracks.Count) throw new BridgeException(L("Дорожка не найдена", "Track not found"));
                var t = tracks[i];
                if (t.WavesStates.Count == 0) throw new BridgeException(L($"На дорожке {Quoted(t.Name)} нет Waves VST3", $"Track {Quoted(t.Name)} has no Waves VST3"));
                return (t.Name, t.WavesStates, new List<string>());
            case BridgePresetSource.FxChain(var path):
                string name = Path.GetFileNameWithoutExtension(path);
                var warnings = new List<string>();
                var states = RfxChain.Parse(File.ReadAllText(path, System.Text.Encoding.UTF8), name, warnings);
                if (states.Count == 0) throw new BridgeException(L($"В {Quoted(name)} нет Waves VST3", $"{Quoted(name)} has no Waves VST3"));
                return (name, states, warnings);
            default:
                throw new BridgeException(L("Нет источника пресета", "No preset source"));
        }
    }

    public bool PresetFileExists(string name) => File.Exists(BridgeEngine.PresetFilePath(PresetFolder, name));

    /// <summary>Saves a rack preset as a file in the Waves preset folder, or into the open session.</summary>
    public FileResult SavePreset(BridgePresetSource source, string name, bool intoSession)
    {
        var (_, states, warnings) = StatesOf(source);
        if (intoSession)
        {
            UpdateSuperRackRunning();
            if (SuperRackRunning) throw Running();
            if (_session is not { } s) throw new BridgeException(L("Откройте сессию", "Open a session"));
            BridgeEngine.SavePresetIntoSession(name, states, s.Path, Catalog);
            Reload();
            string file = Quoted(Path.GetFileName(s.Path));
            return new FileResult(L($"Пресет {Quoted(name)} добавлен в {file}", $"Preset {Quoted(name)} added to {file}"),
                string.Join("\n", warnings), warnings.Count > 0, UndoWrite(s.Path, existed: true));
        }
        string target = BridgeEngine.PresetFilePath(PresetFolder, name);
        bool existed = File.Exists(target);
        if (existed) File.Copy(target, target + ".bak", overwrite: true);
        string written = BridgeEngine.SavePresetFile(PresetFolder, name, states, Catalog);
        RefreshPresets();
        return new FileResult(L($"Пресет {Quoted(name)} сохранён", $"Preset {Quoted(name)} saved"),
            string.Join("\n", new[] { written }.Concat(warnings)), warnings.Count > 0, () =>
            {
                if (existed) BridgeEngine.RestoreBackup(written);
                else File.Delete(written);
                RefreshPresets();
            });
    }
}
