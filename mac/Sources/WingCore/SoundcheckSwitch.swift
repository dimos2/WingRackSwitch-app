import Combine
import Foundation

/// The virtual soundcheck on WING: reads the live patch, writes the playback over it and puts it
/// back. The state that must survive a restart lives in `config.soundcheck`.
public final class SoundcheckSwitch: ObservableObject {
    /// Set by AppController right after it creates this; lives as long as the app.
    weak var app: AppController!

    var config: AppConfig { app.config }
    var wing: WingClient { app.wing }
    var file: FileLog { app.file }
    var wingRunning: Bool { app.wingRunning }

    /// The console's answers for the addresses the soundcheck changed.
    @Published public internal(set) var values: [String: String] = [:]
    /// Where the switch goes while busy: true into the soundcheck, false back to live.
    @Published public private(set) var target: Bool?
    /// Done or failed: the soundcheck button shows the state again, the previous one after a failure.
    @Published public private(set) var busy = false {
        didSet {
            guard busy != oldValue else { return }
            if !busy { target = nil }
            app?.labels.labelSnapshotButtons()
        }
    }

    /// Busy switching to `to`; the soundcheck button shows it at once.
    func start(_ to: Bool) {
        target = to
        busy = true
    }

    public var active: Bool { config.soundcheck != nil }

    /// What the console shows by its answers: live, soundcheck, or a mix (a scene or a hand brought part of the patch back).
    public var look: SoundcheckState.Look {
        guard let st = config.soundcheck else { return .live }
        return st.look(values)
    }

    public var lookTitle: String {
        switch look {
        case .live: return L("Живой звук", "Live")
        case .soundcheck: return L("Soundcheck", "Soundcheck")
        case .mixed: return L("Смешанное", "Mixed")
        case .unknown: return L("Soundcheck, пульт не ответил", "Soundcheck, no answer from the console")
        }
    }

    /// The switch's title: a scene may already have brought the whole live patch back, then it
    /// only finishes the soundcheck.
    public var actionTitle: String {
        if busy { return L("Переключаю…", "Switching…") }
        guard active else { return L("Включить Soundcheck", "Start soundcheck") }
        return look == .live ? L("Завершить Soundcheck", "Finish soundcheck") : L("Вернуть живой звук", "Back to live")
    }

    public func toggle() {
        if busy {
            file.write("Soundcheck", "нажатие во время переключения пропущено")
            return
        }
        if active { exit() } else { enter() }
    }

