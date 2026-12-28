import Foundation

/// REAPER projects made from the WING patch: a new recording project, and the soundcheck copy of
/// a mix project in which every track plays to its own driver output instead of the master.
public enum ReaperBuild {
    /// REAPER's input number for SoundGrid output `k`: mono k−1, a stereo pair 1024+k−1.
    public static func input(output k: Int, stereo: Bool) -> Int { (stereo ? 1024 : 0) + k - 1 }

    /// The other way round; nil for MIDI and multichannel inputs.
    public static func output(input: Int) -> (output: Int, stereo: Bool)? {
        switch input {
        case 0..<1024: return (input + 1, false)
        case 1024..<2048: return (input - 1024 + 1, true)
        default: return nil
        }
    }

    /// Hardware output for driver output `k`: a stereo pair k−1, a mono output 1024+k−1.
    /// The same layout as the inputs; not yet checked against a project saved by REAPER.
    public static func hardwareOutput(_ k: Int, stereo: Bool) -> Int { (stereo ? 0 : 1024) + k - 1 }

    /// WING colours 1…12 as RGB.
    static let wingColors: [Int: (Int, Int, Int)] = [
        1: (103, 135, 180), 2: (30, 110, 220), 3: (40, 60, 170), 4: (0, 190, 190),
        5: (40, 180, 60), 6: (140, 170, 40), 7: (230, 200, 30), 8: (240, 140, 20),
        9: (220, 40, 40), 10: (240, 110, 100), 11: (230, 90, 180), 12: (150, 90, 200),
    ]

    /// REAPER's PEAKCOL for a WING colour, or nil for none.
    static func peakColor(_ wing: Int) -> Int? {
        guard let (r, g, b) = wingColors[wing] else { return nil }
        return 0x100_0000 | r | g << 8 | b << 16
    }

    /// A new project with a track per SoundGrid output: its name and colour from the console,
    /// recording from the driver input of the same number. Input monitoring stays off.
    public static func newProject(_ tracks: [WingPatch.Track], armed: Bool) -> String {
        var lines = ["<REAPER_PROJECT 0.1 \"7.0\" 0", "  SAMPLERATE 48000 0 0", "  MASTER_NCH 2 2", "  MASTERHWOUT 0 0 1 0 0 0 0 -1"]
        for t in tracks {
            lines.append("  <TRACK {\(UUID().uuidString)}")
            lines.append("    NAME " + Rpp.quote(t.name))
            if let c = peakColor(t.color) { lines.append("    PEAKCOL \(c)") }
            lines.append("    REC \(armed ? 1 : 0) \(input(output: t.output, stereo: t.stereo)) 0 0 0 0 0 0")
            lines.append("    NCHAN 2")
            lines.append("    MAINSEND 1 0")
            lines.append("    TRACKID {\(UUID().uuidString)}")
            lines.append("  >")
        }
        lines.append(">")
        return lines.joined(separator: "\n") + "\n"
    }

    /// What became of one track in the soundcheck copy.
    public struct CopyLine: Equatable {
        public let track: String
        /// Driver output the track plays to; nil when it got none.
        public let output: String?
        public let note: String
        public let warning: Bool
    }

    /// The soundcheck copy of a mix project: every track with recorded items plays to the driver
    /// output of the number it records from, nothing goes to the master, the master has no output,
    /// input monitoring and record arm are off. With a patch, each track's input is checked against it.
    /// `shift` moves every output by X−1: USB has no SuperRack between REAPER and the console to do it.
    /// An output past the group's last input (48 on USB) is left out.
    public static func soundcheckCopy(_ text: String, patch: [WingPatch.Track]?, shift: Int = 0, group: String = "MOD") -> (text: String, lines: [CopyLine]) {
        var lines = text.components(separatedBy: "\n").map { $0.hasSuffix("\r") ? String($0.dropLast()) : $0 }
        while let l = lines.last, l.trimmed.isEmpty { lines.removeLast() }
        var out: [String] = []
        var report: [CopyLine] = []
        var used: [Int: String] = [:]
        let byOutput = Dictionary((patch ?? []).map { ($0.output, $0) }, uniquingKeysWith: { a, _ in a })
        var i = 0
        var depth = 0
        while i < lines.count {
            let s = lines[i].trimmed
            if depth == 1 && s.hasPrefix("MASTERHWOUT") {
                // No master output: REAPER writes the bare keyword.
                if !out.contains(where: { $0.trimmed == "MASTERHWOUT" }) { out.append(lines[i].leadingWhitespace + "MASTERHWOUT") }
                i += 1
                continue
            }
            if depth == 1 && s.hasPrefix("<TRACK") {
                let end = Rpp.blockEnd(lines, i)
                let (block, line) = soundcheckTrack(Array(lines[i...end]), byOutput: patch == nil ? nil : byOutput, shift: shift, group: group, used: &used)
                out += block
                report.append(line)
                i = end + 1
                continue
            }
            if s.hasPrefix("<") { depth += 1 } else if s == ">" { depth -= 1 }
            out.append(lines[i])
            i += 1
        }
        let eol = text.contains("\r\n") ? "\r\n" : "\n"
        return (out.joined(separator: eol) + eol, report)
    }

