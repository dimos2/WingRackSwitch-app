import AppKit
import SwiftUI
import WingCore

// ---------------------------------------------------------------- Soundcheck

/// The WING patch and the REAPER projects made from it.
struct SoundcheckTab: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var sc: SoundcheckModel

    var body: some View {
        TabPage(maxWidth: 1000) {
            PatchSourceSection()
            ReaperProjectSection()
            SoundcheckSwitchSection()
        }
        .onAppear {
            if sc.patch == nil, !app.config.soundcheckScene.isEmpty, FileManager.default.fileExists(atPath: app.config.soundcheckScene) {
                let u = URL(fileURLWithPath: app.config.soundcheckScene)
                do { try sc.openScene(u) } catch { app.reportOpenFailed(u, error) }
            }
            if sc.chosenGroup == nil, !app.config.soundcheckGroup.isEmpty { sc.chosenGroup = app.config.soundcheckGroup }
        }
    }
}

struct PatchSourceSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var sc: SoundcheckModel
    @State var reading = false

    var body: some View {
        SettingsGroup(L("Патч WING", "WING patch"), first: true,
                      info: .info(L("Патч берётся из сцены WING (.snap из WING Edit, папка ~/Documents/WingEdit/Library, или с флешки) или с подключённого пульта по OSC. Дорожка — каждый выход SoundGrid с источником, стерео-вход на двух соседних выходах — одна стерео-дорожка.", "The patch comes from a WING scene (.snap from WING Edit, folder ~/Documents/WingEdit/Library, or from a USB stick) or from the connected console over OSC. A track is every SoundGrid output with a source; a stereo input on two neighbouring outputs is one stereo track."))) {
            SettingRow(L("Источник", "Source"), first: true) {
                Text(sc.source ?? L("не выбран", "none")).foregroundColor(sc.source == nil ? .secondary : .primary)
                Button(L("Сцена…", "Scene…")) { chooseScene() }
                Button(reading ? L("Читаю…", "Reading…") : L("С пульта", "From console")) { readConsole() }
                    .disabled(!app.wingRunning || reading)
                if sc.patch != nil || !app.config.soundcheckScene.isEmpty || !app.config.soundcheckGroup.isEmpty {
                    IconButton("xmark", L("Сбросить", "Reset"), color: Color(nsColor: .errorText)) { reset() }
                }
            }
            SettingRow("Output group") {
                ChoiceSegments(options: WingPatch.outputGroups.map { ($0, WingPatch.groupTitle($0)) },
                               selection: sc.group ?? "MOD") { g in
                    sc.chosenGroup = g
                    app.update { $0.soundcheckGroup = g }
                }
            }
            if sc.patch != nil {
                CardRow {
                    if sc.tracks.isEmpty {
                        Text(L("Выходов \(sc.group ?? "") с источником нет", "No \(sc.group ?? "") outputs with a source")).foregroundColor(.secondary)
                    } else {
                        PatchList(tracks: sc.tracks, group: sc.group ?? "")
                    }
                }
            }
        }
    }

    func chooseScene() {
        let dir = app.config.soundcheckScene.isEmpty
            ? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Documents/WingEdit/Library")
            : URL(fileURLWithPath: app.config.soundcheckScene).deletingLastPathComponent()
        guard let u = Panels.open(L("Сцена WING", "WING scene"), exts: ["snap"], dir: dir) else { return }
        do {
            try sc.openScene(u)
            app.update { $0.soundcheckScene = u.path }
            app.report(L("Сцена \(quoted(u.lastPathComponent)): дорожек \(sc.tracks.count)", "Scene \(quoted(u.lastPathComponent)): \(sc.tracks.count) tracks"), .success)
        } catch {
            app.report(L("Не удалось прочитать \(quoted(u.lastPathComponent)): ", "Could not read \(quoted(u.lastPathComponent)): ") + error.localizedDescription, .error)
        }
    }

    /// Forgets the patch and the remembered scene, so nothing is loaded on the next visit.
    func reset() {
        sc.reset()
        app.update {
            $0.soundcheckScene = ""
            $0.soundcheckGroup = ""
        }
        app.report(L("Патч сброшен", "Patch cleared"), .info)
    }

    func readConsole() {
        reading = true
        app.soundcheck.readWingPatch { r in
            reading = false
            switch r {
            case .success(let (p, _)):
                sc.setFromConsole(p)
                app.report(L("Патч с пульта: дорожек \(sc.tracks.count)", "Patch from the console: \(sc.tracks.count) tracks"), .success)
            case .failure(let e):
                app.report(L("Патч с пульта не прочитан: ", "Could not read the patch from the console: ") + e.localizedDescription, .error)
            }
        }
    }
}

