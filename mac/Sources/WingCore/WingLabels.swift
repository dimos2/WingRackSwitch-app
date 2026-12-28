import Foundation

/// What the utility shows on WING's Custom Controls: the rack name on the encoder, where the
/// snapshot buttons go, LIVE/SNDCHK on the soundcheck button and the lit buttons. Each label the
/// utility writes over is read first and given back when it is no longer wanted. Nothing is written
/// to an element until WING says it is the one learned (see `owned`): a scene may hold something
/// else, or nothing, in the same place.
public final class WingLabels {
    /// Set by AppController right after it creates this; lives as long as the app.
    weak var app: AppController!

    var config: AppConfig { app.config }
    var wing: WingClient { app.wing }
    var file: FileLog { app.file }
    var wingRunning: Bool { app.wingRunning }

    /// Label last written to the encoder on WING, so a repeated select does not resend it.
    var sentEncoderLabel: String?

    /// Waiting for WING to answer with the encoder's own label, before the rack name goes over it.
    var labelQuery: DispatchWorkItem?
    /// Snapshot button labels written to WING, by name address, so an unchanged one is not resent.
    var sentButtonLabels: [String: String] = [:]
    /// Button name addresses asked of WING for their own label, before the snapshot names go over it.
    var buttonLabelQueries = Set<String>()
    var buttonLabelTimeout: DispatchWorkItem?
    /// Name addresses whose own label was read since the last connect or scene load. The label kept
    /// in the config from before stays until then: the console may still show the utility's one.
    var readLabels = Set<String>()
    /// The last label written to each name address, to know it again after a dropout.
    var lastWritten: [String: String] = [:]

    /// Whether each lit button should be on, by its "…/val" address.
    var buttonLights: [String: Bool] = [:]
    /// What the console's button shows as far as known: written by the utility or sent by a press.
    var sentButtonLights: [String: Bool] = [:]
    /// When the utility last wrote each button's value, so its own write coming back is not a press.
    var buttonLightWrittenAt: [String: Date] = [:]
    /// "…/mode" and "…/$fname" of the Custom Controls elements asked about, by element
    /// ("/$ctl/user/U/N/bu"), as WING last reported them.
    var consoleModes: [String: String] = [:]
    var consoleFnames: [String: String] = [:]
    /// Elements asked about since the last connect or scene load.
    var askedElements = Set<String>()
    /// What each element was last found to be, so a change is logged once.
    var elementOurs: [String: Bool] = [:]
    var relabel: DispatchWorkItem?
    /// A label changed on the console may be the start of a scene load: wait for the rest of it
    /// before writing over it, so the scene's own elements are known first.
    static let relabelAfterChangeSeconds = 0.3
    /// Lit buttons the console last sent 127 for, so its 0 after that is a release.
    var heldByConsole = Set<String>()

    /// Lights a Custom Controls button through its own value (127 on, 0 off): WING has no separate
    /// light for a button, "…/led" does not exist and "/$ctl/user/U/N/led" lights the whole element.
    func lightButton(_ b: ControlBinding, _ on: Bool) {
        guard wingRunning, b.address.hasPrefix("/$ctl/user/"), b.address.hasSuffix("/val") else { return }
        let a = b.address
        buttonLights[a] = on
        guard sentButtonLights[a] != on else { return }
        writeButtonLight(a, on)
    }

    /// Lights that could not be written while WING had not said the button is the learned one.
    func relightButtons() {
        for (a, on) in buttonLights where sentButtonLights[a] != on { writeButtonLight(a, on) }
    }

    func writeButtonLight(_ a: String, _ on: Bool) {
        guard owned(a) == true else { return }
        wing.send(OscMessage(a, [.int(on ? 127 : 0)]).encode())
        sentButtonLights[a] = on
        buttonLightWrittenAt[a] = Date()
        file.write("кнопка", "\(a) \(on ? 127 : 0)")
    }

    /// The button no longer belongs to an action: switched off and no longer watched.
    func forgetButtonLight(_ b: ControlBinding) {
        guard buttonLights[b.address] != nil else { return }
        lightButton(b, false)
        buttonLights[b.address] = nil
        heldByConsole.remove(b.address)
    }

