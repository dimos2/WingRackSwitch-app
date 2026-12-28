import AppKit
import SwiftUI
import UniformTypeIdentifiers
import WingCore

// ---------------------------------------------------------------- REAPER ⇄ SuperRack

enum BridgePage: Hashable {
    case plugins, presets
}

/// Waves plugins and their settings between a REAPER project and a SuperRack session, as files.
struct BridgeTab: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var bridge: BridgeModel
    @State var page = BridgePage.plugins

    var body: some View {
        Group {
            if bridge.superRackRunning {
                HStack(spacing: Space.s) {
                    Text(L("SuperRack запущен", "SuperRack is running")).font(Typo.section)
                    InfoButton.info(L("Перенос пишет файлы сессии .sprk напрямую, поэтому работает, только когда SuperRack закрыт. Иначе SuperRack при сохранении записал бы свою версию поверх.", "Transfer writes .sprk session files directly, so it works only while SuperRack is closed. Otherwise SuperRack would write its own version over them when saving."))
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                TabPage(maxWidth: 1100) {
                    Picker("", selection: $page) {
                        Text(L("Плагины по дорожкам", "Plugins by track")).tag(BridgePage.plugins)
                        Text(L("Пресеты и FX Chain", "Presets and FX Chains")).tag(BridgePage.presets)
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                    .fixedSize()
                    .padding(.bottom, Space.xl)
                    BridgeFilesHeader(directed: page == .plugins)
                    if page == .plugins {
                        BridgePairsSection()
                    } else {
                        BridgePresetsSection()
                    }
                }
            }
        }
        .onAppear { openRemembered() }
        .onDrop(of: [UTType.fileURL], isTargeted: nil) { providers in
            for p in providers {
                _ = p.loadObject(ofClass: URL.self) { url, _ in
                    guard let url = url else { return }
                    DispatchQueue.main.async { BridgeActions(app: app, bridge: bridge).open(url) }
                }
            }
            return true
        }
    }

    /// The files open last time, if they are still there.
    func openRemembered() {
        let fm = FileManager.default
        if !bridge.hasProject, !app.config.bridgeProject.isEmpty, fm.fileExists(atPath: app.config.bridgeProject) {
            let u = URL(fileURLWithPath: app.config.bridgeProject)
            do { try bridge.openProject(u) } catch { app.reportOpenFailed(u, error) }
        }
        if !bridge.hasSession, !app.config.bridgeSession.isEmpty, fm.fileExists(atPath: app.config.bridgeSession) {
            let u = URL(fileURLWithPath: app.config.bridgeSession)
            do { try bridge.openSession(u) } catch { app.reportOpenFailed(u, error) }
        }
    }
}

/// Panels, alerts and status-line reports around the model.
struct BridgeActions {
    let app: AppController
    let bridge: BridgeModel

    func open(_ url: URL) {
        switch url.pathExtension.lowercased() {
        case "rpp": openProject(url)
        case "sprk": openSession(url)
        case "rfxchain": presetFrom(.fxChain(url))
        default: app.report(L("Не тот файл: \(url.lastPathComponent)", "Wrong file: \(url.lastPathComponent)"), .warning)
        }
    }

    func chooseProject() {
        let dir = bridge.projectURL?.deletingLastPathComponent()
            ?? (app.config.bridgeProject.isEmpty ? nil : URL(fileURLWithPath: app.config.bridgeProject).deletingLastPathComponent())
        if let u = Panels.open(L("Проект REAPER", "REAPER project"), exts: ["rpp", "RPP"], dir: dir) { openProject(u) }
    }

    func chooseSession() {
        let dir = bridge.sessionURL?.deletingLastPathComponent() ?? BridgeModel.sessionsFolder
        if let u = Panels.open(L("Сессия SuperRack", "SuperRack session"), exts: ["sprk"], dir: dir) { openSession(u) }
    }

    func openProject(_ url: URL) {
        do {
            try bridge.openProject(url)
            app.update { $0.bridgeProject = url.path }
            app.report(L("Открыт проект \(quoted(url.lastPathComponent))", "Opened project \(quoted(url.lastPathComponent))"), .success)
        } catch {
            app.reportOpenFailed(url, error)
        }
    }

    func openSession(_ url: URL) {
        do {
            try bridge.openSession(url)
            app.update { $0.bridgeSession = url.path }
            app.report(L("Открыта сессия \(quoted(url.lastPathComponent))", "Opened session \(quoted(url.lastPathComponent))"), .success)
        } catch {
            app.reportOpenFailed(url, error)
        }
    }

    func reload() {
        do {
            try bridge.reload()
            app.report(L("Файлы перечитаны", "Files reread"), .success)
        } catch {
            app.report(L("Не удалось перечитать: ", "Could not reread: ") + error.localizedDescription, .error)
        }
    }

    /// A finished write in the status line, with Undo when the old file can be put back.
    func announce(_ r: BridgeResult) {
        let text = r.details.isEmpty ? r.summary : r.summary + "\n" + r.details
        app.announce(text, r.warning ? .warning : .success, undo: r.undo.map { undo in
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

    func failed(_ error: Error) {
        app.report(error.localizedDescription, .error)
    }

    func transfer() {
        var newProject: URL?
        if bridge.direction == .toReaper && !bridge.hasProject {
            let name = bridge.sessionURL?.deletingPathExtension().lastPathComponent ?? "SuperRack"
            guard let u = Panels.save(L("Новый проект REAPER", "New REAPER project"), name: name, ext: "rpp",
                                      dir: bridge.sessionURL?.deletingLastPathComponent()) else { return }
            newProject = u
        }
        do {
            announce(try bridge.transfer(newProject: newProject))
            if let u = newProject { app.update { $0.bridgeProject = u.path } }
        } catch {
            failed(error)
        }
    }

    func exportFXChains(_ ids: [String]) {
        let existing = bridge.fxChainConflicts(ids)
        if !existing.isEmpty {
            guard Panels.confirm(L("Перезаписать FX Chain?", "Overwrite FX Chains?"), existing.joined(separator: "\n"),
                                 ok: L("Перезаписать", "Overwrite")) else { return }
        }
        do {
            let (r, files) = try bridge.exportFXChains(ids)
            announce(r)
            NSWorkspace.shared.activateFileViewerSelecting(files)
        } catch {
            failed(error)
        }
    }

    func presetToTrack(_ presetId: String, trackId: String?) {
        do { announce(try bridge.presetToTrack(presetId, trackId: trackId)) } catch { failed(error) }
    }

    func chooseFXChain() {
        if let u = Panels.open("FX Chain", exts: ["RfxChain"], dir: BridgeModel.fxChainFolder) { presetFrom(.fxChain(u)) }
    }

    /// Asks for the preset's name and where it goes, then saves it.
    func presetFrom(_ source: BridgePresetSource) {
        do {
            let (suggested, plugins) = try bridge.presetPlugins(source)
            var buttons = [L("В папку пресетов", "To the preset folder")]
            if bridge.hasSession { buttons.append(L("В сессию \(quoted(bridge.sessionURL!.lastPathComponent))", "Into session \(quoted(bridge.sessionURL!.lastPathComponent))")) }
            buttons.append(L("Отмена", "Cancel"))
            guard let (name, choice) = Panels.askName(L("Пресет Rack", "Rack preset"), plugins, value: suggested, buttons: buttons),
                  choice < buttons.count - 1 else { return }
            let intoSession = choice == 1
            if !intoSession && bridge.presetFileExists(name) {
                guard Panels.confirm(L("Пресет \(quoted(name)) уже есть", "Preset \(quoted(name)) exists"), "",
                                     ok: L("Перезаписать", "Overwrite")) else { return }
            }
            announce(try bridge.savePreset(source, name: name, intoSession: intoSession))
        } catch {
            failed(error)
        }
    }
}

enum BridgeSide {
    case reaper, superRack

    var title: String { self == .reaper ? "REAPER" : "SuperRack" }
    /// What one row of this side is.
    var item: String { self == .reaper ? L("Дорожка REAPER", "REAPER track") : L("Rack SuperRack", "SuperRack rack") }
}

extension BridgeDirection {
    var title: String {
        switch self {
        case .toSuperRack: return "REAPER → SuperRack"
        case .toReaper: return "SuperRack → REAPER"
        }
    }

    var from: BridgeSide { self == .toSuperRack ? .reaper : .superRack }
    var to: BridgeSide { self == .toSuperRack ? .superRack : .reaper }
}

/// The two files side by side. On the plugin page they read as source → destination, with a
/// button that swaps them; on the preset page they are just the two open files.
struct BridgeFilesHeader: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var bridge: BridgeModel
    let directed: Bool

    var body: some View {
        let left: BridgeSide = directed ? bridge.direction.from : .reaper
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline) {
                SectionTitle(L("Файлы", "Files"), first: true,
                             info: .info(L("Перенос пишет прямо в эти файлы, прежняя версия остаётся рядом как .bak, «Вернуть» в строке состояния возвращает её. Проект, изменённый утилитой, откройте в REAPER заново, не сохраняя старый поверх. Файлы можно перетащить в окно.", "Transfer writes straight into these files; the previous version stays next to it as .bak, and Undo in the status line puts it back. Reopen a project changed by the utility in REAPER without saving the old one over it. Files can be dropped onto the window.")))
                Spacer()
            }
            HStack(spacing: Space.m) {
                BridgeFileCard(side: left, role: directed ? L("Откуда", "From") : nil, target: false)
                if directed {
                    SwapDirectionButton { bridge.swapDirection() }
                }
                BridgeFileCard(side: left == .reaper ? .superRack : .reaper, role: directed ? L("Куда", "To") : nil, target: directed)
            }
            .animation(.easeOut(duration: 0.15), value: bridge.direction)
        }
    }
}

/// Round swap button between the two file cards, drawn like the cards themselves. Its own circle
/// instead of the system bezel keeps the arrows centred in it; hover tints it like the target card,
/// and the arrows turn half a turn as the cards change places.
struct SwapDirectionButton: View {
    let action: () -> Void
    @State private var hovered = false
    @State private var turns = 0.0

    var body: some View {
        Button {
            turns += 0.5
            action()
        } label: {
            Image(systemName: "arrow.left.arrow.right")
                .font(.system(size: 16, weight: .semibold))
                .foregroundColor(hovered ? .primary : .secondary)
                .rotationEffect(.degrees(turns * 360))
                .frame(width: 40, height: 40)
                .contentShape(Circle())
        }
        .buttonStyle(SwapCircleStyle(hovered: hovered))
        .onHover { hovered = $0 }
        .animation(.easeOut(duration: 0.15), value: hovered)
        .animation(.easeInOut(duration: 0.25), value: turns)
        .help(L("Поменять направление", "Swap direction"))
    }
}

private struct SwapCircleStyle: ButtonStyle {
    let hovered: Bool

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .background(Circle().fill(Color.card))
            .background(Circle().fill(Color.primary.opacity(configuration.isPressed ? 0.12 : 0)))
            .overlay(Circle().stroke(hovered ? Color.accentColor.opacity(0.7) : Color.cardLine, lineWidth: hovered ? 1.5 : 1))
    }
}

