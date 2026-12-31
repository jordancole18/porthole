// Draws the Mac icon's sizes and the disk image's background: swift art.swift <folder>
import AppKit

let folder = CommandLine.arguments[1]

func draw(_ name: String, _ width: Int, _ height: Int, dpi: CGFloat = 72, _ body: (CGFloat, CGFloat) -> Void) {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height, bitsPerSample: 8, samplesPerPixel: 4,
                               hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    body(CGFloat(width), CGFloat(height))
    rep.size = NSSize(width: CGFloat(width) * 72 / dpi, height: CGFloat(height) * 72 / dpi)
    try! rep.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: "\(folder)/\(name).png"))
}
func color(_ hex: Int) -> NSColor {
    NSColor(deviceRed: CGFloat(hex >> 16) / 255, green: CGFloat(hex >> 8 & 255) / 255, blue: CGFloat(hex & 255) / 255, alpha: 1)
}
func ring(_ x: CGFloat, _ y: CGFloat, _ r: CGFloat) -> NSBezierPath { NSBezierPath(ovalIn: NSRect(x: x - r, y: y - r, width: 2 * r, height: 2 * r)) }

// A brass porthole with the sea behind it, on the rounded square Mac icons use.
for (name, size) in [("16x16", 16), ("16x16@2x", 32), ("32x32", 32), ("32x32@2x", 64), ("128x128", 128), ("128x128@2x", 256),
                     ("256x256", 256), ("256x256@2x", 512), ("512x512", 512), ("512x512@2x", 1024)] {
    draw("Porthole.iconset/icon_\(name)", size, size) { s, _ in
        let u = s / 1024
        let tile = NSBezierPath(roundedRect: NSRect(x: 100 * u, y: 100 * u, width: 824 * u, height: 824 * u), xRadius: 186 * u, yRadius: 186 * u)
        NSGradient(starting: color(0x3A3F45), ending: color(0x1D2023))!.draw(in: tile, angle: -90)
        let c = 512 * u
        NSGradient(starting: color(0xF3C871), ending: color(0xBD8000))!.draw(in: ring(c, c, 320 * u), angle: -90)
        color(0x5C3D00).setFill()
        for i in 0..<8 { let a = CGFloat(i) * .pi / 4 + .pi / 8; ring(c + cos(a) * 272 * u, c + sin(a) * 272 * u, 20 * u).fill() }
        let glass = ring(c, c, 222 * u)
        NSGradient(starting: color(0xBFE3F5), ending: color(0x6FB2DC))!.draw(in: glass, angle: -90)
        NSGraphicsContext.current!.saveGraphicsState()
        glass.addClip()
        for (level, height, shade) in [(500, 26, 0x2F7FB8), (420, 30, 0x1B5E92)] {
            let wave = NSBezierPath()
            wave.move(to: NSPoint(x: 0, y: 0))
            for x in stride(from: 0, through: 1024, by: 8) {
                wave.line(to: NSPoint(x: CGFloat(x) * u, y: (CGFloat(level) + CGFloat(height) * sin(CGFloat(x) / 52 + CGFloat(level))) * u))
            }
            wave.line(to: NSPoint(x: s, y: 0))
            color(shade).setFill()
            wave.fill()
        }
        NSGraphicsContext.current!.restoreGraphicsState()
        color(0x5C3D00).setStroke()
        glass.lineWidth = 10 * u
        glass.stroke()
    }
}

// Light, since Finder writes the names under the icons in black.
for scale in [1, 2] {
    draw(scale == 1 ? "background" : "background@2x", 600 * scale, 380 * scale, dpi: CGFloat(72 * scale)) { w, h in
        let u = w / 600
        color(0xF5F6F7).setFill()
        NSRect(x: 0, y: 0, width: w, height: h).fill()
        let arrow = NSBezierPath()
        arrow.move(to: NSPoint(x: 258 * u, y: 200 * u)); arrow.line(to: NSPoint(x: 342 * u, y: 200 * u))
        arrow.move(to: NSPoint(x: 320 * u, y: 222 * u)); arrow.line(to: NSPoint(x: 342 * u, y: 200 * u)); arrow.line(to: NSPoint(x: 320 * u, y: 178 * u))
        arrow.lineWidth = 6 * u; arrow.lineCapStyle = .round; arrow.lineJoinStyle = .round
        color(0xBD8000).setStroke()
        arrow.stroke()
        let text = "Drag Porthole into Applications" as NSString
        let look: [NSAttributedString.Key: Any] = [.font: NSFont.systemFont(ofSize: 15 * u, weight: .medium), .foregroundColor: color(0x59616A)]
        text.draw(at: NSPoint(x: (w - text.size(withAttributes: look).width) / 2, y: 52 * u), withAttributes: look)
    }
}
