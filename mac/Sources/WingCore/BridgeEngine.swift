import Foundation

/// A REAPER track and the SuperRack rack its Waves plugins go to or come from.
struct BridgePair: Identifiable {
    let id = UUID()
    /// nil: a new track (towards REAPER).
    var track: RppTrack?
    /// nil: nothing goes to SuperRack.
    var rack: SRRack?
    var enabled = true
}

/// What a transfer did: one line per pair, then what went wrong along the way.
struct BridgeReport {
    var lines: [String] = []
    var warnings: [String] = []

    var text: String {
        var t = lines.joined(separator: "\n")
        if !warnings.isEmpty { t += (t.isEmpty ? "" : "\n\n") + L("Внимание:", "Warnings:") + "\n" + warnings.joined(separator: "\n") }
        return t
    }
}

/// Moving Waves plugin states between a REAPER project (.rpp) and a SuperRack session (.sprk).
/// The plugin's XML state is the same in both and goes across unchanged.
enum Bridge {
    static var missingHint: String {
        L("Установите плагин и сделайте в REAPER: Preferences → Plug-ins → VST → Re-scan.",
          "Install the plugin and in REAPER do Preferences → Plug-ins → VST → Re-scan.")
    }

    /// Name for pairing: no case, spaces or punctuation, and without the "W"/"WSG" a rack-return
    /// channel often carries: "El.Gtr 1 W" and "Elgtr1" are both "elgtr1".
    static func pairKey(_ s: String) -> String {
        var tokens = s.lowercased().components(separatedBy: CharacterSet.alphanumerics.inverted).filter { !$0.isEmpty }
        if tokens.count > 1, let last = tokens.last, last == "w" || last == "wsg" { tokens.removeLast() }
        return tokens.joined()
    }

    /// Track and rack indices paired by name: equal keys first, then a key that is the start of
    /// exactly one other ("snareb" → "snarebot"), at least three letters long.
    static func autoPairs(tracks: [String], racks: [String]) -> [(track: Int, rack: Int)] {
        let tk = tracks.map(pairKey), rk = racks.map(pairKey)
        var freeT = Set(tracks.indices), freeR = Set(racks.indices)
        var out: [(track: Int, rack: Int)] = []
        func pair(_ i: Int, _ j: Int) {
            out.append((i, j))
            freeT.remove(i)
            freeR.remove(j)
        }
        for i in tracks.indices where !tk[i].isEmpty {
            if let j = racks.indices.first(where: { freeR.contains($0) && rk[$0] == tk[i] }) { pair(i, j) }
        }
        func prefixed(_ a: String, _ b: String) -> Bool { a.count >= 3 && b.count >= 3 && (a.hasPrefix(b) || b.hasPrefix(a)) }
        for i in tracks.indices where freeT.contains(i) {
            let rs = racks.indices.filter { freeR.contains($0) && prefixed(tk[i], rk[$0]) }
            guard rs.count == 1, let j = rs.first else { continue }
            let ts = tracks.indices.filter { freeT.contains($0) && prefixed(tk[$0], rk[j]) }
            if ts == [i] { pair(i, j) }
        }
        return out.sorted { $0.track < $1.track }
    }

    /// Tracks left without a pair → free racks, both in order. A track takes the first free rack of
    /// its width, or the first free one if none is left.
    static func orderPairs(tracks: [Bool], racks: [Bool]) -> [(track: Int, rack: Int)] {
        var free = Array(racks.indices)
        var out: [(track: Int, rack: Int)] = []
        for (i, stereo) in tracks.enumerated() {
            guard let at = free.firstIndex(where: { racks[$0] == stereo }) ?? free.indices.first else { break }
            out.append((i, free.remove(at: at)))
        }
        return out
    }

    /// The track's plugins in the width of the rack: a stereo plugin goes into a mono rack as its mono version.
    static func fit(_ states: [WavesState], to rack: SRRack, catalog: WavesCatalog) -> (states: [WavesState], unfit: [String]) {
        let want: WavesCatalog.Width = rack.isMono ? .mono : .stereo
        var out: [WavesState] = []
        var unfit: [String] = []
        for st in states {
            let nc = catalog.variant(st.cc, want: want)
            if let wd = catalog.width(nc), wd != want, wd != .monoToStereo { unfit.append(catalog.displayName(st.cc)) }
            out.append(st.with(cc: nc))
        }
        return (out, unfit)
    }

