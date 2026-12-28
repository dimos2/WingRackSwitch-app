import Combine
import Foundation
import ServiceManagement

public enum LearnTarget {
    case none, select, prevPlugin, nextPlugin, encoder, prevSnapshot, nextSnapshot
    case storeSnapshot, saveSession, tapTempo, tempoEncoder
    case reaperPlay, reaperStop, reaperRecord, reaperMarker, reaperPrevMarker, reaperNextMarker
    case soundcheck

    /// Targets learned from a button press (not a select or an encoder).
    var isButton: Bool { ![.none, .select, .encoder, .tempoEncoder].contains(self) }
    /// Targets learned only from a Custom Controls encoder ("…/enc/val").
    var isEncoder: Bool { self == .encoder || self == .tempoEncoder }

    /// What to do on the console while learning.
    public var prompt: String {
        switch self {
        case .none: return ""
        case .select: return L("Нажмите Select на CH 1 пульта…", "Press Select on CH 1 of the console…")
        case .prevPlugin: return L("Нажмите кнопку «предыдущий плагин» на пульте…", "Press the “previous plugin” button on the console…")
        case .nextPlugin: return L("Нажмите кнопку «следующий плагин» на пульте…", "Press the “next plugin” button on the console…")
        case .encoder: return L("Поверните энкодер на пульте…", "Turn the encoder on the console…")
        case .prevSnapshot: return L("Нажмите кнопку «предыдущий снапшот» на пульте…", "Press the “previous snapshot” button on the console…")
        case .nextSnapshot: return L("Нажмите кнопку «следующий снапшот» на пульте…", "Press the “next snapshot” button on the console…")
        case .storeSnapshot: return L("Нажмите кнопку «сохранить снапшот» на пульте…", "Press the “store snapshot” button on the console…")
        case .saveSession: return L("Нажмите кнопку «сохранить сессию» на пульте…", "Press the “save session” button on the console…")
        case .tapTempo: return L("Нажмите кнопку «тап темпа» на пульте…", "Press the “tap tempo” button on the console…")
        case .tempoEncoder: return L("Поверните энкодер темпа на пульте…", "Turn the tempo encoder on the console…")
        case .reaperPlay, .reaperStop, .reaperRecord, .reaperMarker, .reaperPrevMarker, .reaperNextMarker, .soundcheck:
            return L("Нажмите кнопку \(title) на пульте…", "Press the \(title) button on the console…")
        }
    }

    /// What is being learned, for the banner and the result.
    public var title: String {
        switch self {
        case .none: return ""
        case .select: return L("Select на пульте", "Select on the console")
        case .prevPlugin: return L("кнопка «Предыдущий плагин»", "“Previous plugin” button")
        case .nextPlugin: return L("кнопка «Следующий плагин»", "“Next plugin” button")
        case .encoder: return L("энкодер", "encoder")
        case .prevSnapshot: return L("кнопка «Предыдущий снапшот»", "“Previous snapshot” button")
        case .nextSnapshot: return L("кнопка «Следующий снапшот»", "“Next snapshot” button")
        case .storeSnapshot: return L("кнопка «Сохранить снапшот»", "“Store snapshot” button")
        case .saveSession: return L("кнопка «Сохранить сессию»", "“Save session” button")
        case .tapTempo: return L("кнопка «Тап темпа»", "“Tap tempo” button")
        case .tempoEncoder: return L("энкодер темпа", "tempo encoder")
        case .reaperPlay: return L("кнопка «REAPER Play»", "“REAPER Play” button")
        case .reaperStop: return L("кнопка «REAPER Stop»", "“REAPER Stop” button")
        case .reaperRecord: return L("кнопка «REAPER Record»", "“REAPER Record” button")
        case .reaperMarker: return L("кнопка «REAPER маркер»", "“REAPER marker” button")
        case .reaperPrevMarker: return L("кнопка «REAPER предыдущий маркер»", "“REAPER previous marker” button")
        case .reaperNextMarker: return L("кнопка «REAPER следующий маркер»", "“REAPER next marker” button")
        case .soundcheck: return L("кнопка «Живой звук ⇄ Soundcheck»", "“Live ⇄ Soundcheck” button")
        }
    }
}

public enum Tone {
    case info, success, warning, error
}

public struct Notice: Equatable {
    public let text: String
    public let tone: Tone
    public var time = Date()

    static let timeFormat: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "HH:mm:ss"
        return f
    }()

    /// "17:20:05   text", so the status line shows when the last thing happened.
    public var line: String { text.isEmpty ? "" : Self.timeFormat.string(from: time) + "   " + text }
}

/// A short message in the corner, optionally with "Вернуть" for a reversible action.
public struct Toast: Identifiable {
    public let id = UUID()
    public let text: String
    public let tone: Tone
    public let undo: (() -> Void)?
}

public struct LogEntry: Identifiable {
    public let id: Int
    public let time: Date
    public let source: String
    public let address: String
    public let value: String

    static let timeFormat: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "HH:mm:ss.SSS"
        return f
    }()

    public var timeText: String { Self.timeFormat.string(from: time) }
    /// The row as plain text, for copying.
    public var line: String { "\(timeText)  \(source)  \(address)  \(value)" }
}

/// Monitor rows. Messages arrive from network queues at fader speed, so they are buffered and
/// published a few times per second.
/// A fixed number of the latest items: appending to a full ring drops the oldest, nothing is shifted.
struct Ring<T> {
    let capacity: Int
    private var items: [T?]
    /// Where the next item goes.
    private var head = 0
    private(set) var count = 0

    init(capacity: Int) {
        self.capacity = capacity
        items = Array(repeating: nil, count: capacity)
    }

    mutating func append(_ item: T) {
        items[head] = item
        head = (head + 1) % capacity
        count = min(count + 1, capacity)
    }

    /// Takes everything out, oldest first.
    mutating func drain() -> [T] {
        var out: [T] = []
        out.reserveCapacity(count)
        var i = (head - count + capacity) % capacity
        for _ in 0..<count {
            if let item = items[i] { out.append(item) }
            items[i] = nil
            i = (i + 1) % capacity
        }
        count = 0
        return out
    }

    mutating func removeAll() { _ = drain() }

    /// Newest first, only those that pass.
    func newestFirst(where keep: (T) -> Bool) -> [T] {
        var out: [T] = []
        out.reserveCapacity(count)
        var i = head
        for _ in 0..<count {
            i = (i - 1 + capacity) % capacity
            if let item = items[i], keep(item) { out.append(item) }
        }
        return out
    }
}

/// OSC messages for the monitor. Messages arrive on any thread into a ring; while the monitor is on
/// screen they are moved to the shown ring at most every `flushDelay`, and only when there are any.
/// Off screen nothing is published: the latest `maxEntries` wait for the monitor to appear.
public final class MonitorStore: ObservableObject {
    public static let maxEntries = 5000
    static let flushDelay = 0.15

    /// Newest first, through the filter. Rebuilt once per flush or filter change, not per redraw.
    @Published public private(set) var rows: [LogEntry] = []
    @Published public var paused = false {
        didSet { if !paused { skipped = 0 } }
    }
    @Published public private(set) var skipped = 0
    /// Part of an address shows only those messages; "!text" hides them.
    public var filter = "" {
        didSet { if filter != oldValue { rebuild() } }
    }

    // Any thread, under the lock.
    let lock = NSLock()
    var incoming = Ring<LogEntry>(capacity: maxEntries)
    /// Since the last flush, counting those the full ring dropped.
    var arrived = 0
    var nextId = 0
    var visible = false
    var flushPending = false

