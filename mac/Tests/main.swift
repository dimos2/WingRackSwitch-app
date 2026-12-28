// Checks of WingCore logic that needs neither a console nor SuperRack. Built together with the
// WingCore sources (so internal helpers are reachable) and run by build.sh.
import Foundation

var failures = 0
// The checks compare Russian texts whatever the system language is.
Lang.english = false

func check(_ ok: Bool, _ what: String, line: Int = #line) {
    if !ok {
        failures += 1
        print("✗ \(what) (строка \(line))")
    }
}

// OSC codec: what is encoded decodes back unchanged.
let msg = OscMessage("/waves.com/remote/ShowRack", [.int(7), .float(0.5), .string("Куплет"), .bool(true)])
check(OscMessage.decode(msg.encode()) == msg, "OSC: кодирование и разбор")
check(OscMessage.decode(OscMessage.encodeBare("/?"))?.address == "/?", "OSC: адрес без тегов")

// SuperRack rack list: [index name inputs outputs inFormat outFormat firstIn firstOut mute in sgGroup] per rack.
// "Oh W" and "Kick W" as SuperRack 15.12 sent them on 2026-11-16: the eighth field is the first output.
let racks = ProLinkServer.parseRacks([
    .int(3),
    .arrayOpen, .int(0), .string("Oh W"), .int(2), .int(2), .int(101), .int(101), .int(29), .int(0), .bool(false), .bool(true), .int(0), .arrayClose,
    .arrayOpen, .int(1), .string("Kick W"), .int(1), .int(1), .int(100), .int(100), .int(23), .int(3), .bool(false), .bool(true), .int(0), .arrayClose,
    .arrayOpen, .int(2), .string("Drums"), .int(1), .int(1), .int(100), .int(100), .int(-1), .int(-1), .bool(false), .bool(false), .int(0), .arrayClose,
])
check(racks == [RackInfo(index: 0, name: "Oh W", firstInput: 29, inputs: 2, outputs: 2, firstOutput: 0),
                RackInfo(index: 1, name: "Kick W", firstInput: 23, inputs: 1, outputs: 1, firstOutput: 3),
                RackInfo(index: 2, name: "Drums", firstInput: -1, inputs: 1, outputs: 1, firstOutput: -1)], "ProLink: список Rack")
