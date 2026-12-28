import Foundation
import SQLite3

private let SQLITE_TRANSIENT = unsafeBitCast(-1, to: sqlite3_destructor_type.self)

struct BridgeError: LocalizedError {
    var message: String
    init(_ m: String) { message = m }
    var errorDescription: String? { message }
}

// MARK: - Обёртка SQLite

final class SQLiteDB {
    private var db: OpaquePointer?

    init(path: String) throws {
        if sqlite3_open_v2(path, &db, SQLITE_OPEN_READWRITE, nil) != SQLITE_OK {
            let m = db.map { String(cString: sqlite3_errmsg($0)) } ?? "?"
            sqlite3_close(db)
            throw BridgeError(L("SQLite: не открыть \(path): \(m)", "SQLite: cannot open \(path): \(m)"))
        }
    }

    deinit { close() }

    func close() {
        if db != nil { sqlite3_close(db); db = nil }
    }

    private func prepare(_ sql: String, _ binds: [Any?]) throws -> OpaquePointer? {
        var st: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &st, nil) == SQLITE_OK else {
            throw BridgeError("SQLite: \(String(cString: sqlite3_errmsg(db)))\n\(sql.prefix(200))")
        }
        for (i, b) in binds.enumerated() {
            let idx = Int32(i + 1)
            switch b {
            case let v as Int: sqlite3_bind_int64(st, idx, Int64(v))
            case let v as Int64: sqlite3_bind_int64(st, idx, v)
            case let v as Bool: sqlite3_bind_int64(st, idx, v ? 1 : 0)
            case let v as String: sqlite3_bind_text(st, idx, v, -1, SQLITE_TRANSIENT)
            default: sqlite3_bind_null(st, idx)
            }
        }
        return st
    }

    @discardableResult
    func query(_ sql: String, _ binds: [Any?] = []) throws -> [[String?]] {
        let st = try prepare(sql, binds)
        defer { sqlite3_finalize(st) }
        var rows: [[String?]] = []
        while true {
            let rc = sqlite3_step(st)
            if rc == SQLITE_DONE { break }
            guard rc == SQLITE_ROW else { throw BridgeError("SQLite: \(String(cString: sqlite3_errmsg(db)))") }
            let n = sqlite3_column_count(st)
            rows.append((0..<n).map { i in
                guard let p = sqlite3_column_text(st, i) else { return nil }
                let len = Int(sqlite3_column_bytes(st, i))
                return String(decoding: UnsafeBufferPointer(start: p, count: len), as: UTF8.self)
            })
        }
        return rows
    }

    func exec(_ sql: String, _ binds: [Any?] = []) throws { try query(sql, binds) }
}

// MARK: - Модель сессии

struct SRPlug {
    var id: Int64
    var slot: Int
    var short: String
    var cc: String
    var state: WavesState
}

final class SRRack: Identifiable, Hashable {
    let id: Int64           // chainer obj_id
    let objType: Int
    let objIndex: Int
    var name: String
    let inputs: Int
    var plugs: [SRPlug] = []

    init(id: Int64, objType: Int, objIndex: Int, name: String, inputs: Int) {
        self.id = id; self.objType = objType; self.objIndex = objIndex; self.name = name; self.inputs = inputs
    }
    static func == (a: SRRack, b: SRRack) -> Bool { a.id == b.id }
    func hash(into h: inout Hasher) { h.combine(id) }

    var label: String { name.isEmpty ? "Rack \(objIndex + 1)" : name }
    var hasDefaultName: Bool { name.isEmpty || reFirst("^(Rack \\d+)$", name) != nil }
    var isInput: Bool { objType == 0 }
    var isMono: Bool { inputs == 1 }
}

struct SRUserPreset {
    var name: String
    var xml: String
}

final class SRSession {
    let url: URL
    var racks: [SRRack] = []
    var userPresets: [SRUserPreset] = []

    /// Size and date of the file and its -wal as read, to notice that SuperRack has saved it since.
    let stamp: [String]

    init(url: URL) {
        self.url = url
        stamp = Self.stamp(url)
    }

    static func stamp(_ url: URL) -> [String] {
        ["", "-wal"].map { suffix in
            guard let a = try? FileManager.default.attributesOfItem(atPath: url.path + suffix) else { return "" }
            return "\(a[.size] ?? 0) \((a[.modificationDate] as? Date)?.timeIntervalSinceReferenceDate ?? 0)"
        }
    }

    var changedOnDisk: Bool { Self.stamp(url) != stamp }

