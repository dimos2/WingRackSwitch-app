import Foundation

/// Daily text log for debugging sessions at the console: app events and the messages the app acts
/// on (everything the monitor shows with the verbose log). Stays on this computer, nothing is sent anywhere.
public final class FileLog: @unchecked Sendable {
    // A day of fader moves must not fill the disk.
    static let maxFileBytes: UInt64 = 50 * 1024 * 1024

    public static var folder: URL {
        FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Logs/WingRackSwitch", isDirectory: true)
    }

    let q = DispatchQueue(label: "WingRackSwitch.FileLog", qos: .utility)
    let lock = NSLock()
    var _enabled: Bool
    var _verbose = false
    var handle: FileHandle?
    var day = ""
    var size: UInt64 = 0
    var capped = false
    let dayFormat: DateFormatter
    let timeFormat: DateFormatter

    public init(enabled: Bool, retentionDays: Int) {
        _enabled = enabled
        dayFormat = DateFormatter()
        dayFormat.locale = Locale(identifier: "en_US_POSIX")
        dayFormat.dateFormat = "yyyy-MM-dd"
        timeFormat = DateFormatter()
        timeFormat.locale = Locale(identifier: "en_US_POSIX")
        timeFormat.dateFormat = "HH:mm:ss.SSS"
        q.async { Self.deleteOld(retentionDays) }
    }

    public var enabled: Bool {
        get {
            lock.lock()
            defer { lock.unlock() }
            return _enabled
        }
        set {
            lock.lock()
            _enabled = newValue
            lock.unlock()
        }
    }

    /// Every WING message and SuperRack reply goes to the file, not only what the app acts on.
    /// Kept here, readable from any thread, since the network queues ask for it.
    public var verbose: Bool {
        get {
            lock.lock()
            defer { lock.unlock() }
            return _verbose
        }
        set {
            lock.lock()
            _verbose = newValue
            lock.unlock()
        }
    }

    /// A line stamped `at` (when the message arrived), or now.
    public func write(_ source: String, _ text: String, at: Date = Date()) {
        guard enabled else { return }
        q.async { self.append(at, source, text) }
    }

    /// Waits for queued lines to reach the disk.
    public func flush() {
        q.sync { try? handle?.synchronize() }
    }

    func append(_ time: Date, _ source: String, _ text: String) {
        let today = dayFormat.string(from: time)
        if handle == nil || today != day {
            try? handle?.close()
            handle = open(today)
            day = today
            capped = false
        }
        guard let h = handle else { return }
        if size > Self.maxFileBytes {
            if !capped { writeLine(h, "… журнал за день достиг 50 МБ, дальше сегодня не пишется") }
            capped = true
            return
        }
        let padded = source.count < 12 ? source + String(repeating: " ", count: 12 - source.count) : source
        writeLine(h, "\(timeFormat.string(from: time))  \(padded)  \(text)")
    }

    func writeLine(_ h: FileHandle, _ line: String) {
        let data = Data((line + "\n").utf8)
        do {
            try h.write(contentsOf: data)
            size += UInt64(data.count)
        } catch {
            // Disk full or file gone: drop this line and reopen on the next one.
            try? h.close()
            handle = nil
        }
    }

    func open(_ day: String) -> FileHandle? {
        let fm = FileManager.default
        try? fm.createDirectory(at: Self.folder, withIntermediateDirectories: true)
        let url = Self.folder.appendingPathComponent("\(day).log")
        if !fm.fileExists(atPath: url.path) { fm.createFile(atPath: url.path, contents: nil) }
        guard let h = try? FileHandle(forWritingTo: url) else { return nil }
        size = (try? h.seekToEnd()) ?? 0
        return h
    }

    static func deleteOld(_ retentionDays: Int) {
        let fm = FileManager.default
        guard let files = try? fm.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.contentModificationDateKey]) else { return }
        let cutoff = Date().addingTimeInterval(-Double(retentionDays) * 86400)
        for f in files where f.pathExtension == "log" {
            if let m = try? f.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate, m < cutoff {
                try? fm.removeItem(at: f)
            }
        }
    }
}
