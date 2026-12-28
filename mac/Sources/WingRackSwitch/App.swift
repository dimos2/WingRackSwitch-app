import AppKit
import SwiftUI
import WingCore

@main
struct WingRackSwitchApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) var delegate

    var body: some Scene {
        Window("WING → SuperRack", id: "main") {
            MainView()
                .environmentObject(delegate.controller)
                .environmentObject(delegate.controller.monitor)
                .environmentObject(delegate.controller.showSync)
                .environmentObject(delegate.controller.reaperLink)
                .environmentObject(delegate.controller.soundcheck)
                .environmentObject(delegate.controller.tempo)
                .environmentObject(delegate.patchFeed)
                .environmentObject(delegate.bridge)
                .environmentObject(delegate.soundcheck)
                .frame(minWidth: 840, minHeight: 540)
        }
        .defaultSize(width: 1120, height: 740)
        .commands {
            CommandGroup(replacing: .newItem) {}
        }

        MenuBarExtra {
            MenuContent()
                .environmentObject(delegate.controller)
                .environmentObject(delegate.controller.soundcheck)
        } label: {
            Image(nsImage: Self.menuBarIcon)
        }
    }

    /// The SR monogram from Resources/MenuBarIcon.png; a template image, so it follows the menu bar colour.
    static let menuBarIcon: NSImage = {
        guard let image = Bundle.main.image(forResource: "MenuBarIcon") else {
            return NSImage(systemSymbolName: "slider.horizontal.3", accessibilityDescription: nil)!
        }
        image.size = NSSize(width: 18, height: 18)
        image.isTemplate = true
        return image
    }()
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    let controller = AppController()
    let bridge = BridgeModel()
    let soundcheck = SoundcheckModel()
    lazy var patchFeed = PatchFeed(app: controller)
    /// Keeps App Nap off. Napped in the background, the 500 ms keep-alive went out late and
    /// SuperRack closed the link every few seconds (Remote blinking, 12.11.2026), and WING
    /// encoder turns were handled in bursts.
    var activity: NSObjectProtocol?

    func applicationDidFinishLaunching(_ notification: Notification) {
        activity = ProcessInfo.processInfo.beginActivity(
            options: [.userInitiatedAllowingIdleSystemSleep, .latencyCritical],
            reason: "WING ⇄ SuperRack link runs in real time")
        controller.start()
        NotificationCenter.default.addObserver(self, selector: #selector(windowWillClose(_:)),
                                               name: NSWindow.willCloseNotification, object: nil)
        if !controller.config.showWindowAtLaunch {
            // SwiftUI opens the window on launch; close it and live in the menu bar only.
            DispatchQueue.main.async {
                for w in NSApp.windows where w.canBecomeMain { w.close() }
                NSApp.setActivationPolicy(.accessory)
            }
        }
    }

    // The app keeps running in the menu bar when the window is closed.
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    func applicationWillTerminate(_ notification: Notification) {
        controller.shutdown()
    }

    @objc func windowWillClose(_ n: Notification) {
        guard let w = n.object as? NSWindow, w.canBecomeMain else { return }
        // No window left: drop the Dock icon until it is opened again from the menu bar.
        DispatchQueue.main.async {
            if !NSApp.windows.contains(where: { $0.isVisible && $0.canBecomeMain }) {
                NSApp.setActivationPolicy(.accessory)
            }
        }
    }
}

struct MenuContent: View {
    @EnvironmentObject var app: AppController
    @EnvironmentObject var switcher: SoundcheckSwitch
    @Environment(\.openWindow) var openWindow

    var body: some View {
        Group {
            Text("WING: \(app.wingTitle)")
            Text("SuperRack: \(app.superRackTitle)")
            if let s = app.snapshotSummary {
                Text(L("Снапшот: \(s)", "Snapshot: \(s)"))
            }
            if app.superRackOnline && app.superRackSystem.sessionDirty == true {
                Text(L("Сессия SuperRack не сохранена", "SuperRack session not saved"))
            }
            if app.selectedChannel > 0 {
                Text(L("Выбран \(Strips.label(app.selectedChannel))", "Selected: \(Strips.label(app.selectedChannel))"))
            }
        }
        SnapshotMenu()
        if app.wingRunning {
            Divider()
            Text(switcher.lookTitle)
            Button(switcher.actionTitle) {
                switcher.toggle()
            }
            .disabled(switcher.busy)
        }
        Divider()
        Button(L("Открыть окно", "Open window")) {
            NSApp.setActivationPolicy(.regular)
            openWindow(id: "main")
            NSApp.activate(ignoringOtherApps: true)
        }
        Divider()
        Button(L("Выйти", "Quit")) { NSApp.terminate(nil) }
            .keyboardShortcut("q")
    }
}

/// Snapshot control from the menu bar: it goes over ProLink, so it works even when SuperRack
/// locks its own snapshot buttons.
struct SnapshotMenu: View {
    @EnvironmentObject var app: AppController

    var body: some View {
        if app.superRackOnline {
            Divider()
            Button(L("Предыдущий снапшот", "Previous snapshot")) { app.stepSnapshot(-1) }
            Button(L("Следующий снапшот", "Next snapshot")) { app.stepSnapshot(1) }
            if let list = app.superRackSystem.snapshots, !list.isEmpty {
                Menu(L("Вызвать снапшот", "Recall snapshot")) {
                    ForEach(list) { s in
                        Button("\(s.index + 1) \(quoted(s.name))\(s.index == app.superRackSystem.currentSnapshot ? " ✓" : "")") {
                            app.recallSnapshot(s.index, reason: L("из меню", "from the menu"))
                        }
                    }
                }
            }
            Button(L("Сохранить в текущий снапшот", "Store to current snapshot")) { app.storeSnapshot() }
        }
    }
}
