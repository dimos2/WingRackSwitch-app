import Darwin
import Foundation

/// A rack as SuperRack reports it. Channels are 0-based; -1 means none is assigned.
public struct RackInfo: Codable, Equatable, Identifiable {
    public var index: Int
    public var name: String
    public var firstInput: Int
    /// Number of inputs: 1 mono, 2 stereo.
    public var inputs: Int
    public var outputs: Int
    public var firstOutput: Int

    public init(index: Int, name: String, firstInput: Int, inputs: Int = 1, outputs: Int = 1, firstOutput: Int = -1) {
        self.index = index
        self.name = name
        self.firstInput = firstInput
        self.inputs = inputs
        self.outputs = outputs
        self.firstOutput = firstOutput
    }

    enum CodingKeys: String, CodingKey { case index, name, firstInput, inputs, outputs, firstOutput }

    /// Racks saved before 2026-11-19 have no inputs/outputs/firstOutput (they had a wrong lastInput).
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        index = try c.decode(Int.self, forKey: .index)
        name = try c.decode(String.self, forKey: .name)
        firstInput = try c.decode(Int.self, forKey: .firstInput)
        inputs = try c.decodeIfPresent(Int.self, forKey: .inputs) ?? 1
        outputs = try c.decodeIfPresent(Int.self, forKey: .outputs) ?? 1
        firstOutput = try c.decodeIfPresent(Int.self, forKey: .firstOutput) ?? -1
    }

    public var id: Int { index }

    /// The last input channel (0-based); equals firstInput for a mono rack.
    public var lastInput: Int { firstInput < 0 ? firstInput : firstInput + max(inputs, 1) - 1 }

    /// ShowRack addresses racks by their first input, so a rack without one cannot be opened.
    public var hasInput: Bool { firstInput >= 0 }
}

/// A command SuperRack refused: its name (nil when the reply does not say), the error code and the text to show.
public struct CommandFailure: Equatable {
    public var command: String?
    public var code: Int32
    public var message: String
}

/// Plays the "console" side of Waves ProLink: answers SuperRack discovery, accepts its TCP
/// connection and sends remote commands.
///
/// All state lives on one serial queue; callbacks are invoked on that queue.
public final class ProLinkServer: @unchecked Sendable {
    public static let discoveryPort: UInt16 = 40123
    static let prefix = "/waves.com/remote/"
    static let magic: [UInt8] = [0, 0, 0, 1, 0x57, 0x61, 0x76, 0x65] // 00 00 00 01 "Wave"
    static let helloHeader: [UInt8] = [0, 0, 0, 0, 0, 1, 0, 0]
    static let helloParam: UInt32 = 500
    static let maxFrameLength = 1 << 20
    static let silenceTimeoutMs: Int64 = 5000
    /// SuperRack answers RecallSnapshot before it has switched, and GetCurrentSnapshotNumber keeps
    /// giving the old number for a while: seen live, a quick second "next" was counted from the old
    /// snapshot and skipped one. For this long after a recall only the recalled number is taken.
    static let recallSettleMs: Int64 = 1500
    static let replyTimeoutMs = 500
    // Loading or saving a session takes SuperRack over a second (1.4 s seen); the next command
    // must not go out before the session has changed.
    static let slowCommands: Set<String> = ["LoadSession", "SaveSession"]
    static let slowReplyTimeoutMs = 10_000
    static let touchAndTurn = "ChangeControllerValue"
    // SuperRack answers NavigatePlugin before it has moved to the next slot; a step sent right
    // after the answer is counted from the old slot and lost (plugin 3 ended on 2, 28.10.2026).
    static let navigateSettleMs = 60
    // System status is polled this often (in 500 ms keep-alive ticks).
    static let statusPollTicks = 4
    // Polled requests and their answers; kept out of the monitor so it is not flooded. CPU usage is
    // no longer asked for, but a stray answer stays quiet too.
    static let quietNames: Set<String> = [
        "GetCPUUsage", "GiveCPUUsage", "GetSessionDirtyState", "GiveSessionDirtyState",
        "GetCurrentSnapshotNumber", "GiveCurrentSnapshotNumber", "GetListOfSnapshots", "GiveListOfSnapshot",
        "GetSessionDirectoryPath", "GiveSessionDirectoryPath", "GetRacksInfo", "GiveRackInfo",
    ]
    // The snapshot list changes rarely: it is re-read every this many status polls.
    static let snapshotListPolls = 5

    enum FrameType: UInt32 {
        case hello = 1, ack = 2, bye = 3, keepAlive = 4, osc = 5
    }

    struct Command {
        var name: String
        var args: [OscArg]
        var quiet = false
        /// Pause after the answer before the next command goes out (see `navigateSettleMs`).
        var settleMs = 0
        /// The outcome, on the ProLink queue: true or false from ResultCommand, nil when the command
        /// was never sent or not answered.
        var done: ((Bool?) -> Void)? = nil
    }

    /// What SuperRack reports about itself; nil until the first answer.
    public struct SystemStatus: Equatable {
        public var sessionDirty: Bool?
        public var snapshots: [Snapshot]?
        /// Index into `snapshots` (0-based); -1 when none is recalled.
        public var currentSnapshot: Int?
        /// The current snapshot differs from what was stored in it.
        public var snapshotDirty: Bool?
        /// Waves I/O and SoundGrid server health (NotifyIOBoxStatus, NotifySGSStatus).
        public var ioBoxOk: Bool?
        public var serverOk: Bool?
        /// Where SuperRack keeps sessions saved and loaded by the console (".../Integrated Sessions").
        public var sessionDirectory: String?
        /// SuperRack connected from this machine, so `sessionDirectory` can be checked on disk.
        public var isLocal = false
    }