    /// Читает копию сессии — оригинал (и его -wal/-shm) не трогаем.
    static func load(_ url: URL, catalog: WavesCatalog) throws -> SRSession {
        let s = SRSession(url: url)
        let tmp = try TempDB(copyOf: url)
        defer { tmp.remove() }
        let db = try SQLiteDB(path: tmp.path)
        defer { db.close() }
        var byID: [Int64: SRRack] = [:]
        for r in try db.query("""
            select c.obj_id, o.obj_type, o.obj_index, coalesce(sc.name,''), c.num_inputs
            from chainer c join object o on o.id=c.obj_id
            left join snapshot_chainer sc on sc.chainer_id=c.obj_id and sc.snapshot_id=-1
            where o.obj_type = 0
            order by o.obj_type, o.obj_index
            """) {
            let rack = SRRack(id: Int64(r[0] ?? "0") ?? 0, objType: Int(r[1] ?? "0") ?? 0, objIndex: Int(r[2] ?? "0") ?? 0,
                              name: r[3] ?? "", inputs: Int(r[4] ?? "2") ?? 2)
            s.racks.append(rack)
            byID[rack.id] = rack
        }
        // Только входные Rack (obj_type 0) — выходы, шины и т.п. не трогаем.
        // В базе Rack больше, чем каналов в сессии (напр. 64 входа при 16 настроенных) — лишние скрыты в SuperRack.
        if let cfg = try? db.query("select track_type, num_tracks from config_info") {
            var limit: [Int: Int] = [:]
            for r in cfg { if let k = Int(r[0] ?? ""), let v = Int(r[1] ?? "") { limit[k] = v } }
            s.racks = s.racks.filter { r in limit[r.objType].map { r.objIndex < $0 } ?? true }
            byID = byID.filter { id, _ in s.racks.contains { $0.id == id } }
        }
        var seen = Set<Int64>()
        for r in try db.query("""
            select p.id, p.chainer_id, p.slot, p.plugin_name, p.plugin_4cc, pp.preset, sp.bypass
            from plug p join snapshot_plugin sp on sp.plug_id=p.id and sp.snapshot_id=-1
            join plugin_preset pp on pp.id=sp.preset_id
            where sp.setup_type_id in (-1,0) order by p.chainer_id, p.slot, sp.setup_type_id
            """) {
            guard let pid = Int64(r[0] ?? ""), !seen.contains(pid), let cid = Int64(r[1] ?? ""), let rack = byID[cid] else { continue }
            seen.insert(pid)
            let cc = r[4] ?? ""
            let short = r[3] ?? cc
            catalog.shortNames[cc] = short
            rack.plugs.append(SRPlug(id: pid, slot: Int(r[2] ?? "0") ?? 0, short: short, cc: cc,
                                     state: WavesState(cc: cc, xml: r[5] ?? "", bypass: r[6] == "1")))
        }
        if let rows = try? db.query("select name, preset from user_presets order by name collate nocase") {
            s.userPresets = rows.map { SRUserPreset(name: $0[0] ?? "", xml: $0[1] ?? "") }
        }
        return s
    }

    var racksWithPlugins: [SRRack] { racks.filter { !$0.plugs.isEmpty } }
}

/// Временная копия базы (вместе с -wal).
final class TempDB {
    let path: String
    init(copyOf url: URL) throws {
        let fm = FileManager.default
        let dir = fm.temporaryDirectory.appendingPathComponent("wsgbridge-\(UUID().uuidString)")
        try fm.createDirectory(at: dir, withIntermediateDirectories: true)
        path = dir.appendingPathComponent("s.sprk").path
        try fm.copyItem(atPath: url.path, toPath: path)
        let wal = url.path + "-wal"
        if fm.fileExists(atPath: wal) { try? fm.copyItem(atPath: wal, toPath: path + "-wal") }
    }
    func remove() {
        try? FileManager.default.removeItem(atPath: (path as NSString).deletingLastPathComponent)
    }
}

// MARK: - Запись в сессию

/// Все изменения делаются во временной копии; в итоговый файл попадает только проверенный результат.
final class SRWriter {
    let base: URL
    private let tmp: TempDB
    private let db: SQLiteDB
    private let catalog: WavesCatalog

    init(base: URL, catalog: WavesCatalog) throws {
        self.base = base
        self.catalog = catalog
        tmp = try TempDB(copyOf: base)
        db = try SQLiteDB(path: tmp.path)
        try db.exec("pragma foreign_keys=off")
        try db.exec("begin")
    }

