import AppKit
import Combine
import SwiftUI
import WingCore

// ---------------------------------------------------------------- Patch

/// What the patch tab shows, published only when it changes: the tab does not redraw on every
/// toast, status line or encoder turn that changes AppController.
final class PatchFeed: ObservableObject {
    struct State: Equatable {
        var model = PatchModel()
        var assigned = 0
        var channelCount = 0
        var patchEmpty = true
        var proLinkName = ""
        /// SuperRack session the patch belongs to: its name ("" when not saved yet) and path.
        var session: String?
        var sessionPath = ""
    }

    @Published private(set) var state = State()
    let app: AppController
    var changes: AnyCancellable?
    /// One refresh for a run of changes in the same turn of the main loop.
    var refreshQueued = false

    init(app: AppController) {
        self.app = app
        state = Self.make(app)
        // objectWillChange comes before the change: read the values once it is in.
        changes = app.objectWillChange.sink { [weak self] _ in
            guard let self = self, !self.refreshQueued else { return }
            self.refreshQueued = true
            DispatchQueue.main.async { self.refresh() }
        }
    }

    func refresh() {
        refreshQueued = false
        let s = Self.make(app)
        if s != state { state = s }
    }

    static func make(_ app: AppController) -> State {
        var m = PatchModel()
        m.strips = app.patchRows
        m.racks = app.racks
        m.offline = !app.superRackOnline
        m.selectedChannel = app.selectedChannel
        m.activeRack = app.activeRackIndex
        m.names = app.channelNames
        for ch in m.strips {
            if let r = app.rowState(ch) { m.rows[ch] = PatchModel.Row(rackIndex: r) }
        }
        return State(model: m, assigned: app.assignedCount, channelCount: app.config.channelCount,
                     patchEmpty: app.config.patch.isEmpty, proLinkName: app.config.proLinkName,
                     session: app.patchSessionName, sessionPath: app.config.patchSession ?? "")
    }
}

struct PatchTab: View {
    @EnvironmentObject var feed: PatchFeed
    var app: AppController { feed.app }

    var body: some View {
        let st = feed.state
        let model = st.model
        return VStack(alignment: .leading, spacing: Space.m) {
            HStack(alignment: .center, spacing: Space.l) {
                InfoButton.help(L("Щелчок по клетке назначает Rack каналу, щелчок по точке снимает назначение. Щелчок по каналу слева открывает его Rack без пульта.", "Click a cell to assign the rack to the channel; click a dot to unassign it. Click a channel on the left to open its rack without the console."))
                if let s = st.session {
                    Text(s.isEmpty ? L("Новая сессия", "New session") : L("Сессия «\(s)»", "Session “\(s)”"))
                        .font(Typo.section).lineLimit(1).truncationMode(.middle)
                        .help(st.sessionPath)
                }
                Spacer(minLength: 8)
                HStack(spacing: Space.s) {
                    Text(L("Входных каналов", "Input channels")).foregroundColor(.secondary)
                    Picker("", selection: Binding(get: { st.channelCount },
                                                  set: { v in
                                                      app.update { $0.channelCount = v }
                                                      app.requestChannelNames()
                                                  })) {
                        ForEach(Strips.inputChoices(st.channelCount), id: \.self) { Text("\($0)").tag($0) }
                    }
                    .labelsHidden()
                    .pickerStyle(.menu)
                    .fixedSize()
                }
                .fixedSize()
                Text(L("Назначено: \(st.assigned) из \(model.rowCount)", "Assigned: \(st.assigned) of \(model.rowCount)")).foregroundColor(.secondary).fixedSize()
                Button(L("Снять все назначения", "Clear all assignments"), role: .destructive) { app.clearPatch() }
                    .disabled(st.patchEmpty)
                    .fixedSize()
            }
            ZStack {
                PatchGrid(model: model,
                          onCell: { app.toggleCell($0, $1) },
                          onChannel: { app.selectChannel($0) })
                if model.racks.isEmpty {
                    HStack(spacing: Space.s) {
                        Text(L("Rack пока нет", "No racks yet")).font(Typo.section)
                        InfoButton.help(L("Список Rack придёт из SuperRack сам, как только он подключится. В SuperRack: Setup → Pro Link Console Remote → шестерёнка → выберите «\(st.proLinkName)» → Assign.", "Racks arrive from SuperRack as soon as it connects. In SuperRack: Setup → Pro Link Console Remote → gear → select “\(st.proLinkName)” → Assign."))
                    }
                }
            }
            .background(Color(nsColor: .textBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 10))
            .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color(nsColor: .separatorColor)))
            // As wide as the grid, so a few racks do not leave an empty field to the window edge.
            .frame(maxWidth: model.racks.isEmpty ? .infinity : PatchGridView.contentWidth(racks: model.racks.count), alignment: .leading)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.horizontal, Space.xl)
        .padding(.vertical, Space.l)
    }
}