struct ReaperProjectSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var sc: SoundcheckModel

    var body: some View {
        SettingsGroup(L("Проект REAPER", "REAPER project"),
                      info: .info(L("Новый проект: дорожка на каждый выход SoundGrid с именем и цветом источника, вход драйвера с тем же номером, мониторинг входа выключен. Копия для Soundcheck пишется рядом с проектом сведения как «<имя> Soundcheck.rpp»: каждая дорожка с записью играет на выход драйвера с номером своего входа (для USB — плюс X−1), в мастер ничего не идёт, у мастера нет выхода, мониторинг и запись выключены. Проект сведения не меняется. С открытым патчем входы дорожек сверяются с ним.", "New project: a track per SoundGrid output with the source's name and colour, recording from the driver input of the same number, input monitoring off. The soundcheck copy is written next to the mix project as “<name> soundcheck.rpp”: every track with a recording plays to the driver output numbered like its input (plus X−1 for USB), nothing goes to the master, the master has no output, monitoring and record arm are off. The mix project stays as it is. With a patch open, the tracks' inputs are checked against it."))) {
            SwitchRow(L("Дорожки нового проекта готовы к записи", "New project tracks armed"), first: true, isOn: app.binding(\.soundcheckArm))
            SettingRow(L("Новый проект из патча", "New project from the patch")) {
                Button(L("Создать…", "Create…")) { newProject() }.disabled(sc.tracks.isEmpty)
            }
            SettingRow(L("Копия для Soundcheck", "Soundcheck copy")) {
                Button(L("Из проекта…", "From project…")) { soundcheckCopy() }
            }
            // Only what needs a look; the whole report is in the status line's details.
            let problems = sc.copyLines.filter(\.warning)
            if !problems.isEmpty {
                CardRow {
                    VStack(alignment: .leading, spacing: Space.xs) {
                        ForEach(Array(problems.enumerated()), id: \.offset) { _, l in
                            HStack(spacing: Space.m) {
                                Text(l.track).frame(width: 200, alignment: .leading)
                                Text("→ " + (l.output ?? "—")).monospacedDigit().frame(width: 80, alignment: .leading)
                                Text(l.note).foregroundColor(Color(nsColor: .amber)).frame(maxWidth: .infinity, alignment: .leading)
                            }
                            .lineLimit(1)
                        }
                    }
                    .font(Typo.label)
                }
            }
        }
    }

    func announce(_ r: BridgeResult) {
        app.announce(r.details.isEmpty ? r.summary : r.summary + "\n" + r.details, r.warning ? .warning : .success, undo: r.undo.map { undo in
            {
                do {
                    try undo()
                    app.report(L("Возвращено как было", "Restored"), .success)
                } catch {
                    app.report(L("Не удалось вернуть: ", "Could not restore: ") + error.localizedDescription, .error)
                }
            }
        })
    }

    func newProject() {
        let name = (sc.source.map { ($0 as NSString).deletingPathExtension } ?? "WING")
        let dir = app.config.bridgeProject.isEmpty ? nil : URL(fileURLWithPath: app.config.bridgeProject).deletingLastPathComponent()
        guard let u = Panels.save(L("Новый проект REAPER", "New REAPER project"), name: name, ext: "rpp", dir: dir) else { return }
        do { announce(try sc.newProject(to: u, armed: app.config.soundcheckArm)) } catch { app.report(error.localizedDescription, .error) }
    }

    func soundcheckCopy() {
        let dir = app.config.bridgeProject.isEmpty ? nil : URL(fileURLWithPath: app.config.bridgeProject).deletingLastPathComponent()
        guard let u = Panels.open(L("Проект сведения REAPER", "REAPER mix project"), exts: ["rpp", "RPP"], dir: dir) else { return }
        do {
            // MOD and CRD: SuperRack moves driver 1–32 to the playback inputs; USB goes straight to the console.
            let group = app.soundcheck.planGroup(sc.patch)
            let (r, file) = try sc.soundcheckCopy(of: u, shift: group == "USB" ? app.config.firstPlayback(group) - 1 : 0, group: group)
            announce(r)
            NSWorkspace.shared.activateFileViewerSelecting([file])
        } catch {
            app.report(error.localizedDescription, .error)
        }
    }
}

extension SoundcheckState.Look {
    var color: Color {
        switch self {
        case .live: return Color(nsColor: .systemGreen)
        case .soundcheck: return Color(nsColor: .systemOrange)
        case .mixed, .unknown: return Color(nsColor: .systemRed)
        }
    }
}

