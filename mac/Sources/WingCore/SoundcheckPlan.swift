import Foundation

/// OSC values as WING sends them back: compared loosely, written in the right type.
public enum SoundcheckValue {
    /// "19", "19.0" → "19"; "ON"/"true" → "1", "OFF"/"false" → "0"; text in capitals.
    public static func normal(_ v: String) -> String {
        let t = v.trimmingCharacters(in: .whitespaces)
        if let d = Double(t), d.rounded() == d { return String(Int(d)) }
        switch t.uppercased() {
        case "ON", "TRUE", "T": return "1"
        case "OFF", "FALSE", "F": return "0"
        default: return t.uppercased()
        }
    }

    public static func same(_ a: String?, _ b: String?) -> Bool {
        guard let a = a, let b = b else { return false }
        return normal(a) == normal(b)
    }

    public static func int(_ v: String) -> Int? {
        Int(v) ?? Double(v).map { Int($0) }
    }

    /// The argument to write: a number as int, anything else as text.
    public static func arg(_ v: String) -> OscArg {
        if let i = int(v.trimmingCharacters(in: .whitespaces)) { return .int(Int32(i)) }
        return .string(v)
    }
}

/// How one track plays back in the soundcheck.
public struct SoundcheckRow: Identifiable, Equatable {
    public enum Mode: Equatable {
        /// An output that feeds a rack takes the playback instead of the stage source.
        case rack
        /// No rack: the channel's own source is the playback instead of the stage input.
        case channel
        /// Another track records the same source; the console hears that one ("USB 7").
        case same(String)
        /// Nothing on the console takes this source.
        case none
    }

    public var id: Int { track.output }
    public let track: WingPatch.Track
    public let mode: Mode
    /// Outputs into the racks that switch to the playback: "MOD 7/8".
    public let racks: String
    /// Channels that will hear the playback: the rack returns, then the channels switched themselves.
    public let channels: [Int]
    public let channelNames: String
    /// First playback input in the recording's group (X+k−1).
    public let playback: Int
    public let problem: String?

    public var playbackLabel: String { track.stereo ? "\(playback)/\(playback + 1)" : "\(playback)" }
    /// Heard on the console: counted in "N instruments from playback".
    public var plays: Bool { mode == .rack || mode == .channel }
}

/// What entering the soundcheck writes, and what can go wrong.
public struct SoundcheckPlan: Equatable {
    public let group: String
    public let firstPlayback: Int
    public let rows: [SoundcheckRow]
    /// Addresses and values in the order they are written.
    public let writes: [(address: String, value: String)]
    public let problems: [String]

    public static func == (a: SoundcheckPlan, b: SoundcheckPlan) -> Bool {
        a.group == b.group && a.firstPlayback == b.firstPlayback && a.rows == b.rows && a.problems == b.problems
            && a.writes.map(\.address) == b.writes.map(\.address) && a.writes.map(\.value) == b.writes.map(\.value)
    }

    public var canEnter: Bool { problems.isEmpty && !writes.isEmpty }

    /// Addresses one plan writes and the other does not, or writes with another value; in write order.
    public static func differences(_ a: SoundcheckPlan, _ b: SoundcheckPlan) -> [String] {
        let pa = Set(a.writes.map { "\($0.address)=\(SoundcheckValue.normal($0.value))" })
        let pb = Set(b.writes.map { "\($0.address)=\(SoundcheckValue.normal($0.value))" })
        var out: [String] = []
        for w in a.writes + b.writes {
            let key = "\(w.address)=\(SoundcheckValue.normal(w.value))"
            if pa.contains(key) != pb.contains(key) && !out.contains(w.address) { out.append(w.address) }
        }
        return out
    }

