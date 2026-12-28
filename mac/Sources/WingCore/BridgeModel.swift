import AppKit
import Foundation

/// Which way the plugins go.
public enum BridgeDirection: String, CaseIterable {
    case toSuperRack, toReaper
}

/// One line of the pair list: where the plugins come from, where they go and what will happen.
public struct BridgeRow: Identifiable, Equatable {
    public let id: String
    public let source: String
    public let plugins: String
    public let target: String
    /// Waves plugins the target has now, which the transfer replaces.
    public let targetPlugins: String
    /// What the transfer does here, in a word or two.
    public let status: String
    /// What else happens or goes wrong: a rename, plugins with no mono/stereo or VST3 version.
    public let note: String
    /// The target's plugins change, not only their settings.
    public let rebuild: Bool
    /// Something will not go as asked: no target, a plugin missing in REAPER, no mono version.
    public let warning: Bool
    public let included: Bool
    /// There is something to move and somewhere to put it.
    public let active: Bool
}

/// A rack or track a row can be paired with: a tile in the target picker, a line in a menu.
public struct BridgeTarget: Identifiable, Equatable {
    public let id: String
    /// Its place in the session or project; "M" for the master track.
    public let number: String
    public let title: String
    public let detail: String
    public let selected: Bool
    /// The other row that goes here now.
    public let owner: String?
    /// It has plugins already.
    public let filled: Bool
    public let stereo: Bool
}

public enum BridgePresetGroup {
    case folder, session, rack
}

/// A rack preset from the Waves folder or the session, or a session rack used as one.
public struct BridgePreset: Identifiable, Equatable {
    public let id: String
    public let group: BridgePresetGroup
    public let name: String
    public let plugins: String
}

/// The outcome of a write, for the status line; `undo` puts the previous file back.
public struct BridgeResult {
    public let summary: String
    public let details: String
    public let warning: Bool
    public let undo: (() throws -> Void)?
}

/// Where a new rack preset comes from.
public enum BridgePresetSource {
    case track(String)
    case fxChain(URL)
}

/// The REAPER ⇄ SuperRack tab: an open project and session, the pairs for each direction and
/// the writes. It works on files, so SuperRack must be closed while it writes a session.
public final class BridgeModel: ObservableObject {
    @Published public var direction = BridgeDirection.toSuperRack
    /// Grows on every open, close and reread, so views built from the files can start afresh.
    @Published public private(set) var generation = 0
    @Published public private(set) var superRackRunning = false
    @Published private(set) var folderPresets: [RackPreset] = []

    @Published private(set) var project: RppProject?
    @Published private(set) var session: SRSession?
    /// Towards SuperRack: track index in the project → rack id. A track not here goes nowhere.
    @Published private var rackFor: [Int: Int64] = [:]
    /// Towards REAPER: rack id → track index. A rack not here becomes a new track.
    @Published private var trackFor: [Int64: Int] = [:]
    @Published private var excluded: [BridgeDirection: Set<String>] = [:]

    private var catalogStore: WavesCatalog?
    var catalog: WavesCatalog {
        if let c = catalogStore { return c }
        let c = WavesCatalog()
        catalogStore = c
        return c
    }

    private var observers: [NSObjectProtocol] = []

    public static let superRackBundles = ["com.WavesAudio.SuperRack-SoundGrid", "com.WavesAudio.SuperRack-Performer"]