    // ---------------------------------------------------------------- whose element

    /// "/$ctl/user/3/4/bd" for any address under that Custom Controls element ("…/val", "…/name",
    /// "…/mode", "…/$fname"); nil for any other address.
    static func element(_ address: String) -> String? {
        let p = address.split(separator: "/", omittingEmptySubsequences: false)
        guard p.count >= 7, p[1] == "$ctl", p[2] == "user", ["bu", "bd", "enc"].contains(p[5]) else { return nil }
        return p[0..<6].joined(separator: "/")
    }

    /// Modes in which WING sends the element's value over OSC: the only ones the utility can learn.
    static let learnableModes: Set<String> = ["MIDINT", "MIDINP", "MIDICCP", "MIDICCT", "MIDICC"]

    /// An element is the utility's when it sends MIDI (as it did when learned) and the same MIDI
    /// message it was learned with; `learned` is nil for one learned before the message was kept.
    static func isOurs(mode: String, fname: String, learned: String?) -> Bool {
        learnableModes.contains(mode) && (learned == nil || learned == fname)
    }

    /// Whether the element `address` belongs to is the learned one: nil while WING has not said
    /// (it is asked), true for an address outside Custom Controls.
    func owned(_ address: String) -> Bool? {
        guard let e = Self.element(address) else { return true }
        if let ours = decided(e) { return ours }
        if askedElements.insert(e).inserted {
            wing.send(OscMessage.encodeBare(e + "/mode"))
            wing.send(OscMessage.encodeBare(e + "/$fname"))
        }
        return nil
    }

    /// What WING last said about the element, without asking it; nil when not known.
    func decided(_ e: String) -> Bool? {
        guard let mode = consoleModes[e], let fname = consoleFnames[e] else { return nil }
        return Self.isOurs(mode: mode, fname: fname, learned: config.controlFnames[e])
    }

    /// A press of an element WING said is someone else's.
    func isForeign(_ address: String) -> Bool {
        guard let e = Self.element(address) else { return false }
        return decided(e) == false
    }

    /// "…/mode" or "…/$fname" of an element asked about: the answer, or an edit on the console.
    /// True when the message was one of these.
    func onElementSetup(_ msg: OscMessage) -> Bool {
        let a = msg.address
        guard a.hasSuffix("/mode") || a.hasSuffix("/$fname"), let e = Self.element(a), askedElements.contains(e) else { return false }
        let v = msg.primaryValue ?? ""
        if a.hasSuffix("/mode") { consoleModes[e] = v } else { consoleFnames[e] = v }
        guard let mode = consoleModes[e], let fname = consoleFnames[e] else { return true }
        let ours = Self.isOurs(mode: mode, fname: fname, learned: config.controlFnames[e])
        // One learned before its message was kept takes the message it has now.
        if ours && config.controlFnames[e] == nil { app.update { $0.controlFnames[e] = fname } }
        guard elementOurs[e] != ours else { return true }
        let wasOurs = elementOurs[e] == true
        elementOurs[e] = ours
        file.write("контрол", "\(e): \(mode) \"\(fname)\" — \(ours ? "свой" : "чужой, не трогаю")")
        if !ours && wasOurs { dropElement(e) }
        // A scene load sends the mode and the message apart: wait for the rest of it.
        scheduleRelabel(after: Self.relabelAfterChangeSeconds)
        return true
    }

    /// The element now holds something else: what the utility wrote there and kept from it is gone.
    func dropElement(_ e: String) {
        let prefix = e + "/"
        readLabels = readLabels.filter { !$0.hasPrefix(prefix) }
        sentButtonLabels = sentButtonLabels.filter { !$0.key.hasPrefix(prefix) }
        sentButtonLights = sentButtonLights.filter { !$0.key.hasPrefix(prefix) }
        heldByConsole = heldByConsole.filter { !$0.hasPrefix(prefix) }
        if sentEncoderLabel != nil, AppController.encoderNameAddress(config.encoder.address)?.hasPrefix(prefix) == true {
            sentEncoderLabel = nil
        }
        if app.tempo.sentTempoLabel != nil, AppController.encoderNameAddress(config.tempoEncoder.address)?.hasPrefix(prefix) == true {
            app.tempo.sentTempoLabel = nil
        }
        app.update { c in
            c.snapshotLabelBackup.removeAll { $0.address.hasPrefix(prefix) }
            if c.encoderLabelBackup?.address.hasPrefix(prefix) == true { c.encoderLabelBackup = nil }
        }
    }