// ---------------------------------------------------------------- Console controls

/// Console controls; on a wide window the SuperRack buttons go to a second column.
struct ConsoleTab: View {
    static let twoColumnWidth: CGFloat = 1076

    var body: some View {
        GeometryReader { g in
            let wide = g.size.width >= Self.twoColumnWidth
            TabPage(maxWidth: wide ? 1240 : 820) {
                if wide {
                    HStack(alignment: .top, spacing: Space.xxxl) {
                        VStack(alignment: .leading, spacing: 0) { ConsoleInputs() }.frame(maxWidth: .infinity, alignment: .leading)
                        VStack(alignment: .leading, spacing: 0) { ConsoleSuperRackButtons(first: true) }.frame(maxWidth: .infinity, alignment: .leading)
                    }
                } else {
                    ConsoleInputs()
                    ConsoleSuperRackButtons(first: false)
                }
            }
        }
    }
}

/// Plugin buttons and the encoder.
struct ConsoleInputs: View {
    @EnvironmentObject var app: AppController

    var body: some View {
        SettingsGroup(L("Переключение плагинов", "Plugin switching"), first: true,
                      info: .help(L("Назначьте две кнопки Custom Controls на WING: нажмите «Обучить», затем кнопку на пульте. Срабатывает на нажатие, отпускание игнорируется.", "Assign two Custom Controls buttons on WING: click Learn, then press the button on the console. Acts on press; release is ignored."))) {
            ControlRow(L("Предыдущий плагин", "Previous plugin"), .prevPlugin, \.prevPlugin, first: true) {
                IconButton("chevron.up", L("Проверить", "Test")) { app.navigatePlugin(next: false) }
            }
            ControlRow(L("Следующий плагин", "Next plugin"), .nextPlugin, \.nextPlugin) {
                IconButton("chevron.down", L("Проверить", "Test")) { app.navigatePlugin(next: true) }
            }
        }

        SettingsGroup(L("Энкодер — Touch & Turn", "Encoder — Touch & Turn"),
                      info: .info(L("Щёлкните по ручке в окне плагина SuperRack — энкодер пульта будет крутить именно её. Энкодер Custom Controls утилита сама возвращает в середину хода, чтобы он не упирался в край.", "Click a knob in the SuperRack plugin window and the console encoder turns that knob. The utility returns the Custom Controls encoder to the middle of its travel so it never hits the end."))) {
            ControlRow(L("Энкодер на WING", "Encoder on WING"), .encoder, \.encoder, first: true) {}
            SettingRow(L("Шаг на один щелчок", "Step per click")) {
                TextField("", value: app.binding(\.encoderStep), format: .number).frame(width: 100)
            }
            SwitchRow(L("Ускорение при быстром вращении", "Accelerate on fast turns"), isOn: app.binding(\.encoderAcceleration))
            SwitchRow(L("Имя Rack на энкодере", "Rack name on the encoder"),
                      info: .info(L("Пишет имя открытого Rack в подпись энкодера Custom Controls на WING. При выключении возвращает подпись, которая была до включения. Если сохранить сцену на WING, имя Rack может остаться в ней.", "Writes the open rack's name to the Custom Controls encoder label on WING. Turning it off restores the label it had before. If you store a scene on WING, the rack name may stay in it.")),
                      isOn: Binding(get: { app.config.encoderRackLabel }, set: { app.labels.setEncoderRackLabel($0) }))
        }

        TempoSection()
    }
}

/// Session, snapshot and REAPER buttons.
struct ConsoleSuperRackButtons: View {
    let first: Bool

    var body: some View {
        SaveSessionSection(first: first)
        SnapshotButtonsSection()
        ReaperTransportSection()
    }
}

