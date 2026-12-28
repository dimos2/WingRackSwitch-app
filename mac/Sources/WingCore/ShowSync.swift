import Combine
import Foundation

/// Show sync: what a DiGiCo console does with SuperRack over ProLink, built from what WING reports:
/// show → session, scene → snapshot, channel names → rack names. Nothing here writes to WING.
public final class ShowSync: ObservableObject {
    /// Scene recalled on WING last (file name without ".snap"); nil until WING reports one.
    @Published public private(set) var currentScene: String?
    /// Show open on WING (file name without ".show"); nil when none is open or not yet reported.
    @Published public private(set) var currentShow: String?
    /// SuperRack session this app loaded or saved last; nil until it has done either.
    @Published public private(set) var loadedSession: String?
    /// Waiting for SuperRack to become ready (or saved) to load the session of `currentShow`.
    @Published public private(set) var sessionSyncPending = false

    /// Set by AppController right after it creates this; lives as long as the app.
    weak var app: AppController!

    /// A WING scene that arrived while SuperRack's snapshot list was being (re)read.
    var pendingScene: String?
    /// The scene was asked for after (re)connecting to WING and its answer is still due.
    var sceneQueried = false
    /// When this app last told SuperRack to load or save a session.
    var sessionCommandAt = Date.distantPast
    /// Rack names sent to SuperRack and not yet seen in its rack list, so a burst of channel
    /// names does not rename the same rack twice.
    var sentRackNames: [Int: String] = [:]
    var rackNameWork: DispatchWorkItem?

    var config: AppConfig { app.config }

    /// Show whose session waits to be loaded (SuperRack unsaved or not yet connected).
    public var sessionWaiting: String? { sessionSyncPending ? currentShow : nil }

    // ---------------------------------------------------------------- SuperRack events

    /// SuperRack has just connected: the session it holds is not known yet.
    func superRackConnected() {
        loadedSession = nil
        sessionCommandAt = .distantPast
        sentRackNames = [:]
        if config.followShows && currentShow != nil { sessionSyncPending = true }
    }

    func systemStatusChanged(from old: ProLinkServer.SystemStatus) {
        let s = app.superRackSystem
        if let name = pendingScene, s.snapshots != nil {
            pendingScene = nil
            followScene(name)
        }
        // Status just became known, or the session was just saved: the show opened meanwhile can be loaded now.
        let ready = s.sessionDirty != nil && s.sessionDirectory != nil
        let wasReady = old.sessionDirty != nil && old.sessionDirectory != nil
        if sessionSyncPending && ready && (!wasReady || (old.sessionDirty == true && s.sessionDirty == false)) {
            syncSession()
        }
    }

    /// Renames that SuperRack's rack list now shows are done.
    func racksSeen(_ racks: [RackInfo]) {
        sentRackNames = sentRackNames.filter { index, name in racks.first { $0.index == index }?.name != name }
    }

    // ---------------------------------------------------------------- scenes

    /// `what`: whether WING loaded the scene or saved it.
    func onSceneMessage(_ msg: OscMessage, _ what: SceneTraffic.Verdict = .loaded) {
        let reply = sceneQueried
        sceneQueried = false
        guard let name = Self.fileStem(msg, ".snap") else { return }
        // After a dropout WING repeats the scene it had; recalling its snapshot again would throw
        // away what was changed in SuperRack since.
        if reply, name == currentScene { return }
        currentScene = name
        guard config.followScenes else { return }
        if reply { return followScene(name) }
        switch what {
        case .loaded: followScene(name)
        case .saved: storeScene(name)
        case .unclear:
            // Either guess could throw away SuperRack's state or a snapshot.
            app.report(L("Сцена WING «\(name)»: непонятно, загружена или сохранена, снапшот не тронут", "WING scene “\(name)”: loaded or saved is unclear, snapshot left alone"), .warning)
        }
    }

