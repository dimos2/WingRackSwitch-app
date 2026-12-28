import AppKit
import SwiftUI
import WingCore

/// The one type scale used everywhere; the sizes are shared with the AppKit patch grid.
enum Typo {
    static let bodySize: CGFloat = 13
    static let labelSize: CGFloat = 12
    static let captionSize: CGFloat = 11

    static let title = Font.system(size: 20, weight: .semibold)
    static let section = Font.system(size: 15, weight: .semibold)
    static let body = Font.system(size: bodySize)
    static let label = Font.system(size: labelSize, weight: .medium)
    /// Status line: quiet, so regular weight.
    static let status = Font.system(size: labelSize)
    static let mono = Font.system(size: labelSize, design: .monospaced)
    static let caption = Font.system(size: captionSize)
}

/// The one spacing scale used everywhere; gaps and paddings come only from here.
enum Space {
    static let xxs: CGFloat = 2
    static let xs: CGFloat = 4
    static let s: CGFloat = 8
    static let m: CGFloat = 12
    static let l: CGFloat = 16
    static let xl: CGFloat = 24
    static let xxl: CGFloat = 32
    static let xxxl: CGFloat = 48
}

extension NSColor {
    // System green/red are too light for text on white (below 4.5:1); darker shades in light mode.
    static let successText = NSColor(name: nil) { a in
        a.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? .systemGreen : NSColor(srgbRed: 0.1, green: 0.5, blue: 0.2, alpha: 1)
    }
    static let errorText = NSColor(name: nil) { a in
        a.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? .systemRed : NSColor(srgbRed: 0.78, green: 0.12, blue: 0.1, alpha: 1)
    }
}

extension Tone {
    var color: Color {
        switch self {
        case .info: return .secondary
        case .success: return Color(nsColor: .successText)
        case .warning: return Color(nsColor: .amber)
        case .error: return Color(nsColor: .errorText)
        }
    }

    var symbol: String {
        switch self {
        case .info: return "info.circle"
        case .success: return "checkmark.circle"
        case .warning: return "exclamationmark.triangle"
        case .error: return "xmark.octagon"
        }
    }
}

extension AppController {
    /// Two-way binding to a setting; every change is saved.
    func binding<T>(_ kp: WritableKeyPath<AppConfig, T>) -> Binding<T> {
        Binding(get: { self.config[keyPath: kp] }, set: { v in self.update { $0[keyPath: kp] = v } })
    }
}

enum MainTab: Hashable {
    case patch, console, sync, bridge, soundcheck, connection, monitor
}

struct MainView: View {
    @EnvironmentObject var app: AppController
    @State var tab = MainTab.patch

    var body: some View {
        VStack(spacing: 0) {
            TopBar(tab: $tab)
                .padding(.horizontal, Space.xl)
                .padding(.top, Space.l)
                .padding(.bottom, Space.s)
            if app.learning != .none { LearnBanner() }
            TabView(selection: $tab) {
                PatchTab().tabItem { Text(L("Патч", "Patch")) }.tag(MainTab.patch)
                ConsoleTab().tabItem { Text(L("Пульт", "Console")) }.tag(MainTab.console)
                SyncTab().tabItem { Text(L("Синхронизация", "Sync")) }.tag(MainTab.sync)
                BridgeTab().tabItem { Text("REAPER ⇄ SuperRack") }.tag(MainTab.bridge)
                SoundcheckTab().tabItem { Text(L("Soundcheck", "Soundcheck")) }.tag(MainTab.soundcheck)
                ConnectionTab().tabItem { Text(L("Подключение", "Connection")) }.tag(MainTab.connection)
                MonitorTab().tabItem { Text(L("Монитор", "Monitor")) }.tag(MainTab.monitor)
            }
            .padding(.horizontal, Space.m)
            // First run: nothing works until WING's address is set.
            .onAppear { if app.config.wingIp.trimmingCharacters(in: .whitespaces).isEmpty { tab = .connection } }
            // The tab box's own bottom edge separates the status line; a divider here doubled it.
            Spacer().frame(height: Space.s)
            StatusLine()
        }
        .font(Typo.body)
        .textFieldStyle(.roundedBorder)
        .background(Color(nsColor: .windowBackgroundColor))
    }
}

/// Waves I/O and SoundGrid server errors, as SuperRack reports them while connected.
struct SuperRackBadges: View {
    @EnvironmentObject var app: AppController

