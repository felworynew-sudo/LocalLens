import Foundation
import CoreGraphics
import CoreVideo

private enum LensLimits {
    static let maxDimension = 32768
    static let maxPixels = 80_000_000
    static let maxBoxWidth = 4096
    static let maxBoxHeight = 512
}

@inline(__always)
private func lensReadRGB(_ base: UnsafeRawPointer, _ offset: Int) -> UInt32 {
    let b = UInt32(base.load(fromByteOffset: offset, as: UInt8.self))
    let g = UInt32(base.load(fromByteOffset: offset + 1, as: UInt8.self))
    let r = UInt32(base.load(fromByteOffset: offset + 2, as: UInt8.self))
    return (r << 16) | (g << 8) | b
}

@inline(__always)
private func lensDistanceSquared(_ a: UInt32, _ b: UInt32) -> Int {
    let dr = Int((a >> 16) & 0xFF) - Int((b >> 16) & 0xFF)
    let dg = Int((a >> 8) & 0xFF) - Int((b >> 8) & 0xFF)
    let db = Int(a & 0xFF) - Int(b & 0xFF)
    return dr * dr + dg * dg + db * db
}

@inline(__always)
private func lensQuantBin(_ color: UInt32) -> Int {
    let r = Int((color >> 16) & 0xFF) >> 5
    let g = Int((color >> 8) & 0xFF) >> 5
    let b = Int(color & 0xFF) >> 5
    return (r << 6) | (g << 3) | b
}

// Returns 0 for anything that is not at least 20% along the background-to-foreground blend.
@inline(__always)
private func lensInkAlpha(_ color: UInt32,
                          bgR: Int, bgG: Int, bgB: Int,
                          fr: Int, fg: Int, fb: Int,
                          contrastSq: Int) -> Double {
    let dr = Int((color >> 16) & 0xFF) - bgR
    let dg = Int((color >> 8) & 0xFF) - bgG
    let db = Int(color & 0xFF) - bgB
    let dot = dr * fr + dg * fg + db * fb
    guard dot > 0 else { return 0 }
    guard dot * 100 >= contrastSq * 20 else { return 0 }
    let d2 = dr * dr + dg * dg + db * db
    let residual = d2 * contrastSq - dot * dot
    if residual > 0 && residual * 100 > d2 * contrastSq * 45 {
        return 0
    }
    let alpha = Double(dot) / Double(contrastSq)
    return alpha > 1.0 ? 1.0 : alpha
}

// Flat background check for room expansion. It also ignores sub-20% antialias tails.
@inline(__always)
private func lensIsRoomBackground(_ color: UInt32,
                                  bgR: Int, bgG: Int, bgB: Int,
                                  fr: Int, fg: Int, fb: Int,
                                  contrastSq: Int) -> Bool {
    let dr = Int((color >> 16) & 0xFF) - bgR
    let dg = Int((color >> 8) & 0xFF) - bgG
    let db = Int(color & 0xFF) - bgB
    let d2 = dr * dr + dg * dg + db * db
    if d2 <= 12 * 12 { return true }
    let dot = dr * fr + dg * fg + db * fb
    guard dot > 0 else { return false }
    if dot * 100 >= contrastSq * 20 { return false }
    let residual = d2 * contrastSq - dot * dot
    if residual > 0 && residual * 100 > d2 * contrastSq * 25 {
        return false
    }
    return true
}

fileprivate final class LensPixelStorage {
    let width: Int
    let height: Int
    let bytesPerRow: Int
    let base: UnsafeRawPointer
    private let buffer: CVPixelBuffer?
    private let owned: UnsafeMutableRawPointer?

    fileprivate init?(buffer: CVPixelBuffer) {
        let w = CVPixelBufferGetWidth(buffer)
        let h = CVPixelBufferGetHeight(buffer)
        let (pixels, overflow) = w.multipliedReportingOverflow(by: h)
        guard !overflow,
              CVPixelBufferGetPixelFormatType(buffer) == kCVPixelFormatType_32BGRA,
              w > 0, h > 0,
              w <= LensLimits.maxDimension, h <= LensLimits.maxDimension,
              pixels <= LensLimits.maxPixels else {
            return nil
        }

        let status = CVPixelBufferLockBaseAddress(buffer, .readOnly)
        guard status == kCVReturnSuccess, let rawBase = CVPixelBufferGetBaseAddress(buffer) else {
            if status == kCVReturnSuccess {
                CVPixelBufferUnlockBaseAddress(buffer, .readOnly)
            }
            return nil
        }
        let rowBytes = CVPixelBufferGetBytesPerRow(buffer)
        guard rowBytes >= w * 4 else {
            CVPixelBufferUnlockBaseAddress(buffer, .readOnly)
            return nil
        }

        self.width = w
        self.height = h
        self.bytesPerRow = rowBytes
        self.base = UnsafeRawPointer(rawBase)
        self.buffer = buffer
        self.owned = nil
    }

    fileprivate init?(width: Int, height: Int, bgra: [UInt8]) {
        guard width > 0, height > 0,
              width <= LensLimits.maxDimension, height <= LensLimits.maxDimension else {
            return nil
        }
        let (pixels, overflow) = width.multipliedReportingOverflow(by: height)
        guard !overflow, pixels <= LensLimits.maxPixels else { return nil }
        let (bytes, byteOverflow) = pixels.multipliedReportingOverflow(by: 4)
        guard !byteOverflow, bgra.count == bytes else { return nil }

        let raw = UnsafeMutableRawPointer.allocate(byteCount: bytes, alignment: 16)
        bgra.withUnsafeBytes { source in
            if let sourceBase = source.baseAddress {
                raw.copyMemory(from: sourceBase, byteCount: bytes)
            }
        }
        self.width = width
        self.height = height
        self.bytesPerRow = width * 4
        self.base = UnsafeRawPointer(raw)
        self.buffer = nil
        self.owned = raw
    }

    deinit {
        if let buffer = buffer {
            CVPixelBufferUnlockBaseAddress(buffer, .readOnly)
        }
        owned?.deallocate()
    }
}