    public struct Snapshot: Equatable, Identifiable {
        public var index: Int
        public var name: String
        public var id: Int { index }
    }

    final class Peer {
        let fd: Int32
        let source: DispatchSourceRead
        var buffer = [UInt8]()
        var name = ""
        var ready = false
        var closed = false
        var lastReceived = nowMs()
        let openedAt = nowMs()

        init(fd: Int32, source: DispatchSourceRead) {
            self.fd = fd
            self.source = source
        }
    }

    public let name: String
    public let deviceId: [UInt8]

    public var onStatus: ((String, LinkState) -> Void)?
    public var onRacks: (([RackInfo]) -> Void)?
    /// Every OSC message in either direction (true = sent by us), for the monitor.
    public var onTraffic: ((OscMessage, Bool) -> Void)?
    public var onCommandFailed: ((CommandFailure) -> Void)?
    public var onSystemStatus: ((SystemStatus) -> Void)?
    /// Why a connection ended, for the log.
    public var onDiagnostic: ((String) -> Void)?
    /// Poll session and snapshot state while idle; off leaves only keep-alives on the wire.
    public var pollStatus = true
    /// Report polled requests and their answers to `onTraffic` too (prolink-check --all).
    public var trafficIncludesPolls = false
    /// Claim Touch & Turn with OwnTouchAndTurnControl right after HELLO.
    public var claimTouchAndTurn = true
    /// Vendor id in the discovery reply; SuperRack names the console after it ("WAVES WING Rack Switch")
    /// and remembers it with the Assign. As DiGiCo (1) SuperRack hands sessions and snapshots to the
    /// console and blocks saving them in its own window until it is restarted, so we are WAVES.
    public static let wavesVendor: UInt32 = 0
    public var vendorId = ProLinkServer.wavesVendor
    public static let digicoVendor: UInt32 = 1

    let q = DispatchQueue(label: "WingRackSwitch.ProLink")
    let readyLock = NSLock()
    var _ready = false
    var udpFd: Int32 = -1
    var udpSource: DispatchSourceRead?
    var joined = Set<UInt32>()
    /// While SuperRack is connected the group stays joined only on its interface; nil = all interfaces.
    var pinned: UInt32?
    /// Interface the last discovery request came in on.
    var lastDiscoveryScope: UInt32 = 0
    var tcpFd: Int32 = -1
    var tcpPort: UInt16 = 0
    var acceptSource: DispatchSourceRead?
    var timer: DispatchSourceTimer?
    var ticks = 0
    var peer: Peer?
    var pending: [Command] = []
    var awaitingId: Int32?
    /// The snapshot recalled last and when (see `recallSettleMs`).
    var recalling: (index: Int, atMs: Int64)?
    var awaitingDone: ((Bool?) -> Void)?
    /// Settle time of the command in flight, and whether that pause is running now.
    var awaitingSettleMs = 0
    var settling = false
    var replyTimeout: DispatchWorkItem?
    var nextId: Int32 = 0
    var status = ""
    public private(set) var racks: [RackInfo] = []
    var system = SystemStatus()

    public init(name: String, deviceId: [UInt8]) {
        precondition(deviceId.count == 16, "ProLink device id is 16 bytes")
        self.name = name
        self.deviceId = deviceId
    }

    deinit {
        closeAll()
    }

    /// True once SuperRack has completed the HELLO exchange. Safe from any thread.
    public var isConnected: Bool {
        readyLock.lock()
        defer { readyLock.unlock() }
        return _ready
    }

    func setReady(_ v: Bool) {
        readyLock.lock()
        _ready = v
        readyLock.unlock()
    }

    public func start() {
        q.async { self.startOnQueue() }
    }

    public func stop() {
        q.sync {
            closeAll()
            setStatus(L("остановлен", "stopped"), .off)
        }
    }

    // ---------------------------------------------------------------- commands

    /// Opens the rack whose first input is `firstInput`.
    @discardableResult
    public func showRack(_ firstInput: Int) -> Bool { send("ShowRack", [.int(Int32(firstInput))]) }

    // Direction values verified against SuperRack 15.12: 0 = next slot, 1 = previous slot.
    @discardableResult
    public func navigatePlugin(next: Bool) -> Bool {
        guard isConnected else { return false }
        q.async {
            self.pending.append(Command(name: "NavigatePlugin", args: [.int(next ? 0 : 1)], settleMs: Self.navigateSettleMs))
            self.pump()
        }
        return true
    }

    /// Opens the rack whose first input is `firstInput`; SuperRack shows the plugin last selected in it.
    @discardableResult
    public func openRack(_ firstInput: Int) -> Bool {
        guard isConnected else { return false }
        let show = Command(name: "ShowRack", args: [.int(Int32(firstInput))])
        q.async {
            self.pending = Self.replacingRackOpening(self.pending, with: show)
            self.pump()
        }
        return true
    }

    /// Channels flicked through faster than SuperRack answers would each open a rack; only the
    /// newest selection matters, so rack openings still waiting are dropped in favour of `show`,
    /// and so are plugin steps, which would land in the new rack.
    static func replacingRackOpening(_ pending: [Command], with show: Command) -> [Command] {
        pending.filter { $0.name != "ShowRack" && $0.name != "NavigatePlugin" } + [show]
    }

