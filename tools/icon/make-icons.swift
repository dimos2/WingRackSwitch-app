// Draws the SelectRack "SR" monogram and writes every icon the two apps use:
//
//   mac/Resources/AppIcon.icns              app icon (macOS grid: tile inset 100/1024)
//   mac/Resources/MenuBarIcon.png           menu bar template, 36 px for an 18 pt slot
//   WingRackSwitch/Resources/AppIcon.ico    exe and window icon, 16…256 px
//   WingRackSwitch/Resources/TrayIcon.png   32 px tray base; the app paints the state dot over it
//
// Font: Archivo ExtraBold (SIL Open Font License), kept next to this file.
// Run from the repository root:
//
//   xcrun swiftc -O tools/icon/make-icons.swift -o /tmp/make-icons && /tmp/make-icons
import AppKit
import CoreText
import ImageIO
import UniformTypeIdentifiers

let root = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
let fontURL = root.appendingPathComponent("tools/icon/Archivo-ExtraBold.ttf")
guard let descs = CTFontManagerCreateFontDescriptorsFromURL(fontURL as CFURL) as? [CTFontDescriptor],
      let fontDesc = descs.first else { fatalError("font not found: \(fontURL.path)") }

let white = CGColor(srgbRed: 1, green: 1, blue: 1, alpha: 1)
let amber = CGColor(srgbRed: 0xE9 / 255.0, green: 0xA2 / 255.0, blue: 0x3B / 255.0, alpha: 1)
let tealTop = CGColor(srgbRed: 0x17 / 255.0, green: 0x89 / 255.0, blue: 0x7A / 255.0, alpha: 1)
let tealBottom = CGColor(srgbRed: 0x0C / 255.0, green: 0x5A / 255.0, blue: 0x4F / 255.0, alpha: 1)

enum Style {
    case full        // tile, white S, amber R, underline bar
    case small       // tile, larger letters, no bar: 32 px and below
    case tray        // tile, both letters white (the state dot is amber/green/red)
    case template    // no tile, black glyphs for a macOS template image
}

/// "SR" as a CTLine; `size` is in the 100-unit design space.
func monogram(size: CGFloat, r: CGColor) -> CTLine {
    let font = CTFontCreateWithFontDescriptor(fontDesc, size, nil)
    let s = NSMutableAttributedString(string: "SR", attributes: [
        .init(kCTFontAttributeName as String): font,
        .init(kCTForegroundColorAttributeName as String): white,
        .init(kCTKernAttributeName as String): -0.045 * size,
    ])
    s.addAttribute(.init(kCTForegroundColorAttributeName as String), value: r, range: NSRange(location: 1, length: 1))
    return CTLineCreateWithAttributedString(s)
}