    /// An element just learned: ask WING again and keep the message it sends now.
    func relearned(_ address: String) {
        guard let e = Self.element(address) else { return }
        consoleModes[e] = nil
        consoleFnames[e] = nil
        askedElements.remove(e)
        elementOurs[e] = nil
        app.update { $0.controlFnames[e] = nil }
    }

    /// After a connect or a scene load the console may hold other elements: ask again, read the
    /// labels to give back again, and write only to the learned ones.
    func forgetConsoleControls() {
        consoleModes = [:]
        consoleFnames = [:]
        askedElements = []
        elementOurs = [:]
        sentEncoderLabel = nil
        labelQuery?.cancel()
        labelQuery = nil
        sentButtonLabels = [:]
        buttonLabelQueries = []
        buttonLabelTimeout?.cancel()
        buttonLabelTimeout = nil
        sentButtonLights = [:]
        heldByConsole = []
        app.tempo.sentTempoLabel = nil
        readLabels = []
    }

    /// Everything the utility shows on WING, once for a burst of messages.
    func scheduleRelabel(after seconds: Double = 0) {
        relabel?.cancel()
        let w = DispatchWorkItem { [weak self] in
            self?.relabel = nil
            self?.app.relabelControls()
        }
        relabel = w
        DispatchQueue.main.asyncAfter(deadline: .now() + seconds, execute: w)
    }

    /// A label the utility itself writes: found on the console, it was left there (a scene saved
    /// with it, the utility quit), so it is not the element's own label to give back.
    func isOwnLabel(_ text: String) -> Bool {
        if text.isEmpty { return false }
        let fixed: Set<String> = Set(["LIVE", "SNDCHK", Self.tapTempoLabel] + ReaperCommand.allCases.map(\.buttonLabel))
        if fixed.contains(text) || text.hasPrefix("< ") || text.hasSuffix(" >") { return true }
        if text.hasPrefix("BPM "), Int(text.dropFirst(4)) != nil { return true }
        return (app.liveRacks + config.knownRacks).contains { Self.consoleText($0.name) == text }
    }

    /// The label to give back later, from what WING answered (nil: nothing): the utility's own label
    /// says nothing of the control's, so what was kept before stays.
    func ownerLabel(_ address: String, _ answer: String?, kept: String?) -> String {
        if let a = answer, !isOwnLabel(a), a.isEmpty || lastWritten[address] != a { return a }
        return kept ?? ""
    }

    static func isToggleMode(_ mode: String?) -> Bool { mode == "MIDICCT" || mode == "MIDINT" }

    /// What a lit button's message is to the actions.
    enum ButtonEvent: Equatable {
        /// The utility's own write coming back.
        case echo
        /// A press: a push button going down or a toggle button changing either way.
        case press
        /// A push button's release after the console sent its 127.
        case release
        /// A push button pressed while the utility keeps it lit: the console does not change a
        /// value of 127 and sends only the 0 of the release.
        case pressWhileLit
    }

    static func buttonEvent(on: Bool, toggle: Bool, echo: Bool, lit: Bool, held: Bool) -> ButtonEvent {
        if echo { return .echo }
        if on || toggle { return .press }
        return lit && !held ? .pressWhileLit : .release
    }