    var body: some View {
        if app.superRackOnline {
            if app.superRackSystem.ioBoxOk == false {
                Label(L("Ошибка I/O", "I/O error"), systemImage: "exclamationmark.triangle.fill")
                    .foregroundColor(Color(nsColor: .errorText))
                    .help(L("Waves I/O не назначен в SuperRack или отключён", "Waves I/O is not assigned in SuperRack or is offline"))
            }
            if app.superRackSystem.serverOk == false {
                Label(L("Ошибка сервера", "Server error"), systemImage: "exclamationmark.triangle.fill")
                    .foregroundColor(Color(nsColor: .errorText))
                    .help(L("Сервер SoundGrid не назначен в SuperRack или отключён", "The SoundGrid server is not assigned in SuperRack or is offline"))
            }
        }
    }
}

/// The result of the last action, always visible. A toast lights the line up for a few seconds
/// and carries L("Вернуть", "Undo") for a reversible action. It lives here rather than floating over the
/// window because the AppKit patch grid would swallow clicks on anything drawn above it.
struct StatusLine: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var sync: ShowSync

    var body: some View {
        HStack(spacing: Space.s) {
            if !app.notice.text.isEmpty {
                Image(systemName: app.notice.tone.symbol).foregroundColor(app.notice.tone.color)
                Text(app.notice.line)
                    .foregroundColor(app.toast == nil ? app.notice.tone.color : .primary)
                    .lineLimit(1)
                    .truncationMode(.tail)
                    .help(app.notice.text)
            }
            Spacer()
            if app.toast == nil && app.needsAssign {
                Label(L("Нужен Assign", "Assign needed"), systemImage: "circle.fill")
                    .labelStyle(.titleAndIcon)
                    .imageScale(.small)
                    .foregroundColor(Color(nsColor: .amber))
                    .lineLimit(1)
                    .fixedSize()
                    .help(L("В SuperRack: Setup → Pro Link Console Remote → шестерёнка → снимите привязку «\(app.config.proLinkName)», выберите её снова → Assign", "In SuperRack: Setup → Pro Link Console Remote → gear → unassign “\(app.config.proLinkName)”, select it again → Assign"))
            }
            if app.toast == nil, let show = sync.sessionWaiting {
                Label(L("Ожидает загрузки: \(show)", "Waiting to load: \(show)"), systemImage: "circle.fill")
                    .labelStyle(.titleAndIcon)
                    .imageScale(.small)
                    .foregroundColor(Color(nsColor: .amber))
                    .lineLimit(1)
                    .fixedSize()
            }
            if app.toast == nil && app.superRackOnline && app.superRackSystem.sessionDirty == true {
                Label(L("Сессия не сохранена", "Session not saved"), systemImage: "circle.fill")
                    .labelStyle(.titleAndIcon)
                    .imageScale(.small)
                    .foregroundColor(Color(nsColor: .amber))
                    .lineLimit(1)
                    .fixedSize()
            }
            if app.toast == nil && !sync.sceneSummary.isEmpty {
                Text(sync.sceneSummary)
                    .foregroundColor(.secondary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .help(sync.sceneSummary)
            }
            if let t = app.toast {
                if let undo = t.undo {
                    Button(L("Вернуть", "Undo")) {
                        undo()
                        app.toast = nil
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                }
                Button { app.toast = nil } label: { Image(systemName: "xmark") }
                    .buttonStyle(.borderless)
                    .help(L("Скрыть", "Hide"))
            }
        }
        .font(Typo.status)
        .padding(.horizontal, Space.xl)
        .frame(height: 34)
        .background(app.toast.map { $0.tone == .info ? Color.accentColor : $0.tone.color }?.opacity(0.14) ?? Color.clear)
        .animation(.easeOut(duration: 0.15), value: app.toast?.id)
    }
}

struct TopBar: View {
    @EnvironmentObject var app: AppController
    @Binding var tab: MainTab

    var body: some View {
        HStack(spacing: Space.s) {
            Text("WING → SuperRack").font(Typo.title)
            Spacer(minLength: 24)
            // Both statuses lead to the Connection tab, where they are set up.
            Button { tab = .connection } label: {
                HStack(spacing: Space.s) {
                    Circle().fill(app.wingState.color).frame(width: 8, height: 8)
                    Text("WING: \(app.wingTitle)").foregroundColor(.secondary).lineLimit(1)
                }
            }
            .buttonStyle(.plain)
            .onHover { $0 ? NSCursor.pointingHand.push() : NSCursor.pop() }
            Button { tab = .connection } label: {
                HStack(spacing: Space.s) {
                    Circle().fill(app.proLinkState.color).frame(width: 8, height: 8)
                    Text("SuperRack: \(app.superRackTitle)").foregroundColor(.secondary).lineLimit(1)
                }
            }
            .buttonStyle(.plain)
            .onHover { $0 ? NSCursor.pointingHand.push() : NSCursor.pop() }
            .padding(.leading, Space.l)
            SuperRackBadges()
        }
    }
}

/// Learning in progress, seen from every tab; Esc cancels it.
struct LearnBanner: View {
    @EnvironmentObject var app: AppController

    var body: some View {
        HStack(spacing: Space.m) {
            Text(L("Обучение: \(app.learning.title)", "Learning: \(app.learning.title)")).lineLimit(1)
            Spacer()
            Button(L("Отмена", "Cancel")) { app.cancelLearning() }
                .keyboardShortcut(.cancelAction)
                .controlSize(.small)
        }
        .font(Typo.label)
        .padding(.horizontal, Space.xl)
        .frame(height: 34)
        .background(Color.accentColor.opacity(0.14))
    }
}

extension LinkState {
    var color: Color {
        switch self {
        case .off: return Color(nsColor: .tertiaryLabelColor)
        case .waiting: return Color(nsColor: .systemOrange)
        case .online: return Color(nsColor: .systemGreen)
        case .error: return Color(nsColor: .systemRed)
        }
    }
}


// ---------------------------------------------------------------- building blocks

/// A switch with its track on the left and the text after it, so switches with labels of any
/// length line up in one column, as on Windows.
struct LeadingSwitchStyle: ToggleStyle {
    @Environment(\.isEnabled) var isEnabled

    func makeBody(configuration: Configuration) -> some View {
        HStack(spacing: Space.s) {
            ZStack(alignment: configuration.isOn ? .trailing : .leading) {
                Capsule()
                    .fill(configuration.isOn ? Color.accentColor : Color(nsColor: .tertiaryLabelColor))
                    .frame(width: 32, height: 18)
                Circle()
                    .fill(Color.white)
                    .shadow(color: .black.opacity(0.2), radius: 1, y: 0.5)
                    .frame(width: 14, height: 14)
                    .padding(2)
            }
            .animation(.easeOut(duration: 0.12), value: configuration.isOn)
            configuration.label
        }
        .contentShape(Rectangle())
        .onTapGesture { configuration.isOn.toggle() }
        .opacity(isEnabled ? 1 : 0.4)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(.isButton)
        .accessibilityValue(configuration.isOn ? L("включено", "on") : L("выключено", "off"))
    }
}

extension ToggleStyle where Self == LeadingSwitchStyle {
    static var leadingSwitch: LeadingSwitchStyle { LeadingSwitchStyle() }
}

struct SectionTitle: View {
    let text: String
    var first = false
    var info: InfoButton?

    init(_ text: String, first: Bool = false, info: InfoButton? = nil) {
        self.text = text
        self.first = first
        self.info = info
    }

    var body: some View {
        HStack(spacing: Space.s) {
            Text(text).font(Typo.section)
            if let info = info { info }
        }
        .padding(.top, first ? 0 : Space.xxl)
        .padding(.bottom, Space.s)
    }
}

/// A small circle next to a setting: "i" explains what it is, "?" how to set it up. The text
/// opens in a popover on click, so the window itself carries no explanations.
struct InfoButton: View {
    enum Kind {
        case info, help
    }

    let text: String
    let kind: Kind
    @State var shown = false

    static func info(_ text: String) -> InfoButton { InfoButton(text: text, kind: .info) }
    static func help(_ text: String) -> InfoButton { InfoButton(text: text, kind: .help) }

    var body: some View {
        Button { shown.toggle() } label: {
            Image(systemName: kind == .info ? "info.circle" : "questionmark.circle")
        }
        .buttonStyle(.borderless)
        .foregroundColor(.secondary)
        .accessibilityLabel(kind == .info ? L("Пояснение", "Explanation") : L("Подсказка", "Hint"))
        .popover(isPresented: $shown, arrowEdge: .bottom) {
            Text(text)
                .font(Typo.body)
                .fixedSize(horizontal: false, vertical: true)
                .frame(width: 320, alignment: .leading)
                .padding(Space.l)
        }
    }
}

extension Color {
    /// Settings card fill: a shade lighter than the tab behind it in both appearances, like System Settings groups.
    static let card = adaptive(dark: NSColor(white: 1, alpha: 0.05), light: NSColor(white: 1, alpha: 0.7))
    /// Card frame and the lines between its rows.
    static let cardLine = adaptive(dark: NSColor(white: 1, alpha: 0.08), light: NSColor(white: 0, alpha: 0.08))

    static func adaptive(dark: NSColor, light: NSColor) -> Color {
        Color(nsColor: NSColor(name: nil) { $0.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light })
    }
}

/// A titled group of settings in one rounded card, so sections do not run into each other.
struct SettingsGroup<Content: View>: View {
    let title: String
    var first = false
    var info: InfoButton?
    @ViewBuilder let content: Content

    init(_ title: String, first: Bool = false, info: InfoButton? = nil, @ViewBuilder content: () -> Content) {
        self.title = title
        self.first = first
        self.info = info
        self.content = content()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            SectionTitle(title, first: first, info: info)
            VStack(alignment: .leading, spacing: 0) { content }
                .background(Color.card)
                .clipShape(RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color.cardLine))
        }
    }
}

