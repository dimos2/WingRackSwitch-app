import AppKit
import SwiftUI
import WingCore

/// What the grid draws; rebuilt from the controller on every change.
struct PatchModel: Equatable {
    struct Row: Equatable {
        var rackIndex: Int
    }

    /// WING strip numbers, one per row (see `Strips`); callbacks carry the strip number.
    var strips: [Int] = []
    var rowCount: Int { strips.count }
    var racks: [RackInfo] = []
    /// True when the racks come from the saved list because SuperRack is offline.
    var offline = false
    var selectedChannel = 0
    var activeRack = -1
    var names: [Int: String] = [:]
    /// Keyed by strip number.
    var rows: [Int: Row] = [:]
}

struct PatchGrid: NSViewRepresentable {
    var model: PatchModel
    var onCell: (Int, RackInfo) -> Void
    var onChannel: (Int) -> Void

    func makeNSView(context: Context) -> PatchGridView { PatchGridView() }

    func updateNSView(_ view: PatchGridView, context: Context) {
        view.onCell = onCell
        view.onChannel = onChannel
        view.model = model
    }
}

extension NSColor {
    /// Amber for "no input": darker in light mode so it keeps 4.5:1 on a white background.
    static let amber = NSColor(name: nil) { a in
        a.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
            ? NSColor.systemOrange
            : NSColor(srgbRed: 0.64, green: 0.36, blue: 0, alpha: 1)
    }
}

/// Strip × rack routing matrix. Headers stay in place while the cells scroll: three scroll
/// views, the header ones follow the cell one.
final class PatchGridView: NSView, NSViewToolTipOwner {
    static let cellW: CGFloat = 76, cellH: CGFloat = 34, rowHeaderW: CGFloat = 220, colHeaderH: CGFloat = 62

    /// Width that shows every rack column: row headers, cells, a legacy vertical scroller and the frame.
    static func contentWidth(racks: Int) -> CGFloat {
        let scroller = NSScroller.preferredScrollerStyle == .legacy ? NSScroller.scrollerWidth(for: .regular, scrollerStyle: .legacy) : 0
        return rowHeaderW + CGFloat(racks) * cellW + scroller + 2
    }

    var onCell: ((Int, RackInfo) -> Void)?
    var onChannel: ((Int) -> Void)?
    var model = PatchModel() {
        didSet {
            guard model != oldValue else { return }
            modelChanged(previousSelection: oldValue.selectedChannel)
        }
    }

    let cellScroll = NSScrollView()
    let colScroll = NSScrollView()
    let rowScroll = NSScrollView()
    lazy var cells = GridLayer(owner: self, kind: .cells)
    lazy var cols = GridLayer(owner: self, kind: .columns)
    lazy var rows = GridLayer(owner: self, kind: .rows)
    let corner = NSTextField(labelWithString: L("Канал  ╲  Rack", "Channel  ╲  Rack"))
    var hoverRow = -1, hoverCol = -1

    override init(frame: NSRect) {
        super.init(frame: frame)
        for (sv, doc) in [(cellScroll, cells), (colScroll, cols), (rowScroll, rows)] {
            sv.drawsBackground = false
            sv.documentView = doc
            sv.horizontalScrollElasticity = .none
            sv.verticalScrollElasticity = .none
            addSubview(sv)
        }
        cellScroll.hasVerticalScroller = true
        cellScroll.hasHorizontalScroller = true
        cellScroll.autohidesScrollers = true
        cellScroll.contentView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(self, selector: #selector(syncHeaders),
                                               name: NSView.boundsDidChangeNotification, object: cellScroll.contentView)

        corner.font = .systemFont(ofSize: Typo.labelSize)
        corner.textColor = .secondaryLabelColor
        addSubview(corner)
    }

    required init?(coder: NSCoder) { fatalError() }

    override var isFlipped: Bool { true }

    override func layout() {
        super.layout()
        let w = bounds.width, h = bounds.height
        let rw = Self.rowHeaderW, ch = Self.colHeaderH
        corner.sizeToFit()
        corner.frame.origin = NSPoint(x: 12, y: ch - corner.frame.height - 10)
        colScroll.frame = NSRect(x: rw, y: 0, width: max(0, w - rw), height: ch)
        rowScroll.frame = NSRect(x: 0, y: ch, width: rw, height: max(0, h - ch))
        cellScroll.frame = NSRect(x: rw, y: ch, width: max(0, w - rw), height: max(0, h - ch))
        syncHeaders()
    }

