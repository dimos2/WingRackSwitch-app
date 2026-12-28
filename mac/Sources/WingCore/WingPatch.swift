import Foundation

/// The part of a WING patch the soundcheck needs: what feeds each output and what each input is
/// called. A scene file (.snap) holds it as JSON whose tree mirrors the OSC addresses
/// (`ae_data.io.out.MOD.4.grp` ↔ `/io/out/MOD/4/grp`), so a file and the live console fill the same model.
public struct WingPatch: Equatable {
    /// Where an output takes its signal: input group and number ("A", 17).
    public struct Source: Equatable, Hashable {
        public let group: String
        public let index: Int

        public init(_ group: String, _ index: Int) {
            self.group = group
            self.index = index
        }

        public var label: String { "\(group)\(index)" }
    }

    /// An input as the console names it: mode "M" or "ST" (the odd input of a stereo pair), colour 0…12.
    public struct Input: Equatable {
        public var name = ""
        public var mode = "M"
        public var color = 0

        public init(name: String = "", mode: String = "M", color: Int = 0) {
            self.name = name
            self.mode = mode
            self.color = color
        }
    }

    /// Output group → output number → source. Outputs fed from something other than an input
    /// (a bus send, a matrix) are left out.
    public var outputs: [String: [Int: Source]] = [:]
    /// Input group → input number → name, mode, colour.
    public var inputs: [String: [Int: Input]] = [:]

    /// An input channel's main source, and whether it listens to ALT instead.
    public struct Channel: Equatable {
        public var name = ""
        public var group = "OFF"
        public var input = 1
        public var altOn = false

        public init() {}

        public var source: Source? { WingPatch.inputGroups.contains(group) ? Source(group, input) : nil }
    }

    public var channels: [Int: Channel] = [:]
    public static let channelCount = 40

    public init() {}

    /// Groups an output can take an input from, as WING names them.
    public static let inputGroups: Set<String> = ["LCL", "AUX", "A", "B", "C", "SC", "USB", "CRD", "MOD", "PLAY", "AES", "USR", "OSC"]
    /// Output groups that carry the multitrack to the computer: module, expansion card, USB.
    public static let outputGroups = ["MOD", "CRD", "USB"]
    /// The largest output group (MOD and CRD have 64 outputs).
    public static let outputsPerGroup = 64

    public static func outputCount(_ group: String) -> Int { group == "USB" ? 48 : outputsPerGroup }

    public static func groupTitle(_ group: String) -> String {
        switch group {
        case "MOD": return "Module"
        case "CRD": return "ExpCrd"
        default: return group
        }
    }

    /// Reads the patch out of a WING scene file.
    public static func scene(_ data: Data) throws -> WingPatch {
        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let ae = root["ae_data"] as? [String: Any], let io = ae["io"] as? [String: Any] else {
            throw BridgeError(L("Это не сцена WING", "Not a WING scene"))
        }
        var p = WingPatch()
        for (group, value) in io["out"] as? [String: Any] ?? [:] {
            for (n, conn) in value as? [String: Any] ?? [:] {
                guard let out = Int(n), let c = conn as? [String: Any],
                      let g = c["grp"] as? String, let i = number(c["in"]) else { continue }
                p.setOutput(group, out, group: g, input: i)
            }
        }
        var linked: [Int] = []
        for (n, value) in ae["ch"] as? [String: Any] ?? [:] {
            guard let i = Int(n), let ch = value as? [String: Any], let inp = ch["in"] as? [String: Any] else { continue }
            if (ch["clink"] as? Bool) ?? ((number(ch["clink"]) ?? 0) != 0) { linked.append(i) }
            let conn = inp["conn"] as? [String: Any] ?? [:]
            let set = inp["set"] as? [String: Any] ?? [:]
            var c = Channel()
            c.name = ch["name"] as? String ?? ""
            c.group = conn["grp"] as? String ?? "OFF"
            c.input = number(conn["in"]) ?? 1
            c.altOn = (set["altsrc"] as? Bool) ?? ((number(set["altsrc"]) ?? 0) != 0)
            p.channels[i] = c
        }
        for (group, value) in io["in"] as? [String: Any] ?? [:] {
            for (n, info) in value as? [String: Any] ?? [:] {
                guard let i = Int(n), let d = info as? [String: Any] else { continue }
                p.inputs[group, default: [:]][i] = Input(name: d["name"] as? String ?? "", mode: d["mode"] as? String ?? "M",
                                                          color: number(d["col"]) ?? 0)
            }
        }
        // "Link Customization to Source": the console shows the source's name, not the channel's own.
        for i in linked {
            guard let c = p.channels[i] else { continue }
            p.channels[i]?.name = p.inputs[c.group]?[c.input]?.name ?? ""
        }
        return p
    }

    static func number(_ v: Any?) -> Int? {
        if let i = v as? Int { return i }
        if let d = v as? Double { return Int(d) }
        if let s = v as? String { return Int(s) }
        return nil
    }

    mutating func setOutput(_ outGroup: String, _ out: Int, group: String, input: Int) {
        if Self.inputGroups.contains(group) && input > 0 {
            outputs[outGroup, default: [:]][out] = Source(group, input)
        } else {
            outputs[outGroup]?[out] = nil
        }
    }

    // MARK: SoundGrid tracks