/// One row of a `SettingsGroup`; every row but the first has a line above it.
struct CardRow<Content: View>: View {
    var first = false
    @ViewBuilder let content: Content

    init(first: Bool = false, @ViewBuilder content: () -> Content) {
        self.first = first
        self.content = content()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if !first { Rectangle().fill(Color.cardLine).frame(height: 1).padding(.leading, Space.l) }
            content
                .padding(.horizontal, Space.l)
                .padding(.vertical, Space.s)
                .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
        }
    }
}

/// A setting's name on the left, its controls on the right.
struct SettingRow<Content: View>: View {
    let label: String
    var info: InfoButton?
    var first = false
    @ViewBuilder let content: Content

    init(_ label: String, info: InfoButton? = nil, first: Bool = false, @ViewBuilder content: () -> Content) {
        self.label = label
        self.info = info
        self.first = first
        self.content = content()
    }

    var body: some View {
        CardRow(first: first) {
            HStack(spacing: Space.m) {
                HStack(spacing: Space.s) {
                    Text(label)
                    if let info { info }
                }
                Spacer(minLength: 12)
                // Buttons keep their full titles; a long name gives way first.
                HStack(spacing: Space.s) { content }.fixedSize()
            }
        }
    }
}

/// A setting that is on or off: its name on the left, the switch on the right.
struct SwitchRow: View {
    let label: String
    var info: InfoButton?
    var first = false
    let isOn: Binding<Bool>