fileprivate struct LensTrackPoint {
    let dx: Int
    let dy: Int
    let color: UInt32
}

private struct LensCellChoice {
    var score: Int
    var dx: Int
    var dy: Int
    var color: UInt32
}

struct InkSample {
    let box: CGRect
    let foreground: UInt32
    let background: UInt32
    let room: CGRect
    let anchor: Int
    let bold: Bool
    let flat: Bool

    private let points: [LensTrackPoint]
    private let foregroundPointCount: Int
    private let contrastSquared: Int

    fileprivate init(box: CGRect,
                     foreground: UInt32,
                     background: UInt32,
                     room: CGRect,
                     anchor: Int,
                     bold: Bool,
                     flat: Bool,
                     points: [LensTrackPoint],
                     foregroundPointCount: Int,
                     contrastSquared: Int) {
        self.box = box
        self.foreground = foreground
        self.background = background
        self.room = room
        self.anchor = anchor
        self.bold = bold
        self.flat = flat
        self.points = points
        self.foregroundPointCount = foregroundPointCount
        self.contrastSquared = contrastSquared
    }

    fileprivate var trackingPoints: [LensTrackPoint] { points }
    fileprivate var trackingForegroundCount: Int { foregroundPointCount }
    fileprivate var trackingContrastSquared: Int { contrastSquared }
}

struct LensPixels {
    let width: Int
    let height: Int
    private let storage: LensPixelStorage

    init?(_ buffer: CVPixelBuffer) {
        guard let storage = LensPixelStorage(buffer: buffer) else { return nil }
        self.storage = storage
        self.width = storage.width
        self.height = storage.height
    }

    init?(width: Int, height: Int, bgra: [UInt8]) {
        guard let storage = LensPixelStorage(width: width, height: height, bgra: bgra) else {
            return nil
        }
        self.storage = storage
        self.width = storage.width
        self.height = storage.height
    }

    func rgb(_ x: Int, _ y: Int) -> UInt32 {
        guard x >= 0, y >= 0, x < width, y < height else { return 0 }
        return lensReadRGB(storage.base, y * storage.bytesPerRow + x * 4)
    }

    var signature: UInt64 {
        var hash: UInt64 = 14695981039346656037
        func absorb(_ value: UInt64) {
            hash ^= value
            hash = hash &* 1099511628211
        }

        absorb(UInt64(width))
        absorb(UInt64(height))
        let base = storage.base
        let rowBytes = storage.bytesPerRow
        let grid = 32
        for gy in 0..<grid {
            let y = ((2 * gy + 1) * height) / (2 * grid)
            let rowOffset = y * rowBytes
            for gx in 0..<grid {
                let x = ((2 * gx + 1) * width) / (2 * grid)
                absorb(UInt64(lensReadRGB(base, rowOffset + x * 4)))
            }
        }
        hash ^= hash >> 33
        hash = hash &* 0xff51afd7ed558ccd
        hash ^= hash >> 33
        hash = hash &* 0xc4ceb9fe1a85ec53
        hash ^= hash >> 33
        return hash
    }