struct BridgeFileCard: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var bridge: BridgeModel
    let side: BridgeSide
    let role: String?
    /// The file a transfer writes into.
    let target: Bool

    var actions: BridgeActions { BridgeActions(app: app, bridge: bridge) }
    var url: URL? { side == .reaper ? bridge.projectURL : bridge.sessionURL }

    var body: some View {
        VStack(alignment: .leading, spacing: Space.s) {
            HStack(spacing: Space.s) {
                Text(side.title).font(Typo.section)
                if let role {
                    Text(role.uppercased())
                        .font(.system(size: Typo.captionSize, weight: .semibold))
                        .foregroundColor(target ? .accentColor : .secondary)
                }
            }
            Text(url?.lastPathComponent ?? (side == .reaper ? L("Проект не открыт", "No project open") : L("Сессия не открыта", "No session open")))
                .foregroundColor(url == nil ? .secondary : .primary)
                .lineLimit(1)
                .truncationMode(.middle)
                .help(url?.path ?? "")
            HStack(spacing: Space.s) {
                Button(L("Открыть…", "Open…")) { side == .reaper ? actions.chooseProject() : actions.chooseSession() }
                if url != nil {
                    Button(L("Закрыть", "Close")) { side == .reaper ? bridge.closeProject() : bridge.closeSession() }
                }
            }
            .padding(.top, Space.xxs)
        }
        .padding(Space.l)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color.card)
        .clipShape(RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(target ? Color.accentColor.opacity(0.7) : Color.cardLine, lineWidth: target ? 1.5 : 1))
    }
}