    @objc func syncHeaders() {
        let o = cellScroll.contentView.bounds.origin
        colScroll.contentView.scroll(to: NSPoint(x: o.x, y: 0))
        rowScroll.contentView.scroll(to: NSPoint(x: 0, y: o.y))
        colScroll.reflectScrolledClipView(colScroll.contentView)
        rowScroll.reflectScrolledClipView(rowScroll.contentView)
    }

    func modelChanged(previousSelection: Int) {
        let n = CGFloat(model.racks.count), r = CGFloat(model.rowCount)
        cells.setFrameSize(NSSize(width: n * Self.cellW, height: r * Self.cellH))
        cols.setFrameSize(NSSize(width: n * Self.cellW, height: Self.colHeaderH))
        rows.setFrameSize(NSSize(width: Self.rowHeaderW, height: r * Self.cellH))
        cols.removeAllToolTips()
        for c in model.racks.indices {
            cols.addToolTip(NSRect(x: CGFloat(c) * Self.cellW, y: 0, width: Self.cellW, height: Self.colHeaderH), owner: self, userData: nil)
        }
        redraw()
        if model.selectedChannel != previousSelection { bringChannelIntoView(model.selectedChannel) }
    }

    func view(_ view: NSView, stringForToolTip tag: NSView.ToolTipTag, point: NSPoint, userData data: UnsafeMutableRawPointer?) -> String {
        let c = Int(point.x / Self.cellW)
        guard model.racks.indices.contains(c) else { return "" }
        let r = model.racks[c]
        return r.hasInput ? "\(r.name)\n\(Self.inputLabel(r))" : "\(r.name)\n" + L("Вход не назначен — SuperRack не сможет открыть этот Rack", "No input assigned — SuperRack cannot open this rack")
    }

    func bringChannelIntoView(_ ch: Int) {
        guard let row = model.strips.firstIndex(of: ch) else { return }
        let top = CGFloat(row) * Self.cellH
        let visible = cellScroll.contentView.bounds
        if top < visible.minY || top + Self.cellH > visible.maxY {
            let maxY = max(0, cells.frame.height - visible.height)
            let y = min(maxY, max(0, top - visible.height / 2))
            cellScroll.contentView.scroll(to: NSPoint(x: visible.minX, y: y))
            cellScroll.reflectScrolledClipView(cellScroll.contentView)
        }
    }

    func setHover(_ row: Int, _ col: Int) {
        guard row != hoverRow || col != hoverCol else { return }
        hoverRow = row
        hoverCol = col
        redraw()
    }

    func redraw() {
        cells.needsDisplay = true
        cols.needsDisplay = true
        rows.needsDisplay = true
    }

    static func inputLabel(_ r: RackInfo) -> String {
        r.lastInput > r.firstInput ? L("входы \(r.firstInput + 1)–\(r.lastInput + 1)", "inputs \(r.firstInput + 1)–\(r.lastInput + 1)") : L("вход \(r.firstInput + 1)", "input \(r.firstInput + 1)")
    }

    // ---------------------------------------------------------------- rendering

    static let hoverTint = NSColor.labelColor.withAlphaComponent(0.05)
    static var selectedTint: NSColor { NSColor.controlAccentColor.withAlphaComponent(0.16) }

    static func fill(_ r: NSRect, _ c: NSColor) {
        c.setFill()
        r.fill(using: .sourceOver)
    }

    static func line(_ from: NSPoint, _ to: NSPoint) {
        NSColor.separatorColor.setStroke()
        let p = NSBezierPath()
        p.lineWidth = 1
        p.move(to: from)
        p.line(to: to)
        p.stroke()
    }

    static func text(_ s: String, size: CGFloat, color: NSColor, bold: Bool = false, lines: Int = 1) -> NSAttributedString {
        let p = NSMutableParagraphStyle()
        p.lineBreakMode = lines == 1 ? .byTruncatingTail : .byWordWrapping
        return NSAttributedString(string: s, attributes: [
            .font: NSFont.systemFont(ofSize: size, weight: bold ? .semibold : .regular),
            .foregroundColor: color,
            .paragraphStyle: p,
        ])
    }

