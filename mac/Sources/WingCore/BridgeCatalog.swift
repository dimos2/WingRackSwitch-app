import Foundation

struct VST3Info {
    var uid: UInt32
    var guid: String
    var name: String    // "SSLChannel Mono (Waves)"
    var shell: String   // "WaveShell1-VST3 16.0.vst3"
    var version: Int
}

/// Какие плагины Waves знает REAPER, их короткие имена в SuperRack и mono/stereo-варианты.
final class WavesCatalog {
    private(set) var vst3: [String: VST3Info] = [:]
    var shortNames: [String: String] = [:]
    private(set) var groups: [String: [String]] = [:]
    private(set) var reaperIniFound = false

    static let reaperDir = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent("Library/Application Support/REAPER")

    init() {
        loadReaper()
        loadAlgXML()
    }

    private func loadReaper() {
        let fm = FileManager.default
        var shells: [String: String] = [:]
        let norm = { (s: String) in s.lowercased().replacingOccurrences(of: "[ _\\-]", with: "", options: .regularExpression) }
        for d in ["/Library/Audio/Plug-Ins/VST3", fm.homeDirectoryForCurrentUser.path + "/Library/Audio/Plug-Ins/VST3"] {
            for f in (try? fm.contentsOfDirectory(atPath: d)) ?? [] { shells[norm(f)] = f }
        }
        let ini = WavesCatalog.reaperDir.appendingPathComponent("reaper-vstplugins64.ini")
        guard let text = (try? String(contentsOf: ini, encoding: .utf8)) ?? (try? String(contentsOf: ini, encoding: .isoLatin1)) else { return }
        reaperIniFound = true
        let re = try! NSRegularExpression(pattern: "^(WaveShell[^<=]*\\.vst3)<\\d+=[^,]*,(\\d+)\\{([0-9A-Fa-f]{32}),(.*)$")
        for raw in text.components(separatedBy: .newlines) {
            let line = raw.trimmed
            let ns = line as NSString
            guard let m = re.firstMatch(in: line, range: NSRange(location: 0, length: ns.length)) else { continue }
            let shell = ns.substring(with: m.range(at: 1))
            guard let uid = UInt32(ns.substring(with: m.range(at: 2))) else { continue }
            let guid = ns.substring(with: m.range(at: 3)).uppercased()
            let name = ns.substring(with: m.range(at: 4)).trimmed
            let cc = latin1(hexBytes(guid).sub(3, 7))
            var ver = 0
            if let v = reFirst("(\\d+)\\.(\\d+)\\.vst3$", shell, group: 1), let w = reFirst("(\\d+)\\.(\\d+)\\.vst3$", shell, group: 2) {
                ver = (Int(v) ?? 0) * 1000 + (Int(w) ?? 0)
            }
            if let cur = vst3[cc], cur.version >= ver { continue }
            vst3[cc] = VST3Info(uid: uid, guid: guid, name: name,
                                shell: shells[norm(shell)] ?? shell.replacingOccurrences(of: "_VST3_", with: "-VST3 "),
                                version: ver)
        }
    }

    private func loadAlgXML() {
        let fm = FileManager.default
        let root = "/Applications/Waves"
        for v in ((try? fm.contentsOfDirectory(atPath: root)) ?? []).sorted() where v.hasPrefix("Plug-Ins V") {
            let vdir = root + "/" + v
            for b in (try? fm.contentsOfDirectory(atPath: vdir)) ?? [] where b.hasSuffix(".bundle") {
                let ad = vdir + "/" + b + "/Contents/Resources/AlgXML"
                for x in (try? fm.contentsOfDirectory(atPath: ad)) ?? [] where x.hasSuffix(".xml") {
                    guard let t = try? String(contentsOfFile: ad + "/" + x, encoding: .utf8) else { continue }
                    for m in reAll("<cALGORITHM SubComp=\"([^\"]*)\">(.*?)</cALGORITHM>", t, options: .dotMatchesLineSeparators) {
                        let comps = m[1].split(separator: ",").map { String($0).trimmed }.filter { !$0.isEmpty }
                        let name = reFirst("<Name[^>]*>([^<]*)</Name>", m[2])
                        for c in comps {
                            groups[c] = comps
                            if let name = name, shortNames[c] == nil { shortNames[c] = name }
                        }
                    }
                }
            }
        }
    }

    enum Width { case mono, stereo, monoToStereo }

    func width(_ cc: String) -> Width? {
        guard let n = vst3[cc]?.name else { return nil }
        if n.contains("Mono/Stereo") || n.contains("Mono To Stereo") { return .monoToStereo }
        if n.contains(" Mono") { return .mono }
        if n.contains(" Stereo") { return .stereo }
        return nil
    }

    func variant(_ cc: String, want: Width) -> String {
        guard let w = width(cc), w != want else { return cc }
        for c in groups[cc] ?? [] where width(c) == want { return c }
        return cc
    }

    func shortName(_ cc: String) -> String {
        if let s = shortNames[cc] { return s }
        if let n = vst3[cc]?.name {
            var s = n.replacingOccurrences(of: " (Waves)", with: "")
            if let r = s.range(of: " Mono") ?? s.range(of: " Stereo") { s = String(s[..<r.lowerBound]) }
            return String(s.prefix(7))
        }
        return cc
    }

    func displayName(_ cc: String) -> String {
        if let n = vst3[cc]?.name { return n.replacingOccurrences(of: " (Waves)", with: "") }
        return shortNames[cc] ?? cc
    }

    // MARK: строки FX для FXCHAIN / .RfxChain
    func fxLines(_ st: WavesState) -> [String]? {
        guard let v = vst3[st.cc] else { return nil }
        let mono = width(st.cc) == .mono || width(st.cc) == .monoToStereo
        let blob = VST3Blob(uid: v.uid, ins: mono ? [1] : [1, 2], outs: mono ? [3, 2] : [1, 2],
                            component: WavesComponent.build(st), presetName: st.presetName)
        var out = ["BYPASS \(st.bypass ? 1 : 0) 0 0",
                   "<VST \"VST3: \(v.name)\" \"\(v.shell)\" 0 \"\" \(v.uid){\(v.guid)} \"\""]
        out += blob.lines()
        out += [">", "PRESETNAME \"\(st.presetName.replacingOccurrences(of: "\"", with: "'"))\"",
                "FLOATPOS 0 0 0 0", "FXID {\(UUID().uuidString)}", "WAK 0 0"]
        return out
    }
}
