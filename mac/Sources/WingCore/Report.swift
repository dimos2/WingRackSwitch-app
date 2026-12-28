import Foundation

/// A zip to send after a gig: the logs of the last two days (a show may run past midnight),
/// config.json and info.txt with the versions and the state of both links.
public enum Report {
    static let logFiles = 2

    /// Writes the zip to the desktop and returns it.
    static func create(info: String) throws -> URL {
        let fm = FileManager.default
        let stamp = DateFormatter()
        stamp.locale = Locale(identifier: "en_US_POSIX")
        stamp.dateFormat = "yyyy-MM-dd-HHmm"
        let name = "WingRackSwitch-report-\(stamp.string(from: Date()))"
        let desktop = fm.urls(for: .desktopDirectory, in: .userDomainMask)[0]
        let zip = desktop.appendingPathComponent(name + ".zip")

        // Gathered in a temporary folder, then zipped by ditto as Finder's "Compress" does.
        let work = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        let folder = work.appendingPathComponent(name, isDirectory: true)
        let logs = folder.appendingPathComponent("logs", isDirectory: true)
        try fm.createDirectory(at: logs, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: work) }
        for log in latestLogs() {
            try fm.copyItem(at: log, to: logs.appendingPathComponent(log.lastPathComponent))
        }
        if fm.fileExists(atPath: AppConfig.fileURL.path) {
            try fm.copyItem(at: AppConfig.fileURL, to: folder.appendingPathComponent("config.json"))
        }
        try Data(info.utf8).write(to: folder.appendingPathComponent("info.txt"))

        try? fm.removeItem(at: zip)
        let ditto = Process()
        ditto.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        ditto.arguments = ["-c", "-k", "--norsrc", "--noextattr", "--noqtn", "--keepParent", folder.path, zip.path]
        try ditto.run()
        ditto.waitUntilExit()
        guard ditto.terminationStatus == 0 else {
            throw NSError(domain: "WingRackSwitch", code: Int(ditto.terminationStatus),
                          userInfo: [NSLocalizedDescriptionKey: "ditto: код \(ditto.terminationStatus)"])
        }
        return zip
    }

    static func latestLogs() -> [URL] {
        let files = (try? FileManager.default.contentsOfDirectory(at: FileLog.folder, includingPropertiesForKeys: nil)) ?? []
        return Array(files.filter { $0.pathExtension == "log" }
            .sorted { $0.lastPathComponent > $1.lastPathComponent }
            .prefix(logFiles))
    }

    /// "Ключ: значение" lines for info.txt; empty values are left out.
    static func info(_ lines: [(String, String?)]) -> String {
        lines.compactMap { key, value in
            guard let v = value, !v.isEmpty else { return nil }
            return "\(key): \(v)"
        }.joined(separator: "\n") + "\n"
    }
}