    /// A scene saved on WING: SuperRack's current state goes into the snapshot of the same name,
    /// which keeps its place in the list; a scene with no such snapshot gets one at the end.
    func storeScene(_ name: String) {
        guard app.superRackOnline else {
            app.report(L("Сцена WING «\(name)» сохранена, SuperRack не подключён", "WING scene “\(name)” saved, SuperRack not connected"), .warning)
            return
        }
        // SuperRack still holds the previous show's session, which may have a snapshot of this name.
        guard !sessionSyncPending else {
            app.report(L("Сцена WING «\(name)» сохранена, снапшот не сохранён: сессия шоу ещё не загружена", "WING scene “\(name)” saved, snapshot not stored: the show's session is not loaded yet"), .warning)
            return
        }
        guard let list = app.superRackSystem.snapshots else {
            app.report(L("Сцена WING «\(name)» сохранена, список снапшотов SuperRack ещё не прочитан — снапшот не сохранён", "WING scene “\(name)” saved, the SuperRack snapshot list is not read yet — snapshot not stored"), .warning)
            return
        }
        if let s = list.first(where: { $0.name.compare(name, options: .caseInsensitive) == .orderedSame }) {
            if s.index == app.superRackSystem.currentSnapshot { app.proLink.storeSnapshot() } else { app.proLink.replaceSnapshot(s.index, name: s.name) }
            app.report(L("Снапшот \(s.index + 1) «\(s.name)» сохранён (сцена WING сохранена)", "Snapshot \(s.index + 1) “\(s.name)” stored (WING scene saved)"), .success)
            return
        }
        app.proLink.insertSnapshot(name, at: list.count)
        app.report(L("Создан снапшот \(list.count + 1) «\(name)» (сцена WING сохранена)", "Created snapshot \(list.count + 1) “\(name)” (WING scene saved)"), .success)
    }

    func followScene(_ name: String) {
        guard let list = app.superRackSystem.snapshots else {
            // Right after connecting or loading a session: recall once the list arrives.
            pendingScene = name
            app.report(L("Сцена WING «\(name)»: жду список снапшотов SuperRack", "WING scene “\(name)”: waiting for the SuperRack snapshot list"), .info)
            return
        }
        if let s = list.first(where: { $0.name.compare(name, options: .caseInsensitive) == .orderedSame }) {
            app.recallSnapshot(s.index, reason: L("сцена WING «\(name)»", "WING scene “\(name)”"))
            return
        }
        guard config.createMissingSnapshots else {
            app.report(L("Сцена WING «\(name)»: в SuperRack нет снапшота с таким именем", "WING scene “\(name)”: SuperRack has no snapshot with that name"), .warning)
            return
        }
        guard app.proLink.insertSnapshot(name, at: list.count) else {
            app.report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
            return
        }
        app.report(L("Создан снапшот \(list.count + 1) «\(name)» (сцена WING)", "Created snapshot \(list.count + 1) “\(name)” (WING scene)"), .success)
    }

    /// "I:/DIMOS/Verse.snap" → "Verse": WING names the recalled scene and the open show by their files.
    static func fileStem(_ msg: OscMessage, _ ext: String) -> String? {
        guard case .string(let path)? = msg.args.first, path.lowercased().hasSuffix(ext) else { return nil }
        let file = path.split(separator: "/").last.map(String.init) ?? path
        let name = String(file.dropLast(ext.count)).trimmingCharacters(in: .whitespaces)
        return name.isEmpty ? nil : name
    }

    /// Bottom line, right side: WING show and scene and the SuperRack snapshot, whichever are known.
    public var sceneSummary: String {
        var parts: [String] = []
        if let show = currentShow { parts.append(L("Шоу «\(show)»", "Show “\(show)”")) }
        if let scene = currentScene { parts.append(L("сцена «\(scene)»", "scene “\(scene)”")) }
        if let snapshot = app.snapshotSummary { parts.append(app.superRackSystem.snapshots?.isEmpty == true ? snapshot : L("снапшот \(snapshot)", "snapshot \(snapshot)")) }
        guard let first = parts.first else { return "" }
        return ([first.prefix(1).uppercased() + first.dropFirst()] + parts.dropFirst()).joined(separator: " · ")
    }

    // ---------------------------------------------------------------- show → session

    func onShowMessage(_ msg: OscMessage) {
        let name = Self.fileStem(msg, ".show")
        guard name != currentShow else { return }
        currentShow = name
        app.file.write("WING", name.map { "открыто шоу «\($0)»" } ?? "шоу закрыто")
        // Closing the show leaves SuperRack as it is.
        if name != nil { syncSession() }
    }

    /// Whether SuperRack has `<name>.sprk`; nil when it runs on another machine and cannot be checked.
    func sessionExists(_ name: String) -> Bool? {
        guard app.superRackSystem.isLocal, let dir = app.superRackSystem.sessionDirectory else { return nil }
        return FileManager.default.fileExists(atPath: (dir as NSString).appendingPathComponent(name + ".sprk"))
    }