    /// Writes values one by one with a short pause, so the console keeps up.
    func writeValues(_ writes: [(address: String, value: String)], then: @escaping () -> Void) {
        guard let w = writes.first else { return then() }
        wing.send(OscMessage(w.address, [SoundcheckValue.arg(w.value)]).encode())
        file.write("Soundcheck", "→ \(w.address) \(w.value)")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.02) { [weak self] in
            self?.writeValues(Array(writes.dropFirst()), then: then)
        }
    }

    /// "/io/out/MOD/4/in" → "MOD 4", "/ch/15/in/conn/in" → "CH15".
    static func placeOf(_ address: String) -> String {
        let p = address.split(separator: "/").map(String.init)
        if p.count >= 4, p[0] == "io", p[1] == "out" { return "\(p[2]) \(p[3])" }
        if p.count >= 4, p[0] == "io", p[1] == "in" { return L("вход \(p[2]) \(p[3])", "input \(p[2]) \(p[3])") }
        if p.count >= 2, p[0] == "ch" { return "CH\(p[1])" }
        return address
    }

    /// What one soundcheck address sets, for the list of what was left as changed by hand.
    static func partOf(_ address: String) -> String {
        // The ALT addresses are of a soundcheck left on by an earlier version.
        if address.hasSuffix("/altgrp") { return L("группа ALT", "ALT group") }
        if address.hasSuffix("/altin") { return L("вход ALT", "ALT input") }
        if address.hasSuffix("/altsrc") { return L("ALT вкл.", "ALT on") }
        if address.hasSuffix("/srcauto") { return L("ALT AUTO", "ALT AUTO") }
        if address.hasSuffix("/mode") { return L("моно/стерео", "mono/stereo") }
        return L("источник", "source")
    }

    /// "CH19 (источник), вход USB 31 (моно/стерео)": the place and which of its settings.
    static func placesWithParts(_ addresses: [String]) -> String {
        var order: [String] = []
        var parts: [String: [String]] = [:]
        for a in addresses {
            let place = placeOf(a), part = partOf(a)
            if parts[place] == nil { order.append(place) }
            if !(parts[place] ?? []).contains(part) { parts[place, default: []].append(part) }
        }
        return order.map { "\($0) (\(parts[$0]!.joined(separator: ", ")))" }.joined(separator: ", ")
    }

    static func places(_ addresses: [String]) -> String {
        var seen: [String] = []
        for a in addresses.map(placeOf) where !seen.contains(a) { seen.append(a) }
        return seen.joined(separator: ", ")
    }

    /// Reads the live patch, plans, keeps what the console has in config.json, writes the
    /// soundcheck values and reads them back. With `expecting` (the plan shown in the window),
    /// nothing is written when the console's plan differs: `onMismatch` gets the console's patch.
    public func enter(expecting: SoundcheckPlan? = nil, onMismatch: ((WingPatch) -> Void)? = nil) {
        guard !busy, config.soundcheck == nil else { return }
        guard wingRunning else {
            app.report(L("Soundcheck: WING не подключён", "Soundcheck: WING is not connected"), .warning)
            return
        }
        start(true)
        // All three output groups: the racks may sit on another one than the recording.
        readWingPatch(inputFields: ["mode"]) { [weak self] result in
            guard let self = self else { return }
            switch result {
            case .failure(let e):
                self.busy = false
                self.app.report(L("Soundcheck: ", "Soundcheck: ") + e.localizedDescription, .error)
            case .success(let (patch, values)):
                // A lost answer would silently leave an instrument on the stage input.
                let unanswered = WingPatchQuery.missing(values)
                guard unanswered.isEmpty else {
                    self.busy = false
                    self.file.write("Soundcheck", "не включён: без ответа \(unanswered.count): \(unanswered.prefix(5).joined(separator: ", "))")
                    self.app.report(L("Soundcheck не включён: пульт ответил не на все запросы", "Soundcheck not entered: the console did not answer every query"), .error)
                    return
                }
                let group = self.config.soundcheckGroup.isEmpty ? (patch.outputGroup ?? "MOD") : self.config.soundcheckGroup
                let plan = SoundcheckPlan.make(patch, group: group, firstPlayback: self.config.firstPlayback(group))
                if let shown = expecting {
                    let diff = SoundcheckPlan.differences(shown, plan)
                    if !diff.isEmpty {
                        self.busy = false
                        self.file.write("Soundcheck", "не включён: патч на пульте отличается (\(Self.places(diff)))")
                        // The window shows names and colours, which switching does not read.
                        if let onMismatch = onMismatch {
                            self.readWingPatch { full in if case .success(let (p, _)) = full { onMismatch(p) } }
                        }
                        self.app.announce(L("Soundcheck не включён: патч на пульте отличается от показанного (\(Self.places(diff))). План обновлён с пульта",
                                        "Soundcheck not entered: the console's patch differs from the one shown (\(Self.places(diff))). The plan is updated from the console"), .warning)
                        return
                    }
                }
                guard plan.canEnter else {
                    self.busy = false
                    self.app.report(plan.problems.isEmpty ? L("Soundcheck: нечего переключать", "Soundcheck: nothing to switch")
                                : L("Soundcheck не включён: ", "Soundcheck not entered: ") + plan.problems.joined(separator: "; "), .error)
                    return
                }
                // The playback inputs' modes are not part of the patch read: asked now.
                let missing = Array(Set(plan.writes.map(\.address).filter { values[$0] == nil })).sorted()
                if missing.isEmpty { return self.apply(plan, group: group, values: values) }
                self.queryValues(missing) { more in
                    self.apply(plan, group: group, values: values.merging(more) { a, _ in a })
                }
            }
        }
    }

    /// Keeps what the console has, writes the plan and reads it back.
    func apply(_ plan: SoundcheckPlan, group: String, values: [String: String]) {
        guard let state = SoundcheckState.enter(plan, current: values) else {
            self.busy = false
            self.app.report(L("Soundcheck: пульт ответил не на все запросы", "Soundcheck: the console did not answer every query"), .error)
            return
        }
        // Kept before the first write, so even a crash halfway can go back.
        self.app.update { $0.soundcheck = state }
        self.values = values.filter { state.applied[$0.key] != nil }
        self.file.write("Soundcheck", "вход: \(state.order.count) значений, \(group), воспроизведение с \(plan.firstPlayback)")
        if self.config.reaperUnarmOnSoundcheck { self.app.reaperLink.unarmAll() }
        self.writeValues(state.writes) {
            self.queryValues(state.order) { now in
                self.values = now
                self.busy = false
                let failed = state.order.filter { !SoundcheckValue.same(now[$0], state.applied[$0]) }
                if failed.isEmpty {
                    self.app.announce(L("Soundcheck: \(plan.rows.filter(\.plays).count) инструментов с воспроизведения", "Soundcheck: \(plan.rows.filter(\.plays).count) instruments from playback"), .success)
                } else {
                    self.app.announce(L("Soundcheck включён не полностью, не записалось: ", "Soundcheck only partly on, not written: ") + Self.places(failed), .error)
                }
            }
        }
    }

    /// Puts back what the soundcheck replaced; what was changed by hand meanwhile stays.
    public func exit() {
        guard !busy, let state = config.soundcheck else { return }
        guard wingRunning else {
            app.report(L("Soundcheck: WING не подключён", "Soundcheck: WING is not connected"), .warning)
            return
        }
        start(false)
        queryValues(state.order) { [weak self] now in
            guard let self = self else { return }
            guard now.count == state.order.count else {
                self.busy = false
                self.app.report(L("Soundcheck: пульт ответил не на все запросы, патч не возвращён", "Soundcheck: the console did not answer every query, patch not restored"), .error)
                return
            }
            let (writes, changed) = state.exit(current: now)
            self.file.write("Soundcheck", "выход: вернуть \(writes.count), изменено вручную \(changed.count)")
            self.writeValues(writes) {
                self.queryValues(state.order) { after in
                    let failed = writes.map(\.address).filter { !SoundcheckValue.same(after[$0], state.saved[$0]) }
                    guard failed.isEmpty else {
                        self.values = after
                        self.busy = false
                        self.app.announce(L("Живой звук возвращён не полностью, не записалось: ", "Live patch only partly restored, not written: ") + Self.places(failed), .error)
                        return
                    }
                    // Left before busy ends, so the button does not show the soundcheck again for a moment.
                    self.app.update { $0.soundcheck = nil }
                    self.values = [:]
                    self.busy = false
                    if changed.isEmpty {
                        self.app.announce(L("Живой звук", "Live"), .success)
                    } else {
                        self.app.announce(L("Живой звук. Изменено вручную, оставлено как есть: ", "Live. Changed by hand, left as it is: ") + Self.placesWithParts(changed.reversed()), .warning)
                    }
                }
            }
        }
    }

    /// Asks the console again what the soundcheck addresses hold (after connecting or a scene).
    public func refresh() {
        guard let st = config.soundcheck, wingRunning, !busy else { return }
        queryValues(st.order) { [weak self] now in
            guard let self = self else { return }
            self.values.merge(now) { _, new in new }
            self.app.labels.labelSnapshotButtons()
            if self.look == .mixed || self.look == .live {
                let back = st.order.filter { !SoundcheckValue.same(now[$0], st.applied[$0]) }
                self.app.report(L("Soundcheck: на пульте изменены ", "Soundcheck: changed on the console: ") + Self.places(back), .warning)
            }
        }
    }

    /// The output group the soundcheck uses for this patch.
    public func planGroup(_ patch: WingPatch?) -> String {
        config.soundcheckGroup.isEmpty ? (patch?.outputGroup ?? "MOD") : config.soundcheckGroup
    }

    /// The last plan shown, with what it was made from: the window redraws far more often than these change.
    var cachedPlan: (patch: WingPatch, group: String, first: Int, plan: SoundcheckPlan)?

    /// Checks the plan on the patch at hand, without writing anything.
    public func plan(_ patch: WingPatch) -> SoundcheckPlan {
        let group = planGroup(patch)
        let first = config.firstPlayback(group)
        if let c = cachedPlan, c.group == group, c.first == first, c.patch == patch { return c.plan }
        let plan = SoundcheckPlan.make(patch, group: group, firstPlayback: first)
        cachedPlan = (patch, group, first, plan)
        return plan
    }

    /// See every WING message before the repeat filter, one per query in flight.
    var wingTaps: [UUID: (OscMessage) -> Void] = [:]

    /// Reads the SoundGrid outputs, the channels' sources and the names of the inputs in use from
    /// the console; also every answer by address. Switching asks less: only the inputs' mode.
    public func readWingPatch(groups: [String] = WingPatch.outputGroups, inputFields: [String] = WingPatchQuery.inputFields,
                              _ done: @escaping (Result<(patch: WingPatch, values: [String: String]), Error>) -> Void) {
        guard wingRunning else {
            done(.failure(BridgeError(L("WING не подключён", "WING is not connected"))))
            return
        }
        let first = groups.flatMap(WingPatchQuery.outputAddresses) + WingPatchQuery.channelAddresses()
        file.write("WING", "чтение патча: \(first.count) запросов, \(groups.joined(separator: "+"))")
        queryValues(first) { [weak self] answers in
            let sources = WingPatchQuery.sources(answers, groups: groups)
            self?.queryValues(WingPatchQuery.inputAddresses(sources, fields: inputFields)) { more in
                let all = answers.merging(more) { a, _ in a }
                self?.file.write("WING", "чтение патча: ответов \(all.count)")
                if all.isEmpty {
                    done(.failure(BridgeError(L("WING не ответил", "WING did not answer"))))
                } else {
                    done(.success((WingPatchQuery.patch(all), all)))
                }
            }
        }
    }

    /// Times an unanswered address is asked again: a lossy network drops some questions or answers.
    static let queryRetries = 2

    /// Asks the console for these addresses and collects the answers until it goes quiet; the ones
    /// left unanswered are asked again, up to `queryRetries` times.
    func queryValues(_ addresses: [String], _ done: @escaping ([String: String]) -> Void) {
        let wanted = Set(addresses)
        var answers: [String: String] = [:]
        var last = Date()
        let id = UUID()
        wingTaps[id] = { m in
            guard wanted.contains(m.address) else { return }
            answers[m.address] = m.primaryValue ?? ""
            last = Date()
        }
        func ask(_ list: [String], retriesLeft: Int) {
            // The quiet wait counts from this round's questions, not the last answer of the previous one.
            last = Date()
            sendQueries(list) { [weak self] in
                self?.waitQuiet({ last }) {
                    guard let self = self else { return }
                    let missing = list.filter { answers[$0] == nil }
                    if !missing.isEmpty && retriesLeft > 0 && self.wingRunning {
                        self.file.write("WING", "без ответа \(missing.count) из \(addresses.count), спрашиваю снова")
                        ask(missing, retriesLeft: retriesLeft - 1)
                        return
                    }
                    self.wingTaps[id] = nil
                    done(answers)
                }
            }
        }
        ask(addresses, retriesLeft: Self.queryRetries)
    }

    /// Sends questions in small batches, so the console's input buffer keeps up.
    func sendQueries(_ addresses: [String], then: @escaping () -> Void) {
        guard !addresses.isEmpty else { return then() }
        for a in addresses.prefix(16) { wing.send(OscMessage.encodeBare(a)) }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.03) { [weak self] in
            self?.sendQueries(Array(addresses.dropFirst(16)), then: then)
        }
    }

    /// Calls `then` once no answer has come for half a second, or after four seconds.
    func waitQuiet(_ last: @escaping () -> Date, started: Date = Date(), then: @escaping () -> Void) {
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) { [weak self] in
            if Date().timeIntervalSince(last()) > 0.5 || Date().timeIntervalSince(started) > 4 {
                then()
            } else {
                self?.waitQuiet(last, started: started, then: then)
            }
        }
    }
}