    static func draw(_ t: NSAttributedString, in r: NSRect) {
        t.draw(with: r, options: [.usesLineFragmentOrigin, .truncatesLastVisibleLine])
    }

    func renderCells(_ size: NSSize) {
        let w = Self.cellW, h = Self.cellH
        for (c, rack) in model.racks.enumerated() {
            let col = NSRect(x: CGFloat(c) * w, y: 0, width: w, height: size.height)
            if c == hoverCol { Self.fill(col, Self.hoverTint) }
        }
        for r in 0..<model.rowCount {
            let row = NSRect(x: 0, y: CGFloat(r) * h, width: size.width, height: h)
            if model.strips[r] == model.selectedChannel { Self.fill(row, Self.selectedTint) } else if r == hoverRow { Self.fill(row, Self.hoverTint) }
        }
        if model.rowCount > 0 {
            for r in 1...model.rowCount {
                let y = CGFloat(r) * h - 0.5
                Self.line(NSPoint(x: 0, y: y), NSPoint(x: size.width, y: y))
            }
        }
        drawGroupLines(size.width)
        if !model.racks.isEmpty {
            for c in 1...model.racks.count {
                let x = CGFloat(c) * w - 0.5
                Self.line(NSPoint(x: x, y: 0), NSPoint(x: x, y: size.height))
            }
        }

        for r in 0..<model.rowCount {
            guard let state = model.rows[model.strips[r]], let c = model.racks.firstIndex(where: { $0.index == state.rackIndex }) else { continue }
            let center = NSPoint(x: CGFloat(c) * w + w / 2, y: CGFloat(r) * h + h / 2)
            if !model.racks[c].hasInput {
                // Patched, but SuperRack cannot open it: hollow amber ring.
                let p = NSBezierPath(ovalIn: NSRect(x: center.x - 7, y: center.y - 7, width: 14, height: 14))
                p.lineWidth = 2
                NSColor.amber.setStroke()
                p.stroke()
            } else {
                NSColor.controlAccentColor.setFill()
                NSBezierPath(ovalIn: NSRect(x: center.x - 7, y: center.y - 7, width: 14, height: 14)).fill()
            }
        }
    }

    func renderRows(_ size: NSSize) {
        let h = Self.cellH
        for r in 0..<model.rowCount {
            let y = CGFloat(r) * h
            let ch = model.strips[r]
            let selected = ch == model.selectedChannel
            if selected {
                Self.fill(NSRect(x: 0, y: y, width: size.width, height: h), Self.selectedTint)
                Self.fill(NSRect(x: 0, y: y, width: 3, height: h), .controlAccentColor)
            } else if r == hoverRow {
                Self.fill(NSRect(x: 0, y: y, width: size.width, height: h), Self.hoverTint)
            }
            let number = Self.text(Strips.label(ch), size: Typo.labelSize, color: .secondaryLabelColor)
            number.draw(at: NSPoint(x: 14, y: y + (h - number.size().height) / 2))
            let label = model.names[ch].flatMap { $0.isEmpty ? nil : $0 } ?? "—"
            let name = Self.text(label, size: Typo.bodySize, color: .labelColor, bold: selected)
            let nh = name.size().height
            Self.draw(name, in: NSRect(x: 74, y: y + (h - nh) / 2, width: size.width - 86, height: nh))
            Self.line(NSPoint(x: 0, y: y + h - 0.5), NSPoint(x: size.width, y: y + h - 0.5))
        }
        drawGroupLines(size.width)
        Self.line(NSPoint(x: size.width - 0.5, y: 0), NSPoint(x: size.width - 0.5, y: size.height))
    }

    /// A stronger line above AUX 1, BUS 1, MAIN 1 and MTX 1.
    func drawGroupLines(_ width: CGFloat) {
        guard model.rowCount > 1 else { return }
        NSColor.tertiaryLabelColor.setStroke()
        for r in 1..<model.rowCount where Strips.startsGroup(model.strips[r]) {
            let y = CGFloat(r) * Self.cellH - 0.5
            let p = NSBezierPath()
            p.lineWidth = 1
            p.move(to: NSPoint(x: 0, y: y))
            p.line(to: NSPoint(x: width, y: y))
            p.stroke()
        }
    }