    func sample(_ rect: CGRect) -> InkSample? {
        guard !rect.isNull, !rect.isInfinite else { return nil }
        let r = rect.standardized
        guard r.origin.x.isFinite, r.origin.y.isFinite,
              r.size.width.isFinite, r.size.height.isFinite,
              r.minX.isFinite, r.minY.isFinite, r.maxX.isFinite, r.maxY.isFinite,
              r.width > 0, r.height > 0 else {
            return nil
        }

        let fw = CGFloat(width)
        let fh = CGFloat(height)
        guard r.maxX > 0, r.maxY > 0, r.minX < fw, r.minY < fh else { return nil }
        let clipX0 = max(CGFloat(0), min(fw, r.minX))
        let clipY0 = max(CGFloat(0), min(fh, r.minY))
        let clipX1 = max(CGFloat(0), min(fw, r.maxX))
        let clipY1 = max(CGFloat(0), min(fh, r.maxY))
        guard clipX1 > clipX0, clipY1 > clipY0 else { return nil }

        let x0 = max(0, min(width, Int(clipX0.rounded(.down))))
        let y0 = max(0, min(height, Int(clipY0.rounded(.down))))
        let x1 = max(0, min(width, Int(clipX1.rounded(.up))))
        let y1 = max(0, min(height, Int(clipY1.rounded(.up))))
        let w = x1 - x0
        let h = y1 - y0
        guard w >= 3, h >= 3,
              w <= LensLimits.maxBoxWidth, h <= LensLimits.maxBoxHeight else {
            return nil
        }
        let area = w * h
        let frameArea = width * height
        guard area * 3 <= frameArea else { return nil }

        let base = storage.base
        let rowBytes = storage.bytesPerRow

        // Dominant surrounding ring color.
        let ringThickness = 2
        let ringX0 = max(0, x0 - ringThickness)
        let ringY0 = max(0, y0 - ringThickness)
        let ringX1 = min(width - 1, x1 - 1 + ringThickness)
        let ringY1 = min(height - 1, y1 - 1 + ringThickness)
        guard ringX0 <= ringX1, ringY0 <= ringY1 else { return nil }

        var ringHist = [Int](repeating: 0, count: 512)
        var ringCount = 0
        for yy in ringY0...ringY1 {
            let rowOffset = yy * rowBytes
            for xx in ringX0...ringX1 {
                if xx >= x0 && xx < x1 && yy >= y0 && yy < y1 { continue }
                let color = lensReadRGB(base, rowOffset + xx * 4)
                ringHist[lensQuantBin(color)] += 1
                ringCount += 1
            }
        }
        guard ringCount >= 4 else { return nil }
        var bgBin = 0
        var bgBinCount = -1
        for i in 0..<512 where ringHist[i] > bgBinCount {
            bgBinCount = ringHist[i]
            bgBin = i
        }
        guard bgBinCount > 0 else { return nil }

        var bgSumR = 0
        var bgSumG = 0
        var bgSumB = 0
        var bgSamples = 0
        for yy in ringY0...ringY1 {
            let rowOffset = yy * rowBytes
            for xx in ringX0...ringX1 {
                if xx >= x0 && xx < x1 && yy >= y0 && yy < y1 { continue }
                let color = lensReadRGB(base, rowOffset + xx * 4)
                if lensQuantBin(color) == bgBin {
                    bgSumR += Int((color >> 16) & 0xFF)
                    bgSumG += Int((color >> 8) & 0xFF)
                    bgSumB += Int(color & 0xFF)
                    bgSamples += 1
                }
            }
        }
        guard bgSamples > 0 else { return nil }
        let bgR = bgSumR / bgSamples
        let bgG = bgSumG / bgSamples
        let bgB = bgSumB / bgSamples
        let background = (UInt32(bgR) << 16) | (UInt32(bgG) << 8) | UInt32(bgB)

        var flatMatches = 0
        for yy in ringY0...ringY1 {
            let rowOffset = yy * rowBytes
            for xx in ringX0...ringX1 {
                if xx >= x0 && xx < x1 && yy >= y0 && yy < y1 { continue }
                let color = lensReadRGB(base, rowOffset + xx * 4)
                if lensDistanceSquared(color, background) <= 12 * 12 {
                    flatMatches += 1
                }
            }
        }
        let flat = ringCount >= 8 && flatMatches * 5 >= ringCount * 4

        // Find the strongest contrasting pixels, then take the modal stroke color.
        var maxDistanceSq = 0
        for yy in y0..<y1 {
            let rowOffset = yy * rowBytes
            for xx in x0..<x1 {
                let d2 = lensDistanceSquared(lensReadRGB(base, rowOffset + xx * 4), background)
                if d2 > maxDistanceSq { maxDistanceSq = d2 }
            }
        }
        guard maxDistanceSq >= 28 * 28 else { return nil }

        let strongThresholdSq = min(48 * 48, max(28 * 28, maxDistanceSq / 9))
        var fgHist = [Int](repeating: 0, count: 512)
        var strongPixels = 0
        for yy in y0..<y1 {
            let rowOffset = yy * rowBytes
            for xx in x0..<x1 {
                let color = lensReadRGB(base, rowOffset + xx * 4)
                if lensDistanceSquared(color, background) >= strongThresholdSq {
                    fgHist[lensQuantBin(color)] += 1
                    strongPixels += 1
                }
            }
        }
        guard strongPixels > 0 else { return nil }
        var fgBin = 0
        var fgBinCount = -1
        for i in 0..<512 where fgHist[i] > fgBinCount {
            fgBinCount = fgHist[i]
            fgBin = i
        }
        guard fgBinCount > 0 else { return nil }

        var fgSumR = 0
        var fgSumG = 0
        var fgSumB = 0
        var fgSamples = 0
        for yy in y0..<y1 {
            let rowOffset = yy * rowBytes
            for xx in x0..<x1 {
                let color = lensReadRGB(base, rowOffset + xx * 4)
                if lensQuantBin(color) == fgBin &&
                    lensDistanceSquared(color, background) >= strongThresholdSq {
                    fgSumR += Int((color >> 16) & 0xFF)
                    fgSumG += Int((color >> 8) & 0xFF)
                    fgSumB += Int(color & 0xFF)
                    fgSamples += 1
                }
            }
        }
        guard fgSamples > 0 else { return nil }
        let fgR = fgSumR / fgSamples
        let fgG = fgSumG / fgSamples
        let fgB = fgSumB / fgSamples
        let foreground = (UInt32(fgR) << 16) | (UInt32(fgG) << 8) | UInt32(fgB)
        let contrastSq = lensDistanceSquared(foreground, background)
        guard contrastSq >= 24 * 24 else { return nil }

        let fr = fgR - bgR
        let fgDelta = fgG - bgG
        let fb = fgB - bgB

        // Tight visible-ink bounding box.
        var inkCount = 0
        var minInkX = x1
        var minInkY = y1
        var maxInkX = x0 - 1
        var maxInkY = y0 - 1
        for yy in y0..<y1 {
            let rowOffset = yy * rowBytes
            for xx in x0..<x1 {
                let color = lensReadRGB(base, rowOffset + xx * 4)
                if lensInkAlpha(color, bgR: bgR, bgG: bgG, bgB: bgB,
                                 fr: fr, fg: fgDelta, fb: fb,
                                 contrastSq: contrastSq) > 0 {
                    inkCount += 1
                    if xx < minInkX { minInkX = xx }
                    if xx > maxInkX { maxInkX = xx }
                    if yy < minInkY { minInkY = yy }
                    if yy > maxInkY { maxInkY = yy }
                }
            }
        }
        guard inkCount >= 4 else { return nil }
        guard inkCount * 100 >= area * 2 else { return nil }
        guard inkCount * 100 <= area * 85 else { return nil }
        let bx = minInkX
        let by = minInkY
        let bw = maxInkX - minInkX + 1
        let bh = maxInkY - minInkY + 1
        guard bw >= 2, bh >= 2 else { return nil }
        let tightArea = bw * bh

        // Pick a bounded, spatially distributed set of stroke and background-hole points.
        let emptyChoice = LensCellChoice(score: -1, dx: 0, dy: 0, color: 0)
        var fgCells = [LensCellChoice](repeating: emptyChoice, count: 32)
        var holeCells = [LensCellChoice](repeating: emptyChoice, count: 16)
        var alphaSum = 0.0
        for yy in by..<(by + bh) {
            let rowOffset = yy * rowBytes
            for xx in bx..<(bx + bw) {
                let color = lensReadRGB(base, rowOffset + xx * 4)
                let dx = xx - bx
                let dy = yy - by
                let alpha = lensInkAlpha(color, bgR: bgR, bgG: bgG, bgB: bgB,
                                         fr: fr, fg: fgDelta, fb: fb,
                                         contrastSq: contrastSq)
                if alpha > 0 {
                    alphaSum += alpha
                    let gx = min(7, (dx * 8) / bw)
                    let gy = min(3, (dy * 4) / bh)
                    let cell = gy * 8 + gx
                    let score = Int(alpha * 1000.0)
                    if score > fgCells[cell].score {
                        fgCells[cell] = LensCellChoice(score: score, dx: dx, dy: dy, color: color)
                    }
                } else {
                    let d2bg = lensDistanceSquared(color, background)
                    if d2bg <= 20 * 20 {
                        let gx = min(3, (dx * 4) / bw)
                        let gy = min(3, (dy * 4) / bh)
                        let cell = gy * 4 + gx
                        let score = 400 - d2bg
                        if score > holeCells[cell].score {
                            holeCells[cell] = LensCellChoice(score: score, dx: dx, dy: dy, color: color)
                        }
                    }
                }
            }
        }

        var points: [LensTrackPoint] = []
        points.reserveCapacity(48)
        for cell in fgCells where cell.score >= 0 {
            points.append(LensTrackPoint(dx: cell.dx, dy: cell.dy, color: cell.color))
        }
        let foregroundPointCount = points.count
        guard foregroundPointCount > 0 else { return nil }
        for cell in holeCells where cell.score >= 0 {
            points.append(LensTrackPoint(dx: cell.dx, dy: cell.dy, color: cell.color))
        }

        let density = alphaSum / Double(tightArea)
        let bold = density >= 0.50
        let tightRect = CGRect(x: CGFloat(bx), y: CGFloat(by), width: CGFloat(bw), height: CGFloat(bh))

        // Room: only flat backgrounds get expansion.
        var room = tightRect
        var anchor = 0
        if flat {
            let maxHorizontal = 1024
            let maxVertical = min(64, max(6, bh))
            var roomMinX = bx
            var roomMaxX = bx + bw
            var roomMinY = by
            var roomMaxY = by + bh

            var x = bx - 1
            var steps = 0
            while x >= 0 && steps < maxHorizontal {
                var ok = true
                var yy = by
                while yy < by + bh {
                    let color = lensReadRGB(base, yy * rowBytes + x * 4)
                    if !lensIsRoomBackground(color, bgR: bgR, bgG: bgG, bgB: bgB,
                                             fr: fr, fg: fgDelta, fb: fb,
                                             contrastSq: contrastSq) {
                        ok = false
                        break
                    }
                    yy += 1
                }
                if !ok { break }
                roomMinX = x
                x -= 1
                steps += 1
            }

            x = bx + bw
            steps = 0
            while x < width && steps < maxHorizontal {
                var ok = true
                var yy = by
                while yy < by + bh {
                    let color = lensReadRGB(base, yy * rowBytes + x * 4)
                    if !lensIsRoomBackground(color, bgR: bgR, bgG: bgG, bgB: bgB,
                                             fr: fr, fg: fgDelta, fb: fb,
                                             contrastSq: contrastSq) {
                        ok = false
                        break
                    }
                    yy += 1
                }
                if !ok { break }
                roomMaxX = x + 1
                x += 1
                steps += 1
            }

            var y = by - 1
            steps = 0
            while y >= 0 && steps < maxVertical {
                let rowOffset = y * rowBytes
                var ok = true
                var xx = roomMinX
                while xx < roomMaxX {
                    let color = lensReadRGB(base, rowOffset + xx * 4)
                    if !lensIsRoomBackground(color, bgR: bgR, bgG: bgG, bgB: bgB,
                                             fr: fr, fg: fgDelta, fb: fb,
                                             contrastSq: contrastSq) {
                        ok = false
                        break
                    }
                    xx += 1
                }
                if !ok { break }
                roomMinY = y
                y -= 1
                steps += 1
            }

            y = by + bh
            steps = 0
            while y < height && steps < maxVertical {
                let rowOffset = y * rowBytes
                var ok = true
                var xx = roomMinX
                while xx < roomMaxX {
                    let color = lensReadRGB(base, rowOffset + xx * 4)
                    if !lensIsRoomBackground(color, bgR: bgR, bgG: bgG, bgB: bgB,
                                             fr: fr, fg: fgDelta, fb: fb,
                                             contrastSq: contrastSq) {
                        ok = false
                        break
                    }
                    xx += 1
                }
                if !ok { break }
                roomMaxY = y + 1
                y += 1
                steps += 1
            }

            // Keep a one-pixel safety inset from any expanded edge.
            if roomMinX < bx { roomMinX += 1 }
            if roomMaxX > bx + bw { roomMaxX -= 1 }
            if roomMinY < by { roomMinY += 1 }
            if roomMaxY > by + bh { roomMaxY -= 1 }

            room = CGRect(x: CGFloat(roomMinX), y: CGFloat(roomMinY),
                          width: CGFloat(roomMaxX - roomMinX), height: CGFloat(roomMaxY - roomMinY))
            let leftMargin = bx - roomMinX
            let rightMargin = roomMaxX - (bx + bw)
            if rightMargin > leftMargin * 2 + 4 {
                anchor = -1
            } else if leftMargin > rightMargin * 2 + 4 {
                anchor = 1
            }
        }

        return InkSample(box: tightRect,
                         foreground: foreground,
                         background: background,
                         room: room,
                         anchor: anchor,
                         bold: bold,
                         flat: flat,
                         points: points,
                         foregroundPointCount: foregroundPointCount,
                         contrastSquared: contrastSq)
    }