    public init() {
        superRackRunning = Self.isSuperRackRunning()
        let nc = NSWorkspace.shared.notificationCenter
        for name in [NSWorkspace.didLaunchApplicationNotification, NSWorkspace.didTerminateApplicationNotification] {
            observers.append(nc.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                self?.superRackChanged(running: Self.isSuperRackRunning())
            })
        }
    }

    deinit {
        for o in observers { NSWorkspace.shared.notificationCenter.removeObserver(o) }
    }

    /// SuperRack may have saved the open session before it quit: read it again.
    func superRackChanged(running: Bool) {
        let quit = superRackRunning && !running
        superRackRunning = running
        guard quit, let s = session, s.changedOnDisk else { return }
        // If it cannot be read now, a transfer still notices the change and refuses.
        if let new = try? SRSession.load(s.url, catalog: catalog) { replaceFiles(project: project, session: new) }
    }

    static func isSuperRackRunning() -> Bool {
        NSWorkspace.shared.runningApplications.contains { app in
            superRackBundles.contains(app.bundleIdentifier ?? "")
        }
    }

    /// "SoundGrid" or "Performer" for the SuperRack running on this computer; nil when it runs elsewhere.
    static func superRackEdition() -> String? {
        for app in NSWorkspace.shared.runningApplications {
            switch app.bundleIdentifier {
            case "com.WavesAudio.SuperRack-SoundGrid": return "SoundGrid"
            case "com.WavesAudio.SuperRack-Performer": return "Performer"
            default: continue
            }
        }
        return nil
    }

    // MARK: files

    public var projectURL: URL? { project?.url }
    public var sessionURL: URL? { session?.url }
    public var hasProject: Bool { project != nil }
    public var hasSession: Bool { session != nil }

    public static var sessionsFolder: URL {
        for p in ["/Users/Shared/Waves/SuperRack SoundGrid/Sessions", "/Users/Shared/Waves/SuperRack Performer/Sessions"]
        where FileManager.default.fileExists(atPath: p) { return URL(fileURLWithPath: p) }
        return URL(fileURLWithPath: "/Users/Shared/Waves")
    }

    public static var fxChainFolder: URL { RfxChain.folder }
    public static var presetFolder: URL { RackPreset.folder }

    public func openProject(_ url: URL) throws {
        project = try RppProject.load(url)
        remap()
        generation += 1
    }

    public func openSession(_ url: URL) throws {
        guard url.pathExtension.lowercased() == "sprk" else {
            throw BridgeError(L("Нужна сохранённая сессия .sprk", "A saved .sprk session is needed"))
        }
        session = try SRSession.load(url, catalog: catalog)
        remap()
        generation += 1
    }

    public func closeProject() {
        project = nil
        remap()
        generation += 1
    }

    public func closeSession() {
        session = nil
        remap()
        generation += 1
    }

    /// Reads both files again, keeping the pairs that still make sense.
    public func reload() throws {
        let p = try project?.url.map(RppProject.load) ?? project
        let s = try session.map { try SRSession.load($0.url, catalog: catalog) }
        folderPresets = RackPreset.loadFolder()
        replaceFiles(project: p, session: s)
    }

    /// The same files read again: the pairs stay with their tracks and racks.
    func replaceFiles(project p: RppProject?, session s: SRSession?) {
        let trackAt = Self.sameTracks(tracks, p?.tracks ?? [])
        let rackAt = Self.sameRacks(racks, s?.racks ?? [])
        project = p
        session = s
        var toRack: [Int: Int64] = [:]
        for (t, r) in rackFor { if let t = trackAt[t], let r = rackAt[r] { toRack[t] = r } }
        rackFor = toRack
        var toTrack: [Int64: Int] = [:]
        for (r, t) in trackFor { if let t = trackAt[t], let r = rackAt[r] { toTrack[r] = t } }
        trackFor = toTrack
        excluded = [
            .toSuperRack: Set((excluded[.toSuperRack] ?? []).compactMap { Int($0.dropFirst()).flatMap { trackAt[$0] }.map { "t\($0)" } }),
            .toReaper: Set((excluded[.toReaper] ?? []).compactMap { Int64($0.dropFirst()).flatMap { rackAt[$0] }.map { "r\($0)" } }),
        ]
        reconcile()
        generation += 1
    }

    /// Where each track is after a reread: by its GUID, else by a name only one track has.
    static func sameTracks(_ old: [RppTrack], _ new: [RppTrack]) -> [Int: Int] {
        func only(_ list: [RppTrack], _ same: (RppTrack) -> Bool) -> Int? {
            let found = list.indices.filter { same(list[$0]) }
            return found.count == 1 ? found[0] : nil
        }
        var out: [Int: Int] = [:]
        for (i, t) in old.enumerated() {
            if t.isMaster {
                out[i] = only(new) { $0.isMaster }
            } else if !t.guid.isEmpty, let n = only(new, { $0.guid == t.guid }) {
                out[i] = n
            } else if only(old, { !$0.isMaster && $0.name == t.name }) != nil,
                      let n = only(new, { $0.name == t.name && !$0.isMaster }), !old.contains(where: { !$0.guid.isEmpty && $0.guid == new[n].guid }) {
                out[i] = n
            }
        }
        return out
    }

    /// Which rack each one is after a reread: the same id in the same place or with the same name,
    /// else a name only one rack has.
    static func sameRacks(_ old: [SRRack], _ new: [SRRack]) -> [Int64: Int64] {
        var out: [Int64: Int64] = [:]
        for r in old {
            if let n = new.first(where: { $0.id == r.id }), n.objIndex == r.objIndex || n.label == r.label {
                out[r.id] = n.id
            } else if !r.hasDefaultName, old.filter({ $0.label == r.label }).count == 1 {
                let named = new.filter { $0.label == r.label }
                if named.count == 1 { out[r.id] = named[0].id }
            }
        }
        return out
    }

    public func swapDirection() {
        direction = direction == .toSuperRack ? .toReaper : .toSuperRack
    }

    public func refreshPresets() {
        folderPresets = RackPreset.loadFolder()
    }

    /// Pairs from scratch, by name. In a new session, with no plugins in any rack, the other tracks
    /// take the unnamed racks in order.
    public func remap() {
        rackFor = [:]
        trackFor = [:]
        excluded = [:]
        for p in Bridge.autoPairs(tracks: tracks.map(\.name), racks: racks.map(\.label)) {
            rackFor[p.track] = racks[p.rack].id
            trackFor[racks[p.rack].id] = p.track
        }
        if racks.allSatisfy({ $0.plugs.isEmpty }) { pairInOrder() }
        folderPresets = RackPreset.loadFolder()
    }

    /// Checked tracks without a rack → empty unnamed racks nobody took, both in order.
    var orderPairs: [(track: Int, rack: SRRack)] {
        let ex = excluded[.toSuperRack] ?? []
        let ts = tracks.indices.filter { !tracks[$0].isMaster && !tracks[$0].wavesStates.isEmpty && rackFor[$0] == nil && !ex.contains("t\($0)") }
        let taken = Set(rackFor.values)
        let rs = racks.filter { $0.isInput && $0.plugs.isEmpty && $0.hasDefaultName && !taken.contains($0.id) }
        return Bridge.orderPairs(tracks: ts.map(isStereo), racks: rs.map { !$0.isMono }).map { (ts[$0.track], rs[$0.rack]) }
    }

    /// By the recording input; without one, by the plugins.
    func isStereo(_ track: Int) -> Bool {
        tracks[track].stereoInput ?? tracks[track].wavesStates.contains { catalog.width($0.cc) == .stereo }
    }

    public var canPairInOrder: Bool { direction == .toSuperRack && !orderPairs.isEmpty }

    public func pairInOrder() {
        for p in orderPairs { rackFor[p.track] = p.rack.id }
    }

    /// After a reread: drop pairs whose track or rack is gone; a rack still headed for a new track
    /// takes the track of its name, which a transfer to REAPER has just created.
    func reconcile() {
        let tracks = project?.tracks ?? []
        let rackIds = Set((session?.racks ?? []).map(\.id))
        rackFor = rackFor.filter { tracks.indices.contains($0.key) && rackIds.contains($0.value) }
        trackFor = trackFor.filter { rackIds.contains($0.key) && tracks.indices.contains($0.value) }
        let used = Set(trackFor.values)
        for r in session?.racks ?? [] where !r.plugs.isEmpty && trackFor[r.id] == nil {
            if let i = tracks.indices.first(where: { !used.contains($0) && !tracks[$0].isMaster && tracks[$0].name.matchKey == r.label.matchKey }) {
                trackFor[r.id] = i
            }
        }
    }

    // MARK: rows

    var tracks: [RppTrack] { project?.tracks ?? [] }
    var racks: [SRRack] { session?.racks ?? [] }

    func rack(_ id: Int64?) -> SRRack? { id.flatMap { id in racks.first { $0.id == id } } }

    func names(_ ccs: [String]) -> String { ccs.map { catalog.shortName($0) }.joined(separator: ", ") }

    public var rows: [BridgeRow] {
        let ex = excluded[direction] ?? []
        switch direction {
        case .toSuperRack:
            return tracks.indices.filter { !tracks[$0].wavesStates.isEmpty }.map { i in
                let t = tracks[i]
                let id = "t\(i)"
                let r = rack(rackFor[i])
                var status: String
                var notes: [String] = []
                var warning = false
                var rebuild = false
                if let r = r {
                    let (states, unfit) = Bridge.fit(t.wavesStates, to: r, catalog: catalog)
                    let same = r.plugs.map(\.cc) == states.map(\.cc)
                    rebuild = !same
                    status = same ? L("настройки", "settings")
                        : r.plugs.isEmpty ? L("новая цепочка", "new chain")
                        : L("замена цепочки", "chain replaced")
                    if r.hasDefaultName { notes.append(L("Rack станет \(quoted(String(t.name.prefix(31))))", "rack becomes \(quoted(String(t.name.prefix(31))))")) }
                    if !unfit.isEmpty {
                        warning = true
                        notes.append(L("нет \(r.isMono ? "mono" : "stereo")-версии: ", "no \(r.isMono ? "mono" : "stereo") version: ") + unfit.joined(separator: ", "))
                    }
                } else {
                    status = session == nil ? L("сессия не открыта", "no session open") : L("нет пары", "no pair")
                    warning = true
                }
                return BridgeRow(id: id, source: t.name, plugins: names(t.wavesStates.map(\.cc)),
                                 target: r?.label ?? "—", targetPlugins: r.map { names($0.plugs.map(\.cc)) } ?? "",
                                 status: status, note: notes.joined(separator: " · "),
                                 rebuild: rebuild, warning: warning,
                                 included: !ex.contains(id), active: r != nil)
            }
        case .toReaper:
            return racks.filter { !$0.plugs.isEmpty }.map { r in
                let id = "r\(r.id)"
                let ti = trackFor[r.id]
                let t = ti.map { tracks[$0] }
                let ccs = r.plugs.map(\.cc)
                let missing = r.plugs.filter { catalog.vst3[$0.cc] == nil }.map(\.short)
                let kept = ccs.filter { catalog.vst3[$0] != nil }
                var status: String
                if let t = t {
                    let have = t.wavesStates.map(\.cc)
                    status = have == kept ? L("настройки", "settings")
                        : have.isEmpty ? L("добавит плагины", "adds plugins")
                        : L("замена Waves", "Waves replaced")
                } else {
                    status = project == nil ? L("новый проект", "new project") : L("новая дорожка", "new track")
                }
                let note = missing.isEmpty ? "" : L("нет в REAPER: ", "not in REAPER: ") + missing.joined(separator: ", ")
                return BridgeRow(id: id, source: r.label, plugins: names(ccs),
                                 target: t?.name ?? L("Новая дорожка", "New track"),
                                 targetPlugins: t.map { names($0.wavesStates.map(\.cc)) } ?? "",
                                 status: status, note: note, rebuild: t.map { $0.wavesStates.map(\.cc) != kept } ?? true,
                                 warning: !missing.isEmpty, included: !ex.contains(id), active: !kept.isEmpty)
            }
        }
    }

    public func toggle(_ rowId: String) {
        var ex = excluded[direction] ?? []
        if ex.contains(rowId) { ex.remove(rowId) } else { ex.insert(rowId) }
        excluded[direction] = ex
    }

    public func setAll(_ on: Bool) {
        excluded[direction] = on ? [] : Set(rows.map(\.id))
    }

    /// The tiles a click on the row's target offers; no pair at all is `setTarget(rowId, "")`.
    public func targets(for rowId: String) -> [BridgeTarget] {
        switch direction {
        case .toSuperRack:
            guard let i = Int(rowId.dropFirst()) else { return [] }
            let current = rackFor[i]
            let owner = Dictionary(rackFor.map { ($0.value, $0.key) }, uniquingKeysWith: { a, _ in a })
            return racks.filter(\.isInput).map { r in
                BridgeTarget(id: "\(r.id)", number: "\(r.objIndex + 1)", title: r.label,
                             detail: (r.isMono ? "mono" : "stereo") + " · " + (r.plugs.isEmpty ? L("пусто", "empty") : names(r.plugs.map(\.cc))),
                             selected: current == r.id, owner: owner[r.id].flatMap { $0 == i ? nil : tracks[$0].name },
                             filled: !r.plugs.isEmpty, stereo: !r.isMono)
            }
        case .toReaper:
            guard let rid = Int64(rowId.dropFirst()) else { return [] }
            let current = trackFor[rid]
            let owner = Dictionary(trackFor.map { ($0.value, $0.key) }, uniquingKeysWith: { a, _ in a })
            return tracks.indices.map { i in
                trackTarget(i, selected: current == i, owner: owner[i].flatMap { $0 == rid ? nil : rack($0)?.label })
            }
        }
    }

    func trackTarget(_ i: Int, selected: Bool, owner: String?) -> BridgeTarget {
        let t = tracks[i]
        let number = tracks[...i].filter { !$0.isMaster }.count
        return BridgeTarget(id: "\(i)", number: t.isMaster ? "M" : "\(number)", title: t.name,
                            detail: t.wavesStates.isEmpty ? L("без Waves", "no Waves") : names(t.wavesStates.map(\.cc)),
                            selected: selected, owner: owner, filled: !t.wavesStates.isEmpty, stereo: t.stereoInput == true)
    }

    /// Pairs the row with the chosen target; the row that had it gets this row's old one.
    public func setTarget(_ rowId: String, _ targetId: String) {
        switch direction {
        case .toSuperRack:
            guard let i = Int(rowId.dropFirst()) else { return }
            if let r = Int64(targetId) {
                let old = rackFor[i]
                for (k, v) in rackFor where v == r && k != i { rackFor[k] = old }
                rackFor[i] = r
            } else {
                rackFor[i] = nil
            }
        case .toReaper:
            guard let rid = Int64(rowId.dropFirst()) else { return }
            if let t = Int(targetId) {
                let old = trackFor[rid]
                for (k, v) in trackFor where v == t && k != rid { trackFor[k] = old }
                trackFor[rid] = t
            } else {
                trackFor[rid] = nil
            }
        }
    }

    /// How many checked pairs "Transfer" would write.
    public var transferCount: Int { activeRowIds.count }

    var activeRowIds: Set<String> { Set(rows.filter { $0.included && $0.active }.map(\.id)) }

    /// Whether "Transfer" has anything to do.
    public var canTransfer: Bool {
        guard !superRackRunning, !activeRowIds.isEmpty else { return false }
        return direction == .toReaper || (project != nil && session != nil)
    }

    // MARK: transfer

    /// Writes the checked pairs into the session or the project, in place, keeping the old file as
    /// `.bak`. Towards REAPER without an open project, `newProject` is the file to create.
    public func transfer(newProject: URL? = nil) throws -> BridgeResult {
        guard !superRackRunning else { throw BridgeError(L("SuperRack запущен", "SuperRack is running")) }
        // Pairs, chains and settings on the screen come from the files as they were read.
        if let s = session, s.changedOnDisk { throw Bridge.changed(s.url) }
        if let p = project, let url = p.url, try p.changedOnDisk() { throw Bridge.changed(url) }
        let ids = activeRowIds
        switch direction {
        case .toSuperRack:
            guard let s = session, project != nil else { throw BridgeError(L("Откройте проект и сессию", "Open a project and a session")) }
            var pairs: [BridgePair] = []
            for (i, t) in tracks.enumerated() where ids.contains("t\(i)") {
                pairs.append(BridgePair(track: t, rack: rack(rackFor[i])))
            }
            let rep = try Bridge.pushToSuperRack(pairs: pairs, session: s, catalog: catalog, out: s.url)
            try reload()
            return result(rep, file: s.url, existed: true)
        case .toReaper:
            guard let s = session else { throw BridgeError(L("Откройте сессию", "Open a session")) }
            let p: RppProject
            let out: URL
            if let open = project, let url = open.url {
                p = open
                out = url
            } else if let url = newProject {
                p = RppProject.empty()
                out = url
            } else {
                throw BridgeError(L("Не выбран файл проекта", "No project file chosen"))
            }
            let existed = FileManager.default.fileExists(atPath: out.path)
            var pairs: [BridgePair] = []
            for r in s.racks where ids.contains("r\(r.id)") {
                pairs.append(BridgePair(track: trackFor[r.id].map { tracks[$0] }, rack: r))
            }
            let rep = try Bridge.pullToReaper(pairs: pairs, project: p, catalog: catalog, out: out)
            if project == nil {
                project = try RppProject.load(out)
                reconcile()
                generation += 1
            } else {
                try reload()
            }
            return result(rep, file: out, existed: existed)
        }
    }

    func result(_ rep: BridgeReport, file: URL, existed: Bool) -> BridgeResult {
        let summary = L("Перенесено в \(quoted(file.lastPathComponent)): \(rep.lines.count)", "Transferred to \(quoted(file.lastPathComponent)): \(rep.lines.count)")
            + (rep.warnings.isEmpty ? "" : L(", замечаний: \(rep.warnings.count)", ", warnings: \(rep.warnings.count)"))
        return BridgeResult(summary: summary, details: rep.text, warning: !rep.warnings.isEmpty, undo: undoWrite(file, existed: existed))
    }

    /// Puts back the file as it was before a write: from `.bak`, or removes a file the write created.
    func undoWrite(_ file: URL, existed: Bool) -> () throws -> Void {
        { [weak self] in
            // SuperRack may have been started since, with this very session open.
            if self?.superRackRunning == true, file.pathExtension.lowercased() == "sprk" {
                throw BridgeError(L("SuperRack запущен", "SuperRack is running"))
            }
            if existed {
                try Bridge.restoreBackup(file)
            } else {
                try FileManager.default.removeItem(at: file)
                if self?.project?.url == file { self?.project = nil }
            }
            try self?.reload()
        }
    }

    // MARK: presets

    public var presets: [BridgePreset] {
        var out: [BridgePreset] = []
        for (i, p) in folderPresets.enumerated() {
            out.append(BridgePreset(id: "f\(i)", group: .folder, name: p.name, plugins: p.pluginNames.joined(separator: ", ")))
        }
        for (i, p) in sessionPresets.enumerated() {
            out.append(BridgePreset(id: "s\(i)", group: .session, name: p.name, plugins: p.pluginNames.joined(separator: ", ")))
        }
        for r in racks where !r.plugs.isEmpty {
            out.append(BridgePreset(id: "r\(r.id)", group: .rack, name: r.label, plugins: r.plugs.map(\.short).joined(separator: ", ")))
        }
        return out
    }

    var sessionPresets: [RackPreset] {
        guard let s = session else { return [] }
        return s.userPresets.compactMap { up in
            guard var p = ChainerXML.parse(up.xml).first else { return nil }
            p.name = up.name
            p.source = .session(s.url)
            return p
        }
    }

    func rackPreset(_ id: String) -> RackPreset? {
        let key = id.dropFirst()
        switch id.first {
        case "f": return Int(key).flatMap { folderPresets.indices.contains($0) ? folderPresets[$0] : nil }
        case "s": return Int(key).flatMap { i in sessionPresets.indices.contains(i) ? sessionPresets[i] : nil }
        case "r":
            guard let r = rack(Int64(key)), let s = session else { return nil }
            return RackPreset(name: r.label,
                              slots: r.plugs.map { .init(index: $0.slot, cc: $0.cc, name: $0.short, bypass: $0.state.bypass, xml: $0.state.xml) },
                              source: .rack(s.url))
        default: return nil
        }
    }

    /// Tracks of the open project, for "preset → track" and "track → preset".
    public var trackChoices: [BridgeTarget] {
        tracks.indices.map { trackTarget($0, selected: false, owner: nil) }
    }

    /// FX Chain files the chosen presets would overwrite.
    public func fxChainConflicts(_ ids: [String]) -> [String] {
        var missing: [String] = []
        let items = ids.compactMap(rackPreset).map { (name: $0.name, states: $0.states(catalog: catalog, missing: &missing)) }
        return Bridge.fxChainTargets(items).filter { FileManager.default.fileExists(atPath: $0.path) }.map(\.lastPathComponent)
    }

    /// Chosen presets or racks → REAPER FX Chain files in FXChains/SuperRack.
    public func exportFXChains(_ ids: [String]) throws -> (result: BridgeResult, files: [URL]) {
        var missing: [String] = []
        let items = ids.compactMap(rackPreset).map { (name: $0.name, states: $0.states(catalog: catalog, missing: &missing)) }
        let files = try Bridge.exportFXChains(items, catalog: catalog)
        guard !files.isEmpty else {
            throw BridgeError(L("Ни одного плагина нет в REAPER", "None of the plugins is in REAPER") + (missing.isEmpty ? "" : ": " + missing.joined(separator: ", ")))
        }
        var details = files.map(\.lastPathComponent).joined(separator: "\n")
        if !missing.isEmpty { details += "\n\n" + L("Нет в REAPER (VST3), пропущены:", "Not in REAPER (VST3), skipped:") + "\n" + missing.joined(separator: "\n") }
        return (BridgeResult(summary: L("FX Chain сохранено: \(files.count)", "FX Chains saved: \(files.count)"), details: details,
                             warning: !missing.isEmpty, undo: nil), files)
    }

    /// A preset or rack onto a track of the open project (`trackId` nil: a new track), written in place.
    public func presetToTrack(_ presetId: String, trackId: String?) throws -> BridgeResult {
        guard let p = project, let url = p.url else { throw BridgeError(L("Откройте проект REAPER", "Open a REAPER project")) }
        guard let preset = rackPreset(presetId) else { throw BridgeError(L("Пресет не найден", "Preset not found")) }
        var missing: [String] = []
        let states = preset.states(catalog: catalog, missing: &missing)
        guard !states.isEmpty else { throw BridgeError(L("Ни одного плагина пресета нет в REAPER", "None of the preset's plugins is in REAPER")) }
        let rack = SRRack(id: -1, objType: 0, objIndex: 0, name: preset.name, inputs: 2)
        rack.plugs = states.enumerated().map { SRPlug(id: -1, slot: $0.offset, short: $0.element.cc, cc: $0.element.cc, state: $0.element) }
        let track = trackId.flatMap(Int.init).flatMap { tracks.indices.contains($0) ? tracks[$0] : nil }
        var rep = try Bridge.pullToReaper(pairs: [BridgePair(track: track, rack: rack)], project: p, catalog: catalog, out: url)
        if !missing.isEmpty { rep.warnings.append(L("Нет в REAPER (VST3), пропущены:", "Not in REAPER (VST3), skipped:") + "\n" + missing.joined(separator: "\n")) }
        try reload()
        return result(rep, file: url, existed: true)
    }

    /// Plugins of a track or an FX Chain file, with the name a preset made from them would get.
    public func presetPlugins(_ source: BridgePresetSource) throws -> (name: String, plugins: String) {
        let (name, states, _) = try statesOf(source)
        return (name, states.map { catalog.displayName($0.cc) }.joined(separator: ", "))
    }

    func statesOf(_ source: BridgePresetSource) throws -> (String, [WavesState], [String]) {
        switch source {
        case .track(let id):
            guard let i = Int(id), tracks.indices.contains(i) else { throw BridgeError(L("Дорожка не найдена", "Track not found")) }
            let t = tracks[i]
            guard !t.wavesStates.isEmpty else { throw BridgeError(L("На дорожке \(quoted(t.name)) нет Waves VST3", "Track \(quoted(t.name)) has no Waves VST3")) }
            return (t.name, t.wavesStates, [])
        case .fxChain(let url):
            let data = try Data(contentsOf: url)
            let name = url.deletingPathExtension().lastPathComponent
            var warnings: [String] = []
            let states = RfxChain.parse(String(decoding: data, as: UTF8.self), name: name, warnings: &warnings)
            guard !states.isEmpty else { throw BridgeError(L("В \(quoted(name)) нет Waves VST3", "\(quoted(name)) has no Waves VST3")) }
            return (name, states, warnings)
        }
    }

    public func presetFileExists(_ name: String) -> Bool {
        FileManager.default.fileExists(atPath: Bridge.presetFileURL(name: name).path)
    }

    /// Saves a rack preset as a file in the Waves preset folder, or into the open session.
    public func savePreset(_ source: BridgePresetSource, name: String, intoSession: Bool) throws -> BridgeResult {
        let (_, states, warnings) = try statesOf(source)
        if intoSession {
            guard !superRackRunning else { throw BridgeError(L("SuperRack запущен", "SuperRack is running")) }
            guard let s = session else { throw BridgeError(L("Откройте сессию", "Open a session")) }
            try Bridge.savePresetIntoSession(name: name, states: states, session: s.url, catalog: catalog)
            try reload()
            return BridgeResult(summary: L("Пресет \(quoted(name)) добавлен в \(quoted(s.url.lastPathComponent))", "Preset \(quoted(name)) added to \(quoted(s.url.lastPathComponent))"),
                                details: warnings.joined(separator: "\n"), warning: !warnings.isEmpty, undo: undoWrite(s.url, existed: true))
        }
        let file = Bridge.presetFileURL(name: name)
        let existed = FileManager.default.fileExists(atPath: file.path)
        if existed {
            try? FileManager.default.removeItem(atPath: file.path + ".bak")
            try FileManager.default.copyItem(atPath: file.path, toPath: file.path + ".bak")
        }
        let url = try Bridge.savePresetFile(name: name, states: states, catalog: catalog)
        folderPresets = RackPreset.loadFolder()
        return BridgeResult(summary: L("Пресет \(quoted(name)) сохранён", "Preset \(quoted(name)) saved"),
                            details: ([url.path] + warnings).joined(separator: "\n"), warning: !warnings.isEmpty,
                            undo: { [weak self] in
                                if existed { try Bridge.restoreBackup(url) } else { try FileManager.default.removeItem(at: url) }
                                self?.refreshPresets()
                            })
    }
}
