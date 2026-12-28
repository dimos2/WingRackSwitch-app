import Foundation

/// Tells a WING scene load from a scene save by what came with "$active".
///
/// A load sends the values it changes, each once: before "$active" (2026-11-20, FW 3.1.2) or after
/// it (2026-10-27). A save sends "$active" alone, adding a scene to a show also "$scenes" and
/// "$actidx" after it. Meanwhile somebody may be moving a fader: the same address again and again.
struct SceneTraffic {
    enum Verdict { case loaded, saved, unclear }

    /// How long before and after "$active" the scene's own values come.
    static let before = 0.15, after = 0.3
    /// An address that also came this long before is probably being moved by hand.
    static let earlier = 2.0
    /// More different addresses than this are a load, whatever else is going on.
    static let few = 3
    static let library = "/$ctl/lib/"

    private var recent: [(address: String, value: String, at: TimeInterval)] = []

    mutating func add(_ message: OscMessage, _ now: TimeInterval) {
        // Trimmed now and then rather than on every message.
        if let first = recent.first, now - first.at > 2 * Self.earlier { recent.removeAll { now - $0.at > Self.earlier + Self.before + Self.after } }
        recent.append((message.address, message.primaryValue ?? "", now))
    }

    /// `final`: nothing more is waited for. Before that, nil until it is certain to be a load.
    func verdict(activeAt t: TimeInterval, final: Bool) -> Verdict? {
        var counts: [String: Int] = [:]
        var seenEarlier: Set<String> = []
        var listEdited = false
        for m in recent where m.at <= t + Self.after {
            let inWindow = m.at >= t - Self.before
            if m.address.hasPrefix(Self.library) {
                guard inWindow else { continue }
                // GO, or the library cursor moving first: only a recall does that.
                if m.address == Self.library + "$action" && m.value == "GO" { return .loaded }
                if m.address == Self.library + "$actidx" {
                    if m.at < t { return .loaded }
                    // A separate .snap was loaded, or the first scene of a show was added.
                    if m.value == "0" { listEdited = true }
                }
            } else if inWindow {
                counts[m.address, default: 0] += 1
            } else if m.at >= t - Self.earlier {
                seenEarlier.insert(m.address)
            }
        }
        let once = counts.filter { $0.value == 1 }.map(\.key)
        if once.count > Self.few { return .loaded }
        guard final else { return nil }
        if once.contains(where: { !seenEarlier.contains($0) }) { return .loaded }
        if !once.isEmpty || counts.count > Self.few || listEdited { return .unclear }
        return .saved
    }
}
