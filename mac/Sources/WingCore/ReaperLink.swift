import Combine
import Foundation

/// The link to REAPER: its OSC client, transport state, and the commands the console's buttons send.
/// Lighting the buttons on WING stays with AppController, which owns the console.
public final class ReaperLink: ObservableObject {
    @Published public private(set) var status = ""
    @Published public private(set) var state = LinkState.off
    @Published public private(set) var playing = false
    @Published public private(set) var recording = false

    /// Set by AppController right after it creates this; lives as long as the app.
    weak var app: AppController!

    let client = ReaperClient()

    static let bindings: [(command: ReaperCommand, path: WritableKeyPath<AppConfig, ControlBinding>)] = [
        (.play, \.reaperPlay), (.stop, \.reaperStop), (.record, \.reaperRecord),
        (.marker, \.reaperMarker), (.prevMarker, \.reaperPrevMarker), (.nextMarker, \.reaperNextMarker),
    ]

    /// Transport messages REAPER sends back; the rest (time, meters) would flood the monitor.
    static let transport: Set<String> = ["/play", "/stop", "/record", "/pause", "/repeat"]

    var config: AppConfig { app.config }

    func wire() {
        status = L("выключено", "off")
        client.onStatus = { [weak self] s, state in
            self?.app.file.write("REAPER", "состояние: " + s)
            DispatchQueue.main.async {
                self?.status = s
                self?.state = state
            }
        }
        client.onMessage = { [weak self] m in
            guard let self = self, Self.transport.contains(m.address) else { return }
            self.app.monitor.add("REAPER", m)
            self.app.file.write("REAPER", m.description)
            DispatchQueue.main.async { self.onMessage(m) }
        }
    }

    func onMessage(_ m: OscMessage) {
        let on = AppController.isPressed(m)
        switch m.address {
        case "/play":
            playing = on
            app.labels.lightButton(config.reaperPlay, on)
        case "/record":
            recording = on
            app.labels.lightButton(config.reaperRecord, on)
        default: break
        }
    }

    public func setEnabled(_ on: Bool) {
        app.update { $0.reaperEnabled = on }
        if on { restart() } else { client.stop() }
    }

    public func restart() {
        guard config.reaperEnabled else { return }
        guard let send = UInt16(exactly: config.reaperSendPort), let listen = UInt16(exactly: config.reaperListenPort) else {
            app.report(L("REAPER: неверный порт", "REAPER: invalid port"), .error)
            return
        }
        client.start(ip: config.reaperIp.trimmingCharacters(in: .whitespaces), sendPort: send, listenPort: listen)
    }

    public func command(_ cmd: ReaperCommand) {
        guard config.reaperEnabled else {
            app.report(L("REAPER: связь выключена", "REAPER: link is off"), .warning)
            return
        }
        client.send(cmd.message)
        app.report("REAPER: " + cmd.title, .info)
    }

    /// Takes record arm off every track (for the soundcheck).
    public func unarmAll() {
        guard config.reaperEnabled else { return }
        client.send(OscMessage("/action", [.int(Int32(ReaperCommand.unarmAll))]))
        app.file.write("REAPER", "снять запись со всех дорожек")
    }

    func stop() {
        client.stop()
    }
}