    // Track from the previous verified position. Sample points are relative
    // to the ink, so the search need not stay near the first OCR coordinates.
    func follow(_ sample: InkSample, from previous: CGRect, velocity: CGPoint) -> CGRect? {
        locate(sample, near: previous.insetBy(dx:-300,dy:-300), velocity: velocity, origin: previous.origin)
    }

    func locate(_ sample: InkSample, near: CGRect, velocity: CGPoint, origin: CGPoint? = nil) -> CGRect? {
        guard !near.isNull, !near.isInfinite, !sample.box.isNull, !sample.box.isInfinite else {
            return nil
        }
        let nr = near.standardized
        guard nr.minX.isFinite, nr.minY.isFinite, nr.maxX.isFinite, nr.maxY.isFinite,
              sample.box.minX.isFinite, sample.box.minY.isFinite,
              let bx = Int(exactly: origin?.x ?? sample.box.minX),
              let by = Int(exactly: origin?.y ?? sample.box.minY),
              let bw = Int(exactly: sample.box.width),
              let bh = Int(exactly: sample.box.height),
              bw > 0, bh > 0,
              bx >= 0, by >= 0, bx <= width - bw, by <= height - bh else {
            return nil
        }

        let points = sample.trackingPoints
        let fgCount = sample.trackingForegroundCount
        let contrastSq = sample.trackingContrastSquared
        guard !points.isEmpty, fgCount > 0, fgCount <= points.count, contrastSq > 0 else {
            return nil
        }
        let sampleFlat = sample.flat
        let sampleForeground = sample.foreground
        let sampleBackground = sample.background

        let nMinX = max(CGFloat(0), min(CGFloat(width), nr.minX))
        let nMinY = max(CGFloat(0), min(CGFloat(height), nr.minY))
        let nMaxX = max(CGFloat(0), min(CGFloat(width), nr.maxX))
        let nMaxY = max(CGFloat(0), min(CGFloat(height), nr.maxY))
        let minOX = Int(nMinX.rounded(.up))
        let minOY = Int(nMinY.rounded(.up))
        let maxOX = Int(nMaxX.rounded(.down)) - bw
        let maxOY = Int(nMaxY.rounded(.down)) - bh
        guard minOX <= maxOX, minOY <= maxOY else { return nil }
        let nearInnerMinX = Int(nMinX.rounded(.up))
        let nearInnerMaxX = Int(nMaxX.rounded(.down)) - 1
        let anchorOffset = sample.anchor < 0 ? 0 : (sample.anchor > 0 ? bw - 1 : bw / 2)

        let vx = velocity.x.isFinite ? velocity.x : CGFloat(0)
        let vy = velocity.y.isFinite ? velocity.y : CGFloat(0)
        let predictedXFloat = max(CGFloat(minOX), min(CGFloat(maxOX), CGFloat(bx) + vx))
        let predictedYFloat = max(CGFloat(minOY), min(CGFloat(maxOY), CGFloat(by) + vy))
        let predX = Int(predictedXFloat.rounded())
        let predY = Int(predictedYFloat.rounded())

        // Horizontal/vertical probe lines only jump to the prediction when it is within the search range.
        let centerX = abs(predX - bx) <= 300 ? bx : predX
        let centerY = abs(predY - by) <= 300 ? by : predY

        let base = storage.base
        let rowBytes = storage.bytesPerRow

        func find(tolerant: Bool) -> CGRect? {
            func matches(_ ox: Int, _ oy: Int) -> Bool {
                if tolerant {
                    return LensPixels.tolerantMatch(base: base, rowBytes: rowBytes,
                                                    points: points, foregroundCount: fgCount,
                                                    flat: sampleFlat, foreground: sampleForeground,
                                                    background: sampleBackground,
                                                    contrastSq: contrastSq, ox: ox, oy: oy)
                }
                return LensPixels.exactMatch(base: base, rowBytes: rowBytes,
                                             points: points, foregroundCount: fgCount,
                                             flat: sampleFlat, foreground: sampleForeground,
                                             contrastSq: contrastSq, ox: ox, oy: oy)
            }

            func result(_ ox: Int, _ oy: Int) -> CGRect {
                CGRect(x: CGFloat(ox), y: CGFloat(oy), width: CGFloat(bw), height: CGFloat(bh))
            }

            // 1. Old location.
            if bx >= minOX, bx <= maxOX, by >= minOY, by <= maxOY, matches(bx, by) {
                return result(bx, by)
            }
            // 2. Velocity prediction.
            if matches(predX, predY) {
                return result(predX, predY)
            }

            // Anchor-filtered candidate: the sample's anchored edge/centre must remain inside near.
            func anchorAllowed(_ ox: Int) -> Bool {
                let anchorX = ox + anchorOffset
                return anchorX >= nearInnerMinX && anchorX <= nearInnerMaxX
            }

            // 3. Anchor-filtered vertical search around the current row, +/- 300 px.
            var columnIndex = 0
            while columnIndex < 2 {
                let colX = columnIndex == 0 ? predX : bx
                columnIndex += 1
                if (columnIndex == 2 && predX == bx) ||
                    colX < minOX || colX > maxOX || !anchorAllowed(colX) { continue }
                for step in 0...300 {
                    if step == 0 {
                        if centerY >= minOY, centerY <= maxOY, matches(colX, centerY) {
                            return result(colX, centerY)
                        }
                    } else {
                        let down = centerY + step
                        if down >= minOY, down <= maxOY, down - centerY <= 300,
                           matches(colX, down) {
                            return result(colX, down)
                        }
                        let up = centerY - step
                        if up >= minOY, up <= maxOY, centerY - up <= 300,
                           matches(colX, up) {
                            return result(colX, up)
                        }
                    }
                }
            }

            // 4. Horizontal search along the old/predicted row, +/- 300 px.
            var rowIndex = 0
            while rowIndex < 2 {
                let rowY = rowIndex == 0 ? predY : by
                rowIndex += 1
                if (rowIndex == 2 && predY == by) || rowY < minOY || rowY > maxOY { continue }
                for step in 0...300 {
                    if step == 0 {
                        if centerX >= minOX, centerX <= maxOX, anchorAllowed(centerX),
                           matches(centerX, rowY) {
                            return result(centerX, rowY)
                        }
                    } else {
                        let right = centerX + step
                        if right >= minOX, right <= maxOX, right - centerX <= 300,
                           anchorAllowed(right), matches(right, rowY) {
                            return result(right, rowY)
                        }
                        let left = centerX - step
                        if left >= minOX, left <= maxOX, centerX - left <= 300,
                           anchorAllowed(left), matches(left, rowY) {
                            return result(left, rowY)
                        }
                    }
                }
            }

            // 5. Small two-dimensional neighbourhood around old and predicted positions.
            var centerIndex = 0
            while centerIndex < 2 {
                let cx = centerIndex == 0 ? predX : bx
                let cy = centerIndex == 0 ? predY : by
                centerIndex += 1
                if centerIndex == 2 && cx == predX && cy == predY { continue }
                for dy in -3...3 {
                    let y = cy + dy
                    if y < minOY || y > maxOY { continue }
                    for dx in -3...3 {
                        if dx == 0 && dy == 0 { continue }
                        let x = cx + dx
                        if x < minOX || x > maxOX { continue }
                        if matches(x, y) {
                            return result(x, y)
                        }
                    }
                }
            }
            return nil
        }

        // Prefer an exact glyph match anywhere in the bounded search before hover tolerance.
        if let exact = find(tolerant: false) { return exact }
        return find(tolerant: true)
    }

