import AppKit
import CoreGraphics
import Foundation

struct IconSpec {
    let filename: String
    let sizeLabel: String
    let scale: String
    let pixels: Int
}

func buildIconSpecs() -> [IconSpec] {
    [
        IconSpec(filename: "icon_16x16.png", sizeLabel: "16x16", scale: "1x", pixels: 16),
        IconSpec(filename: "icon_16x16@2x.png", sizeLabel: "16x16", scale: "2x", pixels: 32),
        IconSpec(filename: "icon_32x32.png", sizeLabel: "32x32", scale: "1x", pixels: 32),
        IconSpec(filename: "icon_32x32@2x.png", sizeLabel: "32x32", scale: "2x", pixels: 64),
        IconSpec(filename: "icon_128x128.png", sizeLabel: "128x128", scale: "1x", pixels: 128),
        IconSpec(filename: "icon_128x128@2x.png", sizeLabel: "128x128", scale: "2x", pixels: 256),
        IconSpec(filename: "icon_256x256.png", sizeLabel: "256x256", scale: "1x", pixels: 256),
        IconSpec(filename: "icon_256x256@2x.png", sizeLabel: "256x256", scale: "2x", pixels: 512),
        IconSpec(filename: "icon_512x512.png", sizeLabel: "512x512", scale: "1x", pixels: 512),
        IconSpec(filename: "icon_512x512@2x.png", sizeLabel: "512x512", scale: "2x", pixels: 1024)
    ]
}

func renderIconImage(pixels: Int) -> Data? {
    let size = CGFloat(pixels)
    let colorSpace = CGColorSpaceCreateDeviceRGB()

    guard let ctx = CGContext(
        data: nil,
        width: pixels,
        height: pixels,
        bitsPerComponent: 8,
        bytesPerRow: 0,
        space: colorSpace,
        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
    ) else {
        return nil
    }

    let fullRect = CGRect(x: 0, y: 0, width: size, height: size)
    let inset = size * 0.08
    let cardRect = fullRect.insetBy(dx: inset, dy: inset)
    let corner = size * 0.21
    let bgPath = CGPath(roundedRect: cardRect, cornerWidth: corner, cornerHeight: corner, transform: nil)

    ctx.saveGState()
    ctx.addPath(bgPath)
    ctx.clip()

    let bgColors = [
        CGColor(red: 0.08, green: 0.12, blue: 0.24, alpha: 1.0),
        CGColor(red: 0.13, green: 0.24, blue: 0.45, alpha: 1.0),
        CGColor(red: 0.09, green: 0.36, blue: 0.56, alpha: 1.0)
    ] as CFArray

    if let gradient = CGGradient(colorsSpace: colorSpace, colors: bgColors, locations: [0.0, 0.55, 1.0]) {
        ctx.drawLinearGradient(
            gradient,
            start: CGPoint(x: 0, y: size),
            end: CGPoint(x: size, y: 0),
            options: []
        )
    }

    ctx.restoreGState()

    // Outer subtle rim highlight
    ctx.saveGState()
    ctx.addPath(bgPath)
    ctx.setStrokeColor(CGColor(red: 0.55, green: 0.80, blue: 1.0, alpha: 0.35))
    ctx.setLineWidth(max(1.0, size * 0.015))
    ctx.strokePath()
    ctx.restoreGState()

    // Disk platter ring
    let center = CGPoint(x: size * 0.5, y: size * 0.54)
    let outerR = size * 0.28
    let innerR = size * 0.10

    drawPartitionArc(ctx: ctx, center: center, outerR: outerR, innerR: innerR, startDeg: 90, endDeg: 225, color: CGColor(red: 0.24, green: 0.72, blue: 0.98, alpha: 0.96))
    drawPartitionArc(ctx: ctx, center: center, outerR: outerR, innerR: innerR, startDeg: 230, endDeg: 335, color: CGColor(red: 0.31, green: 0.86, blue: 0.65, alpha: 0.96))
    drawPartitionArc(ctx: ctx, center: center, outerR: outerR, innerR: innerR, startDeg: 340, endDeg: 445, color: CGColor(red: 0.98, green: 0.68, blue: 0.24, alpha: 0.96))

    // Center hub
    let hubRect = CGRect(x: center.x - innerR * 0.62, y: center.y - innerR * 0.62, width: innerR * 1.24, height: innerR * 1.24)
    ctx.setFillColor(CGColor(red: 0.93, green: 0.96, blue: 1.0, alpha: 0.95))
    ctx.fillEllipse(in: hubRect)

    // Bottom visual partition bar strip
    let barW = size * 0.56
    let barH = size * 0.085
    let barX = (size - barW) * 0.5
    let barY = size * 0.165
    let barRect = CGRect(x: barX, y: barY, width: barW, height: barH)
    let barPath = CGPath(roundedRect: barRect, cornerWidth: barH * 0.4, cornerHeight: barH * 0.4, transform: nil)

    ctx.saveGState()
    ctx.addPath(barPath)
    ctx.clip()

    ctx.setFillColor(CGColor(red: 0.24, green: 0.72, blue: 0.98, alpha: 1.0))
    ctx.fill(CGRect(x: barX, y: barY, width: barW * 0.45, height: barH))

    ctx.setFillColor(CGColor(red: 0.31, green: 0.86, blue: 0.65, alpha: 1.0))
    ctx.fill(CGRect(x: barX + barW * 0.47, y: barY, width: barW * 0.30, height: barH))

    ctx.setFillColor(CGColor(red: 0.98, green: 0.68, blue: 0.24, alpha: 1.0))
    ctx.fill(CGRect(x: barX + barW * 0.79, y: barY, width: barW * 0.21, height: barH))
    ctx.restoreGState()

    guard let cgImage = ctx.makeImage() else {
        return nil
    }

    let rep = NSBitmapImageRep(cgImage: cgImage)
    return rep.representation(using: .png, properties: [:])
}