    /// The output group with the most outputs fed from inputs.
    public var outputGroup: String? {
        let counted = Self.outputGroups.map { ($0, outputs[$0]?.count ?? 0) }.filter { $0.1 > 0 }
        return counted.max { $0.1 < $1.1 }?.0
    }

    /// One REAPER track per SoundGrid output with a source; a stereo input (odd input in "ST" mode
    /// on two neighbouring outputs) makes one stereo track.
    public struct Track: Equatable {
        /// First SoundGrid output, the same number as the recording input of the driver.
        public let output: Int
        public let stereo: Bool
        public let name: String
        public let color: Int
        public let source: Source

        public var outputLabel: String { stereo ? "\(output)/\(output + 1)" : "\(output)" }
        public var sourceLabel: String { stereo ? "\(source.label)/\(source.index + 1)" : source.label }
    }

    public func tracks(_ group: String) -> [Track] {
        let outs = outputs[group] ?? [:]
        var out: [Track] = []
        var skip = Set<Int>()
        for k in outs.keys.sorted() where !skip.contains(k) {
            guard let src = outs[k] else { continue }
            let info = inputs[src.group]?[src.index] ?? Input()
            let pairNext = outs[k + 1] == Source(src.group, src.index + 1)
            let stereo = info.mode == "ST" && src.index % 2 == 1 && pairNext
            if stereo { skip.insert(k + 1) }
            let name = info.name.isEmpty ? src.label : info.name
            out.append(Track(output: k, stereo: stereo, name: name, color: info.color, source: src))
        }
        return out
    }
}

/// Reading the patch from the live console: questions to ask and how to file the answers.
public enum WingPatchQuery {
    public static func outputAddresses(_ group: String) -> [String] {
        (1...WingPatch.outputCount(group)).flatMap { ["/io/out/\(group)/\($0)/grp", "/io/out/\(group)/\($0)/in"] }
    }

    public static func channelAddresses() -> [String] {
        (1...WingPatch.channelCount).flatMap { n in
            ["/ch/\(n)/$name", "/ch/\(n)/in/conn/grp", "/ch/\(n)/in/conn/in", "/ch/\(n)/in/set/altsrc"]
        }
    }

    /// Name, mode and colour of each source; switching needs only the mode (mono or stereo).
    public static let inputFields = ["name", "mode", "col"]

    public static func inputAddresses(_ sources: Set<WingPatch.Source>, fields: [String] = inputFields) -> [String] {
        sources.sorted { ($0.group, $0.index) < ($1.group, $1.index) }
            .flatMap { s in fields.map { "/io/in/\(s.group)/\(s.index)/\($0)" } }
    }

    /// Builds the patch from answers by address.
    public static func patch(_ answers: [String: String]) -> WingPatch {
        var p = WingPatch()
        var conns: [String: [Int: (grp: String?, input: Int?)]] = [:]
        for (address, value) in answers {
            let parts = address.split(separator: "/").map(String.init)
            if parts.first == "ch", parts.count >= 3, let n = Int(parts[1]) {
                var c = p.channels[n] ?? WingPatch.Channel()
                switch parts.dropFirst(2).joined(separator: "/") {
                case "$name": c.name = value
                case "in/conn/grp": c.group = value
                case "in/conn/in": c.input = SoundcheckValue.int(value) ?? c.input
                case "in/set/altsrc": c.altOn = SoundcheckValue.normal(value) == "1"
                default: break
                }
                p.channels[n] = c
                continue
            }
            guard parts.count == 5, parts[0] == "io", let n = Int(parts[3]) else { continue }
            switch (parts[1], parts[4]) {
            case ("out", "grp"): conns[parts[2], default: [:]][n, default: (nil, nil)].grp = value
            case ("out", "in"): conns[parts[2], default: [:]][n, default: (nil, nil)].input = Int(value) ?? Double(value).map { Int($0) }
            case ("in", "name"): p.inputs[parts[2], default: [:]][n, default: WingPatch.Input()].name = value
            case ("in", "mode"): p.inputs[parts[2], default: [:]][n, default: WingPatch.Input()].mode = value
            case ("in", "col"): p.inputs[parts[2], default: [:]][n, default: WingPatch.Input()].color = Int(value) ?? Double(value).map { Int($0) } ?? 0
            default: break
            }
        }
        for (group, outs) in conns {
            for (n, c) in outs {
                if let g = c.grp, let i = c.input { p.setOutput(group, n, group: g, input: i) }
            }
        }
        return p
    }

    /// Inputs whose names and modes are asked next: what the outputs of `groups` take, and the
    /// inputs of those groups that channels listen to (one of them may be half of a stereo pair).
    public static func sources(_ answers: [String: String], groups: [String]) -> Set<WingPatch.Source> {
        let p = patch(answers)
        return Set(groups.flatMap { g in p.outputs[g].map { Array($0.values) } ?? [] })
            .union(p.channels.values.compactMap(\.source).filter { groups.contains($0.group) })
    }

    /// What a switching plan needs and the console has not answered; a channel's name is not needed.
    public static func missing(_ answers: [String: String]) -> [String] {
        let groups = WingPatch.outputGroups
        return (groups.flatMap(outputAddresses) + channelAddresses().filter { !$0.hasSuffix("/$name") }
                + inputAddresses(sources(answers, groups: groups), fields: ["mode"])).filter { answers[$0] == nil }
    }
}
