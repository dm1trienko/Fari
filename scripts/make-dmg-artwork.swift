import AppKit
import CoreText
import ImageIO
import UniformTypeIdentifiers

// The coordinates below are Finder points, measured from the top left of icon view.
let output = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
let brand = CommandLine.arguments[2]
// Finder keeps icon positions fixed on resize. The canvas extends beyond the initial
// 660 × 408 point view, including on an ultrawide display or a zoomed Finder window.
let width: CGFloat = 2560
let height: CGFloat = 1600
let space = CGColorSpace(name: CGColorSpace.sRGB)!
func ink(_ r: CGFloat, _ g: CGFloat, _ b: CGFloat, _ a: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: r, green: g, blue: b, alpha: a)
}
func rect(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat) -> CGRect {
    CGRect(x: x, y: height - y - h, width: w, height: h)
}
func point(_ x: CGFloat, _ y: CGFloat) -> CGPoint { CGPoint(x: x, y: height - y) }
func gradient(_ ctx: CGContext, _ rect: CGRect, _ first: CGColor, _ last: CGColor) {
    ctx.drawLinearGradient(
        CGGradient(colorsSpace: space, colors: [first, last] as CFArray, locations: [0, 1])!,
        start: CGPoint(x: rect.minX, y: rect.maxY), end: CGPoint(x: rect.maxX, y: rect.minY),
        options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
}
func glow(_ ctx: CGContext, _ center: CGPoint, _ radius: CGFloat, _ color: CGColor) {
    let gradient = CGGradient(
        colorsSpace: space, colors: [color, color.copy(alpha: 0)!] as CFArray, locations: [0, 1])!
    ctx.drawRadialGradient(
        gradient, startCenter: center, startRadius: 0, endCenter: center, endRadius: radius, options: [])
}
func text(
    _ ctx: CGContext, _ value: String, x: CGFloat, baseline: CGFloat, size: CGFloat,
    weight: NSFont.Weight, color: CGColor, maxWidth: CGFloat
) {
    let attr = NSAttributedString(
        string: value,
        attributes: [
            .font: NSFont.systemFont(ofSize: size, weight: weight),
            .foregroundColor: NSColor(cgColor: color)!,
        ])
    let line = CTLineCreateWithAttributedString(attr)
    let scale = min(1, maxWidth / max(1, CGFloat(CTLineGetTypographicBounds(line, nil, nil, nil))))
    ctx.saveGState()
    let origin = point(x, baseline)
    ctx.translateBy(x: origin.x, y: origin.y)
    ctx.scaleBy(x: scale, y: scale)
    ctx.textMatrix = .identity
    ctx.textPosition = .zero
    CTLineDraw(line, ctx)
    ctx.restoreGState()
}
func background(scale: Int) throws {
    let ctx = CGContext(
        data: nil, width: Int(width) * scale, height: Int(height) * scale, bitsPerComponent: 8,
        bytesPerRow: 0,
        space: space, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
    ctx.scaleBy(x: CGFloat(scale), y: CGFloat(scale))
    let screen = CGRect(origin: .zero, size: CGSize(width: width, height: height))
    ctx.setFillColor(ink(0.074, 0.088, 0.104))
    ctx.fill(screen)
    glow(ctx, point(236, 161), 830, ink(0.18, 0.25, 0.235, 0.48))
    // Faint audio contours continue naturally when Finder's window is expanded.
    for band in 0..<18 {
        let path = CGMutablePath()
        for i in 0...124 {
            let x = 660 + CGFloat(i) * 9
            let t = (x - 660) / 850
            let taper = pow(max(0, sin(.pi * min(1, t))), 1.3)
            let y =
                201 + CGFloat(band - 9) * (3.0 + 1.4 * taper) + taper
                * (43 * sin(t * 7 + CGFloat(band) * 0.10) + 19 * cos(t * 12))
            let p = point(x, y)
            if i == 0 { path.move(to: p) } else { path.addLine(to: p) }
        }
        ctx.addPath(path)
        ctx.setStrokeColor(ink(0.53, 0.74, 0.69, 0.055))
        ctx.setLineWidth(0.7)
        ctx.strokePath()
    }
    glow(ctx, point(590, 68), 270, ink(0.29, 0.53, 0.48, 0.25))
    // Fari's dotted voice wave, fading into the upper-right of the canvas.
    for i in 0..<62 {
        let t = CGFloat(i) / 61
        let peak = sin(.pi * t) * pow(0.56 + 0.44 * cos(3.35 * .pi * t + 0.9), 2.0)
        let band = 2 + Int(peak * 13)
        for j in -band...band {
            let distance = abs(CGFloat(j)) / CGFloat(band + 1)
            let alpha = (0.10 + 0.35 * (1 - distance)) * sin(.pi * t)
            ctx.setFillColor(ink(0.64, 0.87, 0.80, alpha))
            ctx.fillEllipse(
                in: rect(370 + t * 270, 50 + CGFloat(j) * 3.1 - 9 * sin(2.0 * .pi * t), 1.25, 1.25))
        }
    }
    text(
        ctx, "Установка " + brand, x: 40, baseline: 54, size: 30, weight: .semibold,
        color: ink(0.94, 0.97, 0.96), maxWidth: 345)
    text(
        ctx, "Перетащи приложение в «Программы».", x: 41, baseline: 82, size: 15, weight: .regular,
        color: ink(0.70, 0.77, 0.76), maxWidth: 450)

    // One translucent surface, with true Finder items placed above its two ends.
    let pane = rect(40, 108, 580, 164)
    let path = CGPath(roundedRect: pane, cornerWidth: 37, cornerHeight: 37, transform: nil)
    ctx.saveGState()
    ctx.setShadow(offset: CGSize(width: 0, height: -5), blur: 13, color: ink(0, 0, 0, 0.27))
    ctx.addPath(path)
    ctx.setFillColor(ink(0.20, 0.27, 0.27))
    ctx.fillPath()
    ctx.restoreGState()
    ctx.saveGState()
    ctx.addPath(path)
    ctx.clip()
    gradient(ctx, pane, ink(0.26, 0.335, 0.33), ink(0.15, 0.196, 0.21))
    glow(ctx, point(100, 114), 265, ink(0.64, 0.82, 0.75, 0.12))
    glow(ctx, point(565, 263), 205, ink(0.50, 0.69, 0.68, 0.10))
    ctx.restoreGState()
    ctx.addPath(path)
    ctx.setStrokeColor(ink(0.82, 0.92, 0.88, 0.35))
    ctx.setLineWidth(0.8)
    ctx.strokePath()
    let arrow = CGMutablePath()
    arrow.move(to: point(303, 186))
    arrow.addLine(to: point(355, 186))
    arrow.move(to: point(344, 175))
    arrow.addLine(to: point(355, 186))
    arrow.addLine(to: point(344, 197))
    ctx.addPath(arrow)
    ctx.setLineWidth(3.5)
    ctx.setLineJoin(.round)
    ctx.setLineCap(.round)
    ctx.setStrokeColor(ink(0.70, 0.87, 0.81))
    ctx.strokePath()
    // Neutral nameplates keep Finder's own black or white filename labels legible in either appearance.
    for badge in [rect(105, 222, 120, 23), rect(435, 222, 120, 23), rect(506, 345, 106, 23)] {
        let path = CGPath(roundedRect: badge, cornerWidth: 10, cornerHeight: 10, transform: nil)
        ctx.saveGState()
        ctx.addPath(path)
        ctx.clip()
        gradient(ctx, badge, ink(0.462, 0.464, 0.461), ink(0.458, 0.462, 0.458))
        ctx.restoreGState()
        ctx.addPath(path)
        ctx.setStrokeColor(ink(0.86, 0.94, 0.89, 0.24))
        ctx.setLineWidth(0.65)
        ctx.strokePath()
    }
    ctx.setStrokeColor(ink(0.62, 0.74, 0.70, 0.22))
    ctx.setLineWidth(0.65)
    ctx.move(to: point(42, 294))
    ctx.addLine(to: point(618, 294))
    ctx.strokePath()
    text(
        ctx, "Начало работы", x: 42, baseline: 330, size: 16, weight: .semibold, color: ink(0.88, 0.92, 0.90),
        maxWidth: 360)
    text(
        ctx, "Инструкция, исходный код и лицензии лежат в папке справа.", x: 42, baseline: 352, size: 12,
        weight: .regular,
        color: ink(0.67, 0.73, 0.72), maxWidth: 455)
    let destination = output.appendingPathComponent(scale == 1 ? "background.png" : "background@2x.png")
    let writer = CGImageDestinationCreateWithURL(
        destination as CFURL, UTType.png.identifier as CFString, 1, nil)!
    CGImageDestinationAddImage(
        writer, ctx.makeImage()!,
        [kCGImagePropertyDPIWidth: 72 * scale, kCGImagePropertyDPIHeight: 72 * scale] as CFDictionary)
    guard CGImageDestinationFinalize(writer) else { throw CocoaError(.fileWriteUnknown) }
}
try FileManager.default.createDirectory(at: output, withIntermediateDirectories: true)
try background(scale: 1)
try background(scale: 2)

// A real folder with a small, deliberately secondary help glyph. Its Finder label stays native.
if CommandLine.arguments.count > 3 {
    let folder = CommandLine.arguments[3]
    let icon = NSImage(size: NSSize(width: 256, height: 256), flipped: false) { _ in
        let c = NSGraphicsContext.current!.cgContext
        let box = CGRect(x: 89, y: 19, width: 78, height: 64)
        let folderPath = CGMutablePath()
        folderPath.move(to: CGPoint(x: box.minX, y: box.maxY - 8))
        folderPath.addQuadCurve(
            to: CGPoint(x: box.minX + 8, y: box.maxY), control: CGPoint(x: box.minX, y: box.maxY))
        folderPath.addLine(to: CGPoint(x: box.minX + 30, y: box.maxY))
        folderPath.addLine(to: CGPoint(x: box.minX + 38, y: box.maxY - 8))
        folderPath.addLine(to: CGPoint(x: box.maxX - 7, y: box.maxY - 8))
        folderPath.addQuadCurve(
            to: CGPoint(x: box.maxX, y: box.maxY - 15), control: CGPoint(x: box.maxX, y: box.maxY - 8))
        folderPath.addLine(to: CGPoint(x: box.maxX, y: box.minY + 8))
        folderPath.addQuadCurve(
            to: CGPoint(x: box.maxX - 8, y: box.minY), control: CGPoint(x: box.maxX, y: box.minY))
        folderPath.addLine(to: CGPoint(x: box.minX + 8, y: box.minY))
        folderPath.addQuadCurve(
            to: CGPoint(x: box.minX, y: box.minY + 8), control: CGPoint(x: box.minX, y: box.minY))
        folderPath.closeSubpath()
        c.addPath(folderPath)
        c.setFillColor(ink(0.50, 0.66, 0.61))
        c.fillPath()
        c.addPath(folderPath)
        c.setLineWidth(3)
        c.setStrokeColor(ink(0.74, 0.86, 0.81))
        c.strokePath()
        return true
    }
    guard NSWorkspace.shared.setIcon(icon, forFile: folder, options: []) else {
        throw CocoaError(.fileWriteUnknown)
    }
}