    // MARK: REAPER → SuperRack

    static func pushToSuperRack(pairs: [BridgePair], session: SRSession, catalog: WavesCatalog, out: URL) throws -> BridgeReport {
        var rep = BridgeReport()
        let w = try SRWriter(base: session.url, catalog: catalog)
        var done = Set<Int64>()
        do {
            for p in pairs where p.enabled {
                guard let t = p.track, let rack = p.rack, !t.wavesStates.isEmpty else { continue }
                if done.contains(rack.id) {
                    rep.warnings.append(L("\(t.name): Rack \(quoted(rack.label)) уже занят другой дорожкой, пропущено", "\(t.name): rack \(quoted(rack.label)) is already taken by another track, skipped"))
                    continue
                }
                done.insert(rack.id)
                let (states, unfit) = fit(t.wavesStates, to: rack, catalog: catalog)
                for u in unfit {
                    rep.warnings.append(L("\(t.name): \(u) — нет \(rack.isMono ? "mono" : "stereo")-версии", "\(t.name): \(u) has no \(rack.isMono ? "mono" : "stereo") version"))
                }
                let same = rack.plugs.count == states.count && zip(rack.plugs, states).allSatisfy { $0.cc == $1.cc }
                if same { try w.updateSettings(rack: rack, states: states) } else { try w.rebuild(rack: rack, states: states) }
                var newName = rack.label
                if rack.hasDefaultName {
                    newName = String(t.name.prefix(31))
                    try w.rename(rack: rack, to: newName)
                }
                rep.lines.append("\(t.name) → \(newName): " + (same ? L("настройки", "settings") : L("новая цепочка", "new chain")) + " (\(states.count))")
            }
            if rep.lines.isEmpty {
                w.cancel()
                throw BridgeError(L("Нечего переносить", "Nothing to transfer"))
            }
            try w.finish(to: out)
        } catch {
            w.cancel()
            throw error
        }
        return rep
    }

    // MARK: SuperRack → REAPER

    static func pullToReaper(pairs: [BridgePair], project: RppProject, catalog: WavesCatalog, out: URL) throws -> BridgeReport {
        var rep = BridgeReport()
        var edits: [LineEdit] = []
        var newTracks: [[String]] = []
        var missing: [String] = []
        var usedTracks = Set<UUID>()
        for p in pairs where p.enabled {
            guard let rack = p.rack, !rack.plugs.isEmpty else { continue }
            var states: [WavesState] = []
            for pl in rack.plugs {
                if catalog.vst3[pl.cc] != nil { states.append(pl.state) } else { missing.append("\(rack.label): \(pl.short) (\(pl.cc))") }
            }
            if let t = p.track {
                if usedTracks.contains(t.id) {
                    rep.warnings.append(L("\(rack.label): дорожка \(quoted(t.name)) уже занята, пропущено", "\(rack.label): track \(quoted(t.name)) is already taken, skipped"))
                    continue
                }
                usedTracks.insert(t.id)
                let (e, onlySettings) = project.edits(for: t, states: states, catalog: catalog)
                edits += e
                rep.lines.append("\(rack.label) → \(t.name): " + (onlySettings ? L("настройки", "settings") : L("плагины Waves заменены", "Waves plugins replaced")) + " (\(states.count))")
            } else {
                newTracks.append(project.newTrackLines(name: rack.label, states: states, catalog: catalog))
                rep.lines.append("\(rack.label) → " + L("новая дорожка", "new track") + " (\(states.count))")
            }
        }
        if rep.lines.isEmpty { throw BridgeError(L("Нечего переносить", "Nothing to transfer")) }
        if !missing.isEmpty {
            rep.warnings.append(L("Нет в REAPER (VST3), пропущены:", "Not in REAPER (VST3), skipped:") + "\n" + missing.joined(separator: "\n") + "\n" + missingHint)
        }
        let text = project.render(edits: edits, newTracks: newTracks)
        if try project.changedOnDisk() { throw changed(out) }
        try writeWithBackup(text: text, to: out)
        return rep
    }