/// WING buttons for REAPER's transport and markers; Play and Record light up while REAPER plays or records.
struct ReaperTransportSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var reaper: ReaperLink

    static let rows: [(ReaperCommand, LearnTarget, WritableKeyPath<AppConfig, ControlBinding>)] = [
        (.play, .reaperPlay, \.reaperPlay), (.stop, .reaperStop, \.reaperStop), (.record, .reaperRecord, \.reaperRecord),
        (.marker, .reaperMarker, \.reaperMarker), (.prevMarker, .reaperPrevMarker, \.reaperPrevMarker),
        (.nextMarker, .reaperNextMarker, \.reaperNextMarker),
    ]

    static func symbol(_ c: ReaperCommand) -> String {
        switch c {
        case .play: return "play.fill"
        case .stop: return "stop.fill"
        case .record: return "record.circle"
        case .marker: return "flag"
        case .prevMarker: return "backward.end.fill"
        case .nextMarker: return "forward.end.fill"
        }
    }

    var body: some View {
        SettingsGroup(L("Транспорт REAPER", "REAPER transport"),
                      info: .info(L("Кнопки Custom Controls на WING управляют REAPER по OSC: Play, Stop, Record, новый маркер, переход к предыдущему и следующему маркеру. Пока REAPER играет или пишет, кнопки Play и Record на пульте горят. Связь с REAPER настраивается на вкладке «Подключение».", "Custom Controls buttons on WING drive REAPER over OSC: Play, Stop, Record, a new marker, previous and next marker. While REAPER plays or records, the Play and Record buttons on the console light up. The REAPER link is set up on the Connection tab."))) {
            ForEach(Array(Self.rows.enumerated()), id: \.offset) { i, r in
                ControlRow(r.0.title, r.1, r.2, first: i == 0) {
                    IconButton(Self.symbol(r.0), L("Проверить", "Test")) { reaper.command(r.0) }
                        .disabled(!app.config.reaperEnabled)
                }
            }
            CardRow {
                Text(L("REAPER: ", "REAPER: ") + (reaper.recording ? L("запись", "recording") : reaper.playing ? L("воспроизведение", "playing") : L("стоит", "stopped")))
                    .foregroundColor(.secondary)
            }
        }
    }
}

/// The OSC address WING reports the selected channel on; learned again only if a firmware changes it.
struct SelectAddressRow: View {
    @EnvironmentObject var app: AppController

    var body: some View {
        let standard = app.config.selectAddress == AppConfig.wingSelectAddress && app.config.selectBaseValue == 0
        SettingRow(L("Адрес Select", "Select address")) {
            Text(standard ? L("Стандартный", "Default") : L("Свой", "Custom")).foregroundColor(.secondary)
            LearnButton(.select)
            if !standard {
                Button(L("По умолчанию", "Default")) {
                    app.update {
                        $0.selectAddress = AppConfig.wingSelectAddress
                        $0.selectBaseValue = 0
                    }
                }
            }
        }
    }
}

struct SnapshotButtonsSection: View {
    @EnvironmentObject var app: AppController
    var first = false

    var body: some View {
        SettingsGroup(L("Снапшоты SuperRack", "SuperRack snapshots"), first: first,
                      info: .info(L("Две кнопки Custom Controls на WING вызывают предыдущий и следующий снапшот SuperRack. Снапшот меняет и выбранные плагины в Rack.", "Two Custom Controls buttons on WING recall the previous and next SuperRack snapshot. A snapshot also changes the selected plugins in the racks."))) {
            ControlRow(L("Предыдущий снапшот", "Previous snapshot"), .prevSnapshot, \.prevSnapshot, first: true) {
                IconButton("chevron.left", L("Проверить", "Test")) { app.stepSnapshot(-1) }
            }
            ControlRow(L("Следующий снапшот", "Next snapshot"), .nextSnapshot, \.nextSnapshot) {
                IconButton("chevron.right", L("Проверить", "Test")) { app.stepSnapshot(1) }
            }
            SwitchRow(L("Имена снапшотов на кнопках", "Snapshot names on the buttons"),
                      info: .info(L("Пишет в подписи кнопок Custom Controls на WING, куда они переключат: «< Verse» и «Chorus >». При выключении возвращает подписи, которые были до включения.", "Writes where the Custom Controls buttons on WING will go to their labels: “< Verse” and “Chorus >”. Turning it off restores the labels they had before.")),
                      isOn: Binding(get: { app.config.snapshotButtonLabels }, set: { app.labels.setSnapshotButtonLabels($0) }))
            ControlRow(L("Сохранить снапшот", "Store snapshot"), .storeSnapshot, \.storeSnapshot,
                       info: .info(L("Сохраняет текущее состояние SuperRack в текущий снапшот. Сохранение сцены на WING по OSC не видно, поэтому нужна кнопка.", "Stores SuperRack's current state into the current snapshot. Storing a scene on WING does not show over OSC, so it takes a button."))) {
                IconButton(L("Сохранить снапшот", "Store snapshot"), action: { app.storeSnapshot() }) { SaveIcon(camera: true) }
            }
        }
    }
}