    /// One rule: whatever takes a recorded stage input takes its recording instead. `group` carries
    /// the recording; the racks may sit on the same group or on another one (recording on USB,
    /// SuperRack on MOD). Switched are the outputs into the racks and the channels' main sources.
    /// Inputs that are not recorded, buses and ALT stay as they are.
    public static func make(_ patch: WingPatch, group: String, firstPlayback x: Int) -> SoundcheckPlan {
        var rows: [SoundcheckRow] = []
        var writes: [(String, String)] = []
        var problems: [String] = []
        let channels = patch.channels.keys.sorted()
        // Inputs of the group already taken by rack returns (any channel's main source).
        var taken: [Int: Int] = [:]
        for n in channels {
            guard let c = patch.channels[n], c.group == group else { continue }
            taken[c.input] = n
            // A channel on a stereo pair (1/2, 3/4…) hears both inputs.
            if patch.inputs[group]?[c.input]?.mode == "ST" {
                let other = c.input % 2 == 1 ? c.input + 1 : c.input - 1
                if taken[other] == nil { taken[other] = n }
            }
        }
        // Other output groups with racks behind them: some channel listens to what comes back.
        let rackGroups = WingPatch.outputGroups.filter { g in g != group && patch.channels.values.contains { $0.group == g } }
        func names(_ chs: [Int]) -> String {
            chs.map { n in
                let name = patch.channels[n]?.name ?? ""
                return name.isEmpty ? "CH\(n)" : "CH\(n) \(name)"
            }.joined(separator: ", ")
        }
        func returns(_ outs: [WingPatch.Source]) -> [Int] {
            channels.filter { n in patch.channels[n]?.source.map(outs.contains) ?? false }
        }
        // Which track already plays a source: a second recording of it changes nothing.
        var playedBy: [WingPatch.Source: WingPatch.Track] = [:]
        for t in patch.tracks(group) {
            let p = x + t.output - 1
            // The two sides of a stereo track, each with its own recording output and playback input.
            let sides = (t.stereo ? [0, 1] : [0]).map { i in
                (source: WingPatch.Source(t.source.group, t.source.index + i), out: WingPatch.Source(group, t.output + i), slot: p + i)
            }
            let slots = sides.map(\.slot)
            // Outputs to switch, each with the playback input it takes.
            var outs: [(out: WingPatch.Source, slot: Int)] = []
            // Racks fed by the recording outputs themselves (SuperRack Performer on USB, or all on MOD).
            var hearing = returns(sides.map(\.out))
            if !hearing.isEmpty { outs = sides.map { ($0.out, $0.slot) } }
            // A rack return or the playback itself is not a stage input: only its own outputs above.
            let stage = t.source.group != group && !rackGroups.contains(t.source.group)
            let earlier = stage ? sides.compactMap { playedBy[$0.source] }.first : nil
            var direct: [(channel: Int, slot: Int)] = []
            if stage && earlier == nil {
                for g in rackGroups {
                    let fed = (patch.outputs[g] ?? [:]).sorted { $0.key < $1.key }
                    for (o, src) in fed {
                        if let side = sides.first(where: { $0.source == src }) { outs.append((WingPatch.Source(g, o), side.slot)) }
                    }
                }
                hearing = returns(outs.map(\.out))
                for n in channels {
                    if let side = sides.first(where: { $0.source == patch.channels[n]?.source }) { direct.append((n, side.slot)) }
                }
                for side in sides { playedBy[side.source] = t }
            }
            let mode: SoundcheckRow.Mode = !outs.isEmpty ? .rack : !direct.isEmpty ? .channel
                : earlier.map { .same("\(group) \($0.outputLabel)") } ?? .none
            let chs = hearing + direct.map(\.channel)

            var problem: String?
            if mode == .rack || mode == .channel {
                let count = WingPatch.outputCount(group)
                let place = slots.map(String.init).joined(separator: "/")
                if slots.contains(where: { $0 > count || $0 < 1 }) {
                    problem = L("вход воспроизведения \(group) \(place) за пределами 1…\(count)", "playback input \(group) \(place) is outside 1…\(count)")
                } else if let busy = slots.first(where: { taken[$0] != nil }), let ch = taken[busy] {
                    problem = L("вход \(group) \(busy) уже занят: \(names([ch]))", "input \(group) \(busy) is already used: \(names([ch]))")
                } else if !direct.isEmpty, t.stereo, p % 2 == 0 {
                    // The channel takes the playback input's mode, and WING pairs inputs 1/2, 3/4…
                    problem = L("стерео \(group) \(place) — не пара на пульте, пары начинаются с нечётного входа",
                                "stereo \(group) \(place) is not a pair on the console, pairs start on an odd input")
                } else if let n = chs.first(where: { patch.channels[$0]?.altOn == true }) {
                    // On ALT the channel would not hear its main source.
                    problem = L("канал на ALT: \(names([n]))", "the channel is on ALT: \(names([n]))")
                }
            }
            rows.append(SoundcheckRow(track: t, mode: mode, racks: Self.labels(outs.map(\.out)), channels: chs,
                                      channelNames: names(chs), playback: p, problem: problem))
            if let problem = problem {
                problems.append("\(t.name): \(problem)")
                continue
            }
            for o in outs {
                writes.append(("/io/out/\(o.out.group)/\(o.out.index)/grp", group))
                writes.append(("/io/out/\(o.out.group)/\(o.out.index)/in", "\(o.slot)"))
            }
            if !direct.isEmpty {
                // The mode belongs to the pair and is set on its odd input: a stereo track in ST, a mono one in M.
                writes.append((Self.modeAddress(group, p), t.stereo ? "ST" : "M"))
                for d in direct {
                    writes.append(("/ch/\(d.channel)/in/conn/grp", group))
                    writes.append(("/ch/\(d.channel)/in/conn/in", "\(d.slot)"))
                }
            }
        }
        return SoundcheckPlan(group: group, firstPlayback: x, rows: rows, writes: writes.map { (address: $0.0, value: $0.1) }, problems: problems)
    }