    // Main thread.
    var shown = Ring<LogEntry>(capacity: maxEntries)

    func add(_ source: String, _ m: OscMessage) {
        lock.lock()
        nextId += 1
        incoming.append(LogEntry(id: nextId, time: Date(), source: source, address: m.address, value: m.formattedArgs))
        arrived += 1
        let schedule = visible && !flushPending
        if schedule { flushPending = true }
        lock.unlock()
        if schedule {
            DispatchQueue.main.asyncAfter(deadline: .now() + Self.flushDelay) { [weak self] in self?.flush() }
        }
    }

    /// The monitor appeared (catch up at once) or went away (stop publishing).
    public func setVisible(_ on: Bool) {
        lock.lock()
        visible = on
        lock.unlock()
        if on { flush() }
    }

    func flush() {
        lock.lock()
        flushPending = false
        let fresh = incoming.drain()
        let count = arrived
        arrived = 0
        lock.unlock()
        guard count > 0 else { return }
        if paused {
            skipped += count
            return
        }
        for e in fresh { shown.append(e) }
        rebuild()
    }

    func rebuild() {
        let f = filter.trimmingCharacters(in: .whitespaces)
        let hide = f.hasPrefix("!")
        let part = hide ? String(f.dropFirst()) : f
        rows = shown.newestFirst { part.isEmpty || $0.address.localizedCaseInsensitiveContains(part) != hide }
    }

    public func clear() {
        shown.removeAll()
        skipped = 0
        rebuild()
    }
}

/// Glue between WING (OSC) and SuperRack (ProLink): channel select → rack, buttons → plugin
/// navigation, encoder → Touch & Turn. Lives on the main thread; network callbacks hop to it.
public final class AppController: ObservableObject {
    // A Custom Controls encoder in MIDI CC mode reports 0..127 and stops at the ends,
    // so it is put back in the middle; a jump larger than this is a recall, not a turn.
    static let encoderCenter: Int32 = 64
    static let maxEncoderJump = 0.25
    // A scene load sends the encoder value stored in the scene right after "$active"; for this long
    // the encoder is not turned by it.
    static let sceneLoadSeconds = 0.5
    /// Learning gives up when the console stays silent this long.
    static let learnTimeoutSeconds = 15.0

    @Published public private(set) var config: AppConfig
    /// Set in init, once the interface language is known.
    @Published public private(set) var wingStatus = ""
    @Published public private(set) var wingState = LinkState.off
    @Published public private(set) var wingRunning = false
    /// The console's name from its "/?" reply; "" until it answers.
    @Published public private(set) var wingName = ""
    @Published public private(set) var proLinkStatus = ""
    @Published public private(set) var proLinkState = LinkState.off
    @Published public private(set) var superRackOnline = false
    @Published public private(set) var liveRacks: [RackInfo] = []
    @Published public private(set) var superRackSystem = ProLinkServer.SystemStatus()
    @Published public private(set) var channelNames: [Int: String] = [:]
    @Published public private(set) var selectedChannel = 0
    @Published public private(set) var activeRackIndex = -1
    @Published public private(set) var learning = LearnTarget.none
    /// Empty until the first action.
    @Published public private(set) var notice = Notice(text: "", tone: .info)
    @Published public var toast: Toast?
    @Published public private(set) var discovered: [WingInfo] = []
    @Published public private(set) var discovering = false
    /// Vendor SuperRack on this Mac stored with this utility's Assign (1 = DiGiCo, from the snapshot
    /// lock of earlier versions); nil when unknown.
    @Published public private(set) var assignedVendor: Int?
    /// The ProLink device id was replaced at launch, so SuperRack has not seen it yet.
    @Published public private(set) var newDeviceId = false

    /// SuperRack needs a new Assign: the device id is new, or SuperRack still holds this utility as a
    /// DiGiCo console (and locks snapshots in its window).
    public var needsAssign: Bool { newDeviceId || (superRackOnline && assignedVendor == Int(ProLinkServer.digicoVendor)) }

    public let monitor = MonitorStore()
    public let showSync = ShowSync()
    public let reaperLink = ReaperLink()
    public let soundcheck = SoundcheckSwitch()
    public let labels = WingLabels()
    public let tempo = TempoControl()
    let wing = WingClient()
    let file: FileLog
    var proLink: ProLinkServer
    var lastEncoderValue: Double?
    /// Set while a WING scene is loading: its encoder value is not a turn.
    var sceneLoad: DispatchWorkItem?
    /// What WING sent lately: tells a scene save from a load.
    var sceneTraffic = SceneTraffic()
    /// "$active" and what came after it, held until it is clear whether it was a save or a load.
    var heldScene: (msg: OscMessage, at: TimeInterval, rest: [OscMessage])?
    var heldSceneWork: DispatchWorkItem?
    var lastTurnMs: Int64 = 0
    var pendingSave: DispatchWorkItem?
    /// Set while SuperRack's racks and session are changing (see `SessionPatch`).
    var patchBase: SessionPatch.Base?
    var patchChangedAt = Date.distantPast
    /// The session has changed and its racks have not come yet.
    var awaitingRacks = false
    var sessionTimer: Timer?
    /// Stands in for SuperRack's preferences in the checks.
    var sessionProbe: (() -> String?)?
    var toastTimer: DispatchWorkItem?
    var learnTimeout: DispatchWorkItem?
    let hotkeyCenter = HotkeyCenter()
    /// Used on the WING queue only.
    var repeats = RepeatFilter()

    public init() {
        let c = AppConfig.load()
        Lang.english = c.language == .en
        config = c
        file = FileLog(enabled: c.logToFile, retentionDays: c.logRetentionDays)
        file.verbose = c.verboseLog
        let version = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "?"
        file.write("утилита", "запуск, версия \(version)")
        proLink = ProLinkServer(name: c.proLinkName, deviceId: c.deviceIdBytes)
        showSync.app = self
        reaperLink.app = self
        soundcheck.app = self
        labels.app = self
        tempo.app = self
        wireProLink()
        wingStatus = L("отключено", "disconnected")
        wing.onMessage = { [weak self] m in
            guard let self = self else { return }
            let at = Date()
            self.monitor.add("WING", m)
            let repeated = self.repeats.isRepeat(m.address, m.formattedArgs, nowMs())
            let line = m.description + (repeated ? "  (повтор, пропущен)" : "")
            let verbose = self.file.verbose
            if verbose { self.file.write("WING", line, at: at) }
            DispatchQueue.main.async {
                if !verbose && self.logsToFile(m.address) { self.file.write("WING", line, at: at) }
                for tap in self.soundcheck.wingTaps.values { tap(m) }
                if !repeated { self.onWingMessage(m) }
            }
        }
        wing.onDiagnostic = { [weak self] text in self?.file.write("WING", text) }
        wing.onStatus = { [weak self] s, state in
            self?.file.write("WING", "состояние: " + s)
            DispatchQueue.main.async {
                self?.wingStatus = s
                self?.wingState = state
                if state != .online { self?.cancelLearning(L("связь с WING потеряна", "connection to WING lost")) }
            }
        }
        wing.onConnected = { [weak self] info in
            DispatchQueue.main.async {
                self?.wingName = info?.name ?? ""
                // The show first: its session is loaded before racks are renamed after the channels.
                self?.wing.send(OscMessage.encodeBare(AppConfig.wingShowAddress))
                if let scene = self?.config.sceneAddress, !scene.isEmpty {
                    self?.showSync.sceneQueried = true
                    self?.wing.send(OscMessage.encodeBare(scene))
                }
                self?.requestChannelNames()
                // The console may hold other Custom Controls than when it was last seen.
                self?.labels.forgetConsoleControls()
                self?.relabelControls()
                self?.soundcheck.refresh()
            }
        }
    }