/// Live ⇄ Soundcheck on the console: the switch, its WING button, and what each track will do.
struct SoundcheckSwitchSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var sc: SoundcheckModel
    @EnvironmentObject var switcher: SoundcheckSwitch

    func mode(_ r: SoundcheckRow) -> String {
        switch r.mode {
        case .rack: return L("через Rack \(r.racks)", "through rack \(r.racks)") + (r.channelNames.isEmpty ? "" : ": " + r.channelNames)
        case .channel: return L("источник канала: ", "channel source: ") + r.channelNames
        case .same(let other): return L("тот же источник, что \(other)", "same source as \(other)")
        case .none: return L("нет канала", "no channel")
        }
    }

    var body: some View {
        // Once per drawing: the plan is cached in SoundcheckSwitch, the group is asked once.
        let group = switcher.planGroup(sc.patch)
        let plan = sc.patch.map { switcher.plan($0) }
        return SettingsGroup(L("Виртуальный Soundcheck", "Virtual soundcheck"),
                      info: .info(L("Запись из REAPER идёт через SuperRack и WING вместо сцены. Всё, что на пульте берёт записанный вход, берёт его запись: выходы в Rack и основные источники каналов без Rack. Дорожка k приходит на вход X+k−1. Незаписанные входы, шины и ALT не меняются. Перед переключением утилита запоминает живой патч, после записи перечитывает его. «Живой звук» возвращает запомненное, а то, что за это время поменяли руками, оставляет и называет. Сцена WING может вернуть часть патча, тогда состояние станет «Смешанное». Сцена, сохранённая во время Soundcheck, сохранит воспроизведение вместо сцены.", "The REAPER recording plays through SuperRack and WING instead of the stage. Whatever takes a recorded input on the console takes its recording: the outputs into the racks and the main sources of channels without a rack. Track k comes in on input X+k−1. Inputs that are not recorded, buses and ALT stay as they are. Before switching, the utility keeps the live patch and reads it back after writing. Live puts back what it kept and leaves (and names) whatever was changed by hand meanwhile. A WING scene can bring part of the patch back; the state then says Mixed. A scene saved during the soundcheck stores the playback instead of the stage."))) {
            CardRow(first: true) {
                HStack(spacing: Space.m) {
                    Circle().fill(switcher.look.color).frame(width: 10, height: 10)
                    Text(switcher.lookTitle).font(Typo.section)
                    Spacer()
                    Button(switcher.actionTitle) {
                        if switcher.active {
                            switcher.exit()
                        } else {
                            // The plan shown here is what gets written; a different console patch stops it.
                            switcher.enter(expecting: plan) { sc.setFromConsole($0) }
                        }
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(switcher.busy || !app.wingRunning)
                }
            }
            SettingRow(L("Первый вход воспроизведения", "First playback input"),
                       info: .info(group == "USB"
                                   ? L("Дорожка k играет из копии REAPER на выход USB X+k−1 и приходит на вход USB X+k−1. Возвраты Rack вместе с воспроизведением должны уложиться в 48 входов.", "Track k plays from the REAPER copy to USB output X+k−1 and arrives at USB input X+k−1. Rack returns and playback together must fit into 48 inputs.")
                                   : L("Дорожка k приходит с выхода драйвера k на вход \(group) X+k−1. Так настраивается SoundGrid Studio. Возвраты Rack вместе с воспроизведением должны уложиться в 64 входа.", "Track k comes from driver output k to input \(group) X+k−1, as set up in SoundGrid Studio. Rack returns and playback together must fit into 64 inputs."))) {
                Stepper(value: app.binding(AppConfig.firstPlaybackKey(group)), in: 1...WingPatch.outputCount(group)) {
                    Text("\(group) \(app.config.firstPlayback(group))").monospacedDigit()
                }
                .disabled(switcher.active)
            }
            ControlRow(L("Кнопка на WING", "Button on WING"), .soundcheck, \.soundcheckButton,
                       info: .info(L("Кнопка Custom Controls переключает живой звук и Soundcheck. Утилита пишет на неё LIVE или SNDCHK и зажигает её в Soundcheck; прежняя подпись возвращается, когда кнопку сбрасывают.", "A Custom Controls button switches between live and soundcheck. The utility labels it LIVE or SNDCHK and lights it during the soundcheck; its previous label comes back when the button is reset."))) {}
            SwitchRow(L("Снимать запись со всех дорожек REAPER при входе", "Disarm all REAPER tracks on entering"), isOn: app.binding(\.reaperUnarmOnSoundcheck))
                .disabled(!app.config.reaperEnabled)
            if let plan = plan {
                if !plan.rows.isEmpty {
                    CardRow { SoundcheckTracks(plan: plan, mode: mode) }
                }
            } else {
                CardRow { Text(L("Патч не загружен: сцена или «С пульта» выше", "No patch loaded: a scene or “From console” above")).foregroundColor(.secondary) }
            }
        }
    }
}
