import Foundation

/// Один эффект в FXCHAIN. Номера строк — индексы в массиве строк файла.
final class RppFX {
    var start: Int          // строка BYPASS
    var end: Int            // первая строка после эффекта
    var vstLine: Int
    var b64Start: Int
    var b64End: Int         // строка ">" закрывающая блок <VST
    var title: String
    var waves: WavesState?
    var blob: VST3Blob?

    init(start: Int, end: Int, vstLine: Int, b64Start: Int, b64End: Int, title: String) {
        self.start = start; self.end = end; self.vstLine = vstLine
        self.b64Start = b64Start; self.b64End = b64End; self.title = title
    }
}

struct RppChain {
    var open: Int
    var close: Int
    var fx: [RppFX]
    var wavesFX: [RppFX] { fx.filter { $0.waves != nil } }
}

final class RppTrack: Identifiable {
    let id = UUID()
    /// REAPER's own "{GUID}" of the track, the same after it is moved or renamed; "" for the master.
    var guid = ""
    var name: String
    var isMaster: Bool
    var start: Int          // строка <TRACK (-1 для мастера)
    var end: Int            // строка ">" трека
    var chain: RppChain?
    /// The recording input is a stereo pair; nil without an audio input or on input 0, which REAPER
    /// also gives to tracks that never record (buses, reverbs).
    var stereoInput: Bool?

    init(name: String, isMaster: Bool, start: Int, end: Int, chain: RppChain?) {
        self.name = name; self.isMaster = isMaster; self.start = start; self.end = end; self.chain = chain
    }
    var wavesStates: [WavesState] { chain?.wavesFX.compactMap { $0.waves } ?? [] }
}

struct LineEdit {
    var start: Int
    var end: Int            // не включительно
    var lines: [String]
}

enum Rpp {
    static func blockEnd(_ lines: [String], _ i: Int) -> Int {
        var depth = 0
        for j in i..<lines.count {
            let s = lines[j].trimmed
            if s.hasPrefix("<") { depth += 1 } else if s == ">" { depth -= 1; if depth == 0 { return j } }
        }
        return lines.count - 1
    }

    static func unquote(_ s: String) -> String {
        let s = s.trimmed
        if s.count >= 2, let f = s.first, f == s.last, "\"'`".contains(f) { return String(s.dropFirst().dropLast()) }
        return s
    }

    static func quote(_ s: String) -> String {
        for q in ["\"", "'", "`"] where !s.contains(q) { return q + s + q }
        return "\"" + s.replacingOccurrences(of: "\"", with: "'") + "\""
    }

    static let fxTags: Set<String> = ["<VST", "<AU", "<JS", "<DX", "<CLAP", "<LV2", "<CONTAINER", "<VIDEO_EFFECT"]

    /// Разобрать эффекты между open и close (open — строка <FXCHAIN / <MASTERFXLIST).
    static func parseChain(_ lines: [String], open: Int, close: Int, owner: String, warnings: inout [String]) -> RppChain {
        var fx: [RppFX] = []
        var pendingBypass: Int? = nil
        var j = open + 1
        while j < close {
            let s = lines[j].trimmed
            if s.hasPrefix("BYPASS ") {
                if let last = fx.last, last.end == -1 { last.end = j }
                pendingBypass = j
            } else if s.hasPrefix("<") {
                let e = blockEnd(lines, j)
                let tag = String(s.prefix(while: { $0 != " " }))
                if let b = pendingBypass, fxTags.contains(tag) {
                    pendingBypass = nil
                    let title = reFirst("\"([^\"]*)\"", s) ?? s
                    let f = RppFX(start: b, end: -1, vstLine: j, b64Start: j + 1, b64End: e, title: title)
                    fx.append(f)
                    if s.hasPrefix("<VST \"VST3:") && s.contains("(Waves)") {
                        let b64 = (j + 1..<e).map { lines[$0].trimmed }
                        if let blob = VST3Blob(lines: b64), let comp = blob.component,
                           let (cc, xml, intByp) = WavesComponent.parse(comp) {
                            let byp = lines[b].trimmed.split(separator: " ").dropFirst().first == "1"
                            f.blob = blob
                            f.waves = WavesState(cc: cc, xml: xml, bypass: byp || intByp, presetName: blob.presetName)
                        } else {
                            warnings.append(L("\(owner): не прочитан \(title)", "\(owner): could not read \(title)"))
                        }
                    } else if s.contains("Waves") {
                        warnings.append(L("\(owner): \(title) — нужна VST3-версия Waves, пропущено", "\(owner): \(title) — needs the Waves VST3 version, skipped"))
                    }
                }
                j = e
            }
            j += 1
        }
        if let last = fx.last, last.end == -1 { last.end = close }
        // эффекты, после которых сразу шёл следующий BYPASS, уже закрыты; остальные — до close
        for f in fx where f.end == -1 { f.end = close }
        return RppChain(open: open, close: close, fx: fx)
    }
}