    func renderColumns(_ size: NSSize) {
        let w = Self.cellW
        for (c, rack) in model.racks.enumerated() {
            let x = CGFloat(c) * w
            if c == hoverCol { Self.fill(NSRect(x: x, y: 0, width: w, height: size.height), Self.hoverTint) }
            let name = Self.text(rack.name, size: Typo.labelSize, color: model.offline ? .secondaryLabelColor : .labelColor, bold: true, lines: 2)
            Self.draw(name, in: NSRect(x: x + 4, y: 6, width: w - 8, height: 32))
            let sub = rack.hasInput
                ? Self.text(Self.inputLabel(rack), size: Typo.captionSize, color: .secondaryLabelColor)
                : Self.text(L("нет входа", "no input"), size: Typo.captionSize, color: .amber)
            let sh = sub.size().height
            Self.draw(sub, in: NSRect(x: x + 4, y: size.height - sh - 7, width: w - 6, height: sh))
            if rack.index == model.activeRack && !model.offline {
                Self.fill(NSRect(x: x, y: size.height - 3, width: w, height: 3), .controlAccentColor)
            }
            Self.line(NSPoint(x: x + w - 0.5, y: 0), NSPoint(x: x + w - 0.5, y: size.height))
        }
        Self.line(NSPoint(x: 0, y: size.height - 0.5), NSPoint(x: size.width, y: size.height - 0.5))
    }

    // ---------------------------------------------------------------- layers

    enum Kind {
        case cells, columns, rows
    }

    final class GridLayer: NSView {
        unowned let owner: PatchGridView
        let kind: Kind

        init(owner: PatchGridView, kind: Kind) {
            self.owner = owner
            self.kind = kind
            super.init(frame: .zero)
        }

        required init?(coder: NSCoder) { fatalError() }

        override var isFlipped: Bool { true }

        override func draw(_ dirtyRect: NSRect) {
            switch kind {
            case .cells: owner.renderCells(bounds.size)
            case .columns: owner.renderColumns(bounds.size)
            case .rows: owner.renderRows(bounds.size)
            }
        }

        override func viewDidChangeEffectiveAppearance() {
            needsDisplay = true
        }

        override func updateTrackingAreas() {
            super.updateTrackingAreas()
            trackingAreas.forEach(removeTrackingArea)
            addTrackingArea(NSTrackingArea(rect: .zero, options: [.mouseMoved, .mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect],
                                           owner: self, userInfo: nil))
        }

        override func resetCursorRects() {
            if kind != .columns { addCursorRect(bounds, cursor: .pointingHand) }
        }

        func hit(_ e: NSEvent) -> (row: Int, col: Int) {
            let p = convert(e.locationInWindow, from: nil)
            let row = Int(p.y / PatchGridView.cellH), col = Int(p.x / PatchGridView.cellW)
            return (p.y >= 0 && row < owner.model.rowCount ? row : -1, p.x >= 0 && col < owner.model.racks.count ? col : -1)
        }

        override func mouseMoved(with e: NSEvent) {
            let (row, col) = hit(e)
            owner.setHover(kind == .columns ? -1 : row, kind == .rows ? -1 : col)
        }

        override func mouseExited(with e: NSEvent) {
            owner.setHover(-1, -1)
        }

        override func mouseDown(with e: NSEvent) {
            // Control-click is a right click, which does nothing here.
            guard !e.modifierFlags.contains(.control) else { return }
            let (row, col) = hit(e)
            guard row >= 0 else { return }
            if kind == .cells && col >= 0 {
                owner.onCell?(owner.model.strips[row], owner.model.racks[col])
            } else if kind == .rows {
                owner.onChannel?(owner.model.strips[row])
            }
        }

        override func scrollWheel(with e: NSEvent) {
            // Headers have no scrollers of their own: scrolling over them moves the cells.
            if kind == .cells { super.scrollWheel(with: e) } else { owner.cellScroll.scrollWheel(with: e) }
        }
    }
}
