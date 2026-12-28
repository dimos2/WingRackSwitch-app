import Foundation

/// WING strips in the order of "/$ctl/$stat/selidx": 40 channels, 8 aux, 16 buses, 4 mains, 8 matrices.
/// A patch entry's channel is the 1-based strip number, so CH 1–40 keep their old numbers.
///
/// FW 3.1 reports 76 strips (selidx position = index / 75) and CH 40 is index 39; the order past the
/// channels follows WING's strip order and is not yet checked on a live console.
public enum Strips {
    public static let inputs = 40

    static let groups: [(label: String, node: String, count: Int)] = [
        ("CH", "ch", inputs),
        ("AUX", "aux", 8),
        ("BUS", "bus", 16),
        ("MAIN", "main", 4),
        ("MTX", "mtx", 8),
    ]

    public static let count = groups.reduce(0) { $0 + $1.count }

    /// Input channel counts offered in the patch header; one set some other way stays in the list.
    public static func inputChoices(_ current: Int) -> [Int] {
        Array(Set([8, 16, 24, 32, inputs, current])).sorted()
    }

    /// Patch rows: the first `inputs` channels, then every other strip.
    public static func rows(_ inputs: Int) -> [Int] {
        Array(1...min(max(inputs, 1), Self.inputs)) + Array((Self.inputs + 1)...count)
    }

    public static func inPatch(_ strip: Int, _ inputs: Int) -> Bool {
        strip >= 1 && (strip <= inputs || (strip > Self.inputs && strip <= count))
    }

    /// "CH 3", "BUS 2", "MTX 8".
    public static func label(_ strip: Int) -> String {
        guard let (g, n) = find(strip) else { return "#\(strip)" }
        return "\(g.label) \(n)"
    }

    /// "/bus/2/$name": the name the console shows. With "Link Customization to Source" (clink) on,
    /// it is the source's name, while "…/name" keeps the strip's own (checked live 2026-11-20).
    public static func nameAddress(_ strip: Int) -> String {
        guard let (g, n) = find(strip) else { return "" }
        return "/\(g.node)/\(n)/$name"
    }

    /// Strip number for a name address such as "/mtx/3/$name".
    public static func fromNameAddress(_ address: String) -> Int? {
        let p = address.split(separator: "/", omittingEmptySubsequences: false)
        guard p.count == 4, p[0].isEmpty, p[3] == "$name", let n = Int(p[2]) else { return nil }
        var first = 1
        for g in groups {
            if g.node == p[1] { return n >= 1 && n <= g.count ? first + n - 1 : nil }
            first += g.count
        }
        return nil
    }

    /// True when `strip` starts a new group (AUX 1, BUS 1…).
    public static func startsGroup(_ strip: Int) -> Bool { find(strip)?.number == 1 }

    static func find(_ strip: Int) -> (group: (label: String, node: String, count: Int), number: Int)? {
        var first = 1
        for g in groups {
            if strip >= first && strip < first + g.count { return (g, strip - first + 1) }
            first += g.count
        }
        return nil
    }
}
