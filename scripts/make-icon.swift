import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

let directory = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!

func color(_ red: CGFloat, _ green: CGFloat, _ blue: CGFloat, _ alpha: CGFloat = 1) -> CGColor {
    CGColor(red: red, green: green, blue: blue, alpha: alpha)
}

func drawMark(_ canvas: CGContext, path: CGPath, width: CGFloat, top: CGColor, bottom: CGColor) {
    canvas.saveGState()
    canvas.setLineWidth(width)
    canvas.setLineJoin(.round)
    canvas.setLineCap(.round)
    canvas.addPath(path)
    canvas.replacePathWithStrokedPath()
    canvas.clip()
    let gradient = CGGradient(colorsSpace: colorSpace, colors: [top, bottom] as CFArray, locations: [0, 1])!
    canvas.drawLinearGradient(gradient, start: CGPoint(x: 410, y: 765), end: CGPoint(x: 530, y: 285),
                              options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
    canvas.restoreGState()
}

func icon(size: Int) -> CGImage {
    let canvas = CGContext(data: nil, width: size, height: size, bitsPerComponent: 8, bytesPerRow: size * 4,
                           space: colorSpace, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    let scale = CGFloat(size) / 1024
    canvas.scaleBy(x: scale, y: scale)

    let tile = CGRect(x: 96, y: 105, width: 832, height: 832)
    let outline = CGPath(roundedRect: tile, cornerWidth: 188, cornerHeight: 188, transform: nil)
    canvas.saveGState()
    canvas.setShadow(offset: CGSize(width: 0, height: -19), blur: 39, color: color(0.02, 0.024, 0.034, 0.38))
    canvas.setFillColor(color(0.075, 0.084, 0.105))
    canvas.addPath(outline)
    canvas.fillPath()
    canvas.restoreGState()

    canvas.saveGState()
    canvas.addPath(outline)
    canvas.clip()
    let surface = CGGradient(colorsSpace: colorSpace,
                              colors: [color(0.21, 0.23, 0.27), color(0.09, 0.10, 0.12), color(0.04, 0.048, 0.064)] as CFArray,
                              locations: [0, 0.55, 1])!
    canvas.drawLinearGradient(surface, start: CGPoint(x: 225, y: 940), end: CGPoint(x: 746, y: 108),
                              options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
    let reflection = CGGradient(colorsSpace: colorSpace,
                                 colors: [color(0.71, 0.78, 0.91, 0.17), color(0.71, 0.78, 0.91, 0)] as CFArray,
                                 locations: [0, 1])!
    let light = CGPoint(x: 348, y: 971)
    canvas.drawRadialGradient(reflection, startCenter: light, startRadius: 0, endCenter: light, endRadius: 665, options: [])
    canvas.addPath(outline)
    canvas.setLineWidth(size <= 32 ? 16 : 9)
    canvas.setStrokeColor(color(0.75, 0.81, 0.91, size <= 32 ? 0.20 : 0.30))
    canvas.strokePath()
    canvas.restoreGState()

    let stem = CGMutablePath()
    stem.move(to: CGPoint(x: 350, y: 322))
    stem.addLine(to: CGPoint(x: 350, y: 626))
    stem.addCurve(to: CGPoint(x: 449, y: 726), control1: CGPoint(x: 350, y: 692), control2: CGPoint(x: 383, y: 726))
    stem.addLine(to: CGPoint(x: 687, y: 726))
    drawMark(canvas, path: stem, width: size <= 32 ? 112 : 102, top: color(0.97, 0.98, 1), bottom: color(0.63, 0.70, 0.81))

    let band = CGMutablePath()
    band.move(to: CGPoint(x: 382, y: 518))
    band.addCurve(to: CGPoint(x: 625, y: 537), control1: CGPoint(x: 472, y: 518), control2: CGPoint(x: 581, y: 507))
    drawMark(canvas, path: band, width: size <= 32 ? 105 : 94, top: color(0.86, 0.91, 0.98), bottom: color(0.62, 0.70, 0.83))
    return canvas.makeImage()!
}

let sizes: [(Int, String)] = [
    (16, "icon_16x16"), (32, "icon_16x16@2x"),
    (32, "icon_32x32"), (64, "icon_32x32@2x"),
    (128, "icon_128x128"), (256, "icon_128x128@2x"),
    (256, "icon_256x256"), (512, "icon_256x256@2x"),
    (512, "icon_512x512"), (1024, "icon_512x512@2x")
]
for (size, name) in sizes {
    let output = directory.appendingPathComponent(name).appendingPathExtension("png")
    let writer = CGImageDestinationCreateWithURL(output as CFURL, UTType.png.identifier as CFString, 1, nil)!
    CGImageDestinationAddImage(writer, icon(size: size), nil)
    guard CGImageDestinationFinalize(writer) else {
        throw CocoaError(.fileWriteUnknown, userInfo: [NSURLErrorKey: output])
    }
}