    /// A message of a button the utility lights, as the actions should see it: nil when it is not a
    /// press (the utility's own write coming back, a push button's release), a press for a toggle
    /// button turned off and for a push button pressed while lit. A push button's light is put back
    /// when it should still be on.
    func litButtonMessage(_ msg: OscMessage) -> OscMessage? {
        let a = msg.address
        guard a.hasPrefix("/$ctl/user/"), a.hasSuffix("/val"), !msg.args.isEmpty else { return msg }
        let on = AppController.isPressed(msg)
        let recent = buttonLightWrittenAt[a].map { Date().timeIntervalSince($0) < 0.3 } ?? false
        let echo = recent && sentButtonLights[a] == on
        let held = heldByConsole.contains(a)
        // Any 0 ends a hold, even one that looks like the utility's own write coming back; a 127
        // starts one, even on a button not watched yet (REAPER may light it before the release).
        if !on { heldByConsole.remove(a) } else if !echo { heldByConsole.insert(a) }
        guard let wanted = buttonLights[a] else { return msg }
        let event = Self.buttonEvent(on: on, toggle: Self.isToggleMode(Self.element(a).flatMap { consoleModes[$0] }), echo: echo,
                                     lit: sentButtonLights[a] == true, held: held)
        if event == .echo { return nil }
        sentButtonLights[a] = on
        switch event {
        case .press:
            return on ? msg : OscMessage(a, [.int(127)])
        case .release:
            if wanted { writeButtonLight(a, true) }
            return nil
        case .pressWhileLit:
            // After the action: lit again unless the press turned it off.
            DispatchQueue.main.async { [weak self] in
                guard let self = self, self.buttonLights[a] == true, self.sentButtonLights[a] != true else { return }
                self.writeButtonLight(a, true)
            }
            return OscMessage(a, [.int(127)])
        case .echo:
            return nil
        }
    }

    /// Show the open rack's name on the Custom Controls encoder ("…/enc/name", per Remote Protocols p. 22).
    func labelEncoder() {
        guard config.encoderRackLabel, let nameAddress = AppController.encoderNameAddress(config.encoder.address), wing.isRunning,
              let rack = app.liveRacks.first(where: { $0.index == app.activeRackIndex }),
              owned(nameAddress) == true else { return }
        let text = Self.consoleText(rack.name)
        guard text != sentEncoderLabel else { return }
        // First keep the label the encoder has, to give it back when the rack label is turned off.
        if config.encoderLabelBackup?.address != nameAddress || !readLabels.contains(nameAddress) {
            guard labelQuery == nil else { return }
            // An encoder learned before this one.
            if config.encoderLabelBackup?.address != nameAddress { restoreEncoderLabel() }
            askEncoderLabel(nameAddress)
            return
        }
        lastWritten[nameAddress] = text
        wing.send(OscMessage(nameAddress, [.string(text)]).encode())
        sentEncoderLabel = text
        file.write("энкодер", "\(nameAddress) \"\(text)\"")
    }