struct SaveSessionSection: View {
    @EnvironmentObject var sync: ShowSync
    var first = false

    var body: some View {
        SettingsGroup(L("Сессия SuperRack", "SuperRack session"), first: first) {
            ControlRow(L("Сохранить сессию", "Save session"), .saveSession, \.saveSession,
                       info: .info(L("Сохранение шоу WING по OSC не видно, поэтому сессию SuperRack сохраняет отдельная кнопка Custom Controls. Имя — как у загруженной сессии или открытого шоу.", "Saving a WING show does not show over OSC, so a separate Custom Controls button saves the SuperRack session. The name is that of the loaded session or the open show.")),
                       first: true) {
                IconButton(L("Сохранить сессию", "Save session"), action: { sync.saveSession() }) { SaveIcon() }
            }
        }
    }
}

// ---------------------------------------------------------------- Show sync

/// What a DiGiCo console keeps in step with SuperRack: sessions, snapshots, rack names.
struct SyncTab: View {
    @EnvironmentObject var app: AppController

    var body: some View {
        TabPage {
            SessionSection()
            SnapshotSection()
            RackNameSection()
        }
    }
}

extension MissingSession {
    var title: String {
        switch self {
        case .keep: return L("Ничего не делать", "Do nothing")
        case .saveCurrent: return L("Сохранить текущее состояние SuperRack под этим именем", "Save SuperRack's current state under this name")
        case .loadEmpty: return L("Начать новую сессию", "Start a new session")
        }
    }
}

struct SessionSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var sync: ShowSync
    /// What turning the switch on would do, while the user confirms it.
    @State var confirm: String?

    var state: String {
        var parts = [L("Шоу WING: ", "WING show: ") + (sync.currentShow.map { quoted($0) } ?? L("не открыто", "not open"))]
        if let s = sync.loadedSession { parts.append(L("сессия SuperRack: «\(s)»", "SuperRack session: “\(s)”")) }
        if sync.sessionSyncPending { parts.append(L("загрузка ждёт сохранения SuperRack", "loading waits for SuperRack to be saved")) }
        return parts.joined(separator: " · ")
    }

    var body: some View {
        SettingsGroup(L("Шоу WING → сессия SuperRack", "WING show → SuperRack session"), first: true,
                      info: .info(L("Открытие шоу на WING загружает сессию SuperRack с тем же именем из папки Integrated Sessions: шоу «Тур» (Тур.show) → сессия «Тур». Несохранённые изменения SuperRack не теряются: загрузка ждёт, пока SuperRack сохранят.", "Opening a show on WING loads the SuperRack session of the same name from the Integrated Sessions folder: show “Tour” (Tour.show) → session “Tour”. Unsaved SuperRack changes are not lost: loading waits until SuperRack is saved."))) {
            SwitchRow(L("Загружать сессию SuperRack при открытии шоу", "Load the SuperRack session when a show opens"), first: true, isOn: Binding(get: { app.config.followShows }, set: { on in
                if on, let preview = sync.followShowsPreview { confirm = preview } else { sync.setFollowShows(on) }
            }))
                .alert(L("Загружать сессию по шоу?", "Load sessions by show?"), isPresented: Binding(get: { confirm != nil }, set: { if !$0 { confirm = nil } })) {
                    Button(L("Включить", "Turn on")) { sync.setFollowShows(true) }
                    Button(L("Отмена", "Cancel"), role: .cancel) {}
                } message: {
                    Text(confirm ?? "")
                }
            CardRow {
                VStack(alignment: .leading, spacing: Space.s) {
                    HStack(spacing: Space.s) {
                        Text(L("Если сессии с таким именем нет", "If there is no session with that name"))
                        InfoButton.info(L("Если SuperRack работает на другом компьютере, утилита не видит его папку и не может проверить, есть ли сессия. Тогда загрузка идёт только в режиме «Начать новую сессию».", "If SuperRack runs on another computer, the utility cannot see its folder or check whether the session exists. Then it loads only in “Start a new session” mode."))
                    }
                    Picker("", selection: app.binding(\.missingSession)) {
                        ForEach(MissingSession.allCases, id: \.self) { Text($0.title).tag($0) }
                    }
                    .pickerStyle(.radioGroup)
                    .labelsHidden()
                    .disabled(!app.config.followShows)
                }
            }
            CardRow {
                Text(state).foregroundColor(.secondary)
            }
        }
    }
}