func drawPartitionArc(
    ctx: CGContext,
    center: CGPoint,
    outerR: CGFloat,
    innerR: CGFloat,
    startDeg: CGFloat,
    endDeg: CGFloat,
    color: CGColor
) {
    let startRad = startDeg * .pi / 180.0
    let endRad = endDeg * .pi / 180.0

    let path = CGMutablePath()
    path.addArc(center: center, radius: outerR, startAngle: startRad, endAngle: endRad, clockwise: false)
    path.addArc(center: center, radius: innerR, startAngle: endRad, endAngle: startRad, clockwise: true)
    path.closeSubpath()

    ctx.saveGState()
    ctx.addPath(path)
    ctx.setFillColor(color)
    ctx.fillPath()
    ctx.restoreGState()
}

func runGenerator() throws {
    let fm = FileManager.default
    let outDir = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
        .appendingPathComponent("KanoAyuPartitionMagic/Assets.xcassets/AppIcon.appiconset")

    try fm.createDirectory(at: outDir, withIntermediateDirectories: true)

    let specs = buildIconSpecs()
    var imagesJson: [[String: Any]] = []

    for spec in specs {
        guard let pngData = renderIconImage(pixels: spec.pixels) else {
            fatalError("Failed to render \(spec.filename)")
        }

        let fileUrl = outDir.appendingPathComponent(spec.filename)
        try pngData.write(to: fileUrl)

        imagesJson.append([
            "filename": spec.filename,
            "idiom": "mac",
            "scale": spec.scale,
            "size": spec.sizeLabel
        ])
    }

    let contents: [String: Any] = [
        "images": imagesJson,
        "info": ["author": "xcode", "version": 1]
    ]

    let jsonData = try JSONSerialization.data(withJSONObject: contents, options: [.prettyPrinted, .sortedKeys])
    try jsonData.write(to: outDir.appendingPathComponent("Contents.json"))
    print("Generated \(specs.count) icon assets in \(outDir.path)")
}

try runGenerator()