    public func start() {
        hotkeyCenter.onPress = { [weak self] id in self?.hotkeyPressed(id) }
        registerHotkeys()
        proLink.start()
        dedupePatch(racks)
        startSessionWatch()
        if config.deviceIdReplaced {
            newDeviceId = true
            file.write("SuperRack", "новый ID устройства ProLink \(config.proLinkDeviceId): утилита теперь представляется как WAVES")
            update { $0.deviceIdReplaced = false }
        }
        if config.autoConnect && Net.ipv4(config.wingIp.trimmingCharacters(in: .whitespaces)) != nil {
            connectWing()
        }
        reaperLink.wire()
        if config.reaperEnabled { reaperLink.restart() }
    }

    // ---------------------------------------------------------------- REAPER
    // The link lives in ReaperLink, lighting the console buttons in WingLabels.



    public func shutdown() {
        wing.stop()
        reaperLink.stop()
        proLink.stop()
        saveNow()
        file.write("утилита", "выход")
        file.flush()
    }

    public var wingOnline: Bool { wingState == .online }

    /// Live list while SuperRack is connected, otherwise the last one seen.
    public var racks: [RackInfo] { superRackOnline ? liveRacks : config.knownRacks }

    public var logFolder: URL { FileLog.folder }

    /// Zips the recent logs, the settings and the state of both links to the desktop; returns the zip.
    public func createReport() throws -> URL {
        file.write("утилита", "собран отчёт")
        file.flush()
        let stamp = DateFormatter()
        stamp.locale = Locale(identifier: "en_US_POSIX")
        stamp.dateFormat = "yyyy-MM-dd HH:mm:ss"
        let info = Report.info([
            ("Собран", stamp.string(from: Date())),
            ("Утилита", Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String),
            ("Система", "macOS " + ProcessInfo.processInfo.operatingSystemVersionString),
            ("WING", "\(config.wingIp) — \(wingStatus)"),
            ("SuperRack", proLinkStatus),
            ("Шоу", showSync.currentShow),
            ("Сцена", showSync.currentScene),
            ("Сессия SuperRack", showSync.loadedSession),
            ("Снапшот", snapshotSummary),
            ("Темп", tempo.tempo.map(String.init)),
        ])
        return try Report.create(info: info)
    }

    // ---------------------------------------------------------------- settings