struct RackNameSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var sync: ShowSync
    /// Renames turning the switch on would make, while the user confirms them.
    @State var confirm: String?

    var body: some View {
        SettingsGroup(L("Имена каналов → имена Rack", "Channel names → rack names"),
                      info: .info(L("Назначенный каналу Rack получает имя канала и меняет его вслед за пультом. Канал без имени Rack не трогает. SuperRack хранит имена Rack в снапшотах, поэтому переименование помечает текущий снапшот изменённым.", "A rack assigned to a channel takes the channel's name and follows it when it changes on the console. A channel without a name leaves its rack alone. SuperRack keeps rack names in snapshots, so renaming marks the current snapshot modified."))) {
            SwitchRow(L("Называть Rack по каналам WING", "Name racks after WING channels"), first: true, isOn: Binding(get: { app.config.syncRackNames }, set: { on in
                let renames = on ? sync.rackRenames() : []
                if renames.isEmpty {
                    sync.setSyncRackNames(on)
                } else {
                    confirm = L("Будут переименованы Rack (\(renames.count)): \(ShowSync.renameSummary(renames)).", "Racks to be renamed (\(renames.count)): \(ShowSync.renameSummary(renames)).")
                }
            }))
                .alert(L("Называть Rack по каналам?", "Name racks after channels?"), isPresented: Binding(get: { confirm != nil }, set: { if !$0 { confirm = nil } })) {
                    Button(L("Переименовать", "Rename")) { sync.setSyncRackNames(true) }
                    Button(L("Отмена", "Cancel"), role: .cancel) {}
                } message: {
                    Text(confirm ?? "")
                }
        }
    }
}

struct TempoSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var tempo: TempoControl

    var body: some View {
        SettingsGroup(L("Темп", "Tempo"),
                      info: .info(L("Темп WING по OSC не сообщает, поэтому для него нужна кнопка Custom Controls. Темп для плагинов с синхронизацией (задержки, модуляция) — среднее по последним нажатиям.", "WING does not report its tempo over OSC, so tempo takes a Custom Controls button. The tempo for synced plugins (delays, modulation) is the average of the last taps."))) {
            ControlRow(L("Тап темпа", "Tap tempo"), .tapTempo, \.tapTempo, first: true,
                       status: tempo.tempo.map { "\($0) BPM" } ?? L("темп не задан", "no tempo")) {
                IconButton("hand.tap", L("Тап", "Tap")) { tempo.tap() }
            }
            ControlRow(L("Энкодер темпа", "Tempo encoder"), .tempoEncoder, \.tempoEncoder,
                       info: .info(L("Второй энкодер Custom Controls крутит темп SuperRack: щелчок — 1 BPM, при быстром вращении 2 BPM. На подписи энкодера показывается темп. SuperRack свой темп не сообщает, поэтому отсчёт идёт от последнего темпа, отправленного утилитой (тапом или энкодером), при запуске — от 120. Темп, изменённый в окне SuperRack, утилита не видит.", "A second Custom Controls encoder turns SuperRack's tempo: 1 BPM per click, 2 BPM when turned fast. The encoder label shows the tempo. SuperRack does not report its tempo, so counting starts from the last tempo the utility sent (by tap or encoder), 120 at launch. A tempo changed in the SuperRack window is not seen by the utility."))) {
                IconButton("minus", L("Темп −1", "Tempo −1")) { tempo.turnTempo(-1) }
                IconButton("plus", L("Темп +1", "Tempo +1")) { tempo.turnTempo(1) }
            }
        }
    }
}

struct SnapshotSection: View {
    @EnvironmentObject var app: AppController

