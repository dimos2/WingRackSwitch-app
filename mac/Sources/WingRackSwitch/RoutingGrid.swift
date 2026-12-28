import SwiftUI
import WingCore

/// The WING patch as a plain list, three tracks across: the name, the console input and the
/// SoundGrid output it goes to. For reading only.
struct PatchList: View {
    let tracks: [WingPatch.Track]
    let group: String

    static let columns = 3

    var body: some View {
        let perColumn = (tracks.count + Self.columns - 1) / Self.columns
        HStack(alignment: .top, spacing: Space.xl) {
            ForEach(0..<Self.columns, id: \.self) { c in
                VStack(alignment: .leading, spacing: Space.xs) {
                    line(L("Имя", "Name"), L("Вход WING", "WING input"), nil, L("Выход", "Output"))
                        .font(Typo.label)
                        .foregroundColor(.secondary)
                    ForEach(tracks.dropFirst(c * perColumn).prefix(perColumn), id: \.output) { t in
                        line(t.name, t.sourceLabel, "→", "\(group) \(t.outputLabel)")
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .opacity(c * perColumn < tracks.count ? 1 : 0)
            }
        }
        .padding(.vertical, Space.xs)
    }

    func line(_ name: String, _ source: String, _ arrow: String?, _ output: String) -> some View {
        HStack(spacing: Space.s) {
            Text(name).truncationMode(.tail).help(name).frame(maxWidth: .infinity, alignment: .leading)
            Text(source).foregroundColor(.secondary).frame(width: 76, alignment: .leading)
            Text(arrow ?? "").foregroundColor(.secondary).frame(width: 14)
            Text(output).frame(width: 84, alignment: .leading)
        }
        .lineLimit(1)
        .monospacedDigit()
    }
}

// ---------------------------------------------------------------- Virtual soundcheck

/// What each track does in the soundcheck, one column per track read top to bottom: the track,
/// the playback input it comes back on, and what hears it on the console. Eight slots to a row.
struct SoundcheckTracks: View {
    let plan: SoundcheckPlan
    let mode: (SoundcheckRow) -> String

    /// Rows of eight slots; a stereo track takes two and never splits across rows.
    var blocks: [[SoundcheckRow]] {
        var out: [[SoundcheckRow]] = []
        var used = SlotRow.slots
        for r in plan.rows {
            let span = r.track.stereo ? 2 : 1
            if used + span > SlotRow.slots {
                out.append([])
                used = 0
            }
            used += span
            out[out.count - 1].append(r)
        }
        return out
    }

    var body: some View {
        VStack(alignment: .leading, spacing: Space.m) {
            ForEach(Array(blocks.enumerated()), id: \.offset) { _, rows in
                HStack(alignment: .top, spacing: Space.s) {
                    VStack(alignment: .leading, spacing: 0) {
                        Text(L("Дорожка", "Track")).frame(height: TrackColumn.tileH)
                        Spacer().frame(height: TrackColumn.arrowH)
                        Text(L("На пульте", "On console")).frame(height: TrackColumn.tileH)
                    }
                    .font(Typo.label)
                    .foregroundColor(.secondary)
                    .padding(.vertical, TrackColumn.pad)
                    .frame(width: 74, alignment: .leading)
                    SlotRow {
                        ForEach(rows) { r in
                            TrackColumn(row: r, group: plan.group, about: mode(r))
                                .layoutValue(key: SlotSpan.self, value: r.track.stereo ? 2 : 1)
                        }
                    }
                }
            }
            // A column is too narrow for the whole text of a problem.
            ForEach(plan.rows.filter { $0.problem != nil }) { r in
                Text("\(r.track.name): \(r.problem ?? "")").foregroundColor(Color(nsColor: .errorText)).textSelection(.enabled)
            }
        }
        .padding(.vertical, Space.s)
    }
}

/// One track: its tile on top, the playback input under an arrow, and what hears it at the bottom.
struct TrackColumn: View {
    static let tileH: CGFloat = 48, arrowH: CGFloat = 22, pad: CGFloat = 3

    let row: SoundcheckRow
    let group: String
    /// How the track is heard, in words, for the tooltip.
    let about: String

    var kind: String {
        switch row.mode {
        case .rack: return "Rack"
        case .channel: return L("Канал", "Channel")
        case .same(let other): return L("как \(other)", "as \(other)")
        case .none: return L("нет канала", "no channel")
        }
    }

    var body: some View {
        let accent = Color.accentColor
        let amber = Color(nsColor: .amber)
        let error = Color(nsColor: .errorText)
        VStack(spacing: 0) {
            tile(Text("\(group) \(row.track.outputLabel)").font(.system(size: Typo.labelSize, weight: .semibold)).monospacedDigit(),
                 Text(row.track.name).font(Typo.caption))
                .background(RoundedRectangle(cornerRadius: 6).fill(Color.cardLine))
            HStack(spacing: 3) {
                Image(systemName: "arrow.down").font(.system(size: 9, weight: .semibold))
                Text(row.problem ?? "\(group) \(row.playbackLabel)").font(Typo.caption).monospacedDigit().lineLimit(1)
            }
            .foregroundColor(row.problem == nil ? .secondary : error)
            .frame(height: Self.arrowH)
            tile(Text(kind).font(.system(size: Typo.captionSize, weight: .semibold)),
                 Text(row.channelNames.isEmpty ? (row.racks.isEmpty ? " " : row.racks) : row.channelNames).font(Typo.caption))
                .foregroundColor(row.mode == .none ? amber : .primary)
                .background(RoundedRectangle(cornerRadius: 6).fill(row.mode == .rack ? accent.opacity(0.16) : row.mode == .none ? amber.opacity(0.12) : Color.card))
                .overlay(RoundedRectangle(cornerRadius: 6).stroke(row.problem != nil ? error : row.mode == .rack ? accent.opacity(0.5) : row.mode == .none ? amber : Color.secondary.opacity(0.4),
                                                                  lineWidth: row.problem != nil ? 2 : 1))
        }
        .padding(Self.pad)
        .contentShape(Rectangle())
        .help(["\(row.track.name) ← \(row.track.sourceLabel)", about, row.problem].compactMap { $0 }.joined(separator: "\n"))
    }

    func tile(_ top: Text, _ bottom: Text) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            top
            Spacer(minLength: 0)
            bottom
        }
        .lineLimit(1)
        .padding(.horizontal, 6)
        .padding(.vertical, 5)
        .frame(maxWidth: .infinity, minHeight: Self.tileH, maxHeight: Self.tileH, alignment: .topLeading)
    }
}

/// How many slots of a `SlotRow` a view takes.
struct SlotSpan: LayoutValueKey {
    static let defaultValue = 1
}

/// Eight equal slots across the width offered; a view spans `SlotSpan` of them.
struct SlotRow: Layout {
    static let slots = 8
    var gap: CGFloat = 4

    func slot(_ width: CGFloat) -> CGFloat { max(0, (width - gap * CGFloat(Self.slots - 1)) / CGFloat(Self.slots)) }

    func width(_ v: LayoutSubview, _ slot: CGFloat) -> CGFloat {
        let n = CGFloat(v[SlotSpan.self])
        return slot * n + gap * (n - 1)
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let w = proposal.width ?? CGFloat(Self.slots) * 100
        let s = slot(w)
        let h = subviews.map { $0.sizeThatFits(ProposedViewSize(width: width($0, s), height: nil)).height }.max() ?? 0
        return CGSize(width: w, height: h)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let s = slot(bounds.width)
        var x = bounds.minX
        for v in subviews {
            let w = width(v, s)
            v.place(at: CGPoint(x: x, y: bounds.minY), proposal: ProposedViewSize(width: w, height: bounds.height))
            x += w + gap
        }
    }
}