    /// Touch & Turn: turns the plugin control currently focused in SuperRack.
    @discardableResult
    public func changeControllerValue(_ delta: Int) -> Bool { send(Self.touchAndTurn, [.int(Int32(delta))]) }

    /// Recalls snapshot `index` (0-based, as in GetListOfSnapshots) and re-reads the current one.
    @discardableResult
    public func recallSnapshot(_ index: Int) -> Bool {
        guard send("RecallSnapshot", [.int(Int32(index))]) else { return false }
        q.async {
            // Assume it worked, so a quick second press steps on from here; the re-read corrects it.
            self.recalling = (index, nowMs())
            var s = self.system
            s.currentSnapshot = index
            self.setSystem(s)
            self.pending.append(Command(name: "GetCurrentSnapshotNumber", args: [], quiet: true))
            self.refreshRacks()
            self.pump()
        }
        return true
    }

    /// Whether a reported current snapshot `n` is taken: right after a recall SuperRack still reports
    /// the snapshot it is leaving.
    static func takeCurrentSnapshot(_ n: Int, recalling: Int?, sinceRecallMs: Int64) -> Bool {
        guard let target = recalling else { return true }
        return n == target || sinceRecallMs >= recallSettleMs
    }

    /// Re-reads all racks: a snapshot recall brings back the rack names stored in the snapshot,
    /// and SuperRack does not send NotifyRacksConfigChanged for it.
    func refreshRacks() {
        pending.append(Command(name: "GetRacksInfo", args: [.int(-1)], quiet: true))
    }

    /// Creates snapshot `name` at position `index` (the snapshot count appends) from SuperRack's
    /// current state, then re-reads the list.
    @discardableResult
    public func insertSnapshot(_ name: String, at index: Int) -> Bool {
        guard send("InsertSnapshot", [.int(Int32(index)), .string(name)]) else { return false }
        q.async {
            // Add it now, so the same scene arriving again before the re-read does not create a second one.
            var s = self.system
            if var list = s.snapshots {
                list = list.map { $0.index >= index ? Snapshot(index: $0.index + 1, name: $0.name) : $0 }
                list.insert(Snapshot(index: index, name: name), at: min(index, list.count))
                s.snapshots = list
                self.setSystem(s)
            }
            self.pending.append(Command(name: "GetListOfSnapshots", args: [], quiet: true))
            self.pump()
        }
        return true
    }

    /// Stores SuperRack's current state into the current snapshot. SuperRack 15.12 ignores the
    /// index argument and always stores into the current snapshot.
    @discardableResult
    public func storeSnapshot() -> Bool {
        guard isConnected else { return false }
        q.async {
            self.pending.append(Command(name: "StoreSnapshot", args: [.int(Int32(max(self.system.currentSnapshot ?? 0, 0)))]))
            self.pump()
        }
        return true
    }

    /// Puts SuperRack's current state into snapshot `index` (not the current one) under `name`, in
    /// the same place: StoreSnapshot only writes the current snapshot, so a new snapshot is inserted
    /// in front of the old one, and the old one is deleted only once the insert succeeded.
    @discardableResult
    public func replaceSnapshot(_ index: Int, name: String) -> Bool {
        guard isConnected else { return false }
        let reread = [Command(name: "GetListOfSnapshots", args: [], quiet: true),
                      Command(name: "GetCurrentSnapshotNumber", args: [], quiet: true)]
        q.async {
            self.pending.append(Command(name: "InsertSnapshot", args: [.int(Int32(index)), .string(name)]) { ok in
                // Runs on this queue before the next command goes out: the delete follows the insert.
                let delete = Command(name: "DeleteSnapshot", args: [.int(1), .int(Int32(index + 1))])
                self.pending.insert(contentsOf: (ok == true ? [delete] : []) + reread, at: 0)
            })
            self.pump()
        }
        return true
    }

    /// Renames rack `index` (0-based, not its input). Rack names are part of SuperRack snapshots.
    /// `done` gets the outcome, on the ProLink queue (see `Command.done`).
    @discardableResult
    public func setRackName(_ index: Int, _ name: String, done: ((Bool?) -> Void)? = nil) -> Bool {
        guard isConnected else { return false }
        q.async {
            self.pending.append(Command(name: "SetRackName", args: [.int(Int32(index)), .string(name)], done: done))
            self.pump()
        }
        return true
    }

    /// Saves the session as `<sessionDirectory>/<name>.sprk` and makes it the current one ("Save As").
    @discardableResult
    public func saveSession(_ name: String) -> Bool { send("SaveSession", [.string(name), .bool(true)]) }

    /// Loads `<sessionDirectory>/<name>.sprk`. Unsaved changes are dropped without asking, and a
    /// missing file loads an empty session (then fails with SessionFileNotFound).
    @discardableResult
    public func loadSession(_ name: String) -> Bool {
        guard send("LoadSession", [.string(name), .bool(false)]) else { return false }
        q.async {
            // The snapshots belong to the old session until they are re-read.
            var s = self.system
            s.snapshots = nil
            s.currentSnapshot = nil
            self.setSystem(s)
            self.pending.append(Command(name: "GetListOfSnapshots", args: [], quiet: true))
            self.pending.append(Command(name: "GetCurrentSnapshotNumber", args: [], quiet: true))
            self.pump()
        }
        return true
    }