    var body: some View {
        SettingsGroup(L("Сцены WING → снапшоты SuperRack", "WING scenes → SuperRack snapshots"),
                      info: .info(L("При вызове сцены на WING утилита вызывает снапшот SuperRack с тем же именем: сцена «Куплет» (файл Куплет.snap) → снапшот «Куплет». Регистр букв не важен.", "When a scene is recalled on WING, the utility recalls the SuperRack snapshot of the same name: scene “Verse” (file Verse.snap) → snapshot “Verse”. Letter case does not matter."))) {
            CardRow(first: true) {
                Text(L("Сейчас: ", "Now: ") + (app.snapshotSummary ?? L("SuperRack не подключён", "SuperRack not connected")) + (app.superRackSystem.snapshotDirty == true ? L(", изменён", ", modified") : ""))
                    .foregroundColor(.secondary)
            }
            SwitchRow(L("Вызывать снапшот SuperRack при смене сцены WING", "Recall the SuperRack snapshot when the WING scene changes"), isOn: app.binding(\.followScenes))
            SwitchRow(L("Создавать снапшот, если его нет", "Create the snapshot if there is none"),
                      info: .info(L("Новая сцена на WING (или сцена без пары) сохраняет текущее состояние SuperRack как снапшот с её именем в конце списка. Пересохранить снапшот можно кнопкой «Сохранить снапшот» на вкладке «Пульт».", "A new scene on WING (or a scene without a match) stores SuperRack's current state as a snapshot with its name at the end of the list. To store it again, use Store snapshot on the Console tab.")),
                      isOn: app.binding(\.createMissingSnapshots))
                .disabled(!app.config.followScenes)
        }
    }
}

// ---------------------------------------------------------------- Connection

struct ConnectionTab: View {
    @EnvironmentObject var app: AppController
    @State var proLinkName = ""

    var body: some View {
        TabPage {
            SettingsGroup("WING", first: true) {
                SettingRow(L("IP-адрес пульта", "Console IP address"), first: true) {
                    TextField(L("например 192.168.1.62", "e.g. 192.168.1.62"), text: app.binding(\.wingIp)).frame(width: 220)
                    Button(app.discovering ? L("Ищу…", "Searching…") : L("Найти в сети", "Find on network")) { app.discoverWing() }
                        .disabled(app.discovering)
                    if app.wingRunning {
                        Button(L("Отключить", "Disconnect")) { app.disconnectWing() }
                    } else {
                        Button(L("Подключить", "Connect")) { app.connectWing() }.buttonStyle(.borderedProminent)
                    }
                }
                if app.discovered.count > 1 {
                    CardRow {
                        HStack {
                            ForEach(app.discovered) { w in
                                Button(w.description) { app.useWing(w) }
                            }
                        }
                    }
                }
                SettingRow(L("OSC-порт", "OSC port")) {
                    TextField("", value: app.binding(\.wingPort), format: .number.grouping(.never)).frame(width: 100)
                }
                SelectAddressRow()
            }

            SettingsGroup("SuperRack (ProLink)",
                          info: .help(L("В SuperRack: Setup → Pro Link Console Remote → шестерёнка → выберите это имя → Assign. Нужен IPv6 (link-local) на сетевом интерфейсе. Если macOS спросит про доступ к локальной сети, разрешите.", "In SuperRack: Setup → Pro Link Console Remote → gear → select this name → Assign. The network interface needs IPv6 (link-local). If macOS asks about local network access, allow it."))) {
                CardRow(first: true) {
                    Text(L("Состояние: \(app.proLinkStatus)", "Status: \(app.proLinkStatus)")).foregroundColor(.secondary)
                }
                SettingRow(L("Имя устройства в SuperRack", "Device name in SuperRack")) {
                    TextField("", text: $proLinkName).frame(width: 260)
                    Button(L("Применить", "Apply")) {
                        let name = proLinkName.trimmingCharacters(in: .whitespaces)
                        guard !name.isEmpty, name != app.config.proLinkName else { return }
                        app.update { $0.proLinkName = name }
                        app.restartProLink()
                    }
                    .disabled(proLinkName.trimmingCharacters(in: .whitespaces).isEmpty || proLinkName == app.config.proLinkName)
                }
            }

            ReaperConnectionSection()

            SettingsGroup(L("Запуск", "Launch"), info: .info(L("Окно можно закрыть: приложение продолжит работать в строке меню.", "You can close the window: the app keeps running in the menu bar."))) {
                SwitchRow(L("Подключаться к WING при запуске", "Connect to WING at launch"), first: true, isOn: app.binding(\.autoConnect))
                SwitchRow(L("Открывать окно при запуске", "Open the window at launch"), isOn: app.binding(\.showWindowAtLaunch))
                SwitchRow(L("Запускать при входе в систему", "Launch at login"), isOn: Binding(get: { app.launchAtLogin }, set: { app.setLaunchAtLogin($0) }))
                SettingRow("Язык / Language", info: .info(L("Язык сменится после перезапуска утилиты.", "The language changes after the utility restarts."))) {
                    Picker("", selection: app.binding(\.language)) {
                        Text("Русский").tag(Language.ru)
                        Text("English").tag(Language.en)
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                    .fixedSize()
                }
            }

            HotkeySection()
        }
        .onAppear { proLinkName = app.config.proLinkName }
    }
}

struct ReaperConnectionSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var reaper: ReaperLink