    init(_ label: String, info: InfoButton? = nil, first: Bool = false, isOn: Binding<Bool>) {
        self.label = label
        self.info = info
        self.first = first
        self.isOn = isOn
    }

    var body: some View {
        SettingRow(label, info: info, first: first) {
            Toggle(label, isOn: isOn).labelsHidden().toggleStyle(.switch)
        }
    }
}

/// A console control learned from WING: whether it is set, with Learn, Reset and `extra` buttons.
/// The OSC address itself stays out of sight (the Monitor shows it).
struct ControlRow<Extra: View>: View {
    @EnvironmentObject var app: AppController
    let title: String
    let target: LearnTarget
    let binding: WritableKeyPath<AppConfig, ControlBinding>
    var info: InfoButton?
    var first = false
    /// A value shown in the middle of the row, so the buttons stay where they are in every row.
    var status: String?
    let extra: Extra

    init(_ title: String, _ target: LearnTarget, _ binding: WritableKeyPath<AppConfig, ControlBinding>,
         info: InfoButton? = nil, first: Bool = false, status: String? = nil, @ViewBuilder extra: () -> Extra) {
        self.title = title
        self.target = target
        self.binding = binding
        self.info = info
        self.first = first
        self.status = status
        self.extra = extra()
    }

    var body: some View {
        let assigned = !app.config[keyPath: binding].address.isEmpty
        CardRow(first: first) {
            ZStack {
            HStack(spacing: Space.m) {
                HStack(spacing: Space.s) {
                    // Filled or hollow: the shape tells the state, the colour only adds to it.
                    Image(systemName: assigned ? "circle.fill" : "circle")
                        .font(.system(size: 9))
                        .foregroundColor(assigned ? Color(nsColor: .successText) : .secondary)
                        .help(assigned ? L("Назначено", "Assigned") : L("Не назначено", "Not assigned"))
                    Text(title)
                    if let info { info }
                }
                Spacer(minLength: 12)
                HStack(spacing: Space.s) {
                    LearnButton(target)
                    if assigned {
                        IconButton("xmark", L("Сбросить", "Reset"), color: Color(nsColor: .errorText)) { app.update { $0[keyPath: binding] = ControlBinding() } }
                    }
                    extra
                }.fixedSize()
            }
            if let status {
                Text(status).foregroundColor(.secondary).monospacedDigit().allowsHitTesting(false)
            }
            }
        }
    }
}

