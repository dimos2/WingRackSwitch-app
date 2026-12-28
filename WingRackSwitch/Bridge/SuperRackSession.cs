using System.Text;
using Microsoft.Data.Sqlite;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Bridge;

/// <summary>A small SQLite wrapper: "?" placeholders bound in order, every value read back as text.</summary>
sealed class SqliteDb : IDisposable
{
    SqliteConnection? _db;

    public SqliteDb(string path)
    {
        // No pooling: a pooled connection keeps the file open, and the temporary copy could not be removed.
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
        var db = new SqliteConnection(cs);
        try
        {
            db.Open();
        }
        catch (SqliteException e)
        {
            db.Dispose();
            throw new BridgeException(L($"SQLite: не открыть {path}: {e.Message}", $"SQLite: cannot open {path}: {e.Message}"));
        }
        _db = db;
    }

    public void Dispose() => Close();

    public void Close()
    {
        _db?.Dispose();
        _db = null;
    }

    SqliteCommand Prepare(string sql, object?[] binds)
    {
        if (_db == null) throw new BridgeException("SQLite: closed");
        // Microsoft.Data.Sqlite binds by name, so each "?" becomes $p1, $p2, …
        var text = new StringBuilder();
        int n = 0;
        foreach (char c in sql)
        {
            if (c == '?') text.Append("$p").Append(++n);
            else text.Append(c);
        }
        var cmd = _db.CreateCommand();
        cmd.CommandText = text.ToString();
        for (int i = 0; i < binds.Length; i++)
        {
            object value = binds[i] switch
            {
                null => DBNull.Value,
                bool b => b ? 1L : 0L,
                int v => (long)v,
                long v => v,
                string s => s,
                var other => other.ToString() ?? "",
            };
            cmd.Parameters.AddWithValue("$p" + (i + 1), value);
        }
        return cmd;
    }

    public List<string?[]> Query(string sql, params object?[] binds)
    {
        using var cmd = Prepare(sql, binds);
        var rows = new List<string?[]>();
        try
        {
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var row = new string?[r.FieldCount];
                for (int i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetString(i);
                rows.Add(row);
            }
        }
        catch (SqliteException e)
        {
            throw new BridgeException($"SQLite: {e.Message}\n{(sql.Length > 200 ? sql[..200] : sql)}");
        }
        return rows;
    }

    public void Exec(string sql, params object?[] binds) => Query(sql, binds);

    /// <summary>Like <see cref="Exec"/>, for tables an older session may not have.</summary>
    public void TryExec(string sql, params object?[] binds)
    {
        try
        {
            Exec(sql, binds);
        }
        catch (BridgeException)
        {
        }
    }
}

sealed record SrPlug(long Id, int Slot, string Short, string Cc, WavesState State);

/// <summary>An input rack of a SuperRack session.</summary>
sealed class SrRack
{
    /// <summary>The chainer's obj_id.</summary>
    public long Id { get; }
    public int ObjType { get; }
    public int ObjIndex { get; }
    public string Name { get; set; }
    public int Inputs { get; }
    public List<SrPlug> Plugs { get; set; } = new();

    public SrRack(long id, int objType, int objIndex, string name, int inputs)
    {
        Id = id;
        ObjType = objType;
        ObjIndex = objIndex;
        Name = name;
        Inputs = inputs;
    }

    public string Label => Name.Length == 0 ? $"Rack {ObjIndex + 1}" : Name;
    public bool HasDefaultName => Name.Length == 0 || Bytes.ReFirst(@"^(Rack \d+)$", Name) != null;
    public bool IsInput => ObjType == 0;
    public bool IsMono => Inputs == 1;
}

sealed record SrUserPreset(string Name, string Xml);

/// <summary>What the transfer needs of a .sprk session: its input racks, their plugins and the session's rack presets.</summary>
sealed class SrSession
{
    public string Path { get; }
    public List<SrRack> Racks { get; } = new();
    public List<SrUserPreset> UserPresets { get; } = new();

    /// <summary>Size and date of the file and its -wal as read, to notice that SuperRack has saved it since.</summary>
    readonly string _stamp;

    SrSession(string path)
    {
        Path = path;
        _stamp = Stamp(path);
    }

    static string Stamp(string path) => string.Join("|", new[] { path, path + "-wal" }.Select(p => new FileInfo(p))
        .Select(f => f.Exists ? $"{f.Length} {f.LastWriteTimeUtc.Ticks}" : ""));

    public bool ChangedOnDisk
    {
        get
        {
            try
            {
                return Stamp(Path) != _stamp;
            }
            catch (IOException)
            {
                // Gone between the two looks.
                return true;
            }
        }
    }