    var body: some View {
        SettingsGroup("REAPER",
                      info: .help(L("В REAPER: Preferences → Control/OSC/web → Add → OSC (Open Sound Control). Pattern config: Default. Mode: Configure device IP+local port. Device IP — адрес этого Mac (127.0.0.1, если REAPER на нём же), Device port — порт приёма ниже (9000), Local listen port — порт отправки ниже (8000). Allow binding messages to REAPER actions и FX learn можно не включать.", "In REAPER: Preferences → Control/OSC/web → Add → OSC (Open Sound Control). Pattern config: Default. Mode: Configure device IP+local port. Device IP is this Mac's address (127.0.0.1 if REAPER runs here), Device port is the listen port below (9000), Local listen port is the send port below (8000)."))) {
            SwitchRow(L("Связь с REAPER", "REAPER link"), first: true,
                      isOn: Binding(get: { app.config.reaperEnabled }, set: { reaper.setEnabled($0) }))
            CardRow {
                HStack(spacing: Space.s) {
                    Circle().fill(reaper.state.color).frame(width: 8, height: 8)
                    Text(L("Состояние: \(reaper.status)", "Status: \(reaper.status)")).foregroundColor(.secondary)
                }
            }
            SettingRow(L("IP-адрес REAPER", "REAPER IP address")) {
                TextField("127.0.0.1", text: app.binding(\.reaperIp)).frame(width: 160)
            }
            SettingRow(L("Порт отправки (REAPER слушает)", "Send port (REAPER listens)")) {
                TextField("", value: app.binding(\.reaperSendPort), format: .number.grouping(.never)).frame(width: 100)
            }
            SettingRow(L("Порт приёма (ответы REAPER)", "Listen port (REAPER replies)")) {
                TextField("", value: app.binding(\.reaperListenPort), format: .number.grouping(.never)).frame(width: 100)
                Button(L("Применить", "Apply")) { reaper.restart() }.disabled(!app.config.reaperEnabled)
            }
        }
    }
}

/// Computer hotkeys for snapshots and saving: they work while another program is in front.
struct HotkeySection: View {
    @EnvironmentObject var app: AppController
    @State var recording: HotkeyAction?
    @State var monitor: Any?

    var body: some View {
        SettingsGroup(L("Горячие клавиши", "Hotkeys")) {
            ForEach(Array(HotkeyAction.allCases.enumerated()), id: \.element) { i, action in
                let key = app.config.hotkeys[action.rawValue]
                SettingRow(action.title, first: i == 0) {
                    Text(key?.text ?? L("Не назначено", "Not assigned"))
                        .foregroundColor(key == nil ? .secondary : .primary)
                        .frame(minWidth: 110, alignment: .leading)
                    if recording == action {
                        Button(L("Нажмите сочетание… (отмена)", "Press the keys… (cancel)")) { stop() }
                            .buttonStyle(.borderedProminent)
                    } else {
                        Button(L("Назначить", "Assign")) { start(action) }
                    }
                    if key != nil {
                        IconButton("xmark", L("Сбросить", "Reset"), color: Color(nsColor: .errorText)) { app.setHotkey(nil, for: action) }
                    }
                }
            }
        }
        .onDisappear { stop() }
    }

    func start(_ action: HotkeyAction) {
        stop()
        recording = action
        app.suspendHotkeys()
        monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { e in
            let f = e.modifierFlags.intersection(.deviceIndependentFlagsMask)
            // Esc alone cancels.
            if e.keyCode == 53 && f.isDisjoint(with: [.command, .option, .control, .shift]) {
                stop()
                return nil
            }
            if let key = Hotkey.make(keyCode: e.keyCode, command: f.contains(.command), option: f.contains(.option),
                                     control: f.contains(.control), shift: f.contains(.shift), characters: e.charactersIgnoringModifiers) {
                stop()
                app.setHotkey(key, for: action)
            } else {
                app.report(L("Нужен ⌘, ⌃ или ⌥ — или клавиша F1–F20", "Needs ⌘, ⌃ or ⌥ — or a key F1–F20"), .warning)
            }
            return nil
        }
    }