    static func soundcheckTrack(_ block: [String], byOutput: [Int: WingPatch.Track]?, shift: Int, group: String, used: inout [Int: String]) -> ([String], CopyLine) {
        var lines = block
        var name = ""
        var input: Int?
        var hasItems = false
        var mainSend: Int?
        var depth = 0
        var drop = Set<Int>()
        for (j, raw) in lines.enumerated() {
            let s = raw.trimmed
            if depth == 1 {
                var f = s.split(separator: " ", omittingEmptySubsequences: true).map(String.init)
                switch f.first {
                case "NAME": name = Rpp.unquote(String(s.dropFirst(5)))
                case "REC" where f.count >= 4:
                    input = Int(f[2])
                    f[1] = "0"
                    f[3] = "0"
                    lines[j] = raw.leadingWhitespace + f.joined(separator: " ")
                case "MAINSEND" where f.count >= 2:
                    f[1] = "0"
                    lines[j] = raw.leadingWhitespace + f.joined(separator: " ")
                    mainSend = j
                case "HWOUT": drop.insert(j)
                default: break
                }
                if s.hasPrefix("<ITEM") { hasItems = true }
            }
            if s.hasPrefix("<") { depth += 1 } else if s == ">" { depth -= 1 }
        }
        if name.isEmpty { name = L("Без имени", "Untitled") }
        let indent = (lines.count > 1 ? lines[1].leadingWhitespace : "    ")
        var kept = lines.enumerated().filter { !drop.contains($0.offset) }.map(\.element)
        let at = mainSend.map { m in m + 1 - drop.filter { $0 < m }.count } ?? (kept.count - 1)

        guard hasItems else {
            if mainSend == nil { kept.insert(indent + "MAINSEND 0 0", at: kept.count - 1) }
            return (kept, CopyLine(track: name, output: nil, note: L("нет записи, без выхода", "no recording, no output"), warning: false))
        }
        guard let inp = input, let (k, stereo) = output(input: inp) else {
            return (kept, CopyLine(track: name, output: nil, note: L("вход не аудио, без выхода", "input is not audio, no output"), warning: true))
        }
        var notes: [String] = []
        var warning = false
        if let byOutput = byOutput {
            if let t = byOutput[k] {
                if t.stereo != stereo {
                    notes.append(t.stereo ? L("на пульте стерео", "stereo on the console") : L("на пульте моно", "mono on the console"))
                    warning = true
                }
                if Bridge.pairKey(t.name) != Bridge.pairKey(name) {
                    // Another name is most likely another channel: the project was recorded with a different patch.
                    notes.append(L("на пульте \(quoted(t.name))", "on the console \(quoted(t.name))"))
                    warning = true
                }
            } else {
                let place = group == "USB" ? "USB" : "SoundGrid"
                notes.append(L("выход \(place) \(k) без источника", "\(place) output \(k) has no source"))
                warning = true
            }
        }
        let played = k + shift
        let label = stereo ? "\(played)/\(played + 1)" : "\(played)"
        let count = WingPatch.outputCount(group)
        if played + (stereo ? 1 : 0) > count {
            if mainSend == nil { kept.insert(indent + "MAINSEND 0 0", at: kept.count - 1) }
            notes.append(L("выход \(label) за пределами 1…\(count), без выхода", "output \(label) is outside 1…\(count), no output"))
            return (kept, CopyLine(track: name, output: nil, note: notes.joined(separator: ", "), warning: true))
        }
        if let other = used[k] {
            notes.append(L("тот же выход, что у \(quoted(other))", "same output as \(quoted(other))"))
            warning = true
        } else {
            used[k] = name
        }
        let hw = indent + "HWOUT \(hardwareOutput(played, stereo: stereo)) 0 1 0 0 0 0 -1:U -1"
        if mainSend == nil {
            kept.insert(contentsOf: [indent + "MAINSEND 0 0", hw], at: kept.count - 1)
        } else {
            kept.insert(hw, at: at)
        }
        return (kept, CopyLine(track: name, output: label, note: notes.joined(separator: ", "), warning: warning))
    }

    /// "1.11.rpp" → "1.11 Soundcheck.rpp" next to it.
    public static func soundcheckURL(for project: URL) -> URL {
        project.deletingLastPathComponent()
            .appendingPathComponent(project.deletingPathExtension().lastPathComponent + L(" Soundcheck", " soundcheck"))
            .appendingPathExtension(project.pathExtension.isEmpty ? "rpp" : project.pathExtension)
    }
}