/// Mutually exclusive options; the chosen one is bold with a green bar under it, like a tab.
struct ChoiceSegments: View {
    let options: [(tag: String, title: String)]
    let selection: String
    let pick: (String) -> Void

    var body: some View {
        HStack(spacing: Space.s) {
            ForEach(options, id: \.tag) { o in
                let on = o.tag == selection
                Button { pick(o.tag) } label: {
                    VStack(spacing: 4) {
                        Text(o.title)
                            .fontWeight(on ? .semibold : .regular)
                            .foregroundColor(on ? .primary : .secondary)
                        Rectangle()
                            .fill(on ? Color(nsColor: .successText) : Color.clear)
                            .frame(height: 3)
                    }
                    .padding(.horizontal, 6)
                    .frame(minWidth: 56)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
        .fixedSize()
    }
}

/// A small button that shows a symbol; its name is in the tooltip.
struct IconButton: View {
    let help: String
    let action: () -> Void
    let icon: AnyView

    init(_ symbol: String, _ help: String, color: Color? = nil, action: @escaping () -> Void) {
        self.help = help
        self.action = action
        icon = AnyView(Image(systemName: symbol).foregroundColor(color))
    }

    /// A button with a drawn icon, for what SF Symbols does not have (a floppy disk).
    init<Icon: View>(_ help: String, action: @escaping () -> Void, @ViewBuilder icon: () -> Icon) {
        self.help = help
        self.action = action
        self.icon = AnyView(icon())
    }

    var body: some View {
        Button(action: action) { icon.frame(width: 16) }.help(help)
    }
}

/// A floppy disk outline: SF Symbols has none, and it is what reads as "save" (Windows shows the same).
struct FloppyShape: Shape {
    func path(in r: CGRect) -> Path {
        let s = min(r.width, r.height), x = r.midX - s / 2, y = r.midY - s / 2
        func p(_ px: CGFloat, _ py: CGFloat) -> CGPoint { CGPoint(x: x + px * s, y: y + py * s) }
        var path = Path()
        path.move(to: p(0.12, 0.08))
        path.addLine(to: p(0.74, 0.08))
        path.addLine(to: p(0.88, 0.26))
        path.addLine(to: p(0.88, 0.92))
        path.addLine(to: p(0.12, 0.92))
        path.closeSubpath()
        path.addRect(CGRect(origin: p(0.30, 0.08), size: CGSize(width: 0.36 * s, height: 0.26 * s)))
        path.addRect(CGRect(origin: p(0.24, 0.58), size: CGSize(width: 0.52 * s, height: 0.34 * s)))
        return path
    }
}

/// "Save": a floppy disk; with a small camera for a snapshot, so it is told from saving the session.
struct SaveIcon: View {
    var camera = false

    var body: some View {
        FloppyShape()
            .stroke(Color.primary, style: StrokeStyle(lineWidth: 1.2, lineJoin: .round))
            .frame(width: 14, height: 14)
            .overlay(alignment: .bottomTrailing) {
                if camera {
                    Image(systemName: "camera.fill")
                        .font(.system(size: 7))
                        .padding(1)
                        .background(Circle().fill(Color(nsColor: .windowBackgroundColor)))
                        .offset(x: 5, y: 3)
                }
            }
    }
}

struct LearnButton: View {
    @EnvironmentObject var app: AppController
    let target: LearnTarget

    init(_ target: LearnTarget) { self.target = target }

    var body: some View {
        if app.learning == target {
            Button(L("Жду пульт… (отмена)", "Waiting for the console… (cancel)")) { app.toggleLearning(target) }
                .buttonStyle(.borderedProminent)
        } else {
            Button(L("Обучить", "Learn")) { app.toggleLearning(target) }
        }
    }
}

struct TabPage<Content: View>: View {
    var maxWidth: CGFloat = 820
    @ViewBuilder let content: Content

    init(maxWidth: CGFloat = 820, @ViewBuilder content: () -> Content) {
        self.maxWidth = maxWidth
        self.content = content()
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 0) { content }
                .frame(maxWidth: maxWidth, alignment: .leading)
                .padding(.horizontal, Space.xl)
                .padding(.top, Space.xl)
                .padding(.bottom, Space.xl)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
    }
}