/// Draws into a `px`×`px` bitmap. `inset` is the empty margin around the tile, in design units.
func render(px: Int, style: Style, inset: CGFloat = 2) -> CGImage {
    let ctx = CGContext(data: nil, width: px, height: px, bitsPerComponent: 8, bytesPerRow: 0,
                        space: CGColorSpace(name: CGColorSpace.sRGB)!,
                        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    ctx.scaleBy(x: CGFloat(px) / 100, y: CGFloat(px) / 100)
    ctx.setShouldSmoothFonts(false)

    // Design space is 100×100 with y up; the tile fills 100 - 2*inset.
    let side = 100 - 2 * inset
    let k = side / 96 // sketch proportions were drawn on a 96-unit tile
    if style != .template {
        let tile = CGPath(roundedRect: CGRect(x: inset, y: inset, width: side, height: side),
                          cornerWidth: 22 * k, cornerHeight: 22 * k, transform: nil)
        ctx.addPath(tile)
        ctx.clip()
        let g = CGGradient(colorsSpace: nil, colors: [tealTop, tealBottom] as CFArray, locations: [0, 1])!
        ctx.drawLinearGradient(g, start: CGPoint(x: 0, y: 100 - inset), end: CGPoint(x: 0, y: inset), options: [])
        ctx.resetClip()
    }

    let fontSize: CGFloat
    let glyphMidY: CGFloat
    switch style {
    case .full: fontSize = 46 * k; glyphMidY = 50 + 3.5 * k
    case .small: fontSize = 54 * k; glyphMidY = 50
    case .tray: fontSize = 54 * k; glyphMidY = 57 // above the state dot in the lower right corner
    case .template: fontSize = 66; glyphMidY = 50
    }
    let rColor: CGColor = style == .full || style == .small ? amber : white
    let line = monogram(size: fontSize, r: rColor)
    let b = CTLineGetBoundsWithOptions(line, .useGlyphPathBounds)
    ctx.textPosition = CGPoint(x: 50 - b.midX, y: glyphMidY - b.midY)
    CTLineDraw(line, ctx)

    if style == .full {
        ctx.setFillColor(white.copy(alpha: 0.35)!)
        let bar = CGRect(x: 50 - 28 * k, y: 50 - 31 * k, width: 56 * k, height: 5 * k)
        ctx.addPath(CGPath(roundedRect: bar, cornerWidth: 2.5 * k, cornerHeight: 2.5 * k, transform: nil))
        ctx.fillPath()
    }

    var image = ctx.makeImage()!
    if style == .template {
        // Template images use only alpha: turn the white glyphs black.
        let t = CGContext(data: nil, width: px, height: px, bitsPerComponent: 8, bytesPerRow: 0,
                          space: CGColorSpace(name: CGColorSpace.sRGB)!,
                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
        t.clip(to: CGRect(x: 0, y: 0, width: px, height: px), mask: alphaMask(image))
        t.setFillColor(CGColor(srgbRed: 0, green: 0, blue: 0, alpha: 1))
        t.fill(CGRect(x: 0, y: 0, width: px, height: px))
        image = t.makeImage()!
    }
    return image
}

func alphaMask(_ image: CGImage) -> CGImage {
    let w = image.width, h = image.height
    let m = CGContext(data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: 0,
                      space: CGColorSpaceCreateDeviceGray(), bitmapInfo: CGImageAlphaInfo.alphaOnly.rawValue)!
    m.draw(image, in: CGRect(x: 0, y: 0, width: w, height: h))
    // An alpha-only bitmap can't be a mask directly; rebuild it as a grayscale image.
    let gray = CGContext(data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: m.bytesPerRow,
                         space: CGColorSpaceCreateDeviceGray(), bitmapInfo: CGImageAlphaInfo.none.rawValue)!
    memcpy(gray.data!, m.data!, m.bytesPerRow * h)
    return gray.makeImage()!
}

func png(_ image: CGImage) -> Data {
    let data = NSMutableData()
    let dest = CGImageDestinationCreateWithData(data, UTType.png.identifier as CFString, 1, nil)!
    CGImageDestinationAddImage(dest, image, nil)
    CGImageDestinationFinalize(dest)
    return data as Data
}

func write(_ data: Data, _ path: String) {
    let url = root.appendingPathComponent(path)
    try! FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
    try! data.write(to: url)
    print("→ \(path)")
}

/// ICO with PNG-compressed entries (Windows Vista and later).
func ico(_ sizes: [Int]) -> Data {
    let images = sizes.map { png(render(px: $0, style: $0 <= 32 ? .small : .full)) }
    var out = Data()
    func u16(_ v: Int) { out.append(contentsOf: [UInt8(v & 0xFF), UInt8(v >> 8 & 0xFF)]) }
    func u32(_ v: Int) { u16(v & 0xFFFF); u16(v >> 16) }
    u16(0); u16(1); u16(sizes.count)
    var offset = 6 + 16 * sizes.count
    for (size, data) in zip(sizes, images) {
        out.append(UInt8(size >= 256 ? 0 : size)); out.append(UInt8(size >= 256 ? 0 : size))
        out.append(0); out.append(0)
        u16(1); u16(32); u32(data.count); u32(offset)
        offset += data.count
    }
    images.forEach { out.append($0) }
    return out
}

// macOS app icon: tile 824/1024 of the canvas, as on the Big Sur grid.
let iconset = FileManager.default.temporaryDirectory.appendingPathComponent("SelectRack.iconset")
try? FileManager.default.removeItem(at: iconset)
try! FileManager.default.createDirectory(at: iconset, withIntermediateDirectories: true)
let macInset: CGFloat = 100 / 1024 * 100
for base in [16, 32, 128, 256, 512] {
    for scale in [1, 2] {
        let px = base * scale
        let name = scale == 1 ? "icon_\(base)x\(base).png" : "icon_\(base)x\(base)@2x.png"
        try! png(render(px: px, style: px <= 32 ? .small : .full, inset: macInset))
            .write(to: iconset.appendingPathComponent(name))
    }
}
let iconutil = Process()
iconutil.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
iconutil.arguments = ["-c", "icns", iconset.path, "-o", root.appendingPathComponent("mac/Resources/AppIcon.icns").path]
try! iconutil.run()
iconutil.waitUntilExit()
precondition(iconutil.terminationStatus == 0, "iconutil failed")
print("→ mac/Resources/AppIcon.icns")

write(png(render(px: 36, style: .template)), "mac/Resources/MenuBarIcon.png")
write(ico([16, 20, 24, 32, 40, 48, 64, 256]), "WingRackSwitch/Resources/AppIcon.ico")
write(png(render(px: 32, style: .tray, inset: 0)), "WingRackSwitch/Resources/TrayIcon.png")