    @inline(__always)
    private static func exactMatch(base: UnsafeRawPointer,
                                   rowBytes: Int,
                                   points: [LensTrackPoint],
                                   foregroundCount: Int,
                                   flat: Bool,
                                   foreground: UInt32,
                                   contrastSq: Int,
                                   ox: Int,
                                   oy: Int) -> Bool {
        var i = 0
        while i < foregroundCount {
            let p = points[i]
            let offset = (oy + p.dy) * rowBytes + (ox + p.dx) * 4
            if lensReadRGB(base, offset) != p.color { return false }
            i += 1
        }
        let holeGuardSq = contrastSq / 5
        let count = points.count
        while i < count {
            let p = points[i]
            let offset = (oy + p.dy) * rowBytes + (ox + p.dx) * 4
            let color = lensReadRGB(base, offset)
            if flat {
                if color != p.color { return false }
            } else {
                if lensDistanceSquared(color, foreground) < holeGuardSq { return false }
            }
            i += 1
        }
        return true
    }

    @inline(__always)
    private static func tolerantMatch(base: UnsafeRawPointer,
                                      rowBytes: Int,
                                      points: [LensTrackPoint],
                                      foregroundCount: Int,
                                      flat: Bool,
                                      foreground: UInt32,
                                      background: UInt32,
                                      contrastSq: Int,
                                      ox: Int,
                                      oy: Int) -> Bool {
        let count = points.count
        let holes = count - foregroundCount
        let toleranceSq = 36 * 36
        var currentBgR = Int((background >> 16) & 0xFF)
        var currentBgG = Int((background >> 8) & 0xFF)
        var currentBgB = Int(background & 0xFF)

        if holes > 0 {
            if flat {
                var sumR = 0
                var sumG = 0
                var sumB = 0
                var matched = 0
                var i = foregroundCount
                while i < count {
                    let p = points[i]
                    let offset = (oy + p.dy) * rowBytes + (ox + p.dx) * 4
                    let color = lensReadRGB(base, offset)
                    if lensDistanceSquared(color, p.color) <= toleranceSq {
                        matched += 1
                        sumR += Int((color >> 16) & 0xFF)
                        sumG += Int((color >> 8) & 0xFF)
                        sumB += Int(color & 0xFF)
                    }
                    i += 1
                }
                guard matched > 0, matched * 4 >= holes * 3 else { return false }
                currentBgR = sumR / matched
                currentBgG = sumG / matched
                currentBgB = sumB / matched
            } else {
                let holeGuardSq = contrastSq / 5
                var good = 0
                var i = foregroundCount
                while i < count {
                    let p = points[i]
                    let offset = (oy + p.dy) * rowBytes + (ox + p.dx) * 4
                    let color = lensReadRGB(base, offset)
                    if lensDistanceSquared(color, foreground) >= holeGuardSq {
                        good += 1
                    }
                    i += 1
                }
                guard good > 0, good * 4 >= holes * 3 else { return false }
            }
        }

        let currentBg = (UInt32(currentBgR) << 16) | (UInt32(currentBgG) << 8) | UInt32(currentBgB)
        var nearCount = 0
        var strokeGood = 0
        var i = 0
        while i < foregroundCount {
            let p = points[i]
            let offset = (oy + p.dy) * rowBytes + (ox + p.dx) * 4
            let color = lensReadRGB(base, offset)
            let colorDistance = lensDistanceSquared(color, p.color)
            guard colorDistance <= toleranceSq else {
                i += 1
                continue
            }
            nearCount += 1
            let originalContrast = lensDistanceSquared(p.color, background)
            let currentContrast = lensDistanceSquared(color, currentBg)
            if currentContrast * 100 >= originalContrast * 36 {
                strokeGood += 1
            }
            i += 1
        }

        guard nearCount * 100 >= foregroundCount * 85 else { return false }
        guard strokeGood * 100 >= foregroundCount * 75 else { return false }
        let minimumStrokes = foregroundCount >= 3 ? 3 : foregroundCount
        guard strokeGood >= minimumStrokes else { return false }
        return true
    }