    private func putPreset(_ xml: String) throws -> Int64 {
        let h = SHA3.hex256(xml)
        try db.exec("insert or ignore into plugin_preset(hash, ref_count, preset) values (?,0,?)", [h, xml])
        guard let id = try db.query("select id from plugin_preset where hash=?", [h]).first?[0].flatMap({ Int64($0) }) else {
            throw BridgeError(L("не удалось записать пресет", "could not write the preset"))
        }
        return id
    }

    func updateSettings(rack: SRRack, states: [WavesState]) throws {
        for (p, st) in zip(rack.plugs, states) {
            let pre = try putPreset(st.xml)
            try db.exec("update snapshot_plugin set preset_id=?, bypass=? where plug_id=? and snapshot_id=-1",
                        [pre, st.bypass, p.id])
        }
    }

    func rebuild(rack: SRRack, states: [WavesState]) throws {
        for p in rack.plugs {
            try db.exec("delete from snapshot_plugin where plug_id=?", [p.id])
            try db.exec("delete from plug_sidechain where plug_id=?", [p.id])
            try? db.exec("update hot_plug set plug_id=-1 where plug_id=?", [p.id])
            for k in 1...12 {
                try? db.exec("update snapshot_hot_plugins set hp_\(k)_plug_id=-1 where hp_\(k)_plug_id=?", [p.id])
            }
        }
        try db.exec("delete from plug where chainer_id=?", [rack.id])
        for (slot, st) in states.enumerated() {
            let pre = try putPreset(st.xml)
            try db.exec("""
                insert into plug(chainer_id, slot, plugin_name, plugin_4cc, additional_info, disabled, recall_safe,
                                 side_chain, hot_plugin, vendor_name, plug_role, ignore_latency)
                values (?, ?, ?, ?, '', 0, 0, 0, -1, 'Waves', 0, 0)
                """, [rack.id, slot, catalog.shortName(st.cc), st.cc])
            try db.exec("""
                insert into snapshot_plugin(plug_id, preset_id, snapshot_id, setup_type_id, bypass, mute)
                select (select max(id) from plug), ?, id, -1, ?, 0 from snapshot
                """, [pre, st.bypass])
        }
        try db.exec("update snapshot_chainer set selected_slot=? where chainer_id=?", [states.isEmpty ? -1 : 0, rack.id])
    }

    func rename(rack: SRRack, to name: String) throws {
        try db.exec("update snapshot_chainer set name=? where chainer_id=?", [String(name.prefix(31)), rack.id])
    }

    func upsertUserPreset(name: String, xml: String) throws {
        try db.exec("insert or replace into user_presets(name, preset) values (?, ?)", [name, xml])
    }

    /// Проверить и записать. Если out == base — старая версия сохраняется как .sprk.bak.
    func finish(to out: URL) throws {
        let fm = FileManager.default
        defer { db.close(); tmp.remove() }
        try db.exec("commit")
        guard try db.query("pragma integrity_check").first?[0] == "ok" else {
            throw BridgeError(L("Проверка целостности базы не пройдена, ничего не записано", "Database integrity check failed, nothing written"))
        }
        _ = try? db.query("pragma wal_checkpoint(TRUNCATE)")
        db.close()
        if out.standardizedFileURL == base.standardizedFileURL {
            try Self.backUp(base)
        }
        let staging = out.path + ".writing"
        try? fm.removeItem(atPath: staging)
        try fm.copyItem(atPath: tmp.path, toPath: staging)
        if fm.fileExists(atPath: out.path) { try fm.removeItem(atPath: out.path) }
        try fm.moveItem(atPath: staging, toPath: out.path)
        try? fm.removeItem(atPath: out.path + "-wal")
        try? fm.removeItem(atPath: out.path + "-shm")
    }

    /// Keeps the session as `.bak`, with what a crashed SuperRack left in its -wal: one file is all
    /// that is put back, and the -wal goes after the write.
    static func backUp(_ url: URL) throws {
        let fm = FileManager.default
        let copy = try TempDB(copyOf: url)
        defer { copy.remove() }
        if fm.fileExists(atPath: copy.path + "-wal") {
            let db = try SQLiteDB(path: copy.path)
            _ = try db.query("pragma wal_checkpoint(TRUNCATE)")
            db.close()
        }
        let bak = url.path + ".bak"
        try? fm.removeItem(atPath: bak)
        try fm.copyItem(atPath: copy.path, toPath: bak)
    }

    func cancel() {
        try? db.exec("rollback")
        db.close()
        tmp.remove()
    }
}