    func askEncoderLabel(_ address: String) {
        wing.send(OscMessage.encodeBare(address))
        let w = DispatchWorkItem { [weak self] in self?.keepEncoderLabel(address, nil) }
        labelQuery = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 1, execute: w)
    }

    func onEncoderLabel(_ address: String, _ label: String) {
        if labelQuery != nil {
            keepEncoderLabel(address, label)
        } else if let sent = sentEncoderLabel, label != sent {
            // A scene load brings back the label stored in the scene: put the rack name back.
            sentEncoderLabel = nil
            scheduleRelabel(after: Self.relabelAfterChangeSeconds)
        }
    }

    func keepEncoderLabel(_ address: String, _ answer: String?) {
        labelQuery?.cancel()
        labelQuery = nil
        let kept = config.encoderLabelBackup
        let label = ownerLabel(address, answer, kept: kept?.address == address ? kept?.value : nil)
        readLabels.insert(address)
        app.update { $0.encoderLabelBackup = ControlBinding(address: address, value: label) }
        file.write("энкодер", "исходная подпись \(address) \"\(label)\"")
        if config.encoderRackLabel { labelEncoder() } else { restoreEncoderLabel() }
    }

    /// Gives the encoder back the label it had before the rack names; kept for later while WING is away.
    func restoreEncoderLabel() {
        labelQuery?.cancel()
        labelQuery = nil
        guard let b = config.encoderLabelBackup, wing.isRunning else { return }
        // Turned off while WING was away: first see whose element it is and what it shows now.
        if !readLabels.contains(b.address), b.address == AppController.encoderNameAddress(config.encoder.address) {
            guard let ours = owned(b.address) else { return }
            if ours { return askEncoderLabel(b.address) }
        }
        // An element that holds something else now keeps its own label.
        guard let e = Self.element(b.address), decided(e) == true else {
            app.update { $0.encoderLabelBackup = nil }
            return
        }
        wing.send(OscMessage(b.address, [.string(b.value)]).encode())
        file.write("энкодер", "подпись возвращена: \(b.address) \"\(b.value)\"")
        app.update { $0.encoderLabelBackup = nil }
    }

    /// "< Verse" on the previous snapshot button, "Chorus >" on the next one: where a press goes.
    static func snapshotButtonText(_ list: [ProLinkServer.Snapshot]?, _ current: Int?, _ step: Int) -> String {
        let name: String
        if let list = list {
            if let target = AppController.snapshotTarget(list.count, current, step) {
                let n = list.first { $0.index == target }?.name ?? ""
                name = n.isEmpty ? String(target + 1) : n
            } else {
                name = "—"
            }
        } else {
            name = "Snapshot"
        }
        return consoleText(step < 0 ? "< " + name : name + " >")
    }

    /// WING shows only Latin letters: Cyrillic in a label for the console is transliterated
    /// ("Куплет" → "Kuplet"), dashes and quotes become ASCII ones.
    static func consoleText(_ text: String) -> String {
        var out = ""
        for ch in text {
            let lower = Character(ch.lowercased())
            if let latin = cyrillicToLatin[lower] {
                out += ch == lower || latin.isEmpty ? latin : latin.prefix(1).uppercased() + latin.dropFirst()
            } else if "—–".contains(ch) {
                out += "-"
            } else if "«»“”„".contains(ch) {
                out += "\""
            } else {
                out.append(ch)
            }
        }
        return out
    }

    static let cyrillicToLatin: [Character: String] = [
        "а": "a", "б": "b", "в": "v", "г": "g", "д": "d", "е": "e", "ё": "e", "ж": "zh", "з": "z", "и": "i",
        "й": "y", "к": "k", "л": "l", "м": "m", "н": "n", "о": "o", "п": "p", "р": "r", "с": "s", "т": "t",
        "у": "u", "ф": "f", "х": "kh", "ц": "ts", "ч": "ch", "ш": "sh", "щ": "shch", "ъ": "", "ы": "y", "ь": "",
        "э": "e", "ю": "yu", "я": "ya", "і": "i", "ї": "yi", "є": "ye", "ґ": "g",
    ]

    /// The label on the WING button learned for tap tempo.
    static let tapTempoLabel = "TAP"

    /// LIVE or SNDCHK and the light of the soundcheck button; while switching (`target` set), the
    /// state it switches to.
    static func soundcheckButton(active: Bool, look: SoundcheckState.Look, target: Bool?) -> (label: String, lit: Bool) {
        if let t = target { return (t ? "SNDCHK" : "LIVE", t) }
        return (active && look != .live ? "SNDCHK" : "LIVE", active)
    }

    /// "/$ctl/user/1/3/bu/name" for a Custom Controls button; nil for any other address (GPIO has no label).
    static func buttonNameAddress(_ address: String) -> String? {
        guard address.hasPrefix("/$ctl/user/"), address.hasSuffix("/bu/val") || address.hasSuffix("/bd/val") else { return nil }
        return String(address.dropLast(3)) + "name"
    }

    /// Writes where the previous and next snapshot buttons go to their labels on WING.
    public func labelSnapshotButtons() {
        guard wingRunning else { return }
        var wanted: [String: String] = [:]
        if config.snapshotButtonLabels {
            let status = app.superRackOnline ? app.superRackSystem : ProLinkServer.SystemStatus()
            if let a = Self.buttonNameAddress(config.prevSnapshot.address) { wanted[a] = Self.snapshotButtonText(status.snapshots, status.currentSnapshot, -1) }
            if let a = Self.buttonNameAddress(config.nextSnapshot.address) { wanted[a] = Self.snapshotButtonText(status.snapshots, status.currentSnapshot, 1) }
        }
        // The soundcheck button always says where the console is, or where it is going while switching.
        let sc = Self.soundcheckButton(active: app.soundcheck.active, look: app.soundcheck.look, target: app.soundcheck.target)
        if let a = Self.buttonNameAddress(config.soundcheckButton.address) { wanted[a] = sc.label }
        lightButton(config.soundcheckButton, sc.lit)
        // REAPER buttons always say what they do.
        for (cmd, path) in ReaperLink.bindings {
            if let a = Self.buttonNameAddress(config[keyPath: path].address) { wanted[a] = cmd.buttonLabel }
        }
        // So does the tap tempo button (a delay TAP on WING is not a Custom Controls button and gets none).
        if let a = Self.buttonNameAddress(config.tapTempo.address) { wanted[a] = Self.tapTempoLabel }
        // A button no longer labelled by the utility gets its own label back.
        for b in config.snapshotLabelBackup where wanted[b.address] == nil {
            if !readLabels.contains(b.address) {
                // Not since the last connect or scene: first see whose element it is and what it shows.
                guard let ours = owned(b.address) else { continue }
                if ours {
                    askButtonLabel(b.address)
                    continue
                }
            }
            restoreButtonLabel(b)
        }
        for (address, text) in wanted {
            guard owned(address) == true else { continue }
            // First keep the label the button has, to give it back later.
            guard readLabels.contains(address), config.snapshotLabelBackup.contains(where: { $0.address == address }) else {
                askButtonLabel(address)
                continue
            }
            if sentButtonLabels[address] == text { continue }
            lastWritten[address] = text
            wing.send(OscMessage(address, [.string(text)]).encode())
            sentButtonLabels[address] = text
            file.write("кнопка", "\(address) \"\(text)\"")
        }
    }

    func askButtonLabel(_ address: String) {
        guard buttonLabelQueries.insert(address).inserted else { return }
        wing.send(OscMessage.encodeBare(address))
        buttonLabelTimeout?.cancel()
        let w = DispatchWorkItem { [weak self] in
            guard let self = self else { return }
            for a in self.buttonLabelQueries { self.keepButtonLabel(a, nil) }
            self.labelSnapshotButtons()
        }
        buttonLabelTimeout = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 1, execute: w)
    }

    /// A button label from WING: the answer to a query, or a scene load writing over a snapshot name.
    func onButtonLabel(_ address: String, _ label: String) -> Bool {
        if buttonLabelQueries.contains(address) {
            keepButtonLabel(address, label)
            labelSnapshotButtons()
            return true
        }
        guard let sent = sentButtonLabels[address] else { return false }
        if label != sent {
            sentButtonLabels[address] = nil
            scheduleRelabel(after: Self.relabelAfterChangeSeconds)
        }
        return true
    }

    func keepButtonLabel(_ address: String, _ answer: String?) {
        let label = ownerLabel(address, answer, kept: config.snapshotLabelBackup.first { $0.address == address }?.value)
        readLabels.insert(address)
        buttonLabelQueries.remove(address)
        if buttonLabelQueries.isEmpty { buttonLabelTimeout?.cancel() }
        app.update { c in
            c.snapshotLabelBackup.removeAll { $0.address == address }
            c.snapshotLabelBackup.append(ControlBinding(address: address, value: label))
        }
        file.write("кнопка", "исходная подпись \(address) \"\(label)\"")
    }

    func restoreButtonLabel(_ b: ControlBinding) {
        guard wingRunning else { return }
        // An element that holds something else now keeps its own label.
        guard let e = Self.element(b.address), decided(e) == true else {
            sentButtonLabels[b.address] = nil
            app.update { $0.snapshotLabelBackup.removeAll { $0.address == b.address } }
            return
        }
        wing.send(OscMessage(b.address, [.string(b.value)]).encode())
        sentButtonLabels[b.address] = nil
        app.update { $0.snapshotLabelBackup.removeAll { $0.address == b.address } }
        file.write("кнопка", "подпись возвращена: \(b.address) \"\(b.value)\"")
    }

    public func setSnapshotButtonLabels(_ on: Bool) {
        app.update { $0.snapshotButtonLabels = on }
        sentButtonLabels = [:]
        labelSnapshotButtons()
    }

    public func setEncoderRackLabel(_ on: Bool) {
        app.update { $0.encoderRackLabel = on }
        sentEncoderLabel = nil
        if on { labelEncoder() } else { restoreEncoderLabel() }
    }
}