    /// Takes over the session opened or saved in SuperRack's own window since this app last loaded or
    /// saved one. SuperRack on this Mac records its open session in its preferences; the newest .sprk
    /// in the folder would not tell, since opening a session leaves its file untouched.
    /// Returns true when SuperRack has a session open that has no name in its session folder.
    @discardableResult
    func followSuperRackSession() -> Bool {
        guard app.superRackSystem.isLocal, let dir = app.superRackSystem.sessionDirectory,
              let last = SuperRackPrefs.lastSession(edition: app.superRackEdition), last.written > sessionCommandAt else { return false }
        let name = SuperRackPrefs.sessionName(last.path, in: dir)
        // The new session this app started for a show without one has no file yet either.
        if name == nil, let s = loadedSession, sessionExists(s) == false { return false }
        if name != loadedSession {
            app.file.write("SuperRack", name.map { "открыта сессия «\($0)»" } ?? "открыта сессия без имени" + (last.path.isEmpty ? "" : " (\(last.path))"))
            loadedSession = name
        }
        return name == nil
    }

    /// Loads the SuperRack session named after the WING show, as a DiGiCo console does with its own session.
    func syncSession() {
        sessionSyncPending = false
        defer { if !sessionSyncPending { scheduleRackNames() } }
        guard config.followShows, let show = currentShow else { return }
        guard app.superRackOnline, let dirty = app.superRackSystem.sessionDirty, app.superRackSystem.sessionDirectory != nil else {
            sessionSyncPending = true
            return
        }
        followSuperRackSession()
        guard show != loadedSession else { return }

        let exists = sessionExists(show)
        if exists != true {
            switch config.missingSession {
            case .keep:
                app.report(exists == nil
                    ? L("Шоу «\(show)»: SuperRack на другом компьютере, наличие сессии не проверить — не загружаю", "Show “\(show)”: SuperRack is on another computer and the session cannot be checked — not loading")
                    : L("Шоу «\(show)»: в SuperRack нет сессии с таким именем", "Show “\(show)”: SuperRack has no session with that name"), .warning)
                return
            case .saveCurrent:
                guard exists == false else {
                    app.report(L("Шоу «\(show)»: SuperRack на другом компьютере — не сохраняю, чтобы не затереть его сессию", "Show “\(show)”: SuperRack is on another computer — not saving, so as not to overwrite its session"), .warning)
                    return
                }
                app.proLink.saveSession(show)
                loadedSession = show
                sessionCommandAt = Date()
                app.announce(L("Шоу «\(show)»: текущее состояние SuperRack сохранено как сессия «\(show)»", "Show “\(show)”: SuperRack's current state saved as session “\(show)”"), .success)
                return
            case .loadEmpty:
                break
            }
        }
        // LoadSession drops unsaved changes without asking; wait until they are saved.
        if dirty {
            sessionSyncPending = true
            app.announce(L("Шоу «\(show)»: загрузка сессии ждёт сохранения SuperRack", "Show “\(show)”: loading the session waits for SuperRack to be saved"), .warning)
            return
        }

        app.proLink.loadSession(show)
        loadedSession = show
        sessionCommandAt = Date()
        // Scenes arriving with the show wait for the new session's snapshots.
        app.forgetSnapshotList()
        app.report(exists == true ? L("Шоу «\(show)» → сессия SuperRack «\(show)»", "Show “\(show)” → SuperRack session “\(show)”") : L("Шоу «\(show)»: сессии не было, SuperRack начал новую", "Show “\(show)”: no session, SuperRack started a new one"), .success)
    }

    /// Saves the SuperRack session under the name of the session open in SuperRack, or of the open show.
    public func saveSession() {
        guard app.superRackOnline else {
            app.report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
            return
        }
        let unnamed = followSuperRackSession()
        // While a show waits to be loaded, SuperRack still holds some other session: saving it under
        // the new show's name would overwrite that show's session.
        guard let name = loadedSession ?? (sessionSyncPending ? nil : currentShow) else {
            app.report(sessionSyncPending
                ? L("Сессия не сохранена: какая сессия открыта в SuperRack, неизвестно", "Session not saved: it is not known which session SuperRack has open")
                : L("Сессия не сохранена: шоу на WING не открыто", "Session not saved: no show is open on WING"), .warning)
            return
        }
        // A new session opened in SuperRack's window would overwrite the show's own session.
        if unnamed && sessionExists(name) == true {
            app.report(L("Сессия не сохранена: в SuperRack открыта новая сессия, а сессия «\(name)» уже есть", "Session not saved: SuperRack has a new session open, and session “\(name)” already exists"), .warning)
            return
        }
        app.proLink.saveSession(name)
        loadedSession = name
        sessionCommandAt = Date()
        app.report(L("Сессия SuperRack «\(name)» сохранена", "SuperRack session “\(name)” saved"), .success)
    }

