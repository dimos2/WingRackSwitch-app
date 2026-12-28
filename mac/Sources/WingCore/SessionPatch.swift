import Foundation

/// The patch belongs to the SuperRack session: each .sprk has its own channel → rack list.
///
/// `config.patch` is the list of the session in `config.patchSession`; the lists of the other
/// sessions wait in `config.sessionPatches`. SuperRack writes the new session's path when it starts
/// loading and sends the racks 5–6 s later (live, 2026-12-26). Until both are in, the patch is
/// worked out anew from what it was before (`Base`), so racks of one session cannot spoil the
/// patch of another.
enum SessionPatch {
    /// Key of the patch used with a SuperRack on another computer: its session is not known here.
    static let remote = "@remote"
    /// No change for this long means the racks and the session belong together.
    static let quietSeconds: TimeInterval = 4
    /// How long to wait for the racks after the session changed. None come after "Save as".
    static let racksSeconds: TimeInterval = 30

    /// The patch and the racks as they were before SuperRack started to change.
    struct Base {
        var session: String?
        var patch: [PatchEntry]
        var racks: [RackInfo]
    }

    /// Patch for `session` ("" for a session without a file, nil when it cannot be told) with `racks`.
    static func patch(_ base: Base, session: String?, racks: [RackInfo], stored: [String: [PatchEntry]]) -> [PatchEntry] {
        guard let session = session, let old = base.session, session != old else {
            // Same session; or the very first one, which takes the patch made before there were several.
            return follow(base.patch, from: base.racks, to: racks)
        }
        if !session.isEmpty, let known = stored[session] { return follow(known, from: [], to: racks) }
        // Saved under a new name: the racks are the same.
        if base.racks.map(\.name) == racks.map(\.name) { return base.patch }
        return base.patch.compactMap { e in
            guard !isDefaultName(e.rackName), let r = unique(e.rackName, racks) else { return nil }
            return PatchEntry(channel: e.channel, rackIndex: r.index, rackName: r.name)
        }
    }

    /// Follows racks that were moved (same name) or renamed (same place and inputs). Anything else
    /// is left as it was: the rack may be back with the next list.
    static func follow(_ patch: [PatchEntry], from old: [RackInfo], to racks: [RackInfo]) -> [PatchEntry] {
        patch.map { e in
            if let r = unique(e.rackName, racks) { return PatchEntry(channel: e.channel, rackIndex: r.index, rackName: r.name) }
            guard let was = old.first(where: { $0.index == e.rackIndex }), was.name == e.rackName,
                  let now = racks.first(where: { $0.index == e.rackIndex }),
                  now.firstInput == was.firstInput, now.inputs == was.inputs else { return e }
            return PatchEntry(channel: e.channel, rackIndex: now.index, rackName: now.name)
        }
    }

    /// Racks this utility has just renamed itself are the same racks, even when two of them have
    /// swapped names: without this the patch would follow the names to the other rack.
    static func applyRenames(_ base: inout Base, _ sent: [Int: String], seen: [RackInfo]) {
        for (index, name) in sent {
            guard let now = seen.first(where: { $0.index == index }), now.name == name,
                  let i = base.racks.firstIndex(where: { $0.index == index }),
                  now.firstInput == base.racks[i].firstInput, now.inputs == base.racks[i].inputs else { continue }
            let old = base.racks[i].name
            base.patch = base.patch.map { $0.rackIndex == index && $0.rackName == old ? PatchEntry(channel: $0.channel, rackIndex: index, rackName: name) : $0 }
            base.racks[i] = now
        }
    }

    static func unique(_ name: String, _ racks: [RackInfo]) -> RackInfo? {
        let found = racks.filter { $0.name == name }
        return found.count == 1 ? found[0] : nil
    }

    /// "Rack 7": every session has one, so the name says nothing.
    static func isDefaultName(_ name: String) -> Bool {
        name.range(of: #"^Rack \d+$"#, options: .regularExpression) != nil
    }
}

extension AppController {
    /// Session whose patch is shown: its file name, "" for one not saved yet, nil when not known.
    public var patchSessionName: String? {
        guard let s = config.patchSession, s != SessionPatch.remote else { return nil }
        return s.isEmpty ? "" : URL(fileURLWithPath: s).deletingPathExtension().lastPathComponent
    }

    /// Path of the session SuperRack has open, "" for a new one, nil when it cannot be read.
    func openSession() -> String? {
        if let probe = sessionProbe { return probe() }
        guard superRackSystem.isLocal else { return SessionPatch.remote }
        return SuperRackPrefs.lastSession(edition: superRackEdition)?.path
    }

    /// The connected SuperRack: "SoundGrid" or "Performer". Its session folder names it.
    var superRackEdition: String? {
        if let dir = superRackSystem.sessionDirectory {
            for e in ["SoundGrid", "Performer"] where dir.contains("SuperRack " + e) { return e }
        }
        return BridgeModel.superRackEdition()
    }

    func startSessionWatch() {
        let t = Timer(timeInterval: 1, repeats: true) { [weak self] _ in self?.watchSession() }
        RunLoop.main.add(t, forMode: .common)
        sessionTimer = t
    }

    /// SuperRack does not tell when another session is opened or saved under a new name.
    func watchSession() {
        if superRackOnline, !liveRacks.isEmpty { fitPatch() }
        guard patchUnsettled,
              Date().timeIntervalSince(patchChangedAt) >= (awaitingRacks ? SessionPatch.racksSeconds : SessionPatch.quietSeconds) else { return }
        patchBase = nil
        awaitingRacks = false
        dedupePatch(racks)
        showSync.scheduleRackNames()
    }

    /// It is not settled yet which racks and which session belong together.
    var patchUnsettled: Bool { patchBase != nil || awaitingRacks }

    /// Brings the patch in line with the session and the racks SuperRack has now.
    func fitPatch() {
        let session = openSession()
        guard liveRacks != config.knownRacks || (session != nil && session != config.patchSession) else { return }
        var base = patchBase ?? SessionPatch.Base(session: config.patchSession, patch: config.patch, racks: awaitingRacks ? [] : config.knownRacks)
        SessionPatch.applyRenames(&base, showSync.sentRackNames, seen: liveRacks)
        patchBase = base
        if let s = session, let old = config.patchSession, s != old { awaitingRacks = true }
        // The racks seen before the change may be sent once more while the session loads.
        if liveRacks != config.knownRacks { awaitingRacks = false }
        patchChangedAt = Date()
        let before = config.patchSession
        let patch = SessionPatch.patch(base, session: session, racks: liveRacks, stored: config.sessionPatches)
        update { c in
            if let old = base.session, !old.isEmpty { c.sessionPatches[old] = base.patch }
            c.patch = patch
            c.patchSession = session ?? base.session
            c.knownRacks = liveRacks
        }
        if config.patchSession != before {
            let name = config.patchSession.map { $0.isEmpty ? "новая, без файла" : $0 } ?? "неизвестна"
            file.write("патч", "сессия SuperRack: \(name); назначений \(patch.count)")
        }
    }

    /// The user is about to change the patch: what is on the screen now is what they mean.
    func beginPatchEdit() { patchBase = nil }

    /// Undo: the patch goes back to the session it was taken from, even if another one is open now.
    func restorePatch(_ patch: [PatchEntry], session: String?) {
        if session == config.patchSession {
            beginPatchEdit()
            update { $0.patch = patch }
        } else if let s = session, !s.isEmpty {
            update { $0.sessionPatches[s] = patch }
        }
    }
}
