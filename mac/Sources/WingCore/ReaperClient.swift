import Foundation

/// REAPER's OSC control surface (Preferences → Control/OSC/web → OSC, pattern "Default"): commands
/// go to REAPER's listen port, its feedback comes back to ours.
public final class ReaperClient {
    public var onMessage: ((OscMessage) -> Void)?
    public var onStatus: ((String, LinkState) -> Void)?

    let q = DispatchQueue(label: "WingRackSwitch.Reaper")
    var fd: Int32 = -1
    var source: DispatchSourceRead?
    var target = sockaddr_in()
    var heard = false
    var running = false

    public init() {}

    public var isRunning: Bool { q.sync { running } }

    /// Sends to `ip:sendPort`, listens on `listenPort` (REAPER's "device port" setting).
    public func start(ip: String, sendPort: UInt16, listenPort: UInt16) {
        q.async { self.startOnQueue(ip: ip, sendPort: sendPort, listenPort: listenPort) }
    }

    public func stop() {
        q.async { self.stopOnQueue() }
    }

    public func send(_ msg: OscMessage) {
        let packet = msg.encode()
        q.async { self.sendOnQueue(packet) }
    }

    func startOnQueue(ip: String, sendPort: UInt16, listenPort: UInt16) {
        stopOnQueue()
        guard let addr = Net.ipv4(ip) else {
            setStatus(L("неверный IP-адрес", "invalid IP address"), .error)
            return
        }
        target = Net.sockaddr4(addr, port: sendPort)
        let s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard s >= 0 else {
            setStatus(L("UDP-сокет не открылся: \(Net.errorText())", "UDP socket did not open: \(Net.errorText())"), .error)
            return
        }
        Net.setOption(s, SOL_SOCKET, SO_REUSEADDR, 1)
        var local = Net.sockaddr4(in_addr(s_addr: 0), port: listenPort)
        let bound = local.withSockaddr { bind(s, $0, $1) }
        guard bound == 0 else {
            let err = Net.errorText()
            close(s)
            setStatus(L("порт \(listenPort) занят: \(err)", "port \(listenPort) is busy: \(err)"), .error)
            return
        }
        fd = s
        let src = DispatchSource.makeReadSource(fileDescriptor: s, queue: q)
        src.setEventHandler { [weak self] in self?.readable() }
        src.setCancelHandler { close(s) }
        src.resume()
        source = src
        running = true
        heard = false
        setStatus(L("ожидание REAPER…", "waiting for REAPER…"), .waiting)
    }

    func stopOnQueue() {
        source?.cancel()
        source = nil
        fd = -1
        if running { setStatus(L("отключено", "disconnected"), .off) }
        running = false
    }

    func sendOnQueue(_ packet: Data) {
        guard fd >= 0 else { return }
        let r = packet.withUnsafeBytes { raw in
            target.withSockaddr { sendto(fd, raw.baseAddress, raw.count, 0, $0, $1) }
        }
        if r < 0 { setStatus(L("ошибка отправки: \(Net.errorText())", "send error: \(Net.errorText())"), .error) }
    }

    func readable() {
        var buf = [UInt8](repeating: 0, count: 65536)
        let n = recv(fd, &buf, buf.count, MSG_DONTWAIT)
        guard n > 0 else { return }
        // REAPER packs its feedback into bundles.
        for msg in OscMessage.decodePacket(Data(buf[0..<n])) {
            if !heard {
                heard = true
                setStatus(L("на связи", "connected"), .online)
            }
            onMessage?(msg)
        }
    }

    func setStatus(_ s: String, _ state: LinkState) {
        onStatus?(s, state)
    }
}

/// What the WING buttons ask of REAPER.
public enum ReaperCommand: String, CaseIterable {
    case play, stop, record, marker, prevMarker, nextMarker

    /// REAPER actions (Action List IDs) for the marker commands and "unarm all".
    public static let insertMarker = 40157
    public static let previousMarker = 40172
    public static let nextMarkerAction = 40173
    public static let unarmAll = 40491

    var message: OscMessage {
        switch self {
        case .play: return OscMessage("/play", [.float(1)])
        case .stop: return OscMessage("/stop", [.float(1)])
        case .record: return OscMessage("/record", [.float(1)])
        case .marker: return OscMessage("/action", [.int(Int32(Self.insertMarker))])
        case .prevMarker: return OscMessage("/action", [.int(Int32(Self.previousMarker))])
        case .nextMarker: return OscMessage("/action", [.int(Int32(Self.nextMarkerAction))])
        }
    }

    /// The label on the WING button.
    public var buttonLabel: String {
        switch self {
        case .play: return "PLAY"
        case .stop: return "STOP"
        case .record: return "REC"
        case .marker: return "+"
        case .prevMarker: return "<"
        case .nextMarker: return ">"
        }
    }

    public var title: String {
        switch self {
        case .play: return "Play"
        case .stop: return "Stop"
        case .record: return "Record"
        case .marker: return L("Маркер", "Marker")
        case .prevMarker: return L("Предыдущий маркер", "Previous marker")
        case .nextMarker: return L("Следующий маркер", "Next marker")
        }
    }
}