    /// The file was written by REAPER or SuperRack since it was read.
    static func changed(_ url: URL) -> BridgeError {
        BridgeError(L("Файл \(quoted(url.lastPathComponent)) изменён после открытия, нажмите «Перечитать»", "File \(quoted(url.lastPathComponent)) was changed since it was opened, press “Reread”"))
    }

    /// Writes `text` to `out`; an existing file is kept next to it as `.bak`.
    static func writeWithBackup(text: String, to out: URL) throws {
        let fm = FileManager.default
        if fm.fileExists(atPath: out.path) {
            let bak = out.path + ".bak"
            try? fm.removeItem(atPath: bak)
            try fm.copyItem(atPath: out.path, toPath: bak)
        }
        try text.write(to: out, atomically: true, encoding: .utf8)
    }

    /// Puts the `.bak` written by the last transfer back in place of `url`.
    static func restoreBackup(_ url: URL) throws {
        let fm = FileManager.default
        let bak = url.path + ".bak"
        guard fm.fileExists(atPath: bak) else { throw BridgeError(L("Нет копии \(quoted(url.lastPathComponent + ".bak"))", "No copy \(quoted(url.lastPathComponent + ".bak"))")) }
        let staging = url.path + ".restoring"
        try? fm.removeItem(atPath: staging)
        try fm.copyItem(atPath: bak, toPath: staging)
        if fm.fileExists(atPath: url.path) { try fm.removeItem(atPath: url.path) }
        try fm.moveItem(atPath: staging, toPath: url.path)
    }

    // MARK: Rack presets

    static func presetFileURL(name: String) -> URL {
        RackPreset.folder.appendingPathComponent(safeFileName(name) + ".xps")
    }

    static func savePresetFile(name: String, states: [WavesState], catalog: WavesCatalog) throws -> URL {
        try FileManager.default.createDirectory(at: RackPreset.folder, withIntermediateDirectories: true)
        let url = presetFileURL(name: name)
        let xml = "<?xml version=\"1.0\"?>\n" + ChainerXML.build(name: name, states: states, catalog: catalog, forSession: false)
        try xml.write(to: url, atomically: true, encoding: .utf8)
        return url
    }

    static func savePresetIntoSession(name: String, states: [WavesState], session: URL, catalog: WavesCatalog) throws {
        let w = try SRWriter(base: session, catalog: catalog)
        do {
            try w.upsertUserPreset(name: name, xml: ChainerXML.build(name: "", states: states, catalog: catalog, forSession: true))
            try w.finish(to: session)
        } catch {
            w.cancel()
            throw error
        }
    }

    /// Files the presets would become, one per preset with plugins; equal names get " (2)", " (3)"…
    static func fxChainTargets(_ items: [(name: String, states: [WavesState])]) -> [URL] {
        var taken = Set<String>()
        var out: [URL] = []
        for it in items where !it.states.isEmpty {
            let base = safeFileName(it.name)
            var nm = base
            var n = 1
            while taken.contains(nm.lowercased()) { n += 1; nm = "\(base) (\(n))" }
            taken.insert(nm.lowercased())
            out.append(RfxChain.folder.appendingPathComponent(nm + ".RfxChain"))
        }
        return out
    }

    /// Presets or racks → .RfxChain files in REAPER's FXChains/SuperRack. Returns the files written.
    static func exportFXChains(_ items: [(name: String, states: [WavesState])], catalog: WavesCatalog) throws -> [URL] {
        try FileManager.default.createDirectory(at: RfxChain.folder, withIntermediateDirectories: true)
        let withPlugins = items.filter { !$0.states.isEmpty }
        let targets = fxChainTargets(withPlugins)
        for (it, url) in zip(withPlugins, targets) {
            try RfxChain.text(it.states, catalog: catalog).write(to: url, atomically: true, encoding: .utf8)
        }
        return targets
    }
}
