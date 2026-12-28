import Darwin
import Foundation

/// Connection state behind the status dots; the status text next to it is for people only.
public enum LinkState: Equatable {
    case off, waiting, online, error
}

public struct WingInfo: Equatable, Identifiable {
    public let ip: String
    public let name: String
    public let model: String
    public let serial: String
    public let firmware: String

    public var id: String { ip }
    public var description: String { "\(ip) — \(name) (\(model), FW \(firmware))" }

    /// Parses "WING,ip,name,model,serial,firmware" (discovery reply and "/?" reply).
    public static func parse(_ s: String) -> WingInfo? {
        let p = s.trimmingCharacters(in: CharacterSet(charactersIn: "\0")).components(separatedBy: ",")
        guard p.count >= 6, p[0] == "WING" else { return nil }
        return WingInfo(ip: p[1], name: p[2], model: p[3], serial: p[4], firmware: p[5...].joined(separator: ","))
    }
}

/// OSC client for Behringer WING (UDP 2223). Keeps an OSC subscription ("/*s") alive so that
/// every parameter change on the console is pushed to us. Callbacks run on an internal queue.
public final class WingClient: @unchecked Sendable {
    public static let discoveryPort: UInt16 = 2222
    public static let oscPort: UInt16 = 2223

    public var onMessage: ((OscMessage) -> Void)?
    public var onStatus: ((String, LinkState) -> Void)?
    /// The console answered (first time, or again after it went silent).
    public var onConnected: ((WingInfo?) -> Void)?
    /// Link quality notes for the log (in Russian, as the rest of it): slow "/?" answers and
    /// messages arriving in bursts.
    public var onDiagnostic: ((String) -> Void)?

    /// A "/?" answered later than this is written to the log: on a LAN it takes a few ms.
    static let slowProbeMs: Int64 = 250

    let q = DispatchQueue(label: "WingRackSwitch.Wing")
    var fd: Int32 = -1
    var source: DispatchSourceRead?
    var timer: DispatchSourceTimer?
    var checkTimer: DispatchSourceTimer?
    var wing = sockaddr_in()
    var renewMs = 8000
    /// When the oldest "/?" still unanswered was sent (`nowMs`); nil when none is.
    var probeSent: Int64?
    var alive = false
    var bursts = BurstMeter()
    var running = false
    var status = ""

    public init() {}

    public var isRunning: Bool { q.sync { running } }

    public func start(ip: String, port: UInt16, renewMs: Int) {
        q.async { self.startOnQueue(ip: ip, port: port, renewMs: renewMs) }
    }

    public func stop() {
        q.async { self.stopOnQueue() }
    }

    public func send(_ packet: Data) {
        q.async { self.sendOnQueue(packet) }
    }

    func startOnQueue(ip: String, port: UInt16, renewMs: Int) {
        stopOnQueue()
        guard let addr = Net.ipv4(ip) else {
            setStatus(L("неверный IP-адрес", "invalid IP address"), .error)
            return
        }
        wing = Net.sockaddr4(addr, port: port)
        self.renewMs = max(1000, renewMs)
        probeSent = nil
        alive = false
        bursts = BurstMeter()

        // Ephemeral local port: WING answers and pushes subscription data to the sender port.
        let s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard s >= 0 else {
            setStatus(L("UDP-сокет не открылся: \(Net.errorText())", "UDP socket did not open: \(Net.errorText())"), .error)
            return
        }
        fd = s
        let src = DispatchSource.makeReadSource(fileDescriptor: s, queue: q)
        src.setEventHandler { [weak self] in self?.readable() }
        src.setCancelHandler { close(s) }
        src.resume()
        source = src
        running = true
        setStatus(L("ожидание ответа…", "waiting for a reply…"), .waiting)

        // A subscription dies after 10 s, so renew a bit earlier.
        let t = DispatchSource.makeTimerSource(queue: q)
        t.schedule(deadline: .now(), repeating: .milliseconds(self.renewMs))
        t.setEventHandler { [weak self] in self?.renew() }
        t.resume()
        timer = t
        let c = DispatchSource.makeTimerSource(queue: q)
        c.schedule(deadline: .now() + 1, repeating: 1)
        c.setEventHandler { [weak self] in self?.checkProbe() }
        c.resume()
        checkTimer = c
    }

    func stopOnQueue() {
        timer?.cancel()
        timer = nil
        checkTimer?.cancel()
        checkTimer = nil
        source?.cancel()
        source = nil
        fd = -1
        if running { setStatus(L("отключено", "disconnected"), .off) }
        running = false
    }

    func sendOnQueue(_ packet: Data) {
        guard fd >= 0 else { return }
        let r = packet.withUnsafeBytes { raw in
            wing.withSockaddr { sendto(fd, raw.baseAddress, raw.count, 0, $0, $1) }
        }
        if r < 0 { setStatus(L("ошибка отправки: \(Net.errorText())", "send error: \(Net.errorText())"), .error) }
    }