    @discardableResult
    public func setTempo(_ bpm: Int) -> Bool { send("SetTempo", [.int(Int32(bpm))]) }

    /// Queues `/waves.com/remote/<name>` with a request id prepended; false if SuperRack is not connected.
    @discardableResult
    public func send(_ name: String, _ args: [OscArg] = []) -> Bool {
        guard isConnected else { return false }
        q.async {
            self.pending.append(Command(name: name, args: args))
            self.pump()
        }
        return true
    }

    /// Sends queued commands one at a time, each after the previous one was answered: SuperRack
    /// silently drops commands that arrive in a burst (seen with 18 NavigatePlugin in a row).
    func pump() {
        guard awaitingId == nil, !settling, let peer = peer, peer.ready else { return }
        while !pending.isEmpty {
            var command = pending.removeFirst()
            if command.name == Self.touchAndTurn {
                // Encoder detents queued behind a slow reply become one larger turn.
                var delta = Self.intValue(command.args.first)
                while let next = pending.first, next.name == Self.touchAndTurn {
                    delta += Self.intValue(next.args.first)
                    pending.removeFirst()
                }
                if delta == 0 { continue }
                command.args = [.int(Int32(clamping: delta))]
            }
            // Tempo steps queued behind a slow reply: only the latest tempo matters.
            while command.name == "SetTempo", let next = pending.first, next.name == "SetTempo" {
                command = pending.removeFirst()
            }

            nextId = nextId == Int32.max ? 1 : nextId + 1
            let id = nextId
            // Every command starts with a request id; SuperRack crashes on a missing or mistyped argument.
            let msg = OscMessage(Self.prefix + command.name, [.int(id)] + command.args)
            if !command.quiet || trafficIncludesPolls { onTraffic?(msg, true) }
            guard sendFrame(peer, .osc, [UInt8](msg.encode())) else {
                command.done?(nil)
                return
            }

            awaitingId = id
            awaitingDone = command.done
            awaitingSettleMs = command.settleMs
            let timeout = DispatchWorkItem { [weak self] in
                guard let self = self, self.awaitingId == id else { return }
                self.commandDone(nil)
            }
            replyTimeout = timeout
            let wait = Self.slowCommands.contains(command.name) ? Self.slowReplyTimeoutMs : Self.replyTimeoutMs
            q.asyncAfter(deadline: .now() + .milliseconds(wait), execute: timeout)
            return
        }
    }

    func replyArrived(_ id: Int32, ok: Bool = true) {
        guard awaitingId == id else { return }
        replyTimeout?.cancel()
        replyTimeout = nil
        commandDone(ok)
    }

    /// The command in flight was answered (`ok`) or timed out (nil): send the next one, after its settle time.
    func commandDone(_ ok: Bool?) {
        awaitingId = nil
        let done = awaitingDone
        awaitingDone = nil
        done?(ok)
        guard awaitingSettleMs > 0 else {
            pump()
            return
        }
        settling = true
        q.asyncAfter(deadline: .now() + .milliseconds(awaitingSettleMs)) { [weak self] in
            self?.settling = false
            self?.pump()
        }
    }

    /// Forgets the queued commands and the one in flight, telling those that wait for an outcome.
    func dropPending() {
        let dropped = pending.compactMap(\.done) + [awaitingDone].compactMap { $0 }
        pending.removeAll()
        awaitingId = nil
        awaitingDone = nil
        for done in dropped { done(nil) }
    }

    static func intValue(_ a: OscArg?) -> Int {
        if case .int(let i)? = a { return Int(i) }
        return 0
    }

    // ---------------------------------------------------------------- lifecycle

    func startOnQueue() {
        closeAll()
        do {
            try openListener()
            try openDiscovery()
        } catch let e as SocketError {
            closeAll()
            setStatus(e.text, .error)
            return
        } catch {
            closeAll()
            setStatus(L("ошибка: \(error)", "error: \(error)"), .error)
            return
        }

        let t = DispatchSource.makeTimerSource(queue: q)
        t.schedule(deadline: .now() + .milliseconds(500), repeating: .milliseconds(500))
        t.setEventHandler { [weak self] in self?.tick() }
        t.resume()
        timer = t
        if joined.isEmpty {
            setStatus(L("нет сетевых интерфейсов с IPv6", "no network interfaces with IPv6"), .error)
        } else {
            setStatus(L("ожидание SuperRack…", "waiting for SuperRack…"), .waiting)
        }
    }

    func closeAll() {
        timer?.cancel()
        timer = nil
        acceptSource?.cancel()
        acceptSource = nil
        tcpFd = -1
        udpSource?.cancel()
        udpSource = nil
        udpFd = -1
        joined.removeAll()
        pinned = nil
        lastDiscoveryScope = 0
        if let p = peer { closePeer(p, notify: false) }
        peer = nil
        dropPending()
        if !racks.isEmpty {
            racks = []
            onRacks?([])
        }
    }

