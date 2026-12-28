import Foundation

/// The Soundcheck tab: the WING patch read from a scene file or the console, and the REAPER
/// projects made from it.
public final class SoundcheckModel: ObservableObject {
    @Published public private(set) var patch: WingPatch?
    /// Where the patch came from: a scene file name, or the console.
    @Published public private(set) var source: String?
    /// SoundGrid output group chosen by hand; nil: the one the patch uses.
    @Published public var chosenGroup: String?
    /// Track by track result of the last soundcheck copy.
    @Published public private(set) var copyLines: [ReaperBuild.CopyLine] = []

    public init() {}

    public var group: String? { chosenGroup ?? patch?.outputGroup }

    public var tracks: [WingPatch.Track] {
        guard let p = patch, let g = group else { return [] }
        return p.tracks(g)
    }

    public func openScene(_ url: URL) throws {
        patch = try WingPatch.scene(Data(contentsOf: url))
        source = url.lastPathComponent
        copyLines = []
    }

    /// Forgets the patch, its source, the chosen group and the last copy.
    public func reset() {
        patch = nil
        source = nil
        chosenGroup = nil
        copyLines = []
    }

    public func setFromConsole(_ p: WingPatch) {
        patch = p
        source = L("пульт", "console")
        copyLines = []
    }

    /// Writes a new project with a track per SoundGrid output.
    public func newProject(to url: URL, armed: Bool) throws -> BridgeResult {
        let t = tracks
        guard !t.isEmpty else { throw BridgeError(L("В патче нет выходов SoundGrid с источником", "No SoundGrid outputs with a source in the patch")) }
        let existed = FileManager.default.fileExists(atPath: url.path)
        try Bridge.writeWithBackup(text: ReaperBuild.newProject(t, armed: armed), to: url)
        return BridgeResult(summary: L("Проект \(quoted(url.lastPathComponent)): дорожек \(t.count)", "Project \(quoted(url.lastPathComponent)): \(t.count) tracks"),
                            details: t.map { "\($0.outputLabel)  \($0.name)" }.joined(separator: "\n"), warning: false,
                            undo: Self.undo(url, existed: existed))
    }

    /// Writes "<name> Soundcheck.rpp" next to the mix project, checked against the patch if there is one.
    /// `shift` = X−1 for USB, where nothing between REAPER and the console moves the outputs.
    public func soundcheckCopy(of project: URL, shift: Int = 0, group: String = "MOD") throws -> (result: BridgeResult, file: URL) {
        let data = try Data(contentsOf: project)
        let text = String(data: data, encoding: .utf8) ?? String(decoding: data, as: UTF8.self)
        let (copy, lines) = ReaperBuild.soundcheckCopy(text, patch: patch == nil ? nil : tracks, shift: shift, group: group)
        let out = ReaperBuild.soundcheckURL(for: project)
        let existed = FileManager.default.fileExists(atPath: out.path)
        try Bridge.writeWithBackup(text: copy, to: out)
        copyLines = lines
        let outputs = lines.filter { $0.output != nil }.count
        let warnings = lines.filter(\.warning).count
        let summary = L("Копия \(quoted(out.lastPathComponent)): дорожек с выходом \(outputs)", "Copy \(quoted(out.lastPathComponent)): \(outputs) tracks with an output")
            + (warnings == 0 ? "" : L(", замечаний: \(warnings)", ", warnings: \(warnings)"))
        let details = lines.map { "\($0.track) → \($0.output ?? "—")" + ($0.note.isEmpty ? "" : "  \($0.note)") }.joined(separator: "\n")
        return (BridgeResult(summary: summary, details: details, warning: warnings > 0, undo: Self.undo(out, existed: existed)), out)
    }

    static func undo(_ url: URL, existed: Bool) -> () throws -> Void {
        { if existed { try Bridge.restoreBackup(url) } else { try FileManager.default.removeItem(at: url) } }
    }
}