check(racks[0].lastInput == 30 && racks[1].lastInput == 23, "ProLink: последний вход Rack по числу входов")
check(!racks[2].hasInput, "ProLink: Rack без входа")
// A rack saved in the config before inputs/outputs were read: lastInput is ignored, one input assumed.
let oldRack = try! JSONDecoder().decode(RackInfo.self, from: Data(#"{"index":0,"name":"Vox","firstInput":4,"lastInput":9}"#.utf8))
check(oldRack == RackInfo(index: 0, name: "Vox", firstInput: 4) && oldRack.lastInput == 4, "ProLink: старый сохранённый Rack")
check(Strips.inputChoices(40) == [8, 16, 24, 32, 40] && Strips.inputChoices(12) == [8, 12, 16, 24, 32, 40], "Патч: выбор числа каналов")
// GiveRackInfo: the request id first, then the same list.
check(ProLinkServer.parseRacks([.int(7), .int(1),
    .arrayOpen, .int(0), .string("Vox"), .int(2), .int(2), .int(101), .int(101), .int(4), .int(0), .bool(false), .bool(true), .int(0), .arrayClose,
]) == [RackInfo(index: 0, name: "Vox", firstInput: 4, inputs: 2, outputs: 2, firstOutput: 0)], "ProLink: GiveRackInfo")

// A new rack opening replaces rack openings and plugin steps still waiting, keeps the rest.
let waiting = [ProLinkServer.Command(name: "ShowRack", args: [.int(1)]),
               ProLinkServer.Command(name: "NavigatePlugin", args: [.int(0)]),
               ProLinkServer.Command(name: "ChangeControllerValue", args: [.int(3)])]
let queue = ProLinkServer.replacingRackOpening(waiting, with: ProLinkServer.Command(name: "ShowRack", args: [.int(9)]))
check(queue.map(\.name) == ["ChangeControllerValue", "ShowRack"], "ProLink: очередь схлопывается")
check(ProLinkServer.failure(1, "Request /waves.com/remote/NavigatePlugin ID = 99 failed, got timeout.") == nil, "ProLink: шаг за край слотов — не ошибка")
check(ProLinkServer.failure(1, "Request /waves.com/remote/RecallSnapshot ID = 7 failed, got timeout.")
      == CommandFailure(command: "RecallSnapshot", code: 1, message: "RecallSnapshot: общая ошибка (код 1)"), "ProLink: имя команды из «Request …»")
check(ProLinkServer.failure(2, "/waves.com/remote/ShowRack failed")
      == CommandFailure(command: "ShowRack", code: 2, message: "ShowRack: нет Rack с таким входом (код 2)"), "ProLink: текст отказа")
check(ProLinkServer.failure(39, nil) == CommandFailure(command: nil, code: 39, message: "команда: файл сессии не найден (код 39)"), "ProLink: отказ без имени команды")
check(ProLinkServer.failure(0, "/waves.com/remote/ShowRack succeeded") == nil, "ProLink: успех — не ошибка")

// Scenes go by file name.
check(ShowSync.fileStem(OscMessage("/$ctl/lib/$active", [.string("I:/DIMOS/Куплет.snap")]), ".snap") == "Куплет", "Сцена: имя из файла")
check(ShowSync.fileStem(OscMessage("/$ctl/lib/$active", [.string("")]), ".snap") == nil, "Сцена: пусто")
do {
    // "$active" at 10 s; messages as (address, value, time).
    func verdict(_ msgs: [(String, String, Double)], final: Bool = true) -> SceneTraffic.Verdict? {
        var t = SceneTraffic()
        for m in msgs { t.add(OscMessage(m.0, [.string(m.1)]), m.2) }
        return t.verdict(activeAt: 10, final: final)
    }
    let burst = (1...6).map { ("/ch/\($0)/fdr", "0", 9.95) }
    let fader = (0..<40).map { ("/ch/1/fdr", "\($0)", 9.0 + Double($0) * 0.04) }
    check(verdict([]) == .saved && verdict([], final: false) == nil, "Сцена: один $active — сохранение, но не сразу")
    check(verdict(burst, final: false) == .loaded, "Сцена: пачка до $active — загрузка сразу")
    check(verdict(burst.map { ($0.0, $0.1, 10.05) }, final: false) == .loaded, "Сцена: пачка после $active — загрузка")
    check(verdict(fader) == .saved, "Сцена: движение фейдера — всё равно сохранение")
    check(verdict(fader + burst) == .loaded, "Сцена: загрузка при движении фейдера")
    check(verdict([("/ch/3/mute", "1", 9.95)]) == .loaded, "Сцена: загрузка с одним отличием")
    check(verdict([("/ch/1/fdr", "1", 9.0), ("/ch/1/fdr", "2", 9.95)]) == .unclear, "Сцена: медленный фейдер — непонятно")
    check(verdict([("/$ctl/lib/$scenes", "1", 10.01), ("/$ctl/lib/$actidx", "4", 10.02)]) == .saved, "Сцена: добавлена в шоу — сохранение")
    check(verdict([("/$ctl/lib/$actidx", "2", 9.99)]) == .loaded && verdict([("/$ctl/lib/$action", "GO", 9.98)]) == .loaded, "Сцена: вызов из шоу и GO")
    check(verdict([("/ch/3/mute", "1", 5), ("/ch/4/mute", "1", 11)]) == .saved, "Сцена: чужое время не в счёт")
}
check(TempoControl.delayTimeMs(OscMessage("/fx/4/time", [.string("473"), .float(0.1574), .float(473)])) == 473, "Темп: время дилея WING")
check(TempoControl.delayTimeMs(OscMessage("/$ctl/user/3/1/bu/val", [.string("127"), .float(1), .float(127)])) == nil, "Темп: кнопка — не время дилея")
check(TempoControl.addTap([0, 600, 1200], 1800) == [0, 600, 1200, 1800], "Тап: ровный темп копится")
check(TempoControl.addTap([0, 600, 1200, 1800, 2400], 3000) == [600, 1200, 1800, 2400, 3000], "Тап: среднее по последним пяти")
check(TempoControl.addTap([0, 600, 1200], 1620) == [1200, 1620], "Тап: новый темп без паузы — новый счёт")
check(TempoControl.addTap([0, 600], 3000) == [3000], "Тап: после паузы — новый счёт")
// Right after a recall SuperRack still reports the snapshot it is leaving.
check(ProLinkServer.takeCurrentSnapshot(2, recalling: 1, sinceRecallMs: 300) == false
      && ProLinkServer.takeCurrentSnapshot(1, recalling: 1, sinceRecallMs: 300)
      && ProLinkServer.takeCurrentSnapshot(2, recalling: 1, sinceRecallMs: 1500)
      && ProLinkServer.takeCurrentSnapshot(2, recalling: nil, sinceRecallMs: .max), "Снапшоты: старый номер сразу после вызова не берётся")
check(TempoControl.addTap([0, 450], 513) == [0, 450] && TempoControl.addTap([0], 150) == [0], "Тап: дребезг через 63 мс не считается")
check(ShowSync.fileStem(OscMessage("/$ctl/lib/$actshow", [.string("I:/Тур.show")]), ".show") == "Тур", "Шоу: имя из файла")
check(AppController.controlPlace("/$ctl/user/1/3/bu/val") == "Custom Controls, слой 1, верхняя кнопка 3", "Обучение: место кнопки")
check(AppController.controlPlace("/$ctl/gpio/2/gpstate") == "GPIO 2" && AppController.controlPlace("/ch/1/fdr") == nil, "Обучение: GPIO и не кнопка")

// Patch entries follow renames by name and fall back to the index.
let list = [RackInfo(index: 0, name: "Vox", firstInput: 0), RackInfo(index: 1, name: "Gtr", firstInput: 1)]
check(AppController.resolve(PatchEntry(channel: 1, rackIndex: 5, rackName: "Gtr"), list)?.index == 1, "Патч: по имени")
check(AppController.resolve(PatchEntry(channel: 1, rackIndex: 0, rackName: "Old"), list)?.index == 0, "Патч: по номеру")
// Each SuperRack session has its own patch.
do {
    func rack(_ i: Int, _ n: String, _ input: Int? = nil) -> RackInfo { RackInfo(index: i, name: n, firstInput: input ?? i) }
    func e(_ ch: Int, _ i: Int, _ n: String) -> PatchEntry { PatchEntry(channel: ch, rackIndex: i, rackName: n) }
    let mine = [rack(0, "Kick"), rack(1, "Vox"), rack(2, "Rack 3")]
    let base = SessionPatch.Base(session: "/a.sprk", patch: [e(1, 0, "Kick"), e(2, 1, "Vox"), e(3, 2, "Rack 3")], racks: mine)
    let his = [rack(0, "Mix"), rack(1, "FX"), rack(2, "Rack 3")]
    func fit(_ s: String?, _ racks: [RackInfo], _ stored: [String: [PatchEntry]] = [:]) -> [PatchEntry] {
        SessionPatch.patch(base, session: s, racks: racks, stored: stored)
    }
    check(fit("/b.sprk", his) == [], "Сессии: чужие Rack — патч пуст, «Rack 3» не считается")
    check(fit("/b.sprk", his, ["/b.sprk": [e(65, 0, "Mix")]]) == [e(65, 0, "Mix")], "Сессии: знакомая — её патч")
    check(fit("/b.sprk", mine) == base.patch, "Сессии: «Сохранить как» — патч целиком")
    check(fit("/b.sprk", [rack(0, "Vox"), rack(1, "Bass")]) == [e(2, 0, "Vox")], "Сессии: новая — по именам")
    check(fit("", [rack(0, "Rack 1")], ["": base.patch]) == [], "Сессии: без файла — не из запомненных")
    check(fit("/a.sprk", [rack(0, "Vox", 1), rack(1, "Kick", 0), rack(2, "Rack 3")]).map(\.rackIndex) == [1, 0, 2], "Сессии: Rack переставлены")
    check(fit("/a.sprk", [rack(0, "Kick In"), rack(1, "Vox"), rack(2, "Rack 3")])[0] == e(1, 0, "Kick In"), "Сессии: Rack переименован")
    check(fit("/a.sprk", [rack(0, "Mix", 30), rack(1, "Vox"), rack(2, "Rack 3")])[0] == e(1, 0, "Kick"), "Сессии: другой Rack на том же месте не подменяет")
    check(fit(nil, mine) == base.patch, "Сессии: имя не прочитано — патч прежний")
    let first = SessionPatch.Base(session: nil, patch: base.patch, racks: mine)
    check(SessionPatch.patch(first, session: "/a.sprk", racks: mine, stored: [:]) == base.patch, "Сессии: старый общий патч — первой сессии")
    var c = AppConfig()
    c.patchSession = "/a.sprk"
    c.sessionPatches = ["/b.sprk": [e(65, 0, "Mix")]]
    check((try? JSONDecoder().decode(AppConfig.self, from: JSONEncoder().encode(c))) == c, "Сессии: в настройках")
    check(SuperRackPrefs.edition(ofFile: "SPRK.Mixer SoundGrid.preferences") == "SoundGrid" && SuperRackPrefs.edition(ofFile: "SPRKP.Mixer.preferences") == "Performer"
          && SuperRackPrefs.edition(ofFile: "SoundGrid.Driver.preferences") == nil, "SuperRack: файл настроек по версии")
}
// The same through the controller: racks and the session's path arrive in either order.
do {
    let file = FileManager.default.temporaryDirectory.appendingPathComponent("wrs-checks-\(UUID().uuidString).json")
    setenv("WINGRACKSWITCH_CONFIG", file.path, 1)
    defer { unsetenv("WINGRACKSWITCH_CONFIG"); try? FileManager.default.removeItem(at: file) }
    func racks(_ names: [String]) -> [RackInfo] { names.enumerated().map { RackInfo(index: $0.offset, name: $0.element, firstInput: $0.offset) } }
    let mine = racks(["Kick", "Snare", "Vox"]), his = racks(["Mix", "FX", "Vox"])
    var c = AppConfig()
    c.logToFile = false
    c.knownRacks = mine
    c.patch = [PatchEntry(channel: 1, rackIndex: 0, rackName: "Kick"), PatchEntry(channel: 2, rackIndex: 1, rackName: "Snare")]
    let own = c.patch
    try? c.save()
    let app = AppController()
    var open: String? = "/a.sprk"
    app.sessionProbe = { open }
    func settle() { app.patchChangedAt = .distantPast; app.watchSession() }
    app.onRacksChanged(mine); settle()
    check(app.config.patch == own && app.patchSessionName == "a", "Сессии: общий патч достался открытой")
    // Racks first, the path a moment later; every rack sits at the same input as before.
    app.onRacksChanged(his)
    open = "/b.sprk"; app.fitPatch()
    check(app.config.patch.isEmpty && app.config.sessionPatches["/a.sprk"] == own, "Сессии: Rack раньше имени — патч прежней цел")
    check(app.showSync.rackRenames().isEmpty && app.patchBase != nil, "Сессии: пока меняется, Rack не переименовываются")
    settle()
    app.toggleCell(65, his[0])
    let mix = app.config.patch
    // The path first, then the racks.
    open = "/a.sprk"; app.fitPatch(); app.onRacksChanged(mine); settle()
    check(app.config.patch == own && app.config.sessionPatches["/b.sprk"] == mix, "Сессии: имя раньше Rack")
    // Cleared here, another session opened, then undone: the patch returns to its own session.
    app.clearPatch()
    let undo = app.toast?.undo
    open = "/b.sprk"; app.fitPatch(); app.onRacksChanged(his); settle()
    undo?()
    check(app.config.patch == mix && app.config.sessionPatches["/a.sprk"] == own, "Сессии: «Вернуть» после смены сессии")
    // As SuperRack does it: the path at once, the racks 6 s later.
    func wait(_ s: TimeInterval) { app.patchChangedAt = app.patchChangedAt.addingTimeInterval(-s); app.watchSession() }
    let clash = racks(["FX", "Kick", "Snare"])
    open = "/new.sprk"; app.fitPatch(); wait(6)
    check(app.patchUnsettled, "Сессии: Rack ещё не пришли — ждём")
    app.onRacksChanged(clash); wait(5)
    check(app.config.patch.isEmpty && !app.patchUnsettled, "Сессии: незнакомая не принимается за «Сохранить как»")
    app.toggleCell(7, clash[1]); app.toggleCell(8, clash[2])
    let third = app.config.patch
    for _ in 0..<3 {
        open = "/a.sprk"; app.fitPatch(); wait(6); app.onRacksChanged(mine); wait(5)
        check(app.config.patch == own, "Сессии: туда и обратно, первая цела")
        open = "/new.sprk"; app.fitPatch(); wait(6); app.onRacksChanged(clash); wait(5)
        check(app.config.patch == third, "Сессии: туда и обратно, вторая цела")
    }
    app.update { $0.patch = [PatchEntry(channel: 3, rackIndex: 1, rackName: "Gone"), PatchEntry(channel: 4, rackIndex: 1, rackName: "Kick")] }
    app.dedupePatch(clash)
    check(app.config.patch.count == 2, "Патч: найденный по номеру не снимает настоящий")
    open = "/b.sprk"; app.fitPatch(); wait(6); app.onRacksChanged(his); wait(5)
    open = "/c.sprk"; app.fitPatch(); settle()
    check(app.config.patch == mix && app.patchSessionName == "c", "Сессии: «Сохранить как»")
    open = ""; app.fitPatch(); app.onRacksChanged(racks(["Rack 1", "Rack 2"])); settle()
    check(app.config.patch.isEmpty && app.patchSessionName == "" && app.config.sessionPatches["/c.sprk"] == mix, "Сессии: новая пустая")
    // Two channels swap names on WING: the racks are renamed, the patch stays with the racks.
    open = "/swap.sprk"; app.fitPatch(); wait(6); app.onRacksChanged(mine); wait(5)
    app.update { $0.patch = own }
    app.showSync.sentRackNames = [0: "Snare", 1: "Kick"]
    app.onRacksChanged(racks(["Snare", "Snare", "Vox"]))
    app.onRacksChanged(racks(["Snare", "Kick", "Vox"])); wait(5)
    check(app.config.patch.map(\.rackIndex) == [0, 1] && app.config.patch.map(\.rackName) == ["Snare", "Kick"], "Имена Rack: обмен именами каналов не меняет Rack")
    app.onRacksChanged(mine); wait(5)
    check(app.config.patch.map(\.rackIndex) == [1, 0], "Имена Rack: переставленные в SuperRack — патч за именем")
    // The label to give back survives a dropout.
    let nameAddress = "/$ctl/user/1/4/bu/name"
    app.labels.keepButtonLabel(nameAddress, "FX MUTE")
    app.labels.forgetConsoleControls()
    app.labels.keepButtonLabel(nameAddress, "TAP")
    check(app.config.snapshotLabelBackup.first { $0.address == nameAddress }?.value == "FX MUTE", "Кнопки: своя подпись не затирает исходную")
    app.labels.keepButtonLabel(nameAddress, nil)
    check(app.config.snapshotLabelBackup.first { $0.address == nameAddress }?.value == "FX MUTE", "Кнопки: нет ответа — исходная цела")
    app.labels.keepButtonLabel(nameAddress, "SOLO")
    check(app.config.snapshotLabelBackup.first { $0.address == nameAddress }?.value == "SOLO", "Кнопки: новая подпись на пульте запоминается")
    // Every learned place is asked about, and a press of someone else's button is known.
    let store = "/$ctl/user/1/3/bu"
    app.update { $0.storeSnapshot = ControlBinding(address: store + "/val"); $0.controlFnames[store] = "CC 5:0" }
    app.relabelControls(center: false)
    check(app.labels.askedElements.contains(store), "Кнопки: спрошена и кнопка без подписи")
    _ = app.labels.onElementSetup(OscMessage(store + "/mode", [.string("MIDICCP")]))
    _ = app.labels.onElementSetup(OscMessage(store + "/$fname", [.string("CC 9:0")]))
    check(app.labels.isForeign(store + "/val"), "Кнопки: чужая «Сохранить снапшот»")
    app.labels.relabel?.cancel()
    app.pendingSave?.cancel()
}
var config = AppConfig()
config.patch = [PatchEntry(channel: 3, rackIndex: 1, rackName: "Gtr"), PatchEntry(channel: 4, rackIndex: 0, rackName: "Vox")]
let taken = AppController.takeRack(&config, list[1], for: 1, list)
check(taken == [3] && config.patch.map(\.channel) == [4], "Патч: Rack забирается с другого канала")
let renames = (1...7).map { (rack: RackInfo(index: $0, name: "Rack \($0)", firstInput: $0), name: "Ch \($0)") }
check(ShowSync.renameSummary(Array(renames.prefix(2))) == "Rack 1 → Ch 1, Rack 2 → Ch 2", "Имена Rack: список")
check(ShowSync.renameSummary(renames).hasSuffix("Rack 5 → Ch 5 и ещё 2"), "Имена Rack: длинный список")

// Strips: CH 1–40, then aux, buses, mains and matrices in selidx order.
check(Strips.count == 76, "Полосы: 76 по selidx")
check(Strips.label(41) == "AUX 1" && Strips.label(49) == "BUS 1" && Strips.label(65) == "MAIN 1" && Strips.label(76) == "MTX 8", "Полосы: подписи")
check(Strips.nameAddress(66) == "/main/2/$name" && Strips.fromNameAddress("/mtx/3/$name") == 71, "Полосы: адрес имени")
check(Strips.fromNameAddress("/ch/41/$name") == nil && Strips.fromNameAddress("/ch/40/$name") == 40, "Полосы: каналов 40")
check(Strips.fromNameAddress("/ch/3/name") == nil, "Полосы: своё имя канала не то, что показывает пульт")
check(Strips.rows(24).count == 24 + 36 && Strips.rows(24)[24] == 41, "Полосы: строки сетки")
check(!Strips.inPatch(30, 24) && Strips.inPatch(50, 24), "Полосы: в патче")

// A broken config still gives up the ProLink device id.
let broken = #"{ "wingIp" : "10.0.0.2", "proLinkDeviceId" : "CFED464C74394DE88704F9B113A0C76C", "patch" : [ {"#
check(AppConfig.salvageDeviceId(broken) == "cfed464c74394de88704f9b113a0c76c", "Настройки: ID из битого файла")
check(AppConfig.salvageDeviceId("{}") == nil, "Настройки: ID нет")
// Keys from older versions ("encoderPress", plugin numbers) are ignored, the rest still loads.
let older = #"{ "encoder" : { "address" : "/$ctl/user/3/1/enc/val", "value" : "" }, "encoderPress" : { "address" : "/$ctl/user/3/1/bu/val", "value" : "" }, "#
    + #""selectPluginSlot" : true, "patch" : [ { "channel" : 3, "rackIndex" : 1, "rackName" : "Gtr", "slot" : 2 } ] }"#
let olderConfig = try? JSONDecoder().decode(AppConfig.self, from: Data(older.utf8))
check(olderConfig?.encoder.address == "/$ctl/user/3/1/enc/val", "Настройки: старый encoderPress")
check(olderConfig?.patch == [PatchEntry(channel: 3, rackIndex: 1, rackName: "Gtr")], "Настройки: старый номер плагина в патче")

// SuperRack's preferences keep the Assign (and the vendor) in a hex-encoded preset.
let preset = "<ExternalServiceSurfacePreset><Console><ConsoleUUID>00:11:22:33:44:55:66:77:88:99:aa:bb:cc:dd:ee:ff:</ConsoleUUID><ConsoleVendorId>1</ConsoleVendorId></Console></ExternalServiceSurfacePreset>"
let prefs = "<Surface><Preset>\(Array(preset.utf8).map { String(format: "%02x ", $0) }.joined())</Preset></Surface>"
check(SuperRackPrefs.assignedVendor(deviceId: [UInt8](hex: "00112233445566778899aabbccddeeff")!, preferences: prefs) == 1, "SuperRack: привязка как DiGiCo")
check(SuperRackPrefs.assignedVendor(deviceId: [UInt8](repeating: 1, count: 16), preferences: prefs) == nil, "SuperRack: чужой ID")
let dir = "/Users/Shared/Waves/SuperRack Performer/Integrated Sessions"
check(SuperRackPrefs.lastSession(preferences: "<Mixer><LastSessionName>\(dir)/Tom &amp; Jerry.sprk</LastSessionName></Mixer>") == "\(dir)/Tom & Jerry.sprk", "SuperRack: открытая сессия")
check(SuperRackPrefs.lastSession(preferences: "<LastSessionName></LastSessionName>") == "", "SuperRack: новая сессия")
check(SuperRackPrefs.sessionName("\(dir)/Шоу.sprk", in: dir + "/") == "Шоу", "SuperRack: сессия в папке")
check(SuperRackPrefs.sessionName("/Users/Shared/Waves/SuperRack Performer/Templates/Empty Session.sprk", in: dir) == nil, "SuperRack: сессия не из папки")
check(SuperRackPrefs.sessionName("", in: dir) == nil, "SuperRack: сессия без имени")

check(WingInfo.parse("WING,192.168.1.62,Stage,wing-fullsize,S123,3.1.0")?.firmware == "3.1.0", "WING: ответ на поиск")
check(AppController.isCustomEncoder("/$ctl/user/U1/1/enc/val"), "Энкодер Custom Controls")
// Encoder: absolute position → steps; a jump is a recall, not a turn.
check(AppController.encoderSteps(65.0 / 127, from: 64.0 / 127, custom: true, scale: 100) == 1, "Энкодер: щелчок вправо")
check(AppController.encoderSteps(63.0 / 127, from: 64.0 / 127, custom: true, scale: 100) == -1, "Энкодер: щелчок влево")
check(AppController.encoderSteps(10.0 / 127, from: 64.0 / 127, custom: true, scale: 100) == 0, "Энкодер: скачок")
check(AppController.encoderSteps(0.5, from: nil, custom: true, scale: 100) == 0, "Энкодер: первое значение")
check(AppController.acceleration(20) == 4 && AppController.acceleration(50) == 2 && AppController.acceleration(200) == 1, "Энкодер: ускорение")
check(TempoControl.tempoAcceleration(20) == 2 && TempoControl.tempoAcceleration(200) == 1, "Энкодер темпа: ускорение")

// WING copies of a message within a few ms are skipped; press, release and a new press are not copies.
var repeatFilter = RepeatFilter()
check(!repeatFilter.isRepeat("/$ctl/$stat/selidx", "5", 1000), "Повтор: первое сообщение")
check(repeatFilter.isRepeat("/$ctl/$stat/selidx", "5", 1000), "Повтор: копия в ту же мс")
check(!repeatFilter.isRepeat("/$ctl/$stat/selidx", "5", 1000 + RepeatFilter.windowMs + 1), "Повтор: позже окна")
check(!repeatFilter.isRepeat("/$ctl/user/1/1/bu/val", "127", 2000)
      && !repeatFilter.isRepeat("/$ctl/user/1/1/bu/val", "0", 2001)
      && !repeatFilter.isRepeat("/$ctl/user/1/1/bu/val", "127", 2002), "Повтор: нажатие и отпускание")

// Values of the same addresses packed together after a silence are reported; a scene's spread is not.
var burstMeter = BurstMeter()
check(burstMeter.add("/ch/1/fdr", 0) == nil, "Пачка: первое сообщение")
for i in 1..<12 { _ = burstMeter.add(i % 2 == 0 ? "/ch/1/fdr" : "/ch/1/$fdr", 3000 + Double(i) * 0.1) }
let burstNote = burstMeter.add("/ch/1/fdr", 3100)
check(burstNote?.contains("11 сообщений") == true && burstNote?.contains("тишина 3000 мс") == true, "Пачка: запись в журнал (\(burstNote ?? "нет"))")
for i in 0..<20 { _ = burstMeter.add("/ch/\(i)/mute", 5000 + Double(i) * 0.1) }
check(burstMeter.add("/ch/1/fdr", 6000) == nil, "Пачка: разные адреса не пачка")

// The file keeps controls and the delay's TAP, not faders; SuperRack's "succeeded" is left out.
check(AppController.isControlAddress("/$ctl/user/1/3/bu/val") && AppController.isControlAddress("/$ctl/gpio/2/gpstate")
      && AppController.isControlAddress("/fx/4/time"), "Журнал: органы управления")
check(!AppController.isControlAddress("/ch/1/fdr") && !AppController.isControlAddress("/fx/4/fb"), "Журнал: фейдеры и параметры")
check(AppController.isSuccess(OscMessage("/waves.com/remote/ResultCommand", [.int(12), .int(0), .string("succeeded")]))
      && !AppController.isSuccess(OscMessage("waves.com/remote/ResultCommand", [.int(12), .int(1), .string("failed")]))
      && !AppController.isSuccess(OscMessage("/waves.com/remote/GiveCPUUsage", [.int(12), .int(0)])), "Журнал: успешный ResultCommand")
// Snapshot buttons are labelled with where a press goes.
let snapshotList = [ProLinkServer.Snapshot(index: 0, name: "Intro"), ProLinkServer.Snapshot(index: 1, name: "Verse"), ProLinkServer.Snapshot(index: 2, name: "")]
check(WingLabels.snapshotButtonText(snapshotList, 1, -1) == "< Intro", "Кнопки снапшотов: предыдущий")
check(WingLabels.snapshotButtonText(snapshotList, 1, 1) == "3 >", "Кнопки снапшотов: без имени — номер")
check(WingLabels.snapshotButtonText(snapshotList, 0, -1) == "< -", "Кнопки снапшотов: первый")
check(WingLabels.snapshotButtonText(snapshotList, nil, 1) == "Intro >" && WingLabels.snapshotButtonText(snapshotList, -1, -1) == "< 3",
      "Кнопки снапшотов: ничего не вызвано")
check(WingLabels.snapshotButtonText(nil, nil, 1) == "Snapshot >" && WingLabels.snapshotButtonText([], nil, -1) == "< -",
      "Кнопки снапшотов: список неизвестен или пуст")
// WING shows only Latin letters: labels for the console do not depend on the interface language.
check(WingLabels.snapshotButtonText([ProLinkServer.Snapshot(index: 0, name: "Куплет «Щука» — Ёж")], nil, 1) == "Kuplet \"Shchuka\" - Ezh >",
      "Подписи пульта: транслитерация")
check(WingLabels.consoleText("Vox 1 WSG") == "Vox 1 WSG" && WingLabels.consoleText("Ъ ь Юла") == "  Yula",
      "Подписи пульта: латиница не меняется, твёрдый и мягкий знак пропадают")
check(WingLabels.buttonNameAddress("/$ctl/user/1/3/bu/val") == "/$ctl/user/1/3/bu/name"
      && WingLabels.buttonNameAddress("/$ctl/user/user/2/bd/val") == "/$ctl/user/user/2/bd/name"
      && WingLabels.buttonNameAddress("/$ctl/gpio/1/gpstate") == nil
      && WingLabels.buttonNameAddress("/$ctl/user/3/1/enc/val") == nil, "Кнопки снапшотов: адрес подписи")

// Lit buttons: a push button the utility keeps at 127 sends only the 0 of the release when pressed.
check(WingLabels.element("/$ctl/user/3/4/bd/val") == "/$ctl/user/3/4/bd"
      && WingLabels.element("/$ctl/user/3/1/enc/$fname") == "/$ctl/user/3/1/enc"
      && WingLabels.element("/$ctl/user/3/1/led") == nil
      && WingLabels.element("/$ctl/gpio/1/gpstate") == nil, "Контролы: элемент по адресу")
check(WingLabels.isOurs(mode: "MIDICCP", fname: "CC 5:0", learned: "CC 5:0")
      && WingLabels.isOurs(mode: "MIDICC", fname: "CC 1:0", learned: nil), "Контролы: свой — MIDI и то же сообщение")
check(!WingLabels.isOurs(mode: "OFF", fname: "", learned: nil)
      && !WingLabels.isOurs(mode: "OTHER", fname: "TALK A", learned: nil)
      && !WingLabels.isOurs(mode: "MIDICCP", fname: "CC 7:0", learned: "CC 5:0"), "Контролы: не назначен, функция пульта, другое сообщение — чужой")
typealias BE = WingLabels.ButtonEvent
check(WingLabels.buttonEvent(on: true, toggle: false, echo: false, lit: false, held: false) == BE.press, "Кнопки: push, нажатие")
check(WingLabels.buttonEvent(on: false, toggle: false, echo: false, lit: true, held: true) == BE.release, "Кнопки: push, отпускание после 127")
check(WingLabels.buttonEvent(on: false, toggle: false, echo: false, lit: true, held: false) == BE.pressWhileLit, "Кнопки: push, 0 при горящей — нажатие")
check(WingLabels.buttonEvent(on: false, toggle: false, echo: false, lit: false, held: false) == BE.release, "Кнопки: push, 0 при погасшей — не нажатие")
check(WingLabels.buttonEvent(on: false, toggle: true, echo: false, lit: true, held: false) == BE.press
      && WingLabels.buttonEvent(on: true, toggle: true, echo: false, lit: false, held: false) == BE.press, "Кнопки: toggle, оба направления — нажатие")
check(WingLabels.buttonEvent(on: true, toggle: false, echo: true, lit: true, held: false) == BE.echo, "Кнопки: своё значение вернулось")
// The soundcheck button shows where it is going while switching, so a toggle press to leave is not lit again.
check(WingLabels.soundcheckButton(active: true, look: .soundcheck, target: false) == ("LIVE", false), "Кнопка Soundcheck: выход сразу LIVE и не горит")
check(WingLabels.soundcheckButton(active: false, look: .live, target: true) == ("SNDCHK", true), "Кнопка Soundcheck: вход сразу SNDCHK и горит")
check(WingLabels.soundcheckButton(active: true, look: .soundcheck, target: nil) == ("SNDCHK", true)
      && WingLabels.soundcheckButton(active: true, look: .live, target: nil) == ("LIVE", true)
      && WingLabels.soundcheckButton(active: false, look: .live, target: nil) == ("LIVE", false), "Кнопка Soundcheck: без переключения — по состоянию")
check(ReaperCommand.allCases.map(\.buttonLabel) == ["PLAY", "STOP", "REC", "+", "<", ">"], "Кнопки REAPER: подписи")

// Hotkeys: a typing key needs ⌘, ⌃ or ⌥; F-keys may go alone; modifiers alone are no combination.
check(Hotkey.make(keyCode: 0, command: false, option: false, control: false, shift: true, characters: "a") == nil, "Клавиши: ⇧A не годится")
check(Hotkey.make(keyCode: 0, command: false, option: true, control: true, shift: false, characters: "a")?.text == "⌃⌥A", "Клавиши: ⌃⌥A")
check(Hotkey.make(keyCode: 124, command: true, option: false, control: false, shift: true, characters: nil)?.text == "⇧⌘→", "Клавиши: ⇧⌘→")
check(Hotkey.make(keyCode: 97, command: false, option: false, control: false, shift: false, characters: nil)?.text == "F6", "Клавиши: F6 без модификатора")
check(Hotkey.make(keyCode: 55, command: true, option: false, control: false, shift: false, characters: nil) == nil, "Клавиши: один ⌘")
check(Hotkey.make(keyCode: 49, command: false, option: false, control: false, shift: false, characters: " ") == nil, "Клавиши: пробел без модификатора")

// REAPER ⇄ SuperRack: pairing by name, the Waves state in a VST3 chunk, SuperRack's preset hash.
check(Bridge.pairKey("El.Gtr 1 W") == "elgtr1" && Bridge.pairKey("Vox 1 WSG") == "vox1" && Bridge.pairKey("W") == "w", "Перенос: ключ имени")
let bridgePairs = Bridge.autoPairs(tracks: ["MASTER", "Kick", "Snare", "SnareB", "Elgtr1", "Vox1", "Bass"],
                                   racks: ["Kick W", "Snare W", "Snare Bot W", "El.Gtr 1 W", "Vox 1 WSG", "> WSG"])
check(bridgePairs.map { "\($0.track)-\($0.rack)" } == ["1-0", "2-1", "3-2", "4-3", "5-4"], "Перенос: пары по имени")
check(Bridge.autoPairs(tracks: ["Tom"], racks: ["Tom 1 W", "Tom 2 W"]).isEmpty, "Перенос: неоднозначное начало — без пары")
check(Bridge.orderPairs(tracks: [false, true, false, true], racks: [false, false, true, false]).map { "\($0.track)-\($0.rack)" } == ["0-0", "1-2", "2-1", "3-3"],
      "Перенос: по порядку, стерео в стерео")
check(SHA3.hex256("") == "a7ffc6f8bf1ed76651c14756a061d662f580ff4de43b49fa82d80a4b80f8434a", "Перенос: SHA3-256")
let wavesState = WavesState(cc: "SCHM", xml: "<PresetChunkXMLTree><ActiveSetup>SETUP_B</ActiveSetup></PresetChunkXMLTree>", bypass: false)
if let (cc, xml, byp) = WavesComponent.parse(WavesComponent.build(wavesState)) {
    check(cc == "SCHM" && xml == wavesState.xml && !byp, "Перенос: состояние Waves туда и обратно")
} else {
    check(false, "Перенос: состояние Waves читается")
}
let blob = VST3Blob(uid: 1234, ins: [1], outs: [3, 2], component: WavesComponent.build(wavesState), presetName: "Mix")
let blobBack = VST3Blob(lines: blob.lines())
check(blobBack?.uid == 1234 && blobBack?.ins == [1] && blobBack?.outs == [3, 2] && blobBack?.presetName == "Mix"
      && blobBack?.component == WavesComponent.build(wavesState), "Перенос: блок VST3 REAPER")
let rppText = (["<REAPER_PROJECT 0.1 \"7.0\" 0", "  <TRACK {A}", "    NAME Kick", "    <FXCHAIN", "      BYPASS 0 0 0",
                "      <VST \"VST3: SSLChannel Mono (Waves)\" \"WaveShell1-VST3 16.0.vst3\" 0 \"\" 1234{0} \"\""]
               + blob.lines().map { "        " + $0 } + ["      >", "    >", "  >", ">"]).joined(separator: "\n")
let rpp = RppProject(url: nil, text: rppText)
check(rpp.normalTracks.map(\.name) == ["Kick"] && rpp.normalTracks.first?.wavesStates.first?.cc == "SCHM", "Перенос: дорожка с Waves в .rpp")
var newState = wavesState
newState.xml = "<PresetChunkXMLTree><ActiveSetup>SETUP_A</ActiveSetup></PresetChunkXMLTree>"
newState.bypass = true
let (rppEdits, onlySettings) = rpp.edits(for: rpp.normalTracks[0], states: [newState], catalog: WavesCatalog())
let rppAfter = RppProject(url: nil, text: rpp.render(edits: rppEdits, newTracks: []))
check(onlySettings && rppAfter.normalTracks.first?.wavesStates.first?.xml == newState.xml
      && rppAfter.normalTracks.first?.wavesStates.first?.bypass == true, "Перенос: тот же состав — только настройки")

// WING patch → REAPER: tracks from a scene, inputs, the soundcheck copy.
let sceneJSON = """
{"ae_data":{"io":{"out":{"MOD":{"1":{"grp":"A","in":17},"2":{"grp":"A","in":18},"4":{"grp":"A","in":19},"25":{"grp":"SEND","in":25}},
"CRD":{"1":{"grp":"OFF","in":1}}},"in":{"A":{"17":{"name":"Oh","mode":"ST","col":7},"18":{"name":"Oh","mode":"ST","col":7},
"19":{"name":"Kick","mode":"M","col":7}}}}}}
"""
if let scene = try? WingPatch.scene(Data(sceneJSON.utf8)) {
    let st = scene.tracks(scene.outputGroup ?? "")
    check(scene.outputGroup == "MOD" && st.map(\.name) == ["Oh", "Kick"] && st[0].stereo && !st[1].stereo && st[1].output == 4,
          "Soundcheck: дорожки из сцены")
    check(st.map { ReaperBuild.input(output: $0.output, stereo: $0.stereo) } == [1024, 3], "Soundcheck: входы REAPER")
    let live = WingPatchQuery.patch(["/io/out/MOD/4/grp": "A", "/io/out/MOD/4/in": "19", "/io/in/A/19/name": "Kick", "/io/in/A/19/mode": "M"])
    check(live.tracks("MOD").map(\.name) == ["Kick"], "Soundcheck: патч из ответов пульта")
    let mix = ["<REAPER_PROJECT 0.1 \"7.0\" 0", "  MASTERHWOUT 0 0 1 0 0 0 0 -1",
               "  <TRACK {A}", "    NAME Kick", "    REC 1 3 1 0 0 0 0 0", "    MAINSEND 1 0", "    <ITEM", "    >", "  >",
               "  <TRACK {B}", "    NAME Verb", "    REC 0 0 1 0 0 0 0 0", "    MAINSEND 1 0", "  >", ">"].joined(separator: "\r\n")
    let (copy, copyLines) = ReaperBuild.soundcheckCopy(mix, patch: st)
    check(copy.contains("  MASTERHWOUT\r\n") && copy.contains("    REC 0 3 0 0 0 0 0 0\r\n    MAINSEND 0 0\r\n    HWOUT 1027 0 1 0 0 0 0 -1:U -1")
          && copy.contains("    NAME Verb\r\n    REC 0 0 0 0 0 0 0 0\r\n    MAINSEND 0 0\r\n  >") && !copy.contains("HWOUT 1024"),
          "Soundcheck: копия проекта")
    check(copyLines.map { $0.output ?? "-" } == ["4", "-"] && !copyLines[0].warning, "Soundcheck: отчёт копии")
    let otherName = ReaperBuild.soundcheckCopy(mix.replacingOccurrences(of: "NAME Kick", with: "NAME Snare"), patch: st).lines
    check(otherName.first?.output == "4" && otherName.first?.warning == true, "Soundcheck: другое имя на пульте — замечание")
    let (usbCopy, usbLines) = ReaperBuild.soundcheckCopy(mix, patch: st, shift: 22, group: "USB")
    check(usbCopy.contains("HWOUT 1049 0 1") && usbLines.first?.output == "26", "Soundcheck: копия для USB со сдвигом X")
    let (farCopy, farLines) = ReaperBuild.soundcheckCopy(mix, patch: [], shift: 45, group: "USB")
    check(!farCopy.contains("HWOUT 10") && farLines.first?.output == nil && farLines.first?.warning == true
          && farLines.first?.note.contains("49") == true && farLines.first?.note.contains("USB 4") == true,
          "Soundcheck: копия для USB — выход за 48 не пишется, источник назван по группе")
} else {
    check(false, "Soundcheck: сцена читается")
}
check(ReaperBuild.soundcheckURL(for: URL(fileURLWithPath: "/x/1.11.rpp")).lastPathComponent == "1.11 Soundcheck.rpp", "Soundcheck: имя копии")

// REAPER: feedback comes in bundles; the commands it gets.
var reaperBundle = Data("#bundle\0".utf8) + Data(repeating: 0, count: 8)
for m in [OscMessage("/play", [.float(1)]), OscMessage("/record", [.float(0)])] {
    let e = m.encode()
    reaperBundle.appendBE(UInt32(e.count))
    reaperBundle.append(e)
}
check(OscMessage.decodePacket(reaperBundle).map(\.address) == ["/play", "/record"], "REAPER: bundle разбирается")
check(OscMessage.decodePacket(OscMessage("/stop", [.float(1)]).encode()).map(\.address) == ["/stop"], "REAPER: одиночное сообщение")
check(ReaperCommand.marker.message == OscMessage("/action", [.int(40157)]) && ReaperCommand.play.message == OscMessage("/play", [.float(1)]),
      "REAPER: команды")

// REAPER → SuperRack on a small session: same plugins → only the current state's settings,
// other plugins → a new chain in every snapshot; snapshots keep their settings; Undo puts the file back.
do {
    let dir = FileManager.default.temporaryDirectory.appendingPathComponent("wrs-bridge-\(UUID().uuidString)")
    try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    defer { try? FileManager.default.removeItem(at: dir) }
    let sprk = dir.appendingPathComponent("test.sprk")
    FileManager.default.createFile(atPath: sprk.path, contents: Data())
    let oldXML = "<PresetChunkXMLTree><PluginSubComp>SCHM</PluginSubComp><Old/></PresetChunkXMLTree>"
    let db = try SQLiteDB(path: sprk.path)
    for sql in [
        "create table object(id integer primary key, obj_type integer, obj_index integer)",
        "create table chainer(obj_id integer, num_inputs integer, num_outputs integer)",
        "create table snapshot(id integer primary key, number integer, name text)",
        "create table snapshot_chainer(id integer primary key, chainer_id integer, snapshot_id integer, name text, selected_slot integer default -1)",
        "create table config_info(track_type integer primary key, num_tracks integer)",
        "create table plug(id integer primary key, chainer_id integer, slot integer, plugin_name text, plugin_4cc text, additional_info text, disabled boolean, recall_safe boolean, side_chain boolean, hot_plugin integer, vendor_name text, plug_role integer, ignore_latency boolean)",
        "create table snapshot_plugin(id integer primary key, plug_id integer, preset_id integer, snapshot_id integer, setup_type_id integer, bypass boolean, mute boolean)",
        "create table plugin_preset(id integer primary key, hash varchar(64) unique, ref_count integer, preset text)",
        "create table plug_sidechain(id integer primary key, plug_id integer)",
        "create table hot_plug(number integer primary key, plug_id integer)",
        "create table user_presets(id integer primary key, name text unique, preset text)",
        "insert into snapshot values (-1, 0, ''), (1, 1, 'Verse')",
        "insert into object values (10, 0, 0), (11, 0, 1)",
        "insert into chainer values (10, 1, 1), (11, 2, 2)",
        "insert into snapshot_chainer(chainer_id, snapshot_id, name) values (10, -1, 'Kick W'), (10, 1, 'Kick W'), (11, -1, 'Rack 2'), (11, 1, 'Rack 2')",
        "insert into config_info values (0, 2)",
        "insert into plugin_preset values (1, 'h1', 0, '\(oldXML)')",
        "insert into plug values (100, 10, 0, 'SSL CH', 'SCHM', '', 0, 0, 0, -1, 'Waves', 0, 0)",
        "insert into snapshot_plugin(plug_id, preset_id, snapshot_id, setup_type_id, bypass, mute) values (100, 1, -1, -1, 0, 0), (100, 1, 1, -1, 0, 0)",
    ] { try db.exec(sql) }
    db.close()

    let newKick = WavesState(cc: "SCHM", xml: "<PresetChunkXMLTree><PluginSubComp>SCHM</PluginSubComp><New/></PresetChunkXMLTree>", bypass: true)
    let vox = WavesState(cc: "CL76", xml: "<PresetChunkXMLTree><PluginSubComp>CL76</PluginSubComp></PresetChunkXMLTree>", bypass: false)
    func trackLines(_ name: String, _ st: WavesState) -> [String] {
        let b = VST3Blob(uid: 1, ins: [1], outs: [3, 2], component: WavesComponent.build(st), presetName: "")
        return ["  <TRACK {\(name)}", "    NAME \(name)", "    <FXCHAIN", "      BYPASS \(st.bypass ? 1 : 0) 0 0",
                "      <VST \"VST3: X (Waves)\" \"WaveShell1-VST3 16.0.vst3\" 0 \"\" 1{0} \"\""]
            + b.lines().map { "        " + $0 } + ["      >", "    >", "  >"]
    }
    let project = RppProject(url: nil, text: (["<REAPER_PROJECT 0.1 \"7.0\" 0"] + trackLines("Kick", newKick) + trackLines("Vox", vox) + [">"]).joined(separator: "\n"))
    let catalog = WavesCatalog()
    let session = try SRSession.load(sprk, catalog: catalog)
    check(Bridge.autoPairs(tracks: project.tracks.map(\.name), racks: session.racks.map(\.label)).map(\.rack) == [0], "Перенос: Kick → Kick W, Vox без пары")
    let pairs = [BridgePair(track: project.tracks[1], rack: session.racks[0]), BridgePair(track: project.tracks[2], rack: session.racks[1])]
    let rep = try Bridge.pushToSuperRack(pairs: pairs, session: session, catalog: catalog, out: sprk)
    check(rep.lines.count == 2 && rep.warnings.isEmpty, "Перенос в .sprk: две пары")
    let after = try SRSession.load(sprk, catalog: catalog)
    check(after.racks[0].plugs.first?.state.xml == newKick.xml && after.racks[0].plugs.first?.state.bypass == true, "Перенос в .sprk: тот же состав — новые настройки")
    check(after.racks[1].label == "Vox" && after.racks[1].plugs.map(\.cc) == ["CL76"], "Перенос в .sprk: новая цепочка и имя Rack")
    let check1 = try SQLiteDB(path: sprk.path)
    let verse = try check1.query("select pp.preset from snapshot_plugin sp join plugin_preset pp on pp.id = sp.preset_id where sp.plug_id = 100 and sp.snapshot_id = 1")
    check1.close()
    check(verse.first?.first == oldXML, "Перенос в .sprk: снапшот не тронут")
    check(FileManager.default.fileExists(atPath: sprk.path + ".bak"), "Перенос в .sprk: .bak")
    try Bridge.restoreBackup(sprk)
    let undone = try SRSession.load(sprk, catalog: catalog)
    check(undone.racks[0].plugs.first?.state.xml == oldXML && undone.racks[1].plugs.isEmpty && undone.racks[1].label == "Rack 2", "Перенос в .sprk: «Вернуть»")

    // Saved in REAPER after it was opened here: not overwritten.
    let stale = dir.appendingPathComponent("stale.rpp")
    try project.source.write(to: stale, atomically: true, encoding: .utf8)
    let opened = try RppProject.load(stale)
    let newTrack = [BridgePair(track: nil, rack: session.racks[0])]
    let edited = project.source.replacingOccurrences(of: "NAME Vox", with: "NAME Lead")
    try edited.write(to: stale, atomically: true, encoding: .utf8)
    let refused = (try? Bridge.pullToReaper(pairs: newTrack, project: opened, catalog: catalog, out: stale)) == nil
    check(refused && (try? RppProject.read(stale)) == edited, "Перенос в .rpp: изменённый в REAPER проект не затёрт")
    let reread = try RppProject.load(stale)
    _ = try Bridge.pullToReaper(pairs: newTrack, project: reread, catalog: catalog, out: stale)
    check(try RppProject.load(stale).normalTracks.map(\.name).prefix(2) == ["Kick", "Lead"], "Перенос в .rpp: после «Перечитать» переносится")

    // The pair list: a working session fills only on request, a new one by itself; a taken rack swaps.
    let rppFile = dir.appendingPathComponent("test.rpp")
    var projectLines = project.lines
    if let at = projectLines.firstIndex(of: "    NAME Vox") { projectLines.insert("    REC 0 1027 1 0 0 0 0 0", at: at + 1) }
    if let at = projectLines.firstIndex(of: "    NAME Kick") { projectLines.insert("    REC 0 0 0 0 0 0 0 0", at: at + 1) }
    try projectLines.joined(separator: "\n").write(to: rppFile, atomically: true, encoding: .utf8)
    let model = BridgeModel()
    try model.openProject(rppFile)
    try model.openSession(sprk)
    check(model.tracks.map(\.stereoInput) == [nil, nil, true], "Перенос: стерео по входу записи, вход 0 не в счёт")
    check(model.rows.map(\.target) == ["Kick W", "—"] && model.canPairInOrder, "Перенос: рабочая сессия сама не заполняется")
    model.pairInOrder()
    check(model.rows.map(\.target) == ["Kick W", "Rack 2"] && !model.canPairInOrder, "Перенос: остальные по порядку")
    let tiles = model.targets(for: "t1")
    check(tiles.map(\.number) == ["1", "2"] && tiles[0].selected && tiles[0].filled && tiles[1].owner == "Vox" && tiles[1].stereo, "Перенос: плитки Rack")
    model.setTarget("t1", "11")
    check(model.rows.map(\.target) == ["Rack 2", "Kick W"], "Перенос: занятый Rack меняется местами")
    // A track inserted on top in REAPER, one renamed: the pairs and the unchecked rows stay with their tracks.
    model.toggle("t2")
    var shifted = projectLines
    shifted.insert(contentsOf: trackLines("New", vox), at: 1)
    if let at = shifted.firstIndex(of: "    NAME Vox") { shifted[at] = "    NAME Lead" }
    try shifted.joined(separator: "\n").write(to: rppFile, atomically: true, encoding: .utf8)
    check((try? model.transfer()) == nil, "Перенос: изменённый проект — сначала «Перечитать»")
    try model.reload()
    check(model.rows.map { "\($0.source)-\($0.target)-\($0.included)" } == ["New-—-true", "Kick-Rack 2-true", "Lead-Kick W-false"],
          "Перенос: «Перечитать» — пары за своими дорожками (\(model.rows.map { "\($0.source)-\($0.target)-\($0.included)" }))")
    // SuperRack changed the session and quit: read again by itself; its file is not put back while it runs.
    model.superRackChanged(running: true)
    check((try? model.undoWrite(sprk, existed: true)()) == nil, "Перенос: «Вернуть» при запущенном SuperRack — отказ")
    let saved = try SQLiteDB(path: sprk.path)
    try saved.exec("update snapshot_chainer set name = 'Lead W' where chainer_id = 11")
    saved.close()
    try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(5)], ofItemAtPath: sprk.path)
    model.superRackChanged(running: false)
    check(model.rows.map(\.target) == ["—", "Lead W", "Kick W"], "Перенос: сессия перечитана после выхода SuperRack")
    // What a crashed SuperRack left in the -wal is in the .bak too.
    let live = dir.appendingPathComponent("live.sprk"), crashed = dir.appendingPathComponent("crashed.sprk")
    try FileManager.default.copyItem(at: sprk, to: live)
    let wal = try SQLiteDB(path: live.path)
    _ = try wal.query("pragma journal_mode=wal")
    try wal.exec("update snapshot_chainer set name = 'In wal' where chainer_id = 11")
    for suffix in ["", "-wal"] { try FileManager.default.copyItem(atPath: live.path + suffix, toPath: crashed.path + suffix) }
    wal.close()
    try SRWriter.backUp(crashed)
    let kept = dir.appendingPathComponent("kept.sprk")
    try FileManager.default.copyItem(atPath: crashed.path + ".bak", toPath: kept.path)
    check(try SRSession.load(kept, catalog: catalog).racks[1].label == "In wal", "Перенос в .sprk: .bak вместе с -wal")

    try projectLines.joined(separator: "\n").write(to: rppFile, atomically: true, encoding: .utf8)
    try model.openProject(rppFile)
    let fresh = try SQLiteDB(path: sprk.path)
    for sql in ["delete from snapshot_plugin", "delete from plug", "update snapshot_chainer set name = ''"] { try fresh.exec(sql) }
    fresh.close()
    try model.openSession(sprk)
    check(model.rows.map(\.target) == ["Rack 1", "Rack 2"], "Перенос: новая сессия заполняется по порядку")
} catch {
    check(false, "Перенос в .sprk: \(error)")
}