    /// What turning "load the show's session" on would do right now; nil when it would do nothing yet.
    public var followShowsPreview: String? {
        guard !config.followShows, app.superRackOnline, let show = currentShow, show != loadedSession else { return nil }
        let exists = sessionExists(show)
        if exists == true { return L("Будет загружена сессия SuperRack «\(show)».", "SuperRack session “\(show)” will be loaded.") }
        switch config.missingSession {
        case .keep: return nil
        case .saveCurrent: return exists == false ? L("Текущее состояние SuperRack будет сохранено как сессия «\(show)».", "SuperRack's current state will be saved as session “\(show)”.") : nil
        case .loadEmpty: return L("SuperRack начнёт новую сессию «\(show)».", "SuperRack will start a new session “\(show)”.")
        }
    }

    public func setFollowShows(_ on: Bool) {
        app.update { $0.followShows = on }
        if on { syncSession() } else { sessionSyncPending = false }
    }

    // ---------------------------------------------------------------- channel names → rack names

    public func setSyncRackNames(_ on: Bool) {
        let renames = on ? rackRenames() : []
        app.update { $0.syncRackNames = on }
        guard !renames.isEmpty else {
            scheduleRackNames()
            return
        }
        syncRackNames()
        app.announce(L("Переименовано Rack: \(renames.count)", "Racks renamed: \(renames.count)"), .success) { [weak self] in
            guard let self else { return }
            self.app.update { $0.syncRackNames = false }
            self.rackNameWork?.cancel()
            for (rack, _) in renames {
                self.renameRack(rack.index, rack.name, "Rack \(rack.index + 1) → «\(rack.name)» (возврат)")
            }
            self.app.file.write("SuperRack", "имена Rack возвращены (\(renames.count))")
            self.app.report(L("Имена Rack возвращены", "Rack names restored"), .success)
        }
    }

    /// Racks that would be renamed after their channels now, with the new names.
    public func rackRenames() -> [(rack: RackInfo, name: String)] {
        // Renaming marks the session unsaved, which would hold up loading the show's session.
        // Nor while it is not settled which session's patch applies: racks would get another one's names.
        guard app.superRackOnline, !sessionSyncPending, !app.patchUnsettled else { return [] }
        return config.patch.filter { Strips.inPatch($0.channel, config.channelCount) }.compactMap { e in
            guard let name = app.channelNames[e.channel]?.trimmingCharacters(in: .whitespaces), !name.isEmpty,
                  let rack = AppController.resolve(e, app.liveRacks), rack.name != name else { return nil }
            return (rack, name)
        }
    }

    /// "Rack 1 → Kick, Rack 2 → Snare и ещё 3".
    public static func renameSummary(_ renames: [(rack: RackInfo, name: String)]) -> String {
        let shown = renames.prefix(5).map { "\($0.rack.name) → \($0.name)" }.joined(separator: ", ")
        return renames.count > 5 ? L("\(shown) и ещё \(renames.count - 5)", "\(shown) and \(renames.count - 5) more") : shown
    }

    /// Channel names come in bursts (a request for each channel): rename once they have settled.
    func scheduleRackNames() {
        guard config.syncRackNames else { return }
        rackNameWork?.cancel()
        let w = DispatchWorkItem { [weak self] in self?.syncRackNames() }
        rackNameWork = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.3, execute: w)
    }

    /// Names each patched rack after its WING channel; an unnamed channel leaves the rack alone.
    func syncRackNames() {
        guard config.syncRackNames else { return }
        for (rack, name) in rackRenames() where sentRackNames[rack.index] != name {
            guard renameRack(rack.index, name, "Rack \(rack.index + 1) «\(rack.name)» → «\(name)»") else { return }
        }
    }

    /// Sends SetRackName and logs `what` once SuperRack has answered: a rename queued as SuperRack
    /// goes away is dropped and must not be logged as done.
    @discardableResult
    func renameRack(_ index: Int, _ name: String, _ what: String) -> Bool {
        let server = app.proLink
        let queued = server.setRackName(index, name) { [weak self] ok in
            DispatchQueue.main.async {
                guard let self = self else { return }
                if ok == true {
                    self.app.file.write("SuperRack", what)
                    return
                }
                // Failed or never sent: may be sent again once SuperRack is back.
                if self.app.proLink === server && self.sentRackNames[index] == name { self.sentRackNames[index] = nil }
                self.app.file.write("SuperRack", what + (ok == false ? ": SuperRack отказал" : ": не выполнено, SuperRack не ответил"))
            }
        }
        if queued { sentRackNames[index] = name }
        return queued
    }
}
