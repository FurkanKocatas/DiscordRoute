import AppKit

/// DiscordRoute's route glyph (start node, S-curve, arrow head), drawn with the same geometry as
/// scripts/make-icons.ps1. Original artwork, no third-party logos.
enum RouteIcon {
    enum Tint { case off, on, retry }

    static let blurple = NSColor(srgbRed: 88 / 255, green: 101 / 255, blue: 242 / 255, alpha: 1)   // #5865F2
    static let amber = NSColor(srgbRed: 214 / 255, green: 138 / 255, blue: 40 / 255, alpha: 1)    // #D68A28
    static let grey = NSColor(srgbRed: 96 / 255, green: 102 / 255, blue: 118 / 255, alpha: 1)     // #606676
    static let appBlurple = NSColor(srgbRed: 79 / 255, green: 91 / 255, blue: 230 / 255, alpha: 1) // app.ico tile

    /// Strokes the glyph into a square (y pointing down). `zoom` enlarges it around the centre when there is no tile.
    static func drawGlyph(in r: NSRect, color: NSColor, zoom: CGFloat = 1, lineScale: CGFloat = 0.11) {
        let s = r.width
        func p(_ x: CGFloat, _ y: CGFloat) -> NSPoint {
            NSPoint(x: r.minX + ((x - 0.5) * zoom + 0.5) * s, y: r.minY + ((y - 0.5) * zoom + 0.5) * s)
        }
        color.set()
        let line = NSBezierPath()
        line.lineWidth = max(1.6, s * lineScale * zoom)
        line.lineCapStyle = .round
        line.lineJoinStyle = .round
        let p0 = p(0.27, 0.73), p3 = p(0.65, 0.31)
        line.move(to: p0)
        line.curve(to: p3, controlPoint1: p(0.27, 0.44), controlPoint2: p(0.65, 0.60))
        let ah: CGFloat = 0.17
        line.move(to: p(0.65 - ah, 0.31 + ah * 0.15))
        line.line(to: p(0.65, 0.31 - ah * 0.9))
        line.line(to: p(0.65 + ah, 0.31 + ah * 0.15))
        line.stroke()
        let nr = max(1.8, s * 0.10 * zoom)
        NSBezierPath(ovalIn: NSRect(x: p0.x - nr, y: p0.y - nr, width: 2 * nr, height: 2 * nr)).fill()
    }

    /// Menu bar image, 18 pt: a template (adapts to the menu bar) when off, blurple when on, amber while retrying.
    static func menuBar(_ tint: Tint) -> NSImage {
        let image = NSImage(size: NSSize(width: 18, height: 18), flipped: true) { r in
            drawGlyph(in: r.insetBy(dx: 0.5, dy: 0.5), color: tint == .on ? blurple : tint == .retry ? amber : .black, zoom: 1.32, lineScale: 0.09)
            return true
        }
        image.isTemplate = tint == .off
        return image
    }

    /// Rounded tile with a white glyph, like the Windows icons: blurple on, grey off, amber retrying.
    static func tile(_ size: CGFloat, _ tint: Tint) -> NSImage {
        NSImage(size: NSSize(width: size, height: size), flipped: true) { r in
            drawTile(in: r, background: tint == .on ? appBlurple : tint == .retry ? amber : grey)
            return true
        }
    }

    static func drawTile(in r: NSRect, background bg: NSColor) {
        let s = r.width
        let pad = s <= 20 ? 0.5 : s * 0.04
        let rect = r.insetBy(dx: pad, dy: pad)
        let path = NSBezierPath(roundedRect: rect, xRadius: s * 0.24, yRadius: s * 0.24)
        let c = bg.usingColorSpace(.sRGB) ?? bg
        let top = NSColor(srgbRed: min(1, c.redComponent + 28 / 255), green: min(1, c.greenComponent + 28 / 255), blue: min(1, c.blueComponent + 18 / 255), alpha: 1)
        NSGradient(starting: top, ending: c)?.draw(in: path, angle: 45)
        drawGlyph(in: r, color: .white)
    }

    /// Writes AppIcon.iconset PNGs (used by scripts/build-mac.sh with iconutil). Run: DiscordRoute --write-icons DIR
    static func writeIconset(to dir: String) {
        let sizes: [(String, Int)] = [
            ("16x16", 16), ("16x16@2x", 32), ("32x32", 32), ("32x32@2x", 64), ("128x128", 128),
            ("128x128@2x", 256), ("256x256", 256), ("256x256@2x", 512), ("512x512", 512), ("512x512@2x", 1024),
        ]
        try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        for (name, px) in sizes {
            guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8, samplesPerPixel: 4,
                                             hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { continue }
            NSGraphicsContext.saveGraphicsState()
            NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
            // macOS app icons sit on a ~10 % margin; flip so the glyph matches the Windows orientation.
            let ctx = NSGraphicsContext.current!.cgContext
            ctx.translateBy(x: 0, y: CGFloat(px))
            ctx.scaleBy(x: 1, y: -1)
            let m = CGFloat(px) * 0.1
            drawTile(in: NSRect(x: m, y: m, width: CGFloat(px) - 2 * m, height: CGFloat(px) - 2 * m), background: appBlurple)
            NSGraphicsContext.restoreGraphicsState()
            try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: dir).appendingPathComponent("icon_\(name).png"))
        }
    }
}