// Soundcheck plan: whatever takes a recorded input takes its recording: outputs into racks and channels.
let scScene = """
{"ae_data":{"io":{"out":{"MOD":{"1":{"grp":"A","in":17},"2":{"grp":"A","in":18},"4":{"grp":"A","in":19},"10":{"grp":"A","in":6}}},
"in":{"A":{"17":{"name":"Oh","mode":"ST"},"18":{"name":"Oh","mode":"ST"},"19":{"name":"Kick","mode":"M"},"6":{"name":"Bass","mode":"M"}}}},
"ch":{"15":{"name":"Bass","in":{"conn":{"grp":"A","in":6,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}},
"19":{"name":"Kick","in":{"conn":{"grp":"A","in":19,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}},
"25":{"name":"Kick W","in":{"conn":{"grp":"MOD","in":4,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}},
"30":{"name":"Oh W","in":{"conn":{"grp":"MOD","in":1,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}}}}}
"""
// "Link Customization to Source" (clink): the channel shows its source's name, not its own.
let linkedScene = scScene.replacingOccurrences(of: #""19":{"name":"Kick","in":"#, with: #""19":{"name":"Own","clink":true,"in":"#)
if let lp = try? WingPatch.scene(Data(linkedScene.utf8)) {
    check(lp.channels[19]?.name == "Kick" && lp.channels[15]?.name == "Bass", "Soundcheck: имя канала с clink из сцены")
} else {
    check(false, "Soundcheck: сцена с clink не прочиталась")
}
check(WingPatchQuery.patch(["/ch/3/$name": "Vox", "/ch/3/name": "Own"]).channels[3]?.name == "Vox", "Soundcheck: имя канала с пульта — $name")
if let scPatch = try? WingPatch.scene(Data(scScene.utf8)) {
    let plan = SoundcheckPlan.make(scPatch, group: "MOD", firstPlayback: 33)
    check(plan.rows.map(\.mode) == [.rack, .rack, .channel] && plan.rows.map(\.channels) == [[30], [25, 19], [15]]
          && plan.rows.map(\.racks) == ["MOD 1/2", "MOD 4", ""], "Soundcheck: режимы строк")
    check(plan.writes.map { "\($0.address)=\($0.value)" } == [
        "/io/out/MOD/1/grp=MOD", "/io/out/MOD/1/in=33", "/io/out/MOD/2/grp=MOD", "/io/out/MOD/2/in=34",
        "/io/out/MOD/4/grp=MOD", "/io/out/MOD/4/in=36", "/io/in/MOD/35/mode=M", "/ch/19/in/conn/grp=MOD", "/ch/19/in/conn/in=36",
        "/io/in/MOD/41/mode=M", "/ch/15/in/conn/grp=MOD", "/ch/15/in/conn/in=42"], "Soundcheck: что пишется")
    check(SoundcheckPlan.differences(plan, SoundcheckPlan.make(scPatch, group: "MOD", firstPlayback: 33)).isEmpty, "Soundcheck: тот же патч — планы совпадают")
    var moved = scPatch
    moved.channels[15]?.input = 7
    check(SoundcheckPlan.differences(plan, SoundcheckPlan.make(moved, group: "MOD", firstPlayback: 33))
          == ["/io/in/MOD/41/mode", "/ch/15/in/conn/grp", "/ch/15/in/conn/in"], "Soundcheck: другой патч на пульте — отличия по адресам")
    check(SoundcheckPlan.differences(plan, SoundcheckPlan.make(scPatch, group: "MOD", firstPlayback: 35)).count == 9, "Soundcheck: другой X — отличия")
    check(SoundcheckPlan.make(scPatch, group: "MOD", firstPlayback: 61).problems.count == 1, "Soundcheck: за пределами 64 входов")
    check(SoundcheckPlan.make(scPatch, group: "MOD", firstPlayback: -2).problems.count == 2, "Soundcheck: слот вне диапазона и занятый слот")
    check(SoundcheckPlan.make(scPatch, group: "MOD", firstPlayback: 1).problems.first?.contains("CH30") == true, "Soundcheck: слот занят возвратом Rack")
    // The other half of a stereo rack return is taken too.
    var ret = scPatch
    ret.channels[25] = nil
    ret.channels[30]?.input = 3
    check(SoundcheckPlan.make(ret, group: "MOD", firstPlayback: 1).problems.isEmpty, "Soundcheck: моновозврат MOD 3 не мешает MOD 4")
    ret.inputs["MOD"] = [3: WingPatch.Input(mode: "ST")]
    check(SoundcheckPlan.make(ret, group: "MOD", firstPlayback: 1).rows.first { $0.track.name == "Kick" }?.problem?.contains("CH30") == true, "Soundcheck: стереовозврат занимает и правый вход")
    // Every answer is needed to enter.
    var answers: [String: String] = [:]
    for a in WingPatch.outputGroups.flatMap(WingPatchQuery.outputAddresses) + WingPatchQuery.channelAddresses() where !a.hasSuffix("/$name") {
        answers[a] = a.hasSuffix("/grp") ? "OFF" : "1"
    }
    check(WingPatchQuery.missing(answers).isEmpty, "Soundcheck: все ответы есть")
    answers["/io/out/MOD/5/grp"] = "A"; answers["/ch/7/in/conn/grp"] = "MOD"; answers["/ch/7/in/conn/in"] = nil
    check(Set(WingPatchQuery.missing(answers)) == ["/ch/7/in/conn/in", "/io/in/A/1/mode", "/io/in/MOD/1/mode"], "Soundcheck: чего не хватает")
    // Two outputs of one source (a copied patch): the console hears the first one.
    if let dupPatch = try? WingPatch.scene(Data(scScene.replacingOccurrences(of: #""10":{"grp":"A","in":6}"#, with: #""10":{"grp":"A","in":6},"12":{"grp":"A","in":6}"#).utf8)) {
        let dp = SoundcheckPlan.make(dupPatch, group: "MOD", firstPlayback: 33)
        check(dp.canEnter && dp.rows.last?.mode == .same("MOD 10") && dp.writes.map(\.address) == plan.writes.map(\.address)
              && dp.rows.filter(\.plays).count == 3, "Soundcheck: два трека одного источника — играет первый")
    } else {
        check(false, "Soundcheck: сцена с дублем читается")
    }
    // USB (SuperRack Performer): racks as on the module, 48 inputs.
    var usb = scPatch
    usb.outputs["USB"] = usb.outputs["MOD"]
    usb.outputs["MOD"] = nil
    usb.channels[30]?.group = "USB"
    let up = SoundcheckPlan.make(usb, group: "USB", firstPlayback: 25)
    check(up.rows.map(\.mode) == [.rack, .channel, .channel] && up.rows.map(\.channels) == [[30], [19], [15]]
          && up.writes.first.map { "\($0.address)=\($0.value)" } == "/io/out/USB/1/grp=USB", "Soundcheck USB: Rack Performer")
    check(SoundcheckPlan.make(usb, group: "USB", firstPlayback: 41).problems.count == 1, "Soundcheck USB: за пределами 48 входов")
    check(up.writes.filter { $0.address.hasSuffix("/mode") }.map { "\($0.address)=\($0.value)" } == ["/io/in/USB/27/mode=M", "/io/in/USB/33/mode=M"],
          "Soundcheck USB: моно в канал — режим M на нечётном входе пары")
    // A stereo track into a channel: the channel takes the playback pair's mode, which must be ST and start on an odd input.
    var stAlt = usb
    stAlt.channels[30] = nil
    var oh = WingPatch.Channel()
    oh.group = "A"; oh.input = 17
    stAlt.channels[18] = oh
    let sp = SoundcheckPlan.make(stAlt, group: "USB", firstPlayback: 25)
    check(sp.rows.first?.mode == .channel && sp.writes.contains { $0.address == "/io/in/USB/25/mode" && $0.value == "ST" }
          && sp.writes.firstIndex { $0.address == "/io/in/USB/25/mode" }! < sp.writes.firstIndex { $0.address == "/ch/18/in/conn/in" }!,
          "Soundcheck USB: стерео в канал — пара в ST до переключения канала")
    // A channel on the even side of the pair keeps its side.
    stAlt.channels[18]?.input = 18
    check(SoundcheckPlan.make(stAlt, group: "USB", firstPlayback: 25).writes.contains { $0.address == "/ch/18/in/conn/in" && $0.value == "26" },
          "Soundcheck USB: канал на чётном входе пары")
    stAlt.channels[18]?.altOn = true
    check(SoundcheckPlan.make(stAlt, group: "USB", firstPlayback: 25).rows.first?.problem?.contains("ALT") == true, "Soundcheck: канал на ALT — не входим")
    // Recording on USB, racks on MOD, playback back on the same USB numbers.
    var mix = scPatch
    mix.outputs["USB"] = [1: WingPatch.Source("A", 19), 3: WingPatch.Source("A", 17), 4: WingPatch.Source("A", 18),
                          5: WingPatch.Source("A", 6), 6: WingPatch.Source("MOD", 4)]
    mix.outputs["MOD"]?[10] = nil
    mix.outputs["MOD"]?[12] = WingPatch.Source("A", 30)   // not recorded: stays live
    mix.channels[19] = nil
    let mp = SoundcheckPlan.make(mix, group: "USB", firstPlayback: 1)
    check(mp.canEnter && mp.rows.map(\.mode) == [.rack, .rack, .channel, .none] && mp.rows.map(\.channels) == [[25], [30], [15], []],
          "Soundcheck: запись на USB, рэки на MOD — режимы")
    check(mp.writes.map { "\($0.address)=\($0.value)" } == [
        "/io/out/MOD/4/grp=USB", "/io/out/MOD/4/in=1", "/io/out/MOD/1/grp=USB", "/io/out/MOD/1/in=3", "/io/out/MOD/2/grp=USB", "/io/out/MOD/2/in=4",
        "/io/in/USB/5/mode=M", "/ch/15/in/conn/grp=USB", "/ch/15/in/conn/in=5"], "Soundcheck: запись на USB, рэки на MOD — что пишется")
    let odd = SoundcheckPlan.make(stAlt, group: "USB", firstPlayback: 24)
    check(!odd.canEnter && odd.rows.first?.problem?.contains("24/25") == true, "Soundcheck USB: стерео с чётного входа — не входим")
    check(SoundcheckPlan.modeAddress("USB", 32) == "/io/in/USB/31/mode" && SoundcheckSwitch.placesWithParts(["/io/in/USB/31/mode"]).contains("USB 31"),
          "Soundcheck: адрес режима пары и его название")
    check(AppConfig().firstPlayback("USB") == 1 && AppConfig().firstPlayback("CRD") == 33, "Soundcheck: X по группам")
    check(WingPatchQuery.outputAddresses("USB").count == 96 && WingPatch.groupTitle("CRD") == "ExpCrd", "USB: 48 выходов, названия групп")
    let live = ["/io/out/MOD/1/grp": "A", "/io/out/MOD/1/in": "17", "/io/out/MOD/2/grp": "A", "/io/out/MOD/2/in": "18",
                "/io/out/MOD/4/grp": "A", "/io/out/MOD/4/in": "19", "/ch/15/in/conn/grp": "A", "/ch/15/in/conn/in": "6",
                "/ch/19/in/conn/grp": "A", "/ch/19/in/conn/in": "19", "/io/in/MOD/35/mode": "M", "/io/in/MOD/41/mode": "M"]
    check(SoundcheckState.enter(plan, current: ["/io/out/MOD/1/grp": "A"]) == nil, "Soundcheck: без всех значений не входим")
    if let st = SoundcheckState.enter(plan, current: live) {
        check(st.look(live) == .live, "Soundcheck: до записи — живой звук")
        check(st.writes.count == plan.writes.count - 2 && !st.writes.contains { $0.address.hasSuffix("/mode") },
              "Soundcheck: то, что уже стоит на пульте, не пишется")
        var sc = live
        for w in plan.writes { sc[w.address] = w.value }
        check(st.look(sc) == .soundcheck && st.look([:]) == .unknown, "Soundcheck: индикатор")
        sc["/ch/15/in/conn/grp"] = "A"       // the scene brought the channel back
        sc["/ch/15/in/conn/in"] = "6.0"
        sc["/io/out/MOD/4/in"] = "7"         // a hand on the console
        check(st.look(sc) == .mixed, "Soundcheck: смешанное")
        let (back, changed) = st.exit(current: sc)
        check(changed == ["/io/out/MOD/4/in"] && !back.contains { $0.address == "/io/out/MOD/4/in" || $0.address.hasPrefix("/ch/15/") }
              && back.first?.address == "/ch/19/in/conn/in" && back.count == 7, "Soundcheck: выход не трогает ручные правки")
        // A soundcheck left on by an earlier version, through ALT, still goes back.
        let old = SoundcheckState(group: "USB", firstPlayback: 1, order: ["/ch/9/in/conn/altin", "/ch/9/in/set/srcauto", "/ch/9/in/set/altsrc"],
                                  saved: ["/ch/9/in/conn/altin": "1", "/ch/9/in/set/srcauto": "1", "/ch/9/in/set/altsrc": "0"],
                                  applied: ["/ch/9/in/conn/altin": "7", "/ch/9/in/set/srcauto": "0", "/ch/9/in/set/altsrc": "1"])
        check(old.exit(current: old.applied).writes.map { "\($0.address)=\($0.value)" }
              == ["/ch/9/in/set/altsrc=0", "/ch/9/in/set/srcauto=1", "/ch/9/in/conn/altin=1"], "Soundcheck: выход из прежнего режима ALT")
        check(SoundcheckValue.same("19.0", "19") && SoundcheckValue.same("ON", "1") && !SoundcheckValue.same(nil, "1"), "Soundcheck: сравнение значений")
    } else {
        check(false, "Soundcheck: состояние входа")
    }
} else {
    check(false, "Soundcheck: сцена с каналами читается")
}
check(SoundcheckSwitch.places(["/io/out/MOD/4/in", "/io/out/MOD/4/grp", "/ch/15/in/conn/in"]) == "MOD 4, CH15", "Soundcheck: места в сообщении")

// Monitor: a ring keeps the latest, newest first; nothing is published until the monitor is shown.
var ring = Ring<Int>(capacity: 3)
for i in 1...5 { ring.append(i) }
check(ring.count == 3 && ring.newestFirst { _ in true } == [5, 4, 3], "Монитор: кольцо хранит последние")
check(ring.newestFirst { $0 != 4 } == [5, 3], "Монитор: кольцо с отбором")
check(ring.drain() == [3, 4, 5] && ring.count == 0, "Монитор: кольцо отдаёт старые первыми")
ring.append(6)
check(ring.newestFirst { _ in true } == [6], "Монитор: кольцо после опустошения")

let mon = MonitorStore()
mon.add("WING", OscMessage("/ch/1/fdr", [.float(0.5)]))
mon.add("WING", OscMessage("/ch/2/mute", [.int(1)]))
mon.add("SuperRack", OscMessage("/waves.com/remote/ShowRack", [.int(3)]))
check(mon.rows.isEmpty, "Монитор: без окна ничего не публикуется")
mon.setVisible(true)
check(mon.rows.map(\.address) == ["/waves.com/remote/ShowRack", "/ch/2/mute", "/ch/1/fdr"], "Монитор: при появлении — всё, новые сверху")
mon.filter = "/ch/"
check(mon.rows.map(\.address) == ["/ch/2/mute", "/ch/1/fdr"], "Монитор: фильтр")
mon.filter = "!fdr"
check(mon.rows.map(\.address) == ["/waves.com/remote/ShowRack", "/ch/2/mute"], "Монитор: «!фильтр»")
mon.filter = "!"
check(mon.rows.count == 3, "Монитор: «!» без текста — все")
mon.paused = true
mon.add("WING", OscMessage("/ch/3/fdr", [.float(0.1)]))
mon.add("WING", OscMessage("/ch/4/fdr", [.float(0.1)]))
mon.flush()
check(mon.rows.count == 3 && mon.skipped == 2, "Монитор: пауза считает пропущенные")
mon.paused = false
check(mon.skipped == 0, "Монитор: снятие паузы обнуляет счётчик")
mon.setVisible(false)
for i in 0..<(MonitorStore.maxEntries + 10) { mon.add("WING", OscMessage("/ch/\(i)", [])) }
mon.setVisible(true)
check(mon.rows.count == MonitorStore.maxEntries && mon.rows.first?.address == "/ch/\(MonitorStore.maxEntries + 9)", "Монитор: без окна копятся последние \(MonitorStore.maxEntries)")
mon.clear()
check(mon.rows.isEmpty, "Монитор: очистка")

if failures > 0 {
    print("Проверки: \(failures) не прошли")
    exit(1)
}
print("Проверки пройдены")
