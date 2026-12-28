import Foundation

/// What SuperRack on this Mac remembers about the Assign of this utility and its open session.
/// SuperRack keeps the console vendor with the Assign, so a device once assigned as DiGiCo stays
/// DiGiCo (and locks snapshot and session saving in SuperRack's window) whatever the utility
/// announces later.
enum SuperRackPrefs {
    static var folder: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Preferences/Waves Preferences", isDirectory: true)
    }

    /// Vendor code SuperRack stored with the Assign of `deviceId` (0 WAVES, 1 DiGiCo, …); nil when
    /// this device is not assigned here or the preferences cannot be read.
    static func assignedVendor(deviceId: [UInt8]) -> Int? {
        guard let files = try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil) else { return nil }
        for url in files where url.lastPathComponent.hasSuffix(".Mixer.preferences") {
            guard let text = try? String(contentsOf: url, encoding: .utf8),
                  let vendor = assignedVendor(deviceId: deviceId, preferences: text) else { continue }
            return vendor
        }
        return nil
    }

    /// Session file SuperRack on this Mac opened or saved last ("" for a new session) and when its
    /// preferences were written; nil when they cannot be read. SuperRack updates it on every load and
    /// save, from its own window or over ProLink. SoundGrid and Performer keep a file each: `edition`
    /// picks one, nil takes the one written last.
    static func lastSession(edition: String? = nil) -> (path: String, written: Date)? {
        let keys: [URLResourceKey] = [.contentModificationDateKey]
        guard let files = try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: keys) else { return nil }
        let dated = files.filter { url in
            guard let e = Self.edition(ofFile: url.lastPathComponent) else { return false }
            return edition == nil || e == edition
        }
            .compactMap { url in (try? url.resourceValues(forKeys: Set(keys)).contentModificationDate).map { (url, $0) } }
        guard let (url, written) = dated.max(by: { $0.1 < $1.1 }),
              let text = try? String(contentsOf: url, encoding: .utf8),
              let path = lastSession(preferences: text) else { return nil }
        return (path, written)
    }

    /// "SPRK.Mixer SoundGrid.preferences", "SPRKP.Mixer.preferences".
    static func edition(ofFile name: String) -> String? {
        guard name.hasSuffix(".preferences"), name.contains(".Mixer") else { return nil }
        if name.hasPrefix("SPRKP.") { return "Performer" }
        return name.hasPrefix("SPRK.") ? "SoundGrid" : nil
    }

    static func lastSession(preferences: String) -> String? {
        guard let a = preferences.range(of: "<LastSessionName>"),
              let b = preferences.range(of: "</LastSessionName>", range: a.upperBound..<preferences.endIndex) else { return nil }
        return preferences[a.upperBound..<b.lowerBound]
            .replacingOccurrences(of: "&lt;", with: "<").replacingOccurrences(of: "&gt;", with: ">")
            .replacingOccurrences(of: "&quot;", with: "\"").replacingOccurrences(of: "&apos;", with: "'")
            .replacingOccurrences(of: "&amp;", with: "&")
    }

    /// Session name for `path` when it lies in SuperRack's session folder `directory`; nil otherwise.
    static func sessionName(_ path: String, in directory: String) -> String? {
        let url = URL(fileURLWithPath: path)
        guard url.pathExtension.lowercased() == "sprk",
              url.deletingLastPathComponent().standardizedFileURL.path == URL(fileURLWithPath: directory).standardizedFileURL.path else { return nil }
        return url.deletingPathExtension().lastPathComponent
    }

    /// The ProLink settings sit in the preferences as a hex-encoded XML preset.
    static func assignedVendor(deviceId: [UInt8], preferences: String) -> Int? {
        let uuid = deviceId.map { String(format: "%02x:", $0) }.joined()
        var rest = preferences[...]
        while let open = rest.range(of: "<Preset>"), let close = rest.range(of: "</Preset>", range: open.upperBound..<rest.endIndex) {
            let hex = rest[open.upperBound..<close.lowerBound]
            rest = rest[close.upperBound...]
            guard let bytes = [UInt8](hex: String(hex)) else { continue }
            let xml = String(decoding: bytes, as: UTF8.self)
            for console in xml.components(separatedBy: "<Console>").dropFirst() {
                guard console.lowercased().contains("<consoleuuid>\(uuid)</consoleuuid>"),
                      let a = console.range(of: "<ConsoleVendorId>"),
                      let b = console.range(of: "</ConsoleVendorId>", range: a.upperBound..<console.endIndex) else { continue }
                return Int(console[a.upperBound..<b.lowerBound].trimmingCharacters(in: .whitespaces))
            }
        }
        return nil
    }
}