/// Column widths of the pair list, shared by its header and rows.
private enum PairColumns {
    static let check: CGFloat = 20
    static let side: CGFloat = 250
    static let arrow: CGFloat = 20
}

struct BridgePairsSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var bridge: BridgeModel

    var actions: BridgeActions { BridgeActions(app: app, bridge: bridge) }

    var empty: String {
        switch bridge.direction {
        case .toSuperRack: return bridge.hasProject ? L("В проекте нет дорожек с Waves VST3", "No tracks with Waves VST3 in the project") : L("Проект REAPER не открыт", "No REAPER project open")
        case .toReaper: return bridge.hasSession ? L("В сессии нет Rack с плагинами", "No racks with plugins in the session") : L("Сессия SuperRack не открыта", "No SuperRack session open")
        }
    }

    var body: some View {
        let rows = bridge.rows
        let dir = bridge.direction
        SettingsGroup(L("Перенос плагинов", "Plugin transfer"),
                      info: .info(L("Переносятся только плагины Waves и их настройки: фейдеры, роутинг и плагины не от Waves остаются как были. Пары находятся по имени без учёта регистра, пробелов и окончания W/WSG; щелчок по цели меняет пару. В новой сессии остальные дорожки занимают свободные Rack по порядку. Если состав плагинов тот же, меняются только настройки, иначе цепочка Waves собирается заново. В SuperRack пишется текущее состояние, снапшоты не меняются: вызов снапшота вернёт его старые настройки. В REAPER нужны VST3-версии Waves.", "Only Waves plugins and their settings move: faders, routing and non-Waves plugins stay as they were. Pairs are found by name, ignoring case, spaces and a trailing W/WSG; click the target to change a pair. In a new session the other tracks take the free racks in order. With the same plugins only the settings change; otherwise the Waves chain is rebuilt. SuperRack gets its current state; snapshots stay unchanged, so recalling a snapshot brings back its old settings. REAPER needs the VST3 versions of Waves."))) {
            CardRow(first: true) {
                HStack(spacing: Space.m) {
                    Toggle("", isOn: Binding(get: { !rows.isEmpty && rows.allSatisfy(\.included) }, set: { bridge.setAll($0) }))
                        .labelsHidden()
                        .toggleStyle(.checkbox)
                        .disabled(rows.isEmpty)
                        .frame(width: PairColumns.check)
                    Text(dir.from.item).frame(width: PairColumns.side, alignment: .leading)
                    Spacer().frame(width: PairColumns.arrow)
                    Text(dir.to.item).frame(width: PairColumns.side, alignment: .leading)
                    Text(L("Что будет", "What happens")).frame(maxWidth: .infinity, alignment: .leading)
                }
                .font(Typo.label)
                .foregroundColor(.secondary)
            }
            if rows.isEmpty {
                CardRow { Text(empty).foregroundColor(.secondary) }
            }
            ForEach(rows) { row in
                CardRow { BridgeRowView(row: row) }
            }
            CardRow {
                HStack(spacing: Space.s) {
                    Button(L("Сопоставить заново", "Pair again")) { bridge.remap() }.disabled(rows.isEmpty)
                    Button(L("Остальные по порядку", "Pair the rest in order")) { bridge.pairInOrder() }.disabled(!bridge.canPairInOrder)
                    Button(L("Перечитать", "Reread")) { actions.reload() }
                        .disabled(!bridge.hasProject && !bridge.hasSession)
                    Spacer()
                    Button(L("Перенести \(bridge.transferCount) → \(dir.to.title)", "Transfer \(bridge.transferCount) → \(dir.to.title)")) { actions.transfer() }
                        .buttonStyle(.borderedProminent)
                        .disabled(!bridge.canTransfer)
                }
            }
        }
    }
}