/// Проект REAPER (.RPP) или пустой новый проект.
final class RppProject {
    var url: URL?
    /// The text as read, to notice that REAPER has saved the file since.
    let source: String
    var lines: [String]
    var tracks: [RppTrack] = []
    var warnings: [String] = []

    init(url: URL?, text: String) {
        self.url = url
        source = text
        var ls = text.components(separatedBy: "\n").map { $0.hasSuffix("\r") ? String($0.dropLast()) : $0 }
        while let l = ls.last, l.trimmed.isEmpty { ls.removeLast() }
        self.lines = ls
        parse()
    }

    static func empty() -> RppProject {
        RppProject(url: nil, text: "<REAPER_PROJECT 0.1 \"7.0\" 0\n  SAMPLERATE 48000 0 0\n>\n")
    }

    static func load(_ url: URL) throws -> RppProject {
        RppProject(url: url, text: try read(url))
    }

    static func read(_ url: URL) throws -> String {
        let data = try Data(contentsOf: url)
        return String(data: data, encoding: .utf8) ?? String(decoding: data, as: UTF8.self)
    }

    /// The file on disk is no longer the one read: writing this project would drop what was saved since.
    func changedOnDisk() throws -> Bool {
        guard let url = url, FileManager.default.fileExists(atPath: url.path) else { return false }
        return try Self.read(url) != source
    }

    var master: RppTrack { tracks.first(where: { $0.isMaster })! }
    var normalTracks: [RppTrack] { tracks.filter { !$0.isMaster } }

    private func parse() {
        tracks = []
        warnings = []
        let masterTrack = RppTrack(name: "MASTER", isMaster: true, start: -1, end: -1, chain: nil)
        var depth = 0
        var i = 0
        while i < lines.count {
            let s = lines[i].trimmed
            if depth == 1 && s.hasPrefix("<TRACK") {
                let end = Rpp.blockEnd(lines, i)
                let t = RppTrack(name: "", isMaster: false, start: i, end: end, chain: nil)
                t.guid = String(s.dropFirst(6)).trimmed
                var d = 0
                var j = i
                while j <= end {
                    let x = lines[j].trimmed
                    if d == 1 && x.hasPrefix("NAME ") && t.name.isEmpty { t.name = Rpp.unquote(String(x.dropFirst(5))) }
                    if d == 1 && x.hasPrefix("REC ") {
                        let f = x.split(separator: " ")
                        if f.count > 2, let input = Int(f[2]), input != 0 { t.stereoInput = ReaperBuild.output(input: input)?.stereo }
                    }
                    if d == 1 && x == "<FXCHAIN" {
                        let ce = Rpp.blockEnd(lines, j)
                        t.chain = Rpp.parseChain(lines, open: j, close: ce, owner: t.name.isEmpty ? L("Дорожка", "Track") : t.name, warnings: &warnings)
                        j = ce
                        j += 1
                        continue
                    }
                    if x.hasPrefix("<") { d += 1 } else if x == ">" { d -= 1 }
                    j += 1
                }
                if t.name.isEmpty { t.name = "Track \(tracks.count + 1)" }
                tracks.append(t)
                i = end + 1
                continue
            }
            if depth == 1 && s == "<MASTERFXLIST" {
                let end = Rpp.blockEnd(lines, i)
                masterTrack.chain = Rpp.parseChain(lines, open: i, close: end, owner: "MASTER", warnings: &warnings)
                i = end + 1
                continue
            }
            if s.hasPrefix("<") { depth += 1 } else if s == ">" { depth -= 1 }
            i += 1
        }
        tracks.insert(masterTrack, at: 0)
    }

    // MARK: - Изменения