    /// Changes settings and saves them shortly after (typing in a field saves once).
    public func update(_ body: (inout AppConfig) -> Void) {
        var c = config
        body(&c)
        guard c != config else { return }
        let old = config
        config = c
        scheduleSave()
        // Typed address: the link moves once the typing stops, so a half-typed address (…1.6 on the way to …1.62) is skipped.
        if wingRunning && Self.wingTarget(old) != Self.wingTarget(c) {
            pendingReconnect?.cancel()
            let w = DispatchWorkItem { [weak self] in
                guard let self = self, self.reconnectWingIfMoved() else { return }
                self.report(L("WING: подключаюсь к \(self.config.wingIp.trimmingCharacters(in: .whitespaces))",
                              "WING: connecting to \(self.config.wingIp.trimmingCharacters(in: .whitespaces))"), .info)
            }
            pendingReconnect = w
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.0, execute: w)
        }
        // Learned, taken back or reset: the snapshot buttons' labels follow.
        if old.soundcheckButton.address != c.soundcheckButton.address { labels.forgetButtonLight(old.soundcheckButton) }
        for (_, path) in ReaperLink.bindings where old[keyPath: path].address != c[keyPath: path].address {
            labels.forgetButtonLight(old[keyPath: path])
        }
        if old.prevSnapshot.address != c.prevSnapshot.address || old.nextSnapshot.address != c.nextSnapshot.address
            || old.soundcheckButton.address != c.soundcheckButton.address || old.tapTempo.address != c.tapTempo.address
            || ReaperLink.bindings.contains(where: { old[keyPath: $0.path].address != c[keyPath: $0.path].address }) {
            labels.labelSnapshotButtons()
        }
    }

    public var logToFile: Bool {
        get { config.logToFile }
        set {
            update { $0.logToFile = newValue }
            file.enabled = newValue
        }
    }

    /// Every WING message and SuperRack reply goes to the file, for debugging.
    public var verboseLog: Bool {
        get { config.verboseLog }
        set {
            update { $0.verboseLog = newValue }
            file.verbose = newValue
        }
    }

    /// Whether a WING message goes to the file without the verbose log: what the app acts on or may
    /// learn (controls, select, show, scene, names, a delay's tap), not faders, EQ and sends.
    func logsToFile(_ address: String) -> Bool {
        learning != .none
            || address == config.selectAddress
            || address == config.sceneAddress
            || address == AppConfig.wingSceneAddress
            || address == AppConfig.wingShowAddress
            || Self.isControlAddress(address)
            || Strips.fromNameAddress(address) != nil
            || Self.bindings.contains { config[keyPath: $0.path].address == address }
    }

    /// Custom Controls, GPIO and an effect's delay time (its TAP), the controls a button is learned from.
    static func isControlAddress(_ address: String) -> Bool {
        address.hasPrefix("/$ctl/user/") || address.hasPrefix("/$ctl/gpio/")
            || (address.hasPrefix("/fx/") && address.hasSuffix("/time"))
    }

    /// "ResultCommand id 0 …": a SuperRack command succeeded.
    static func isSuccess(_ m: OscMessage) -> Bool {
        guard m.address.hasSuffix("/ResultCommand"), m.args.count >= 2, case .int(0) = m.args[1] else { return false }
        return true
    }

    func scheduleSave() {
        pendingSave?.cancel()
        let w = DispatchWorkItem { [weak self] in self?.saveNow() }
        pendingSave = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5, execute: w)
    }

    func saveNow() {
        pendingSave?.cancel()
        pendingSave = nil
        do {
            try config.save()
        } catch {
            announce(L("Не удалось сохранить настройки: \(error.localizedDescription)", "Could not save settings: \(error.localizedDescription)"), .error)
        }
    }

    // ---------------------------------------------------------------- connections

    /// Top bar and menu: the console's name while connected, otherwise the state. Firmware stays in the log.
    public var wingTitle: String { wingState == .online && !wingName.isEmpty ? wingName : wingStatus }

    /// Top bar and menu: SoundGrid or Performer while connected, otherwise the state. The version stays in the log.
    public var superRackTitle: String {
        superRackOnline ? (BridgeModel.superRackEdition() ?? L("подключён", "connected")) : proLinkStatus
    }

    func wireProLink() {
        let p = proLink
        p.onStatus = { [weak self, weak p] s, state in
            self?.file.write("SuperRack", "состояние: " + s)
            let online = p?.isConnected ?? false
            DispatchQueue.main.async {
                guard let self = self, self.proLink === p else { return }
                let was = self.superRackOnline
                self.proLinkStatus = s
                self.proLinkState = state
                self.superRackOnline = online
                if online && !was { self.superRackConnected() }
                self.labels.labelSnapshotButtons()
            }
        }
        p.onRacks = { [weak self, weak p] racks in
            DispatchQueue.main.async {
                guard let self = self, self.proLink === p else { return }
                self.superRackOnline = p?.isConnected ?? false
                self.onRacksChanged(racks)
            }
        }
        p.onSystemStatus = { [weak self, weak p] status in
            DispatchQueue.main.async {
                guard let self = self, self.proLink === p else { return }
                // Only changes are logged; the first answer after connecting is just the current state.
                if let dirty = status.sessionDirty, let old = self.superRackSystem.sessionDirty, dirty != old {
                    self.file.write("SuperRack", dirty ? "сессия изменена, не сохранена" : "сессия сохранена")
                }
                let old = self.superRackSystem
                self.superRackSystem = status
                self.systemStatusChanged(from: old)
                self.labels.labelSnapshotButtons()
            }
        }
        p.onTraffic = { [weak self] m, outgoing in
            guard let self = self, !m.address.hasSuffix("NotifyProgress") else { return }
            let source = outgoing ? "→ SuperRack" : "← SuperRack"
            self.monitor.add(source, m)
            // A command is logged when sent; its "succeeded" adds nothing but size.
            if self.file.verbose || outgoing || !Self.isSuccess(m) { self.file.write(source, m.description) }
        }
        p.onDiagnostic = { [weak self] text in self?.file.write("SuperRack", text) }
        p.onCommandFailed = { [weak self] f in
            // Claiming Touch & Turn fails while a previous session still holds it; turning works anyway.
            // LoadSession of the session already open (8), or of a missing one when an empty session was wanted (39).
            if f.command == "OwnTouchAndTurnControl" || (f.command == "LoadSession" && (f.code == 8 || f.code == 39)) {
                self?.file.write("SuperRack", "отказ: " + f.message)
                return
            }
            DispatchQueue.main.async { self?.report(L("SuperRack отклонил команду: ", "SuperRack rejected a command: ") + f.message, .error) }
        }
    }

    /// Applies a new ProLink device name; SuperRack sees the same device id.
    public func restartProLink() {
        proLink.stop()
        proLink = ProLinkServer(name: config.proLinkName, deviceId: config.deviceIdBytes)
        wireProLink()
        superRackOnline = false
        liveRacks = []
        superRackSystem = ProLinkServer.SystemStatus()
        proLink.start()
        announce(L("Имя устройства: «\(config.proLinkName)»", "Device name: “\(config.proLinkName)”"), .success)
    }

    @discardableResult
    public func connectWing() -> Bool {
        let ip = config.wingIp.trimmingCharacters(in: .whitespaces)
        guard Net.ipv4(ip) != nil else {
            announce(L("Укажите IP-адрес WING, например 192.168.1.62", "Enter the WING IP address, e.g. 192.168.1.62"), .error)
            return false
        }
        lastEncoderValue = nil
        labels.sentEncoderLabel = nil
        tempo.lastTempoValue = nil
        tempo.sentTempoLabel = nil
        labels.sentButtonLabels = [:]
        labels.buttonLabelQueries = []
        labels.sentButtonLights = [:]
        labels.heldByConsole = []
        pendingReconnect?.cancel()
        pendingReconnect = nil
        wing.start(ip: ip, port: UInt16(clamping: config.wingPort), renewMs: config.renewIntervalMs)
        wingRunning = true
        connectedWing = Self.wingTarget(config)
        return true
    }

    public func disconnectWing() {
        pendingReconnect?.cancel()
        pendingReconnect = nil
        wing.stop()
        wingRunning = false
        connectedWing = nil
    }

    /// "ip:port" the running WING link was started with.
    var connectedWing: String?
    /// A reconnect after the address was typed, once the typing stops.
    var pendingReconnect: DispatchWorkItem?

    static func wingTarget(_ c: AppConfig) -> String {
        "\(c.wingIp.trimmingCharacters(in: .whitespaces)):\(c.wingPort)"
    }

    /// While the link runs, a changed address or port starts it again on the new one; returns
    /// whether it did.
    @discardableResult
    func reconnectWingIfMoved() -> Bool {
        pendingReconnect?.cancel()
        pendingReconnect = nil
        let ip = config.wingIp.trimmingCharacters(in: .whitespaces)
        guard wingRunning, Net.ipv4(ip) != nil, Self.wingTarget(config) != connectedWing else { return false }
        file.write("WING", "адрес изменён: \(connectedWing ?? "—") → \(Self.wingTarget(config))")
        return connectWing()
    }

    /// Takes a console found on the network; a running link moves to it at once.
    public func useWing(_ w: WingInfo) {
        update { $0.wingIp = w.ip }
        if reconnectWingIfMoved() {
            report(L("Найден \(w.description), подключаюсь", "Found \(w.description), connecting"), .success)
        } else {
            report(L("Найден \(w.description)", "Found \(w.description)"), .success)
        }
    }

    public func discoverWing() {
        discovering = true
        WingClient.discover(timeout: 1.5) { [weak self] found in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.discovering = false
                self.discovered = found
                if found.isEmpty {
                    self.report(L("WING в сети не найден", "No WING found on the network"), .warning)
                } else if found.count == 1 {
                    self.useWing(found[0])
                } else {
                    self.report(L("Найдено пультов: \(found.count)", "Consoles found: \(found.count)"), .info)
                }
            }
        }
    }


    public func requestChannelNames() {
        guard wingRunning else { return }
        for strip in patchRows {
            wing.send(OscMessage.encodeBare(Strips.nameAddress(strip)))
        }
    }

    /// Strip rows of the patch grid: the input channels in use, then aux, buses, mains and matrices.
    public var patchRows: [Int] { Strips.rows(config.channelCount) }

    public func channelName(_ ch: Int) -> String? { channelNames[ch] }

    // ---------------------------------------------------------------- WING input

    func onWingMessage(_ message: OscMessage) {
        let now = ProcessInfo.processInfo.systemUptime
        if message.address == AppConfig.wingSceneAddress {
            settleScene(final: true)
            heldScene = (message, now, [])
            let work = DispatchWorkItem { [weak self] in self?.settleScene(final: true) }
            heldSceneWork = work
            DispatchQueue.main.asyncAfter(deadline: .now() + SceneTraffic.after, execute: work)
            settleScene(final: false)
            return
        }
        sceneTraffic.add(message, now)
        guard heldScene != nil else { return handleWingMessage(message) }
        // Kept in order: a loaded scene must be known before its encoder values are looked at.
        heldScene?.rest.append(message)
        settleScene(final: false)
    }

    /// Passes the held "$active" on, and what came after it, once it is known what it was.
    func settleScene(final: Bool) {
        guard let held = heldScene, let verdict = sceneTraffic.verdict(activeAt: held.at, final: final) else { return }
        heldScene = nil
        heldSceneWork?.cancel()
        heldSceneWork = nil
        handleWingMessage(held.msg, scene: verdict)
        for m in held.rest { handleWingMessage(m) }
    }

    /// `scene`: what "$active" was; of no meaning for other messages.
    func handleWingMessage(_ message: OscMessage, scene: SceneTraffic.Verdict = .loaded) {
        if labels.onElementSetup(message) { return }
        guard let msg = labels.litButtonMessage(message) else { return }
        if labels.onButtonLabel(msg.address, msg.primaryValue ?? "") { return }
        if msg.address == Self.encoderNameAddress(config.encoder.address) {
            labels.onEncoderLabel(msg.address, msg.primaryValue ?? "")
            return
        }
        if msg.address == Self.encoderNameAddress(config.tempoEncoder.address) {
            // A scene load brings back the label stored in the scene: put the tempo back.
            if let sent = tempo.sentTempoLabel, msg.primaryValue ?? "" != sent {
                tempo.sentTempoLabel = nil
                labels.scheduleRelabel(after: WingLabels.relabelAfterChangeSeconds)
            }
            return
        }
        if let strip = Strips.fromNameAddress(msg.address) {
            channelNames[strip] = msg.primaryValue ?? ""
            showSync.scheduleRackNames()
            return
        }
        if msg.address == AppConfig.wingShowAddress {
            showSync.onShowMessage(msg)
            return
        }
        if let st = config.soundcheck, st.applied[msg.address] != nil, let v = msg.primaryValue {
            soundcheck.values[msg.address] = v
            labels.labelSnapshotButtons()
            return
        }
        if msg.address == AppConfig.wingSceneAddress && scene != .saved {
            // The scene brings its own Custom Controls: what is learned may be gone or elsewhere.
            labels.forgetConsoleControls()
            relabelControls(center: false)
            holdEncoder()
            // A scene brings back the patch and ALT it was stored with.
            if config.soundcheck != nil {
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.7) { [weak self] in self?.soundcheck.refresh() }
            }
        }

        // Learning takes only the message it learns; everything else keeps working meanwhile.
        if learning != .none && learn(msg) { return }

        // The same place in this scene holds someone else's button or encoder.
        if msg.address.hasSuffix("/val") && labels.isForeign(msg.address) {
            file.write("контрол", "\(msg.address): чужой, нажатие пропущено")
            return
        }

        if !config.selectAddress.isEmpty && msg.address == config.selectAddress {
            onSelectMessage(msg)
        } else if Self.matches(config.prevPlugin, msg) {
            navigatePlugin(next: false)
        } else if Self.matches(config.nextPlugin, msg) {
            navigatePlugin(next: true)
        } else if !config.encoder.address.isEmpty && msg.address == config.encoder.address {
            onEncoderMessage(msg)
        } else if !config.tempoEncoder.address.isEmpty && msg.address == config.tempoEncoder.address {
            tempo.onTempoEncoderMessage(msg)
        } else if Self.matches(config.prevSnapshot, msg) {
            stepSnapshot(-1)
        } else if Self.matches(config.nextSnapshot, msg) {
            stepSnapshot(1)
        } else if Self.matches(config.storeSnapshot, msg) {
            storeSnapshot()
        } else if Self.matches(config.saveSession, msg) {
            showSync.saveSession()
        } else if Self.matches(config.tapTempo, msg) {
            if let ms = TempoControl.delayTimeMs(msg) { tempo.sendTempo(Int((60000 / ms).rounded())) } else { tempo.tap() }
        } else if !config.sceneAddress.isEmpty && msg.address == config.sceneAddress {
            showSync.onSceneMessage(msg, scene)
        } else if let cmd = ReaperLink.bindings.first(where: { Self.matches(config[keyPath: $0.path], msg) })?.command {
            reaperLink.command(cmd)
        } else if Self.matches(config.soundcheckButton, msg) {
            soundcheck.toggle()
        }
    }

    func onSelectMessage(_ msg: OscMessage) {
        guard let n = Self.number(msg) else { return }
        let ch = n - config.selectBaseValue + 1
        guard Strips.inPatch(ch, config.channelCount) else {
            selectedChannel = 0
            report(L("На пульте выбрана полоса \(n), её нет в патче", "Strip \(n) selected on the console is not in the patch"), .info)
            return
        }
        selectChannel(ch)
    }

    func onEncoderMessage(_ msg: OscMessage) {
        guard let v = Self.position(msg) else { return }
        if sceneLoad != nil {
            lastEncoderValue = v
            return
        }
        let last = lastEncoderValue
        lastEncoderValue = v
        let custom = Self.isCustomEncoder(config.encoder.address)
        if custom && Self.offCenter(v, last) { centerEncoder() }
        turn(Self.encoderSteps(v, from: last, custom: custom, scale: config.encoderScale))
    }


    /// A WING control reports an absolute position; its change since `last` as relative steps.
    /// A Custom Controls encoder jumping further than a turn could is a recall: no steps.
    static func encoderSteps(_ v: Double, from last: Double?, custom: Bool, scale: Double) -> Int {
        guard let prev = last else { return 0 }
        let d = v - prev
        if custom && abs(d) > maxEncoderJump { return 0 }
        let steps = Int((d * scale).rounded())
        return steps == 0 && d != 0 ? (d > 0 ? 1 : -1) : steps
    }

    /// A Custom Controls encoder near an end, or not seen yet, goes back to the middle.
    static func offCenter(_ v: Double, _ last: Double?) -> Bool { v < 0.25 || v > 0.75 || last == nil }

    /// Steps per click for a turn `dt` ms after the previous one.
    static func acceleration(_ dt: Int64) -> Int { dt < 30 ? 4 : dt < 80 ? 2 : 1 }


    static func isCustomEncoder(_ address: String) -> Bool {
        address.hasPrefix("/$ctl/user/") && address.hasSuffix("/enc/val")
    }

    /// A scene load also restores the encoder value stored in the scene, which is not a turn;
    /// once the scene is in, the encoder goes back to the middle.
    func holdEncoder() {
        sceneLoad?.cancel()
        let w = DispatchWorkItem { [weak self] in
            self?.sceneLoad = nil
            self?.centerEncoder()
            self?.tempo.centerTempoEncoder()
        }
        sceneLoad = w
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.sceneLoadSeconds, execute: w)
    }

    /// Everything the utility shows on WING's Custom Controls, again: labels, lights, the encoders
    /// in the middle. Each goes out once WING has said its element is the learned one.
    func relabelControls(center: Bool = true) {
        if center && sceneLoad == nil {
            centerEncoder()
            tempo.centerTempoEncoder()
        }
        // Every learned place, not only the labelled ones: a press of someone else's button is skipped.
        for (_, path) in Self.bindings { _ = labels.owned(config[keyPath: path].address) }
        tempo.labelTempoEncoder()
        if config.encoderRackLabel { labels.labelEncoder() } else { labels.restoreEncoderLabel() }
        labels.labelSnapshotButtons()
        labels.relightButtons()
    }

    /// Set a Custom Controls encoder to the middle so it can turn both ways; WING does not echo the change.
    func centerEncoder() {
        if center(config.encoder.address) { lastEncoderValue = Double(Self.encoderCenter) / 127 }
    }


    func center(_ address: String) -> Bool {
        guard Self.isCustomEncoder(address), wing.isRunning, labels.owned(address) == true else { return false }
        wing.send(OscMessage(address, [.int(Self.encoderCenter)]).encode())
        return true
    }


    /// "/$ctl/user/3/1/enc/name" for a Custom Controls encoder; nil for any other address.
    static func encoderNameAddress(_ address: String) -> String? {
        isCustomEncoder(address) ? String(address.dropLast("val".count)) + "name" : nil
    }


    /// Index of the snapshot "previous" (-1) or "next" (1) goes to; nil when it would stay. With
    /// nothing recalled yet, "next" starts at the first snapshot and "previous" at the last.
    static func snapshotTarget(_ count: Int, _ current: Int?, _ step: Int) -> Int? {
        guard count > 0 else { return nil }
        let from = current ?? -1
        let target = from < 0 ? (step > 0 ? 0 : count - 1) : min(max(from + step, 0), count - 1)
        return target == from ? nil : target
    }


    // ---------------------------------------------------------------- computer hotkeys

    /// Registers the hotkeys from the settings and returns those the system refused; `reportRefused` says so.
    @discardableResult
    func registerHotkeys(reportRefused: Bool = true) -> [HotkeyAction] {
        let keys = HotkeyAction.allCases.compactMap { a in config.hotkeys[a.rawValue].map { (id: a.number, key: $0) } }
        let refused = hotkeyCenter.register(keys).compactMap { id in HotkeyAction.allCases.first { $0.number == id } }
        for a in refused where reportRefused {
            report(L("Сочетание \(config.hotkeys[a.rawValue]?.text ?? "") занято другой программой: «\(a.title)» не работает",
                     "\(config.hotkeys[a.rawValue]?.text ?? "") is taken by another program: “\(a.title)” does not work"), .warning)
        }
        return refused
    }

    /// Assigns `key` to `action` (nil clears it); a combination does one thing, so another action
    /// that had it loses it.
    public func setHotkey(_ key: Hotkey?, for action: HotkeyAction) {
        update { c in
            if let key = key {
                for (name, other) in c.hotkeys where other.sameKeys(key) { c.hotkeys[name] = nil }
            }
            c.hotkeys[action.rawValue] = key
        }
        file.write("клавиши", "\(action.title): \(key?.text ?? "не назначено")")
        let refused = registerHotkeys(reportRefused: false)
        if let key = key, refused.contains(action) {
            update { $0.hotkeys[action.rawValue] = nil }
            registerHotkeys()
            report(L("Сочетание \(key.text) занято другой программой", "\(key.text) is taken by another program"), .warning)
        } else if let key = key {
            report(L("\(action.title): \(key.text)", "\(action.title): \(key.text)"), .success)
        }
    }

    /// While a combination is being recorded the hotkeys are off, so pressing one records it instead.
    public func suspendHotkeys() { hotkeyCenter.unregisterAll() }
    public func resumeHotkeys() { registerHotkeys() }

    func hotkeyPressed(_ id: UInt32) {
        guard let action = HotkeyAction.allCases.first(where: { $0.number == id }) else { return }
        file.write("клавиши", "\(config.hotkeys[action.rawValue]?.text ?? "?"): \(action.title)")
        switch action {
        case .prevSnapshot: stepSnapshot(-1)
        case .nextSnapshot: stepSnapshot(1)
        case .storeSnapshot: storeSnapshot()
        case .saveSession: showSync.saveSession()
        }
    }


    static func matches(_ b: ControlBinding, _ msg: OscMessage) -> Bool {
        guard !b.address.isEmpty, msg.address == b.address else { return false }
        if !b.value.isEmpty {
            return msg.args.contains { $0.text.caseInsensitiveCompare(b.value) == .orderedSame }
        }
        return isPressed(msg)
    }

    /// A button sends a value on press and on release; act only on the press.
    static func hasNumber(_ msg: OscMessage) -> Bool {
        msg.args.contains { a in
            switch a {
            case .int, .float, .int64, .double: return true
            default: return false
            }
        }
    }

    static func isPressed(_ msg: OscMessage) -> Bool {
        if msg.args.isEmpty { return true }
        return msg.args.contains { a in
            switch a {
            case .int(let i): return i != 0
            case .float(let f): return f != 0
            case .bool(let b): return b
            case .string(let s):
                let l = s.lowercased()
                return !s.isEmpty && s != "0" && l != "off" && l != "false"
            default: return false
            }
        }
    }

    static func number(_ msg: OscMessage) -> Int? {
        for a in msg.args { if case .int(let i) = a { return Int(i) } }
        for a in msg.args {
            if case .string(let s) = a, let r = s.range(of: "-?[0-9]+", options: .regularExpression) {
                return Int(s[r])
            }
        }
        for a in msg.args { if case .float(let f) = a { return Int(f.rounded()) } }
        return nil
    }

    static func position(_ msg: OscMessage) -> Double? {
        // ",sff"/",sfi" replies carry the 0..1 position as the first float.
        for a in msg.args { if case .float(let f) = a { return Double(f) } }
        for a in msg.args { if case .int(let i) = a { return Double(i) } }
        return nil
    }

    // ---------------------------------------------------------------- learning

    /// Starts learning `target`, or cancels it when it is already being learned.
    public func toggleLearning(_ target: LearnTarget) {
        if learning == target {
            cancelLearning()
            return
        }
        guard wingOnline else {
            announce(L("WING не на связи", "WING is offline"), .warning)
            return
        }
        learning = target
        learnTimeout?.cancel()
        let w = DispatchWorkItem { [weak self] in self?.cancelLearning(L("пульт молчал \(Int(Self.learnTimeoutSeconds)) с", "no signal from the console for \(Int(Self.learnTimeoutSeconds)) s")) }
        learnTimeout = w
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.learnTimeoutSeconds, execute: w)
        report(target.prompt, .info)
    }

    /// Stops learning without a result; `reason` says why when it was not the user.
    public func cancelLearning(_ reason: String? = nil) {
        guard learning != .none else { return }
        learning = .none
        learnTimeout?.cancel()
        learnTimeout = nil
        report(reason.map { L("Обучение отменено: ", "Learning cancelled: ") + $0 } ?? L("Обучение отменено", "Learning cancelled"), .info)
    }

    /// Learns `msg` for the current target; false when it is not a control to learn, so it is handled as usual.
    func learn(_ msg: OscMessage) -> Bool {
        // While learning a button, ignore the channel-select and scene streams so a stray Select
        // or scene change is not taken.
        if learning != .select && msg.address == config.selectAddress { return false }
        if msg.address == config.sceneAddress || msg.address == AppConfig.wingShowAddress { return false }
        // WING also reports setup edits as text (".../bu/mode \"MIDINT\""); a control carries a number.
        guard Self.hasNumber(msg) else { return false }
        // A button is learned on its press, not on the release that may arrive first.
        if learning.isButton && !Self.isPressed(msg) { return false }

        let target = learning
        if target == .select {
            guard let n = Self.number(msg) else { return false } // wait for a message that carries a number
            update {
                $0.selectAddress = msg.address
                $0.selectBaseValue = n
            }
            finishLearning(target, msg.address)
            selectChannel(1)
            return true
        }
        guard let kp = Self.bindings.first(where: { $0.target == target })?.path else { return false }
        // The encoder is learned only from an encoder, so a fader or knob moved meanwhile is not taken.
        if target.isEncoder && !msg.address.hasSuffix("/enc/val") { return false }

        // A control does one thing: learning it here takes it from whatever it did before.
        let taken = Self.bindings.filter { $0.target != target && config[keyPath: $0.path].address == msg.address }
        let before = config
        update { c in
            c[keyPath: kp] = ControlBinding(address: msg.address)
            for t in taken { c[keyPath: t.path] = ControlBinding() }
        }
        labels.relearned(msg.address)
        _ = labels.owned(msg.address)
        if target == .encoder {
            lastEncoderValue = Self.position(msg)
            centerEncoder()
            labels.sentEncoderLabel = nil
            labels.labelEncoder()
        }
        if target == .tempoEncoder {
            // The rack-name label of an encoder taken here is not given back over the tempo.
            if config.encoderLabelBackup?.address == Self.encoderNameAddress(msg.address) {
                update { $0.encoderLabelBackup = nil }
            }
            tempo.lastTempoValue = Self.position(msg)
            tempo.centerTempoEncoder()
            tempo.sentTempoLabel = nil
            tempo.labelTempoEncoder()
        }
        guard !taken.isEmpty else {
            finishLearning(target, msg.address)
            return true
        }
        finishLearning(target, msg.address, takenFrom: taken.map(\.target)) { [weak self] in
            self?.update { c in
                for p in [kp] + taken.map(\.path) { c[keyPath: p] = before[keyPath: p] }
            }
            self?.report(L("Назначения возвращены", "Assignments restored"), .success)
        }
        return true
    }

    /// Controls learned as a `ControlBinding`, one per target.
    static let bindings: [(target: LearnTarget, path: WritableKeyPath<AppConfig, ControlBinding>)] = [
        (.prevPlugin, \.prevPlugin), (.nextPlugin, \.nextPlugin), (.encoder, \.encoder),
        (.prevSnapshot, \.prevSnapshot), (.nextSnapshot, \.nextSnapshot), (.storeSnapshot, \.storeSnapshot),
        (.saveSession, \.saveSession), (.tapTempo, \.tapTempo), (.tempoEncoder, \.tempoEncoder),
        (.reaperPlay, \.reaperPlay), (.reaperStop, \.reaperStop), (.reaperRecord, \.reaperRecord),
        (.reaperMarker, \.reaperMarker), (.reaperPrevMarker, \.reaperPrevMarker), (.reaperNextMarker, \.reaperNextMarker),
        (.soundcheck, \.soundcheckButton),
    ]

    /// Where a learned control sits on WING, from its address; nil for an address not known to be a control.
    static func controlPlace(_ address: String) -> String? {
        let p = address.split(separator: "/").map(String.init)
        // "/$ctl/user/1/3/bu/val": Custom Controls layer 1, control 3, upper button.
        if p.count == 6, p[0] == "$ctl", p[1] == "user", p[5] == "val" {
            let what: String
            switch p[4] {
            case "bu": what = L("верхняя кнопка", "upper button")
            case "bd": what = L("нижняя кнопка", "lower button")
            case "enc": what = L("энкодер", "encoder")
            default: return nil
            }
            return L("Custom Controls, слой \(p[2]), \(what) \(p[3])", "Custom Controls, layer \(p[2]), \(what) \(p[3])")
        }
        if p.count == 4, p[0] == "$ctl", p[1] == "gpio", p[3] == "gpstate" { return "GPIO \(p[2])" }
        return nil
    }

    func finishLearning(_ target: LearnTarget, _ address: String, takenFrom: [LearnTarget] = [], undo: (() -> Void)? = nil) {
        learning = .none
        learnTimeout?.cancel()
        learnTimeout = nil
        var text = L("Запомнил: ", "Learned: ") + target.title
        if let place = Self.controlPlace(address) { text += " — " + place }
        if !takenFrom.isEmpty { text += L(". Снято назначение: ", ". Unassigned: ") + takenFrom.map(\.title).joined(separator: ", ") }
        announce(text, takenFrom.isEmpty ? .success : .info, undo: undo)
    }

    // ---------------------------------------------------------------- actions

    public func selectChannel(_ ch: Int) {
        selectedChannel = ch
        let (text, tone) = openRack(for: ch)
        report(text, tone)
    }

    func openRack(for ch: Int) -> (String, Tone) {
        let label = channelLabel(ch)
        guard let entry = config.patch.first(where: { $0.channel == ch }) else {
            return (L("\(label): Rack не назначен", "\(label): no rack assigned"), .info)
        }
        guard proLink.isConnected else { return (L("\(label): SuperRack не подключён", "\(label): SuperRack not connected"), .warning) }
        guard let rack = Self.resolve(entry, liveRacks) else {
            return (L("\(label): Rack «\(entry.rackName)» не найден в SuperRack", "\(label): rack “\(entry.rackName)” not found in SuperRack"), .warning)
        }
        guard rack.hasInput else {
            return (L("\(label): у Rack «\(rack.name)» нет входа", "\(label): rack “\(rack.name)” has no input"), .warning)
        }

        proLink.openRack(rack.firstInput)
        activeRackIndex = rack.index
        labels.labelEncoder()
        return ("\(label) → \(rack.name)", .success)
    }

    public func navigatePlugin(next: Bool) {
        if !proLink.navigatePlugin(next: next) {
            report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
        } else {
            report(next ? L("Следующий плагин", "Next plugin") : L("Предыдущий плагин", "Previous plugin"), .info)
        }
    }

    /// The previous or next SuperRack snapshot relative to the current one.
    public func stepSnapshot(_ step: Int) {
        guard superRackOnline else {
            report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
            return
        }
        guard let list = superRackSystem.snapshots, !list.isEmpty else {
            report(L("В сессии SuperRack нет снапшотов", "The SuperRack session has no snapshots"), .warning)
            return
        }
        guard let target = Self.snapshotTarget(list.count, superRackSystem.currentSnapshot, step) else {
            report(step > 0 ? L("Это последний снапшот", "This is the last snapshot") : L("Это первый снапшот", "This is the first snapshot"), .info)
            return
        }
        recallSnapshot(target, reason: step > 0 ? L("следующий", "next") : L("предыдущий", "previous"))
    }

    public func recallSnapshot(_ index: Int, reason: String) {
        guard proLink.recallSnapshot(index) else {
            report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
            return
        }
        let name = superRackSystem.snapshots?.first { $0.index == index }?.name
        report(L("Снапшот \(index + 1)\(name.map { " «\($0)»" } ?? "") (\(reason))", "Snapshot \(index + 1)\(name.map { " “\($0)”" } ?? "") (\(reason))"), .success)
    }

    /// "2 «Verse» из 5", or nil when SuperRack has not reported its snapshots yet.
    public var snapshotSummary: String? {
        guard superRackOnline, let list = superRackSystem.snapshots else { return nil }
        if list.isEmpty { return L("снапшотов нет", "no snapshots") }
        guard let i = superRackSystem.currentSnapshot, let s = list.first(where: { $0.index == i }) else {
            return L("не выбран, всего \(list.count)", "none selected, \(list.count) in all")
        }
        return L("\(i + 1) «\(s.name)» из \(list.count)", "\(i + 1) “\(s.name)” of \(list.count)")
    }

    /// Touch & Turn: turns the control focused in SuperRack by encoder detents.
    public func turn(_ steps: Int) {
        guard steps != 0 else { return }
        let now = nowMs()
        let dt = now - lastTurnMs
        lastTurnMs = now
        let factor = config.encoderAcceleration ? Self.acceleration(dt) : 1
        let delta = steps * max(1, config.encoderStep) * factor
        if !proLink.changeControllerValue(delta) {
            report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
        }
    }

    // ---------------------------------------------------------------- SuperRack state
    // Show sync (show → session, scene → snapshot, rack names) lives in ShowSync.

    func superRackConnected() {
        assignedVendor = superRackSystem.isLocal ? SuperRackPrefs.assignedVendor(deviceId: config.deviceIdBytes) : nil
        if let v = assignedVendor { file.write("SuperRack", "в настройках SuperRack утилита привязана как \(v == 1 ? "DiGiCo (снапшоты и сессия в его окне заблокированы, нужен новый Assign)" : "WAVES")") }
        newDeviceId = false
        showSync.superRackConnected()
    }

    func systemStatusChanged(from old: ProLinkServer.SystemStatus) {
        let s = superRackSystem
        if s.ioBoxOk == false && old.ioBoxOk != false {
            announce(L("SuperRack: ошибка Waves I/O — I/O не назначен или отключён", "SuperRack: Waves I/O error — the I/O is not assigned or is offline"), .error)
        }
        if s.serverOk == false && old.serverOk != false {
            announce(L("SuperRack: ошибка сервера SoundGrid — сервер не назначен или отключён", "SuperRack: SoundGrid server error — the server is not assigned or is offline"), .error)
        }
        showSync.systemStatusChanged(from: old)
    }

    /// A session is loading: its snapshots are not known until SuperRack reports them.
    func forgetSnapshotList() {
        superRackSystem.snapshots = nil
        superRackSystem.currentSnapshot = nil
    }

    /// Stores SuperRack's current state into its current snapshot.
    public func storeSnapshot() {
        guard superRackOnline else {
            report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
            return
        }
        guard let i = superRackSystem.currentSnapshot, i >= 0 else {
            report(L("В SuperRack не выбран снапшот — сохранять некуда", "No snapshot selected in SuperRack — nowhere to store"), .warning)
            return
        }
        proLink.storeSnapshot()
        let name = superRackSystem.snapshots?.first { $0.index == i }?.name
        report(L("Снапшот \(i + 1)\(name.map { " «\($0)»" } ?? "") сохранён", "Snapshot \(i + 1)\(name.map { " “\($0)”" } ?? "") stored"), .success)
    }


    // ---------------------------------------------------------------- patch

    static func resolve(_ e: PatchEntry, _ racks: [RackInfo]) -> RackInfo? {
        let byName = racks.filter { $0.name == e.rackName }
        if byName.count == 1 { return byName[0] }
        return racks.first { $0.index == e.rackIndex }
    }

    /// Rack index patched to a channel, resolved against the current rack list.
    public func rowState(_ ch: Int) -> Int? {
        guard let e = config.patch.first(where: { $0.channel == ch }), let r = Self.resolve(e, racks) else { return nil }
        return r.index
    }

    public var assignedCount: Int {
        let list = racks
        return config.patch.filter { Strips.inPatch($0.channel, config.channelCount) && Self.resolve($0, list) != nil }.count
    }

    /// Left click: patch the channel to this rack, or unpatch it if it already is.
    public func toggleCell(_ ch: Int, _ rack: RackInfo) {
        beginPatchEdit()
        let list = racks
        let before = config.patch
        let same = config.patch.first(where: { $0.channel == ch }).flatMap { Self.resolve($0, list) }?.index == rack.index
        var takenFrom: [Int] = []
        update {
            $0.patch.removeAll { $0.channel == ch }
            if !same {
                takenFrom = Self.takeRack(&$0, rack, for: ch, list)
                $0.patch.append(PatchEntry(channel: ch, rackIndex: rack.index, rackName: rack.name))
            }
        }
        showSync.scheduleRackNames()
        if !takenFrom.isEmpty {
            reportMove(rack, from: takenFrom, to: ch, before: before)
            return
        }
        let label = channelLabel(ch)
        if same {
            file.write("патч", "\(Strips.label(ch)): снят «\(rack.name)»")
            report(L("\(label): назначение снято", "\(label): unassigned"), .info)
        } else {
            file.write("патч", "\(Strips.label(ch)) → «\(rack.name)» (вход \(rack.firstInput))")
            report(rack.hasInput ? "\(label) → \(rack.name)" : L("\(label) → \(rack.name), у Rack нет входа", "\(label) → \(rack.name), the rack has no input"), rack.hasInput ? .success : .warning)
        }
    }

    /// A rack belongs to one channel: patching it to `ch` takes it from every other channel.
    /// Returns the channels it was taken from.
    static func takeRack(_ c: inout AppConfig, _ rack: RackInfo, for ch: Int, _ list: [RackInfo]) -> [Int] {
        let others = c.patch.filter { $0.channel != ch && resolve($0, list)?.index == rack.index }.map(\.channel)
        c.patch.removeAll { others.contains($0.channel) }
        return others
    }

    func reportMove(_ rack: RackInfo, from: [Int], to ch: Int, before: [PatchEntry]) {
        let old = from.map(Strips.label).joined(separator: ", ")
        let session = config.patchSession
        file.write("патч", "«\(rack.name)» перенесён с \(old) на \(Strips.label(ch))")
        announce(L("«\(rack.name)» перенесён с \(old) на \(channelLabel(ch))", "“\(rack.name)” moved from \(old) to \(channelLabel(ch))"), .info) { [weak self] in
            self?.restorePatch(before, session: session)
            self?.file.write("патч", "перенос «\(rack.name)» отменён")
            self?.report(L("Перенос отменён", "Move undone"), .success)
        }
    }

    /// Keeps each rack on one channel, the lowest one; older versions allowed several.
    func dedupePatch(_ list: [RackInfo]) {
        var seen = Set<Int>()
        var dropped: [PatchEntry] = []
        let kept = config.patch.sorted { $0.channel < $1.channel }.filter { e in
            // An entry whose rack is only guessed by its number is not a second one.
            guard let r = Self.resolve(e, list), r.name == e.rackName else { return true }
            if seen.insert(r.index).inserted { return true }
            dropped.append(e)
            return false
        }
        guard !dropped.isEmpty else { return }
        update { $0.patch = kept }
        for e in dropped { file.write("патч", "\(Strips.label(e.channel)): снят «\(e.rackName)» — Rack уже назначен каналу с меньшим номером") }
    }

    public func clearPatch() {
        let removed = config.patch
        guard !removed.isEmpty else { return }
        let session = config.patchSession
        beginPatchEdit()
        update { $0.patch = [] }
        file.write("патч", "сняты все назначения (\(removed.count))")
        announce(L("Сняты все назначения: \(removed.count)", "All assignments cleared: \(removed.count)"), .info) { [weak self] in
            self?.restorePatch(removed, session: session)
            self?.file.write("патч", "назначения возвращены (\(removed.count))")
            self?.report(L("Назначения возвращены", "Assignments restored"), .success)
        }
    }

    func channelLabel(_ ch: Int) -> String {
        if let n = channelName(ch), !n.isEmpty { return "\(Strips.label(ch)) \(quoted(n))" }
        return Strips.label(ch)
    }

    func onRacksChanged(_ racks: [RackInfo]) {
        liveRacks = racks
        // Before the renames now done are forgotten: the patch must know them for its own.
        if !racks.isEmpty { fitPatch() }
        showSync.racksSeen(racks)
        labels.labelEncoder()
        showSync.scheduleRackNames()
        file.write("SuperRack", racks.isEmpty
            ? "Rack нет"
            : "Rack: " + racks.map { "\($0.index):«\($0.name)» вход \($0.firstInput)" }.joined(separator: ", "))
    }

    // ---------------------------------------------------------------- autostart

    public var launchAtLogin: Bool { SMAppService.mainApp.status == .enabled }

    public func setLaunchAtLogin(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
            if on && SMAppService.mainApp.status == .requiresApproval {
                announce(L("Разрешите запуск в Системных настройках → Основные → Объекты входа", "Allow it in System Settings → General → Login Items"), .warning)
            } else {
                report(on ? L("Будет запускаться при входе в систему", "Will launch at login") : L("Автозапуск выключен", "Launch at login is off"), .success)
            }
        } catch {
            announce(L("Не удалось изменить автозапуск: \(error.localizedDescription)", "Could not change launch at login: \(error.localizedDescription)"), .error)
        }
        objectWillChange.send()
    }

    // ---------------------------------------------------------------- feedback

    /// Status-line message, also written to the debug log.
    public func report(_ text: String, _ tone: Tone) {
        file.write("событие", "[\(tone)] \(text)")
        notice = Notice(text: text, tone: tone)
    }

    /// A file that would not open, in the status line and the log. The remembered path stays.
    public func reportOpenFailed(_ url: URL, _ error: Error) {
        report(L("Не удалось открыть \(quoted(url.lastPathComponent)): ", "Could not open \(quoted(url.lastPathComponent)): ") + error.localizedDescription, .error)
    }

    public func announce(_ text: String, _ tone: Tone, undo: (() -> Void)? = nil) {
        file.write("событие", "[\(tone)] \(text)")
        notice = Notice(text: text, tone: tone)
        let t = Toast(text: text, tone: tone, undo: undo)
        toast = t
        toastTimer?.cancel()
        let w = DispatchWorkItem { [weak self] in
            if self?.toast?.id == t.id { self?.toast = nil }
        }
        toastTimer = w
        DispatchQueue.main.asyncAfter(deadline: .now() + (undo == nil && tone != .warning && tone != .error ? 4 : 8), execute: w)
    }
}