    func stop() {
        if let m = monitor { NSEvent.removeMonitor(m) }
        monitor = nil
        guard recording != nil else { return }
        recording = nil
        app.resumeHotkeys()
    }
}

// ---------------------------------------------------------------- Monitor

struct MonitorTab: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var monitor: MonitorStore
    @State var filter = ""
    @State var selection = Set<LogEntry.ID>()

    var rows: [LogEntry] { monitor.rows }

    /// The chosen rows, in the order shown, one per line.
    func copied(_ ids: Set<LogEntry.ID>, _ text: KeyPath<LogEntry, String>) -> String {
        rows.filter { ids.contains($0.id) }.map { $0[keyPath: text] }.joined(separator: "\n")
    }

    func copy(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: Space.m) {
            HStack(spacing: Space.m) {
                TextField(L("Фильтр по адресу", "Filter by address"), text: $filter).frame(width: 280)
                InfoButton.help(L("Часть адреса — показать только такие сообщения. «!текст» — скрыть такие сообщения. ⌘C копирует выделенные строки.", "Part of an address shows only those messages. “!text” hides them. ⌘C copies the selected rows."))
                Toggle(L("Пауза", "Pause"), isOn: $monitor.paused).toggleStyle(.leadingSwitch).padding(.leading, Space.m)
                if monitor.paused && monitor.skipped > 0 {
                    Text(L("пропущено: \(monitor.skipped)", "skipped: \(monitor.skipped)")).foregroundColor(.secondary)
                }
                Button(L("Очистить", "Clear")) { monitor.clear() }
                Spacer()
                // The log-file controls: one group, as a stack takes at most ten views.
                HStack(spacing: Space.m) {
                    Toggle(L("Записывать в файл", "Log to file"), isOn: Binding(get: { app.logToFile }, set: { app.logToFile = $0 }))
                        .toggleStyle(.leadingSwitch)
                    Toggle(L("Подробно", "Verbose"), isOn: Binding(get: { app.verboseLog }, set: { app.verboseLog = $0 }))
                        .toggleStyle(.leadingSwitch)
                        .disabled(!app.logToFile)
                        .padding(.leading, Space.m)
                    InfoButton.info(L("Журнал за день в ~/Library/Logs/WingRackSwitch. Хранится 14 дней, не больше 50 МБ в день. Никуда не отправляется.", "A daily log in ~/Library/Logs/WingRackSwitch. Kept for 14 days, at most 50 MB a day. Never sent anywhere."))
                    Button(L("Открыть папку", "Open folder")) {
                        try? FileManager.default.createDirectory(at: app.logFolder, withIntermediateDirectories: true)
                        NSWorkspace.shared.open(app.logFolder)
                    }
                    Button(L("Собрать отчёт", "Create report")) {
                        do {
                            let zip = try app.createReport()
                            NSWorkspace.shared.activateFileViewerSelecting([zip])
                            app.report(L("Отчёт на рабочем столе: ", "Report on the desktop: ") + zip.lastPathComponent, .success)
                        } catch {
                            app.report(L("Не удалось собрать отчёт: ", "Could not create the report: ") + error.localizedDescription, .error)
                        }
                    }
                }
            }
            Table(rows, selection: $selection) {
                TableColumn(L("Время", "Time"), value: \.timeText).width(min: 90, ideal: 100, max: 110)
                TableColumn(L("Откуда", "Source"), value: \.source).width(min: 90, ideal: 120, max: 140)
                TableColumn(L("Адрес", "Address"), value: \.address).width(min: 200, ideal: 380)
                TableColumn(L("Значения", "Values"), value: \.value)
            }
            .font(Typo.mono)
            .onCopyCommand { [NSItemProvider(object: copied(selection, \.line) as NSString)] }
            .contextMenu(forSelectionType: LogEntry.ID.self) { ids in
                Button(L("Копировать адрес", "Copy address")) { copy(copied(ids, \.address)) }
                Button(L("Копировать строку", "Copy row")) { copy(copied(ids, \.line)) }
            }
        }
        .padding(.horizontal, Space.xl)
        .padding(.vertical, Space.l)
        .onAppear {
            monitor.filter = filter
            monitor.setVisible(true)
        }
        .onDisappear { monitor.setVisible(false) }
        .onChange(of: filter) { monitor.filter = $0 }
    }
}