    /// Поставить плагины на дорожку: при том же составе — только настройки, иначе замена плагинов Waves.
    func edits(for track: RppTrack, states: [WavesState], catalog: WavesCatalog) -> (edits: [LineEdit], onlySettings: Bool) {
        let wf = track.chain?.wavesFX ?? []
        if wf.count == states.count && zip(wf, states).allSatisfy({ $0.waves!.cc == $1.cc }) && !wf.isEmpty {
            var e: [LineEdit] = []
            for (f, st) in zip(wf, states) {
                guard let blob = f.blob else { continue }
                let ind = lines[f.b64Start].leadingWhitespace
                let nb = blob.withComponent(WavesComponent.build(st), presetName: st.presetName)
                e.append(LineEdit(start: f.b64Start, end: f.b64End, lines: nb.lines().map { ind + $0 }))
                var parts = lines[f.start].trimmed.split(separator: " ").map(String.init)
                if parts.count > 1 { parts[1] = st.bypass ? "1" : "0" }
                e.append(LineEdit(start: f.start, end: f.start + 1, lines: [lines[f.start].leadingWhitespace + parts.joined(separator: " ")]))
            }
            return (e, true)
        }
        var new: [String] = []
        for st in states { new += catalog.fxLines(st) ?? [] }
        if let ch = track.chain {
            if let first = wf.first {
                var e = [LineEdit(start: first.start, end: first.end, lines: new)]
                for f in wf.dropFirst() { e.append(LineEdit(start: f.start, end: f.end, lines: [])) }
                return (e, false)
            }
            return ([LineEdit(start: ch.close, end: ch.close, lines: new)], false)
        }
        if track.isMaster {
            let block = ["<MASTERFXLIST", "SHOW 0", "LASTSEL 0", "DOCKED 0"] + new + [">"]
            let at = lines.firstIndex(where: { $0.trimmed.hasPrefix("<TRACK") }) ?? (lines.count - 1)
            return ([LineEdit(start: at, end: at, lines: block)], false)
        }
        let block = ["<FXCHAIN", "SHOW 0", "LASTSEL 0", "DOCKED 0"] + new + [">"]
        var at = track.end
        var d = 0
        for j in track.start...track.end {
            let x = lines[j].trimmed
            if d == 1 && x.hasPrefix("<ITEM") { at = j; break }
            if x.hasPrefix("<") { d += 1 } else if x == ">" { d -= 1 }
        }
        return ([LineEdit(start: at, end: at, lines: block)], false)
    }

    func newTrackLines(name: String, states: [WavesState], catalog: WavesCatalog) -> [String] {
        var out = ["<TRACK {\(UUID().uuidString)}", "NAME " + Rpp.quote(name), "NCHAN 2",
                   "TRACKID {\(UUID().uuidString)}", "<FXCHAIN", "SHOW 0", "LASTSEL 0", "DOCKED 0"]
        for st in states { out += catalog.fxLines(st) ?? [] }
        out += [">", ">"]
        return out
    }

    /// Применить правки и новые дорожки, вернуть текст. Сам проект не меняется.
    func render(edits: [LineEdit], newTracks: [[String]]) -> String {
        var ls = lines
        for e in edits.sorted(by: { $0.start > $1.start }) {
            ls.replaceSubrange(e.start..<max(e.start, e.end), with: e.lines)
        }
        if !newTracks.isEmpty {
            let at = ls.lastIndex(where: { $0.trimmed == ">" }) ?? ls.count
            ls.insert(contentsOf: newTracks.flatMap { $0 }, at: at)
        }
        return ls.joined(separator: "\n") + "\n"
    }
}

// MARK: - .RfxChain

enum RfxChain {
    static func parse(_ text: String, name: String, warnings: inout [String]) -> [WavesState] {
        var ls = ["<TRACK", "<FXCHAIN"]
        ls += text.components(separatedBy: "\n").map { $0.hasSuffix("\r") ? String($0.dropLast()) : $0 }.filter { !$0.trimmed.isEmpty }
        ls += [">", ">"]
        let ch = Rpp.parseChain(ls, open: 1, close: ls.count - 2, owner: name, warnings: &warnings)
        return ch.wavesFX.compactMap { $0.waves }
    }

    static func text(_ states: [WavesState], catalog: WavesCatalog) -> String {
        states.flatMap { catalog.fxLines($0) ?? [] }.joined(separator: "\n") + "\n"
    }

    static var folder: URL { WavesCatalog.reaperDir.appendingPathComponent("FXChains/SuperRack") }
}