    static func selfTest() -> Bool {
        func fillFrame(_ fw: Int, _ fh: Int, _ color: UInt32) -> [UInt8] {
            var bytes = [UInt8](repeating: 0, count: fw * fh * 4)
            let b = UInt8(color & 0xFF)
            let g = UInt8((color >> 8) & 0xFF)
            let r = UInt8((color >> 16) & 0xFF)
            var offset = 0
            while offset < bytes.count {
                bytes[offset] = b
                bytes[offset + 1] = g
                bytes[offset + 2] = r
                bytes[offset + 3] = 255
                offset += 4
            }
            return bytes
        }

        func putRect(_ bytes: inout [UInt8], _ fw: Int, _ fh: Int,
                     x: Int, y: Int, w: Int, h: Int, color: UInt32) {
            let xa = max(0, x)
            let xb = min(fw, x + w)
            let ya = max(0, y)
            let yb = min(fh, y + h)
            guard xa < xb, ya < yb else { return }
            let b = UInt8(color & 0xFF)
            let g = UInt8((color >> 8) & 0xFF)
            let r = UInt8((color >> 16) & 0xFF)
            for yy in ya..<yb {
                var offset = (yy * fw + xa) * 4
                for _ in xa..<xb {
                    bytes[offset] = b
                    bytes[offset + 1] = g
                    bytes[offset + 2] = r
                    bytes[offset + 3] = 255
                    offset += 4
                }
            }
        }

        func glyphRows(_ ch: Character) -> [String] {
            switch ch {
            case "A":
                return [".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"]
            case "E":
                return ["#####", "#....", "#....", "####.", "#....", "#....", "#####"]
            case "F":
                return ["#####", "#....", "#....", "####.", "#....", "#....", "#...."]
            case "I":
                return ["#####", "..#..", "..#..", "..#..", "..#..", "..#..", "#####"]
            case "L":
                return ["#....", "#....", "#....", "#....", "#....", "#....", "#####"]
            case "M":
                return ["#...#", "##.##", "#.#.#", "#.#.#", "#...#", "#...#", "#...#"]
            case "N":
                return ["#...#", "##..#", "##..#", "#.#.#", "#..##", "#..##", "#...#"]
            case "O":
                return [".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."]
            case "P":
                return ["####.", "#...#", "#...#", "####.", "#....", "#....", "#...."]
            case "S":
                return [".####", "#....", "#....", ".###.", "....#", "....#", "####."]
            case "T":
                return ["#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."]
            case "V":
                return ["#...#", "#...#", "#...#", "#...#", "#...#", ".#.#.", "..#.."]
            default:
                return [".....", ".....", ".....", ".....", ".....", ".....", "....."]
            }
        }

        @discardableResult
        func drawText(_ bytes: inout [UInt8], _ fw: Int, _ fh: Int,
                      _ text: String, x: Int, y: Int, scale: Int, color: UInt32) -> CGRect {
            var cursor = x
            var minX = Int.max
            var minY = Int.max
            var maxX = Int.min
            var maxY = Int.min
            for ch in text {
                let rows = glyphRows(ch)
                for rowIndex in 0..<7 {
                    var colIndex = 0
                    for pixel in rows[rowIndex] {
                        if pixel == "#" {
                            let px = cursor + colIndex * scale
                            let py = y + rowIndex * scale
                            putRect(&bytes, fw, fh, x: px, y: py, w: scale, h: scale, color: color)
                            minX = min(minX, px)
                            minY = min(minY, py)
                            maxX = max(maxX, px + scale - 1)
                            maxY = max(maxY, py + scale - 1)
                        }
                        colIndex += 1
                    }
                }
                cursor += 6 * scale
            }
            guard minX <= maxX, minY <= maxY else { return .zero }
            return CGRect(x: CGFloat(minX), y: CGFloat(minY),
                          width: CGFloat(maxX - minX + 1), height: CGFloat(maxY - minY + 1))
        }

        func expanded(_ rect: CGRect) -> CGRect {
            rect.insetBy(dx: -2, dy: -2)
        }

        func shifted(_ color: UInt32, by amount: Int) -> UInt32 {
            let r = min(255, max(0, Int((color >> 16) & 0xFF) + amount))
            let g = min(255, max(0, Int((color >> 8) & 0xFF) + amount))
            let b = min(255, max(0, Int(color & 0xFF) + amount))
            return (UInt32(r) << 16) | (UInt32(g) << 8) | UInt32(b)
        }

        // 1. Static match, exact tight box, foreground/background estimation and signature.
        let fw = 220
        let fh = 140
        let pageColor: UInt32 = 0xF0F2F5
        let inkColor: UInt32 = 0x1E2430
        var page = fillFrame(fw, fh, pageColor)
        let ink = drawText(&page, fw, fh, "SAVE", x: 34, y: 36, scale: 2, color: inkColor)
        guard let pixels = LensPixels(width: fw, height: fh, bgra: page) else { return false }
        guard let sample = pixels.sample(expanded(ink)) else { return false }
        guard sample.box == ink,
              sample.foreground == inkColor,
              sample.background == pageColor,
              sample.anchor == -1 || sample.anchor == 0 || sample.anchor == 1 else {
            return false
        }
        let fullPage = CGRect(x: 0, y: 0, width: CGFloat(fw), height: CGFloat(fh))
        guard pixels.locate(sample, near: fullPage, velocity: .zero) == sample.box else {
            return false
        }
        let sig = pixels.signature
        guard sig == pixels.signature else { return false }
        guard let changedPixels = LensPixels(width: fw, height: fh,
                                             bgra: fillFrame(fw, fh, 0x101820)),
              changedPixels.signature != sig else {
            return false
        }
        guard pixels.rgb(-1, 0) == 0, pixels.rgb(fw, 0) == 0 else { return false }

        // 2. Downward drift and upward drift, including a wrong small velocity prediction.
        var downPage = fillFrame(fw, fh, pageColor)
        drawText(&downPage, fw, fh, "SAVE", x: 34, y: 59, scale: 2, color: inkColor)
        guard let down = LensPixels(width: fw, height: fh, bgra: downPage),
              let downBox = down.locate(sample, near: fullPage, velocity: .zero),
              downBox == sample.box.offsetBy(dx: 0, dy: 23),
              down.follow(sample, from: sample.box, velocity: .zero) == downBox,
              pixels.follow(sample, from: downBox, velocity: CGPoint(x:0,y:23)) == sample.box else {
            return false
        }

        // A prolonged scroll must not be limited by distance from the very
        // first OCR box. Reverse direction and stop on the same caption.
        var previous = sample.box
        var velocity = CGPoint.zero
        for offset in [45, 98, 182, 288, 371, 490, 554, 554, 482, 297, 94, 0] {
            let tall = 680
            var scroll = fillFrame(fw, tall, pageColor)
            drawText(&scroll, fw, tall, "SAVE", x: 34, y: 36+offset, scale: 2, color: inkColor)
            guard let page = LensPixels(width:fw,height:tall,bgra:scroll),
                  let next = page.follow(sample,from:previous,velocity:velocity),
                  next == sample.box.offsetBy(dx:0,dy:CGFloat(offset)) else { return false }
            velocity = CGPoint(x:0,y:next.minY-previous.minY)
            previous = next
        }

        var upPage = fillFrame(fw, fh, pageColor)
        drawText(&upPage, fw, fh, "SAVE", x: 34, y: 17, scale: 2, color: inkColor)
        guard let up = LensPixels(width: fw, height: fh, bgra: upPage),
              let upBox = up.locate(sample, near: fullPage, velocity: CGPoint(x: 0, y: 6)),
              upBox == sample.box.offsetBy(dx: 0, dy: -19) else {
            return false
        }

        // 3. Scene loss and replacement never return the prediction or a stale match.
        guard let blank = LensPixels(width: fw, height: fh, bgra: fillFrame(fw, fh, pageColor)),
              blank.locate(sample, near: fullPage, velocity: CGPoint(x: 0, y: 23)) == nil else {
            return false
        }
        var replacedPage = fillFrame(fw, fh, pageColor)
        drawText(&replacedPage, fw, fh, "STOP", x: 34, y: 36, scale: 2, color: inkColor)
        guard let replaced = LensPixels(width: fw, height: fh, bgra: replacedPage),
              replaced.locate(sample, near: fullPage, velocity: CGPoint(x: 0, y: 12)) == nil else {
            return false
        }

        // 4. Pinned header stays put even when a duplicate scrolls into the predicted position.
        let pinW = 260
        let pinH = 200
        let barColor: UInt32 = 0x34495E
        let white: UInt32 = 0xFFFFFF
        let pinFull = CGRect(x: 0, y: 0, width: CGFloat(pinW), height: CGFloat(pinH))
        var pinnedFrame = fillFrame(pinW, pinH, 0xECEDEF)
        putRect(&pinnedFrame, pinW, pinH, x: 0, y: 0, w: pinW, h: 42, color: barColor)
        let pinnedInk = drawText(&pinnedFrame, pinW, pinH, "ITEM", x: 14, y: 14,
                                 scale: 2, color: white)
        guard let pinnedPixels = LensPixels(width: pinW, height: pinH, bgra: pinnedFrame),
              let pinnedSample = pinnedPixels.sample(expanded(pinnedInk)) else {
            return false
        }
        var scrolledFrame = pinnedFrame
        putRect(&scrolledFrame, pinW, pinH, x: 0, y: 98, w: pinW, h: 42, color: barColor)
        drawText(&scrolledFrame, pinW, pinH, "ITEM", x: 14, y: 112, scale: 2, color: white)
        guard let scrolledPixels = LensPixels(width: pinW, height: pinH, bgra: scrolledFrame),
              let pinnedResult = scrolledPixels.locate(pinnedSample, near: pinFull,
                                                       velocity: CGPoint(x: 0, y: 98)),
              pinnedResult == pinnedSample.box else {
            return false
        }

        // 5. Left-aligned label on a wide flat solid button: usable room, descender padding, no icon touch.
        let menuW = 320
        let menuH = 140
        let buttonColor: UInt32 = 0x2F5E8C
        let iconColor: UInt32 = 0xFFC83D
        let buttonRect = CGRect(x: 10, y: 24, width: 250, height: 38)
        let iconRect = CGRect(x: 224, y: 37, width: 12, height: 12)
        let menuFull = CGRect(x: 0, y: 0, width: CGFloat(menuW), height: CGFloat(menuH))
        var menuFrame = fillFrame(menuW, menuH, pageColor)
        putRect(&menuFrame, menuW, menuH, x: 10, y: 24, w: 250, h: 38, color: buttonColor)
        putRect(&menuFrame, menuW, menuH, x: 224, y: 37, w: 12, h: 12, color: iconColor)
        let menuInk = drawText(&menuFrame, menuW, menuH, "OPEN", x: 26, y: 36,
                               scale: 2, color: white)
        guard let menuPixels = LensPixels(width: menuW, height: menuH, bgra: menuFrame),
              let menuSample = menuPixels.sample(expanded(menuInk)) else {
            return false
        }
        guard menuSample.box == menuInk,
              menuSample.foreground == white,
              menuSample.background == buttonColor,
              menuSample.flat,
              menuSample.anchor == -1,
              !menuSample.bold else {
            return false
        }
        let room = menuSample.room
        guard room.minX >= buttonRect.minX,
              room.minY >= buttonRect.minY,
              room.maxX <= iconRect.minX,
              room.maxY <= buttonRect.maxY,
              room.minX <= menuSample.box.minX,
              room.minY <= menuSample.box.minY,
              room.maxX >= menuSample.box.maxX,
              room.maxY >= menuSample.box.maxY,
              room.maxX > menuSample.box.maxX + 100,
              room.minY <= menuSample.box.minY - 8,
              room.maxY >= menuSample.box.maxY + 8 else {
            return false
        }
        guard menuPixels.locate(menuSample, near: menuFull, velocity: .zero) == menuSample.box else {
            return false
        }
        // Small hover tint is tolerated only while strokes remain verified.
        var hoverFrame = fillFrame(menuW, menuH, pageColor)
        putRect(&hoverFrame, menuW, menuH, x: 10, y: 24, w: 250, h: 38,
                color: shifted(buttonColor, by: 12))
        putRect(&hoverFrame, menuW, menuH, x: 224, y: 37, w: 12, h: 12, color: iconColor)
        drawText(&hoverFrame, menuW, menuH, "OPEN", x: 26, y: 36, scale: 2, color: white)
        guard let hoverPixels = LensPixels(width: menuW, height: menuH, bgra: hoverFrame),
              hoverPixels.locate(menuSample, near: menuFull, velocity: .zero) == menuSample.box else {
            return false
        }
        // A filled foreground-colour loss is not a match.
        guard let filled = LensPixels(width: menuW, height: menuH,
                                      bgra: fillFrame(menuW, menuH, white)),
              filled.locate(menuSample, near: menuFull, velocity: CGPoint(x: 0, y: 20)) == nil else {
            return false
        }

        return true
    }
}
