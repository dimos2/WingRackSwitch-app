import Foundation

/// Полное состояние одного плагина Waves: XML (PresetChunkXMLTree) + bypass.
struct WavesState: Equatable {
    var cc: String          // 4CC компонента, напр. "SCHM"
    var xml: String
    var bypass: Bool
    var presetName: String

    init(cc: String, xml: String, bypass: Bool, presetName: String? = nil) {
        self.cc = cc
        self.xml = cleanXML(xml)
        self.bypass = bypass
        self.presetName = presetName ?? reFirst("<Preset Name=\"([^\"]*)\"", xml) ?? ""
    }

    var activeSetup: String { reFirst("<ActiveSetup>SETUP_([A-Z])</ActiveSetup>", xml) ?? "A" }

    func with(cc newCC: String) -> WavesState {
        guard newCC != cc else { return self }
        var s = self
        s.cc = newCC
        s.xml = reReplaceFirst("<PluginSubComp>[^<]*</PluginSubComp>", in: xml,
                               with: "<PluginSubComp>\(newCC)</PluginSubComp>")
        return s
    }
}

func cleanXML(_ s: String) -> String {
    var s = s
    while let c = s.last, c == "\0" || c.isWhitespace { s.removeLast() }
    return s
}

// MARK: - Состояние компонента Waves внутри VST3

enum WavesComponent {
    static let bypassTail = "<Bypass Version=\"1\" Bypass=\"0\" />\n"

    /// -> (4cc, xml, внутренний bypass)
    static func parse(_ c: [UInt8]) -> (String, String, Bool)? {
        guard c.count >= 28, c.sub(24, 28) == Array("XPst".utf8), let xl = c.be32(at: 20) else { return nil }
        let cc = latin1(c.sub(12, 16))
        let xml = utf8(c.sub(28, 28 + Int(xl)))
        let tail = utf8(c.sub(28 + Int(xl), c.count))
        return (cc, cleanXML(xml), tail.contains("Bypass=\"1\""))
    }

    static func build(_ st: WavesState) -> [UInt8] {
        let xml = Array((st.xml + "\n").utf8)
        var out: [UInt8] = []
        out.appendBE32(UInt32(28 + xml.count))
        out.appendBE32(3)
        out.appendBE32(1)
        out += latin1Bytes(st.cc)
        out += Array(("set" + st.activeSetup).utf8)
        out.appendBE32(UInt32(xml.count))
        out += Array("XPst".utf8)
        out += xml
        out += Array(bypassTail.utf8)
        return out
    }
}

// MARK: - VST3-блок в проекте REAPER (base64)

struct VST3Blob {
    var uid: UInt32
    var ins: [UInt64]
    var outs: [UInt64]
    var tail: [UInt8]
    var data: [UInt8]
    var footer: [UInt8]

    static let magic: UInt32 = 0xFEED5EEE

    init?(lines: [String]) {
        guard lines.count >= 3 else { return nil }
        let parts = lines.map(b64decode)
        let h = parts[0]
        guard let uid = h.le32(at: 0), let nin = h.le32(at: 8), nin < 64 else { return nil }
        var p = 12
        var ins: [UInt64] = []
        for _ in 0..<nin { guard let v = h.le64(at: p) else { return nil }; ins.append(v); p += 8 }
        guard let nout = h.le32(at: p), nout < 64 else { return nil }
        p += 4
        var outs: [UInt64] = []
        for _ in 0..<nout { guard let v = h.le64(at: p) else { return nil }; outs.append(v); p += 8 }
        self.uid = uid
        self.ins = ins
        self.outs = outs
        self.tail = Array(h.suffix(4))
        self.data = parts[1..<(parts.count - 1)].flatMap { $0 }
        self.footer = parts[parts.count - 1]
    }

    init(uid: UInt32, ins: [UInt64], outs: [UInt64], tail: [UInt8] = [0, 0, 0, 0], component: [UInt8], presetName: String) {
        self.uid = uid
        self.ins = ins
        self.outs = outs
        self.tail = tail
        var d: [UInt8] = []
        d.appendLE32(UInt32(component.count))
        d.appendLE32(1)
        d += component
        d += [UInt8](repeating: 0, count: 8)
        self.data = d
        self.footer = [0] + Array(presetName.utf8) + [0, 0, 0, 0, 0]
    }

    var component: [UInt8]? {
        guard let cs = data.le32(at: 0) else { return nil }
        return data.sub(8, 8 + Int(cs))
    }

    var presetName: String {
        let f = footer.dropFirst()
        return utf8(Array(f.prefix(while: { $0 != 0 })))
    }

    func withComponent(_ comp: [UInt8], presetName: String) -> VST3Blob {
        VST3Blob(uid: uid, ins: ins, outs: outs, tail: tail, component: comp, presetName: presetName)
    }

    func lines() -> [String] {
        var h: [UInt8] = []
        h.appendLE32(uid)
        h.appendLE32(Self.magic)
        h.appendLE32(UInt32(ins.count))
        for x in ins { h.appendLE64(x) }
        h.appendLE32(UInt32(outs.count))
        for x in outs { h.appendLE64(x) }
        h.appendLE32(UInt32(data.count))
        h.appendLE32(1)
        h += tail
        var out = [b64encode(h)]
        var i = 0
        while i < data.count {
            out.append(b64encode(data.sub(i, i + 96)))
            i += 96
        }
        out.append(b64encode(footer))
        return out
    }
}