    func renew() {
        // "/?" doubles as a liveness probe: WING always answers it.
        if probeSent == nil { probeSent = nowMs() }
        sendOnQueue(OscMessage.encodeBare("/?"))
        sendOnQueue(OscMessage.encodeBare("/*s"))
    }

    /// A "/?" left unanswered until the next one is due (plus a second) means the console is gone.
    func checkProbe() {
        guard alive, let sent = probeSent, nowMs() - sent > Int64(renewMs + 1000) else { return }
        alive = false
        setStatus(L("нет ответа", "no reply"), .waiting)
    }

    func readable() {
        var buf = [UInt8](repeating: 0, count: 65536)
        let n = recv(fd, &buf, buf.count, MSG_DONTWAIT)
        guard n > 0, let msg = OscMessage.decode(Data(buf[0..<n])) else { return }
        if let burst = bursts.add(msg.address, Double(DispatchTime.now().uptimeNanoseconds) / 1_000_000) { onDiagnostic?(burst) }

        // FW 3.x answers "/?" under the address "/*", so match the reply by both.
        if msg.address == "/?" || msg.address == "/*" {
            if let sent = probeSent {
                probeSent = nil
                let wait = nowMs() - sent
                if wait > Self.slowProbeMs && alive { onDiagnostic?("ответ на /? через \(wait) мс") }
            }
            let info = msg.primaryValue.flatMap(WingInfo.parse)
            setStatus(info.map { L("подключено — \($0.name), FW \($0.firmware)", "connected — \($0.name), FW \($0.firmware)") } ?? L("подключено", "connected"), .online)
            if !alive {
                alive = true
                onConnected?(info)
            }
            return
        }
        onMessage?(msg)
    }

    func setStatus(_ s: String, _ state: LinkState) {
        guard s != status else { return }
        status = s
        onStatus?(s, state)
    }

    /// Broadcasts "WING?" on UDP 2222 and collects the replies for `timeout` seconds.
    public static func discover(timeout: TimeInterval, completion: @escaping ([WingInfo]) -> Void) {
        DispatchQueue.global().async {
            completion(discoverBlocking(timeout: timeout))
        }
    }

    static func discoverBlocking(timeout: TimeInterval) -> [WingInfo] {
        let s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard s >= 0 else { return [] }
        defer { close(s) }
        Net.setOption(s, SOL_SOCKET, SO_BROADCAST, 1)
        var tv = timeval(tv_sec: 0, tv_usec: 200_000)
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        let probe = Array("WING?".utf8)
        var targets = [in_addr(s_addr: INADDR_BROADCAST)] + Net.broadcastAddresses()
        var seen = Set<UInt32>()
        targets = targets.filter { seen.insert($0.s_addr).inserted }
        for t in targets {
            var a = Net.sockaddr4(t, port: discoveryPort)
            _ = a.withSockaddr { sendto(s, probe, probe.count, 0, $0, $1) }
        }

        var found: [String: WingInfo] = [:]
        let deadline = Date().addingTimeInterval(timeout)
        var buf = [UInt8](repeating: 0, count: 2048)
        while Date() < deadline {
            let n = recv(s, &buf, buf.count, 0)
            guard n > 0 else { continue }
            if let info = WingInfo.parse(String(decoding: buf[0..<n], as: UTF8.self)) { found[info.ip] = info }
        }
        return found.values.sorted { $0.ip < $1.ip }
    }
}

/// Finds messages arriving in a burst, several values of one address within a millisecond or two,
/// as when Wi-Fi power saving holds packets back and delivers them together.
struct BurstMeter {
    /// Messages this close together belong to one burst.
    static let gapMs = 2.0
    static let minCount = 10

    var addresses = Set<String>()
    var start = 0.0
    var last = -Double.infinity
    var quietBefore = 0.0
    var count = 0
    var repeats = false

    /// Counts a message arriving at `now` (ms); returns a note for the log when it ends a burst.
    mutating func add(_ address: String, _ now: Double) -> String? {
        let previous = last
        last = now
        if now - previous <= Self.gapMs {
            count += 1
            if !addresses.insert(address).inserted { repeats = true }
            return nil
        }
        let note = count >= Self.minCount && repeats
            ? "пачка: \(count) сообщений за \(Int((previous - start).rounded())) мс, адреса повторяются; до неё тишина \(Int(quietBefore.rounded())) мс"
            : nil
        start = now
        quietBefore = previous.isInfinite ? 0 : now - previous
        count = 1
        repeats = false
        addresses = [address]
        return note
    }
}

/// WING sometimes sends a message twice in the same millisecond ("selidx", "$active"); the second
/// copy must not open the rack or recall the snapshot again.
struct RepeatFilter {
    /// The same value of the same address this soon after is a copy, not a new press.
    static let windowMs: Int64 = 20

    var last: [String: (value: String, at: Int64)] = [:]

    /// True when this is a copy of the message just before it at the same address.
    mutating func isRepeat(_ address: String, _ value: String, _ now: Int64) -> Bool {
        let previous = last[address]
        last[address] = (value, now)
        guard let p = previous else { return false }
        return p.value == value && now - p.at <= Self.windowMs
    }
}