    /// "MOD 7/8, MOD 20": neighbouring outputs of one group together.
    static func labels(_ outs: [WingPatch.Source]) -> String {
        var runs: [(group: String, numbers: [Int])] = []
        for o in outs {
            if let l = runs.last, l.group == o.group, l.numbers.last == o.index - 1 {
                runs[runs.count - 1].numbers.append(o.index)
            } else {
                runs.append((o.group, [o.index]))
            }
        }
        return runs.map { "\($0.group) " + $0.numbers.map(String.init).joined(separator: "/") }.joined(separator: ", ")
    }

    /// The mode of input `n`'s pair: "/io/in/USB/31/mode" for 31 and 32.
    public static func modeAddress(_ group: String, _ n: Int) -> String {
        "/io/in/\(group)/\(n % 2 == 1 ? n : n - 1)/mode"
    }
}

/// The soundcheck in progress, kept in config.json so a restart can still go back to the live patch.
public struct SoundcheckState: Codable, Equatable {
    public var group: String
    public var firstPlayback: Int
    /// Addresses in the order they were written.
    public var order: [String]
    /// What they held before (the live patch) and what the soundcheck wrote.
    public var saved: [String: String]
    public var applied: [String: String]

    public init(group: String, firstPlayback: Int, order: [String], saved: [String: String], applied: [String: String]) {
        self.group = group
        self.firstPlayback = firstPlayback
        self.order = order
        self.saved = saved
        self.applied = applied
    }

    /// Entering: the values the plan writes over what the console has now. Nil when an address is unknown.
    public static func enter(_ plan: SoundcheckPlan, current: [String: String]) -> SoundcheckState? {
        var saved: [String: String] = [:]
        var applied: [String: String] = [:]
        var order: [String] = []
        for w in plan.writes where applied[w.address] == nil {
            guard let now = current[w.address] else { return nil }
            saved[w.address] = now
            applied[w.address] = w.value
            order.append(w.address)
        }
        return SoundcheckState(group: plan.group, firstPlayback: plan.firstPlayback, order: order, saved: saved, applied: applied)
    }

    /// What entering writes: each address once, with the value kept in `applied`; what the console
    /// already holds is not written again.
    public var writes: [(address: String, value: String)] {
        order.compactMap { a in
            guard let v = applied[a], !SoundcheckValue.same(saved[a], v) else { return nil }
            return (a, v)
        }
    }

    /// Leaving: what to write back (reverse order), and the addresses changed by hand meanwhile,
    /// which are left alone. A value the soundcheck did not change is not written again.
    public func exit(current: [String: String]) -> (writes: [(address: String, value: String)], changed: [String]) {
        var writes: [(address: String, value: String)] = []
        var changed: [String] = []
        for a in order.reversed() {
            guard let was = saved[a] else { continue }
            let now = current[a]
            if SoundcheckValue.same(now, applied[a]) {
                if !SoundcheckValue.same(was, applied[a]) { writes.append((a, was)) }
            } else if !SoundcheckValue.same(now, was) {
                changed.append(a)
            }
        }
        return (writes, changed)
    }

    public enum Look: Equatable {
        case live, soundcheck, mixed, unknown
    }

    /// What the console shows now, by its answers.
    public func look(_ current: [String: String]) -> Look {
        var allApplied = true
        var allSaved = true
        for a in order {
            guard let now = current[a] else { return .unknown }
            if !SoundcheckValue.same(now, applied[a]) { allApplied = false }
            if !SoundcheckValue.same(now, saved[a]) { allSaved = false }
        }
        return allApplied ? .soundcheck : allSaved ? .live : .mixed
    }
}