    static long L64(string? s) => long.TryParse(s, out long v) ? v : 0;
    static int I32(string? s, int fallback = 0) => int.TryParse(s, out int v) ? v : fallback;

    /// <summary>Reads a copy of the session: the original (and its -wal/-shm) stays untouched.</summary>
    public static SrSession Load(string path, WavesCatalog catalog)
    {
        // Before the copy: a save during it counts as a change.
        var s = new SrSession(path);
        using var tmp = new TempDb(path);
        using var db = new SqliteDb(tmp.Path);
        foreach (var r in db.Query("""
            select c.obj_id, o.obj_type, o.obj_index, coalesce(sc.name,''), c.num_inputs
            from chainer c join object o on o.id=c.obj_id
            left join snapshot_chainer sc on sc.chainer_id=c.obj_id and sc.snapshot_id=-1
            where o.obj_type = 0
            order by o.obj_type, o.obj_index
            """))
            s.Racks.Add(new SrRack(L64(r[0]), I32(r[1]), I32(r[2]), r[3] ?? "", I32(r[4], 2)));
        // Only input racks (obj_type 0); outputs, buses and the rest stay alone. The database has more
        // racks than the session has channels (64 inputs with 16 set up, say); SuperRack hides the rest.
        try
        {
            var limit = new Dictionary<int, int>();
            foreach (var r in db.Query("select track_type, num_tracks from config_info"))
                if (int.TryParse(r[0], out int k) && int.TryParse(r[1], out int v)) limit[k] = v;
            s.Racks.RemoveAll(r => limit.TryGetValue(r.ObjType, out int max) && r.ObjIndex >= max);
        }
        catch (BridgeException)
        {
        }
        var byId = s.Racks.ToDictionary(r => r.Id);
        var seen = new HashSet<long>();
        foreach (var r in db.Query("""
            select p.id, p.chainer_id, p.slot, p.plugin_name, p.plugin_4cc, pp.preset, sp.bypass
            from plug p join snapshot_plugin sp on sp.plug_id=p.id and sp.snapshot_id=-1
            join plugin_preset pp on pp.id=sp.preset_id
            where sp.setup_type_id in (-1,0) order by p.chainer_id, p.slot, sp.setup_type_id
            """))
        {
            if (!long.TryParse(r[0], out long pid) || seen.Contains(pid) || !long.TryParse(r[1], out long cid) || !byId.TryGetValue(cid, out var rack)) continue;
            seen.Add(pid);
            string cc = r[4] ?? "";
            string shortName = r[3] ?? cc;
            catalog.ShortNames[cc] = shortName;
            rack.Plugs.Add(new SrPlug(pid, I32(r[2]), shortName, cc, new WavesState(cc, r[5] ?? "", r[6] == "1")));
        }
        try
        {
            foreach (var r in db.Query("select name, preset from user_presets order by name collate nocase"))
                s.UserPresets.Add(new SrUserPreset(r[0] ?? "", r[1] ?? ""));
        }
        catch (BridgeException)
        {
        }
        return s;
    }

    public IEnumerable<SrRack> RacksWithPlugins => Racks.Where(r => r.Plugs.Count > 0);
}

/// <summary>A temporary copy of a database, with its -wal.</summary>
sealed class TempDb : IDisposable
{
    public string Path { get; }
    readonly string _dir;

    public TempDb(string source)
    {
        _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wsgbridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Path = System.IO.Path.Combine(_dir, "s.sprk");
        File.Copy(source, Path);
        if (File.Exists(source + "-wal")) TryIo(() => File.Copy(source + "-wal", Path + "-wal"));
    }