struct BridgeRowView: View {
    @EnvironmentObject var bridge: BridgeModel
    let row: BridgeRow
    @State private var picking = false

    var body: some View {
        HStack(spacing: Space.m) {
            Toggle("", isOn: Binding(get: { row.included }, set: { _ in bridge.toggle(row.id) }))
                .labelsHidden()
                .toggleStyle(.checkbox)
                .frame(width: PairColumns.check)
            VStack(alignment: .leading, spacing: Space.xxs) {
                Text(row.source).lineLimit(1)
                Text(row.plugins).font(Typo.caption).foregroundColor(.secondary).lineLimit(1).help(row.plugins)
            }
            .frame(width: PairColumns.side, alignment: .leading)
            Image(systemName: "arrow.right")
                .foregroundColor(.secondary)
                .frame(width: PairColumns.arrow)
            VStack(alignment: .leading, spacing: Space.xxs) {
                Button { picking = true } label: {
                    HStack(spacing: Space.xs) {
                        Text(row.target).lineLimit(1)
                        Image(systemName: "chevron.right").font(.system(size: 9, weight: .semibold))
                    }
                }
                .popover(isPresented: $picking, arrowEdge: .trailing) {
                    BridgeTargetPicker(row: row) { picking = false }
                        .environmentObject(bridge)
                }
                if !row.targetPlugins.isEmpty {
                    Text(row.targetPlugins).font(Typo.caption).foregroundColor(.secondary).lineLimit(1).help(row.targetPlugins)
                }
            }
            .frame(width: PairColumns.side, alignment: .leading)
            VStack(alignment: .leading, spacing: Space.xxs) {
                BridgeStatusChip(text: row.status, tone: row.warning && !row.active ? .problem : row.rebuild ? .change : .same)
                if !row.note.isEmpty {
                    Text(row.note)
                        .font(Typo.caption)
                        .foregroundColor(row.warning ? Color(nsColor: .amber) : .secondary)
                        .lineLimit(2)
                        .help(row.note)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .opacity(row.included ? 1 : 0.5)
        .background(RoundedRectangle(cornerRadius: 6).fill(Color.accentColor.opacity(picking ? 0.14 : 0)).padding(-Space.xs))
    }
}

/// The racks (or tracks) a row can go to, as tiles eight to a row, to the right of its target.
/// A click pairs and closes; a tile taken by another row swaps with it.
struct BridgeTargetPicker: View {
    @EnvironmentObject var bridge: BridgeModel
    let row: BridgeRow
    let close: () -> Void

    static let tile = CGSize(width: 78, height: 44), gap: CGFloat = 5, perRow = 8, maxHeight: CGFloat = 480

    var body: some View {
        let targets = bridge.targets(for: row.id)
        let lines = CGFloat((targets.count + Self.perRow - 1) / Self.perRow)
        let width = Self.tile.width * CGFloat(Self.perRow) + Self.gap * CGFloat(Self.perRow - 1)
        let height = max(0, lines * (Self.tile.height + Self.gap) - Self.gap)
        VStack(alignment: .leading, spacing: Space.m) {
            HStack {
                Text(row.source + " → " + bridge.direction.to.item).font(Typo.section).lineLimit(1)
                Spacer(minLength: Space.m)
                Button(bridge.direction == .toSuperRack ? L("Без пары", "No pair") : L("Новая дорожка", "New track")) { pick("") }
                    .disabled(!targets.contains(where: \.selected))
            }
            ScrollView(height > Self.maxHeight ? .vertical : []) {
                LazyVGrid(columns: Array(repeating: GridItem(.fixed(Self.tile.width), spacing: Self.gap), count: Self.perRow),
                          alignment: .leading, spacing: Self.gap) {
                    ForEach(targets) { t in tile(t) }
                }
            }
            .frame(height: min(height, Self.maxHeight))
        }
        .frame(width: width)
        .padding(Space.l)
    }

    func pick(_ id: String) {
        bridge.setTarget(row.id, id)
        close()
    }

    func tile(_ t: BridgeTarget) -> some View {
        let accent = Color.accentColor
        let fill = t.selected ? accent : t.owner != nil ? accent.opacity(0.16) : t.filled ? Color.primary.opacity(0.24) : Color.primary.opacity(0.06)
        return Button { pick(t.id) } label: {
            VStack(alignment: .leading, spacing: Space.xxs) {
                HStack(spacing: 0) {
                    Text(t.number).font(.system(size: Typo.labelSize, weight: .semibold)).monospacedDigit()
                    Spacer(minLength: 0)
                    if t.stereo { Text("st").font(Typo.caption) }
                }
                Text(t.owner.map { "← " + $0 } ?? t.title).font(Typo.caption)
            }
            .lineLimit(1)
            .padding(.horizontal, 6)
            .frame(width: Self.tile.width, height: Self.tile.height, alignment: .leading)
            .foregroundColor(t.selected ? .white : t.owner != nil || t.filled ? .primary : .secondary)
            .background(RoundedRectangle(cornerRadius: 6).fill(fill))
            .overlay(RoundedRectangle(cornerRadius: 6).stroke(t.owner != nil ? accent.opacity(0.6) : Color.clear))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help([t.title, t.detail, t.owner.map { "← " + $0 }].compactMap { $0 }.joined(separator: "\n"))
    }
}

struct BridgeStatusChip: View {
    enum Tone {
        case same, change, problem
    }

    let text: String
    let tone: Tone

    var color: Color {
        switch tone {
        case .same: return .secondary
        case .change: return .accentColor
        case .problem: return Color(nsColor: .amber)
        }
    }

    var body: some View {
        Text(text)
            .font(.system(size: Typo.captionSize, weight: .medium))
            .foregroundColor(color)
            .padding(.horizontal, Space.s)
            .padding(.vertical, Space.xxs)
            .background(Capsule().fill(color.opacity(0.14)))
    }
}

struct BridgePresetsSection: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var bridge: BridgeModel
    @State var selection = Set<String>()

    var actions: BridgeActions { BridgeActions(app: app, bridge: bridge) }

    func title(_ g: BridgePresetGroup) -> String {
        switch g {
        case .folder: return L("Папка пресетов Rack", "Rack preset folder")
        case .session: return L("Пресеты Rack в сессии", "Rack presets in the session")
        case .rack: return L("Rack сессии", "Session racks")
        }
    }

    var body: some View {
        let presets = bridge.presets
        let chosen = presets.filter { selection.contains($0.id) }.map(\.id)
        SettingsGroup("SuperRack → REAPER",
                      info: .info(L("Пресеты Rack из папки Waves (Super-Rack Chainer User Presets) и из сессии, Rack сессии. FX Chain сохраняются в FXChains/SuperRack REAPER.", "Rack presets from the Waves folder (Super-Rack Chainer User Presets) and from the session, and the session's racks. FX Chains go to REAPER's FXChains/SuperRack."))) {
            CardRow(first: true) {
                HStack(spacing: Space.s) {
                    Button(L("В FX Chain REAPER", "To REAPER FX Chain")) { actions.exportFXChains(chosen) }
                        .disabled(chosen.isEmpty)
                    Menu(L("На дорожку проекта", "Onto a project track")) {
                        if let id = chosen.first {
                            Button(L("Новая дорожка", "New track")) { actions.presetToTrack(id, trackId: nil) }
                            ForEach(bridge.trackChoices) { t in
                                Button(t.title + "   " + t.detail) { actions.presetToTrack(id, trackId: t.id) }
                            }
                        }
                    }
                    .fixedSize()
                    .disabled(chosen.count != 1 || !bridge.hasProject)
                    Spacer()
                    Button(L("Папка FX Chain", "FX Chain folder")) { Panels.reveal(BridgeModel.fxChainFolder) }
                }
            }
            if presets.isEmpty {
                CardRow { Text(L("Пресетов нет", "No presets")).foregroundColor(.secondary) }
            }
            ForEach([BridgePresetGroup.folder, .session, .rack], id: \.self) { g in
                let items = presets.filter { $0.group == g }
                if !items.isEmpty {
                    CardRow {
                        Text(title(g)).font(Typo.label).foregroundColor(.secondary)
                    }
                    ForEach(items) { p in
                        CardRow {
                            HStack(spacing: Space.m) {
                                Toggle("", isOn: Binding(get: { selection.contains(p.id) },
                                                         set: { on in if on { selection.insert(p.id) } else { selection.remove(p.id) } }))
                                    .labelsHidden()
                                    .toggleStyle(.checkbox)
                                Text(p.name.isEmpty ? L("Без имени", "Untitled") : p.name).frame(width: 240, alignment: .leading).lineLimit(1)
                                Text(p.plugins).foregroundColor(.secondary).lineLimit(1).help(p.plugins)
                            }
                        }
                    }
                }
            }
        }
        // Ids are positions in the lists, so a reread starts the choice afresh.
        .onChange(of: presets.map(\.id)) { _ in selection = [] }
        SettingsGroup("REAPER → SuperRack",
                      info: .info(L("Пресет Rack из дорожки или FX Chain сохраняется файлом в папку пресетов или внутрь открытой сессии.", "A rack preset made from a track or FX Chain is saved as a file in the preset folder or inside the open session."))) {
            CardRow(first: true) {
                HStack(spacing: Space.s) {
                    Menu(L("Пресет из дорожки", "Preset from a track")) {
                        ForEach(bridge.trackChoices.filter { $0.detail != L("без Waves", "no Waves") }) { t in
                            Button(t.title + "   " + t.detail) { actions.presetFrom(.track(t.id)) }
                        }
                    }
                    .fixedSize()
                    .disabled(!bridge.hasProject)
                    Button(L("Пресет из FX Chain…", "Preset from FX Chain…")) { actions.chooseFXChain() }
                    Spacer()
                    Button(L("Папка пресетов", "Preset folder")) { Panels.reveal(BridgeModel.presetFolder) }
                }
            }
        }
    }
}

/// Open and save panels and simple alerts.
enum Panels {
    static func open(_ title: String, exts: [String], dir: URL?) -> URL? {
        let p = NSOpenPanel()
        p.message = title
        p.allowedContentTypes = exts.compactMap { UTType(filenameExtension: $0) }
        p.allowsOtherFileTypes = true
        p.canChooseDirectories = false
        p.allowsMultipleSelection = false
        if let d = dir { p.directoryURL = d }
        return p.runModal() == .OK ? p.url : nil
    }

    static func save(_ title: String, name: String, ext: String, dir: URL?) -> URL? {
        let p = NSSavePanel()
        p.message = title
        p.nameFieldStringValue = name
        p.allowedContentTypes = [UTType(filenameExtension: ext)].compactMap { $0 }
        p.canCreateDirectories = true
        if let d = dir { p.directoryURL = d }
        guard p.runModal() == .OK, var u = p.url else { return nil }
        if u.pathExtension.lowercased() != ext.lowercased() { u.appendPathExtension(ext) }
        return u
    }

    static func confirm(_ title: String, _ text: String, ok: String) -> Bool {
        let a = NSAlert()
        a.messageText = title
        a.informativeText = String(text.prefix(4000))
        a.addButton(withTitle: ok)
        a.addButton(withTitle: L("Отмена", "Cancel"))
        return a.runModal() == .alertFirstButtonReturn
    }

    /// A name field with a button per choice; the name and the button pressed (0, 1, …).
    static func askName(_ title: String, _ text: String, value: String, buttons: [String]) -> (String, Int)? {
        let a = NSAlert()
        a.messageText = title
        a.informativeText = text
        for b in buttons { a.addButton(withTitle: b) }
        let f = NSTextField(frame: NSRect(x: 0, y: 0, width: 320, height: 24))
        f.stringValue = value
        a.accessoryView = f
        a.window.initialFirstResponder = f
        let choice = a.runModal().rawValue - NSApplication.ModalResponse.alertFirstButtonReturn.rawValue
        let name = f.stringValue.trimmingCharacters(in: .whitespaces)
        return name.isEmpty ? nil : (name, choice)
    }

    static func reveal(_ folder: URL) {
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        NSWorkspace.shared.open(folder)
    }
}