    func tick() {
        ticks += 1
        // Interfaces come and go (Wi-Fi, adapters); join the group on new ones every 5 s.
        if ticks % 10 == 0 { joinGroup() }

        guard let p = peer else { return }
        // SuperRack sends keep-alives several times a second; silence means it is gone.
        if nowMs() - p.lastReceived > Self.silenceTimeoutMs {
            peerGone(p, "SuperRack молчит \(nowMs() - p.lastReceived) мс")
            return
        }
        _ = sendFrame(p, .keepAlive, [])

        // Poll only while idle, so the status never delays a command from the console.
        if pollStatus && p.ready && ticks % Self.statusPollTicks == 0 && pending.isEmpty && awaitingId == nil && !settling {
            pending.append(Command(name: "GetSessionDirtyState", args: [], quiet: true))
            pending.append(Command(name: "GetCurrentSnapshotNumber", args: [], quiet: true))
            if (ticks / Self.statusPollTicks) % Self.snapshotListPolls == 0 || system.snapshots == nil {
                pending.append(Command(name: "GetListOfSnapshots", args: [], quiet: true))
            }
            pump()
        }
    }

    func setSystem(_ s: SystemStatus) {
        guard s != system else { return }
        system = s
        onSystemStatus?(s)
    }

    func setStatus(_ s: String, _ state: LinkState) {
        guard s != status else { return }
        status = s
        onStatus?(s, state)
    }

    struct SocketError: Error {
        let text: String
    }

    // ---------------------------------------------------------------- discovery

    func openDiscovery() throws {
        let fd = socket(AF_INET6, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { throw SocketError(text: L("UDP-сокет не открылся: \(Net.errorText())", "UDP socket did not open: \(Net.errorText())")) }
        // Another ProLink console on this machine may listen on the same port.
        Net.setOption(fd, SOL_SOCKET, SO_REUSEADDR, 1)
        Net.setOption(fd, SOL_SOCKET, SO_REUSEPORT, 1)
        Net.setOption(fd, IPPROTO_IPV6, IPV6_V6ONLY, 1)

        var addr = sockaddr_in6()
        addr.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
        addr.sin6_family = sa_family_t(AF_INET6)
        addr.sin6_port = Self.discoveryPort.bigEndian
        addr.sin6_addr = in6addr_any
        guard addr.withSockaddr({ bind(fd, $0, $1) }) == 0 else {
            let text = Net.errorText()
            close(fd)
            throw SocketError(text: L("не удалось открыть порт \(Self.discoveryPort): \(text)", "could not open port \(Self.discoveryPort): \(text)"))
        }
        udpFd = fd
        joinGroup()

        let src = DispatchSource.makeReadSource(fileDescriptor: fd, queue: q)
        src.setEventHandler { [weak self] in self?.discoveryReadable() }
        src.setCancelHandler { close(fd) }
        src.resume()
        udpSource = src
    }

    static var group: in6_addr {
        var g = in6_addr()
        inet_pton(AF_INET6, "ff12::7776", &g)
        return g
    }

    /// Joins the discovery group on every interface not joined yet; does nothing while pinned.
    func joinGroup() {
        guard udpFd >= 0, pinned == nil else { return }
        for iface in Net.ipv6Interfaces() where !joined.contains(iface.index) {
            if membership(IPV6_JOIN_GROUP, iface.index) { joined.insert(iface.index) }
        }
    }

    @discardableResult
    func membership(_ option: Int32, _ index: UInt32) -> Bool {
        var mreq = ipv6_mreq(ipv6mr_multiaddr: Self.group, ipv6mr_interface: index)
        let r = setsockopt(udpFd, IPPROTO_IPV6, option, &mreq, socklen_t(MemoryLayout<ipv6_mreq>.size))
        return r == 0 || (option == IPV6_JOIN_GROUP && errno == EADDRINUSE)
    }

    /// SuperRack found: the group is kept only on the interface it came through, so the other
    /// networks (VPN, Wi-Fi, ...) are left alone. Unknown interface: everything stays joined.
    func pinGroup(_ index: UInt32) {
        guard udpFd >= 0, index != 0, pinned != index else { return }
        if !joined.contains(index) {
            guard membership(IPV6_JOIN_GROUP, index) else { return }
            joined.insert(index)
        }
        for other in joined where other != index { membership(IPV6_LEAVE_GROUP, other) }
        joined = [index]
        pinned = index
        var name = [CChar](repeating: 0, count: Int(IF_NAMESIZE) + 1)
        let ifName = if_indextoname(index, &name) != nil ? String(cString: name) : "#\(index)"
        onDiagnostic?("discovery только на \(ifName)")
    }

    /// SuperRack gone: listen everywhere again to find it wherever it comes back.
    func unpinGroup() {
        guard pinned != nil else { return }
        pinned = nil
        joinGroup()
        onDiagnostic?("discovery на всех интерфейсах")
    }

    func discoveryReadable() {
        var buf = [UInt8](repeating: 0, count: 2048)
        var from = sockaddr_storage()
        var fromLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
        let n = withUnsafeMutablePointer(to: &from) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { recvfrom(udpFd, &buf, buf.count, 0, $0, &fromLen) }
        }
        guard n >= 12, Array(buf[0..<8]) == Self.magic, readU32(buf, 8) == 1 else { return }
        if from.ss_family == sa_family_t(AF_INET6) {
            lastDiscoveryScope = withUnsafePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { Net.scope(of: $0.pointee) }
            }
        }