    static void TryIo(Action a)
    {
        try
        {
            a();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => TryIo(() => Directory.Delete(_dir, true));
}

/// <summary>Changes to a session. All of them go into a temporary copy; only a checked result reaches the file.</summary>
sealed class SrWriter
{
    public string Base { get; }
    readonly TempDb _tmp;
    readonly SqliteDb _db;
    readonly WavesCatalog _catalog;

    public SrWriter(string basePath, WavesCatalog catalog)
    {
        Base = basePath;
        _catalog = catalog;
        _tmp = new TempDb(basePath);
        try
        {
            _db = new SqliteDb(_tmp.Path);
            _db.Exec("pragma foreign_keys=off");
            _db.Exec("begin");
        }
        catch
        {
            _db?.Close();
            _tmp.Dispose();
            throw;
        }
    }

    long PutPreset(string xml)
    {
        string h = Sha3.Hex256(xml);
        _db.Exec("insert or ignore into plugin_preset(hash, ref_count, preset) values (?,0,?)", h, xml);
        var rows = _db.Query("select id from plugin_preset where hash=?", h);
        if (rows.Count == 0 || !long.TryParse(rows[0][0], out long id))
            throw new BridgeException(L("не удалось записать пресет", "could not write the preset"));
        return id;
    }

    public void UpdateSettings(SrRack rack, IReadOnlyList<WavesState> states)
    {
        foreach (var (p, st) in rack.Plugs.Zip(states))
        {
            long pre = PutPreset(st.Xml);
            _db.Exec("update snapshot_plugin set preset_id=?, bypass=? where plug_id=? and snapshot_id=-1", pre, st.Bypass, p.Id);
        }
    }

    public void Rebuild(SrRack rack, IReadOnlyList<WavesState> states)
    {
        foreach (var p in rack.Plugs)
        {
            _db.Exec("delete from snapshot_plugin where plug_id=?", p.Id);
            _db.Exec("delete from plug_sidechain where plug_id=?", p.Id);
            _db.TryExec("update hot_plug set plug_id=-1 where plug_id=?", p.Id);
            for (int k = 1; k <= 12; k++)
                _db.TryExec($"update snapshot_hot_plugins set hp_{k}_plug_id=-1 where hp_{k}_plug_id=?", p.Id);
        }
        _db.Exec("delete from plug where chainer_id=?", rack.Id);
        for (int slot = 0; slot < states.Count; slot++)
        {
            var st = states[slot];
            long pre = PutPreset(st.Xml);
            _db.Exec("""
                insert into plug(chainer_id, slot, plugin_name, plugin_4cc, additional_info, disabled, recall_safe,
                                 side_chain, hot_plugin, vendor_name, plug_role, ignore_latency)
                values (?, ?, ?, ?, '', 0, 0, 0, -1, 'Waves', 0, 0)
                """, rack.Id, slot, _catalog.ShortName(st.Cc), st.Cc);
            _db.Exec("""
                insert into snapshot_plugin(plug_id, preset_id, snapshot_id, setup_type_id, bypass, mute)
                select (select max(id) from plug), ?, id, -1, ?, 0 from snapshot
                """, pre, st.Bypass);
        }
        _db.Exec("update snapshot_chainer set selected_slot=? where chainer_id=?", states.Count == 0 ? -1 : 0, rack.Id);
    }

    public void Rename(SrRack rack, string name) =>
        _db.Exec("update snapshot_chainer set name=? where chainer_id=?", Bytes.Prefix(name, 31), rack.Id);

    public void UpsertUserPreset(string name, string xml) =>
        _db.Exec("insert or replace into user_presets(name, preset) values (?, ?)", name, xml);

    /// <summary>Checks and writes the result to <paramref name="output"/>. Over <see cref="Base"/>, the old file stays as .sprk.bak.</summary>
    public void Finish(string output)
    {
        try
        {
            _db.Exec("commit");
            var ok = _db.Query("pragma integrity_check");
            if (ok.Count == 0 || ok[0][0] != "ok")
                throw new BridgeException(L("Проверка целостности базы не пройдена, ничего не записано", "Database integrity check failed, nothing written"));
            try
            {
                _db.Query("pragma wal_checkpoint(TRUNCATE)");
            }
            catch (BridgeException)
            {
            }
            _db.Close();
            if (SamePath(output, Base)) BackUp(Base);
            string staging = output + ".writing";
            File.Copy(_tmp.Path, staging, overwrite: true);
            File.Move(staging, output, overwrite: true);
            foreach (string extra in new[] { output + "-wal", output + "-shm" })
                if (File.Exists(extra)) File.Delete(extra);
        }
        finally
        {
            _db.Close();
            _tmp.Dispose();
        }
    }

    /// <summary>
    /// Keeps the session as ".bak", with what a crashed SuperRack left in its -wal: one file is all
    /// that is put back, and the -wal goes after the write.
    /// </summary>
    internal static void BackUp(string path)
    {
        using var copy = new TempDb(path);
        if (File.Exists(copy.Path + "-wal"))
        {
            using var db = new SqliteDb(copy.Path);
            db.Query("pragma wal_checkpoint(TRUNCATE)");
        }
        File.Copy(copy.Path, path + ".bak", overwrite: true);
    }

    public void Cancel()
    {
        try
        {
            _db.Exec("rollback");
        }
        catch (BridgeException)
        {
        }
        _db.Close();
        _tmp.Dispose();
    }

    static bool SamePath(string a, string b) =>
        string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