        let reply = discoveryReply()
        _ = reply.withUnsafeBytes { raw in
            withUnsafePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sendto(udpFd, raw.baseAddress, raw.count, 0, $0, fromLen) }
            }
        }
    }

    func discoveryReply() -> [UInt8] {
        let nameBytes = Array(name.utf8)
        var d = Data(Self.magic)
        d.appendBE(UInt32(2))
        d.append(contentsOf: Self.helloHeader)
        // Bytes 20..37 stay zero, as in replies observed from other consoles.
        d.append(contentsOf: [UInt8](repeating: 0, count: 18))
        d.appendBE(tcpPort)
        // Console vendor as SuperRack lists it: 0 WAVES, 1 DiGiCo, 2 Lawo, 3 Kramer.
        d.appendBE(vendorId)
        d.append(contentsOf: deviceId)
        d.appendBE(UInt32(nameBytes.count))
        d.append(contentsOf: nameBytes)
        return [UInt8](d)
    }

    // ---------------------------------------------------------------- TCP session

    func openListener() throws {
        let fd = socket(AF_INET6, SOCK_STREAM, IPPROTO_TCP)
        guard fd >= 0 else { throw SocketError(text: L("TCP-сокет не открылся: \(Net.errorText())", "TCP socket did not open: \(Net.errorText())")) }
        Net.setOption(fd, IPPROTO_IPV6, IPV6_V6ONLY, 0)
        var addr = sockaddr_in6()
        addr.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
        addr.sin6_family = sa_family_t(AF_INET6)
        addr.sin6_addr = in6addr_any
        guard addr.withSockaddr({ bind(fd, $0, $1) }) == 0, listen(fd, 4) == 0 else {
            let text = Net.errorText()
            close(fd)
            throw SocketError(text: L("TCP-порт не открылся: \(text)", "TCP port did not open: \(text)"))
        }
        var bound = sockaddr_in6()
        var len = socklen_t(MemoryLayout<sockaddr_in6>.size)
        _ = withUnsafeMutablePointer(to: &bound) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &len) }
        }
        tcpPort = UInt16(bigEndian: bound.sin6_port)
        tcpFd = fd

        let src = DispatchSource.makeReadSource(fileDescriptor: fd, queue: q)
        src.setEventHandler { [weak self] in self?.acceptReadable() }
        src.setCancelHandler { close(fd) }
        src.resume()
        acceptSource = src
    }

    func acceptReadable() {
        var from = sockaddr_in6()
        var fromLen = socklen_t(MemoryLayout<sockaddr_in6>.size)
        let fd = withUnsafeMutablePointer(to: &from) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { accept(tcpFd, $0, &fromLen) }
        }
        guard fd >= 0 else { return }
        let local = from.sin6_family == sa_family_t(AF_INET6) && Net.isLocal(from.sin6_addr)
        Net.setOption(fd, SOL_SOCKET, SO_NOSIGPIPE, 1)
        Net.setOption(fd, IPPROTO_TCP, TCP_NODELAY, 1)
        // A stuck peer must not block the queue for long.
        var tv = timeval(tv_sec: 1, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var text = [CChar](repeating: 0, count: Int(INET6_ADDRSTRLEN))
        var addr = from.sin6_addr
        inet_ntop(AF_INET6, &addr, &text, socklen_t(text.count))
        onDiagnostic?("подключение с \(String(cString: text)) порт \(UInt16(bigEndian: from.sin6_port))")
        // SuperRack reconnects after a restart: the newest connection wins.
        if let old = peer {
            onDiagnostic?("новое подключение заменило прежнее, оно было \(nowMs() - old.openedAt) мс")
            closePeer(old, notify: false)
        }
        let src = DispatchSource.makeReadSource(fileDescriptor: fd, queue: q)
        let p = Peer(fd: fd, source: src)
        src.setEventHandler { [weak self, weak p] in
            guard let self = self, let p = p else { return }
            self.peerReadable(p)
        }
        src.setCancelHandler { close(fd) }
        src.resume()
        peer = p
        var s = SystemStatus()
        s.isLocal = local
        setSystem(s)
        let scope = from.sin6_family == sa_family_t(AF_INET6) ? Net.scope(of: from) : 0
        pinGroup(scope != 0 ? scope : lastDiscoveryScope)
        _ = sendFrame(p, .keepAlive, [])
    }

    func peerReadable(_ p: Peer) {
        guard !p.closed else { return }
        var buf = [UInt8](repeating: 0, count: 64 * 1024)
        let n = recv(p.fd, &buf, buf.count, MSG_DONTWAIT)
        if n < 0 && (errno == EAGAIN || errno == EINTR) { return }
        guard n > 0 else {
            peerGone(p, n == 0 ? "SuperRack закрыл соединение" : "ошибка чтения: \(String(cString: strerror(errno)))")
            return
        }
        p.lastReceived = nowMs()
        p.buffer.append(contentsOf: buf[0..<n])
        do {
            let used = try parseFrames(p)
            p.buffer.removeFirst(used)
        } catch {
            let text = (error as? SocketError)?.text ?? "\(error)"
            let head = p.buffer.prefix(24).map { String(format: "%02x", $0) }.joined(separator: " ")
            peerGone(p, text == "bye" ? "SuperRack прислал BYE" : "не разобрано сообщение SuperRack (\(text)), начало: \(head)")
        }
    }

    func peerGone(_ p: Peer, _ reason: String) {
        let wasCurrent = peer === p
        closePeer(p, notify: false)
        guard wasCurrent else { return }
        onDiagnostic?("связь прервана: \(reason); была \(nowMs() - p.openedAt) мс")
        peer = nil
        replyTimeout?.cancel()
        dropPending()
        racks = []
        onRacks?([])
        setSystem(SystemStatus())
        unpinGroup()
        setStatus(L("SuperRack отключился, ожидание…", "SuperRack disconnected, waiting…"), .waiting)
    }

    func closePeer(_ p: Peer, notify: Bool) {
        guard !p.closed else { return }
        p.closed = true
        p.ready = false
        if peer === p { setReady(false) }
        p.source.cancel()
    }

    func parseFrames(_ p: Peer) throws -> Int {
        let b = p.buffer
        var pos = 0
        while b.count - pos >= 16 {
            guard Array(b[pos..<(pos + 8)]) == Self.magic else { throw SocketError(text: "ProLink stream out of sync") }
            let type = readU32(b, pos + 8)
            let field = Int(readU32(b, pos + 12))

            if type == FrameType.hello.rawValue {
                // HELLO carries a fixed parameter (500) where other frames carry their length.
                guard b.count - pos >= 44 else { break }
                let nameLength = Int(readU32(b, pos + 40))
                guard nameLength <= 1024 else { throw SocketError(text: "ProLink HELLO name too long") }
                guard b.count - pos >= 44 + nameLength else { break }
                p.name = String(decoding: b[(pos + 44)..<(pos + 44 + nameLength)], as: UTF8.self)
                pos += 44 + nameLength

                _ = sendFrameRaw(p, hello())
                _ = sendFrame(p, .keepAlive, [])
                p.ready = true
                setReady(true)
                setStatus(L("подключён — ", "connected — ") + p.name, .online)
                dropPending()
                if claimTouchAndTurn { pending.append(Command(name: "OwnTouchAndTurnControl", args: [])) }
                pending.append(Command(name: "GetSessionDirectoryPath", args: [], quiet: true))
                pump()
                continue
            }

            guard field <= Self.maxFrameLength else { throw SocketError(text: "ProLink frame too large") }
            guard b.count - pos >= 16 + field else { break }
            let body = Data(b[(pos + 16)..<(pos + 16 + field)])
            pos += 16 + field

            if type == FrameType.osc.rawValue, let msg = OscMessage.decode(body) {
                handle(msg)
            } else if type == FrameType.bye.rawValue {
                throw SocketError(text: "bye")
            }
        }
        return pos
    }

    func handle(_ msg: OscMessage) {
        // The prefix may lack its leading slash ("waves.com/remote/GiveOperationMode").
        var name = msg.address
        if name.hasPrefix("/") { name.removeFirst() }
        if name.hasPrefix(Self.prefix.dropFirst()) { name = String(name.dropFirst(Self.prefix.count - 1)) }
        if trafficIncludesPolls || !Self.quietNames.contains(name) { onTraffic?(msg, false) }
        switch name {
        case "NotifyRacksConfigChanged":
            racks = Self.parseRacks(msg.args)
            onRacks?(racks)
        case "GiveRackInfo":
            // id, then the same racks as NotifyRacksConfigChanged (all of them for GetRacksInfo(-1)).
            if case .int(let id)? = msg.args.first { replyArrived(id) }
            racks = Self.parseRacks(msg.args)
            onRacks?(racks)
        case "ResultCommand":
            guard msg.args.count >= 2, case .int(let id) = msg.args[0], case .int(let err) = msg.args[1] else { break }
            replyArrived(id, ok: err == 0)
            var text: String?
            if msg.args.count > 2, case .string(let s) = msg.args[2] { text = s }
            if let failure = Self.failure(err, text) { onCommandFailed?(failure) }
        case "GiveSessionDirtyState":
            if msg.args.count >= 2, case .int(let id) = msg.args[0], case .bool(let dirty) = msg.args[1] {
                replyArrived(id)
                var s = system
                s.sessionDirty = dirty
                setSystem(s)
            }
        case "GiveCurrentSnapshotNumber":
            if msg.args.count >= 2, case .int(let id) = msg.args[0], case .int(let n) = msg.args[1] {
                replyArrived(id)
                let since = recalling.map { nowMs() - $0.atMs } ?? .max
                guard Self.takeCurrentSnapshot(Int(n), recalling: recalling?.index, sinceRecallMs: since) else { return }
                if recalling?.index == Int(n) || since >= Self.recallSettleMs { recalling = nil }
                var s = system
                // Recalled from SuperRack's window or another controller.
                if let old = s.currentSnapshot, old != Int(n) {
                    refreshRacks()
                    pump()
                }
                s.currentSnapshot = Int(n)
                setSystem(s)
            }
        case "GiveSessionDirectoryPath":
            if msg.args.count >= 2, case .int(let id) = msg.args[0], case .string(let path) = msg.args[1] {
                replyArrived(id)
                var s = system
                s.sessionDirectory = path
                setSystem(s)
            }
        // Pushed by SuperRack without a request: the first argument is the state itself.
        case "NotifySessionDirty", "NotifySnapshotDirty", "NotifyIOBoxStatus", "NotifySGSStatus":
            guard case .bool(let on)? = msg.args.first else { break }
            var s = system
            switch name {
            case "NotifySessionDirty": s.sessionDirty = on
            case "NotifySnapshotDirty": s.snapshotDirty = on
            case "NotifyIOBoxStatus": s.ioBoxOk = on
            default: s.serverOk = on
            }
            setSystem(s)
        case "GiveListOfSnapshot":
            // id, count, then (index, name) per snapshot.
            if case .int(let id)? = msg.args.first {
                replyArrived(id)
                var list: [Snapshot] = []
                var i = 2
                while i + 1 < msg.args.count {
                    if case .int(let index) = msg.args[i], case .string(let name) = msg.args[i + 1] {
                        list.append(Snapshot(index: Int(index), name: name))
                    }
                    i += 2
                }
                var s = system
                s.snapshots = list
                setSystem(s)
            }
        default:
            // Get* requests are answered with Give* carrying the request id first.
            if name.hasPrefix("Give"), case .int(let id)? = msg.args.first { replyArrived(id) }
        }
    }

    /// What to show for a failed ResultCommand, or nil when there is nothing to report. A plugin
    /// step past the first or last slot moves nothing, goes unanswered, and some 10 s later SuperRack
    /// reports its own timeout: "Request /waves.com/remote/NavigatePlugin ID = 99 failed, got timeout."
    static func failure(_ err: Int32, _ text: String?) -> CommandFailure? {
        guard err != 0 else { return nil }
        let address = text?.split(separator: " ").first { $0.contains(prefix.dropFirst()) }
        let command = address.map { String($0.split(separator: "/").last ?? $0) }
        if err == 1, command == "NavigatePlugin", text?.contains("got timeout") == true { return nil }
        let shown = command ?? L("команда", "command")
        return CommandFailure(command: command, code: err,
                              message: L("\(shown): \(errorText(err)) (код \(err))", "\(shown): \(errorText(err)) (code \(err))"))
    }

    /// Meaning of `err` in ResultCommand: the order of the error names,
    /// confirmed for 2, 5, 8, 9 and 39.
    public static func errorText(_ code: Int32) -> String {
        switch code {
        case 1: return L("общая ошибка", "general error")
        case 2: return L("нет Rack с таким входом", "no rack with that input")
        case 3: return L("неверный элемент управления", "invalid control")
        case 4: return L("не поддерживается", "not supported")
        case 5: return L("вне допустимого диапазона", "out of range")
        case 6: return L("не реализовано в SuperRack", "not implemented in SuperRack")
        case 7: return L("сессия не загрузилась", "the session did not load")
        case 8: return L("эта сессия уже загружена", "this session is already loaded")
        case 9: return L("неверные данные", "invalid data")
        case 10...30: return L("ошибка зеркалирования", "mirroring error")
        case 39: return L("файл сессии не найден", "session file not found")
        default: return L("неизвестная ошибка", "unknown error")
        }
    }

    /// NotifyRacksConfigChanged / GiveRackInfo (after its id): count, then per rack
    /// [index name inputs outputs inFormat outFormat firstIn firstOut mute in sgGroup].
    public static func parseRacks(_ args: [OscArg]) -> [RackInfo] {
        var result: [RackInfo] = []
        var item: [OscArg]?
        for a in args {
            switch a {
            case .arrayOpen:
                item = []
            case .arrayClose:
                if let it = item, it.count >= 8,
                   case .int(let index) = it[0], case .string(let name) = it[1],
                   case .int(let inputs) = it[2], case .int(let outputs) = it[3],
                   case .int(let first) = it[6], case .int(let firstOut) = it[7] {
                    result.append(RackInfo(index: Int(index), name: name, firstInput: Int(first),
                                           inputs: Int(inputs), outputs: Int(outputs), firstOutput: Int(firstOut)))
                }
                item = nil
            default:
                item?.append(a)
            }
        }
        return result
    }

    // ---------------------------------------------------------------- framing

    func sendFrame(_ p: Peer, _ type: FrameType, _ payload: [UInt8]) -> Bool {
        var d = Data(Self.magic)
        d.appendBE(type.rawValue)
        d.appendBE(UInt32(payload.count))
        d.append(contentsOf: payload)
        return sendFrameRaw(p, [UInt8](d))
    }

    func sendFrameRaw(_ p: Peer, _ bytes: [UInt8]) -> Bool {
        guard !p.closed else { return false }
        var off = 0
        while off < bytes.count {
            let n = bytes[off...].withUnsafeBytes { Darwin.send(p.fd, $0.baseAddress, $0.count, 0) }
            if n < 0 && errno == EINTR { continue }
            if n <= 0 {
                peerGone(p, "ошибка отправки: \(String(cString: strerror(errno)))")
                return false
            }
            off += n
        }
        return true
    }

    func hello() -> [UInt8] {
        let nameBytes = Array(name.utf8)
        var d = Data(Self.magic)
        d.appendBE(FrameType.hello.rawValue)
        d.appendBE(Self.helloParam)
        d.append(contentsOf: Self.helloHeader)
        d.append(contentsOf: deviceId)
        d.appendBE(UInt32(nameBytes.count))
        d.append(contentsOf: nameBytes)
        return [UInt8](d)
    }
}

extension Array where Element == UInt8 {
    /// 32 hex digits ↔ 16-byte ProLink device id.
    public init?(hex: String) {
        let s = hex.filter { $0.isHexDigit }
        guard s.count % 2 == 0 else { return nil }
        var out: [UInt8] = []
        var i = s.startIndex
        while i < s.endIndex {
            let j = s.index(i, offsetBy: 2)
            guard let v = UInt8(s[i..<j], radix: 16) else { return nil }
            out.append(v)
            i = j
        }
        self = out
    }

    public var hex: String { map { String(format: "%02x", $0) }.joined() }
}
