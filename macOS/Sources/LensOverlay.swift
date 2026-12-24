import AppKit
import QuartzCore
import CoreText

struct LensLine {
    let id: Int
    let original: String
    let translation: String?
    let box: CGRect
    let room: CGRect
    let foreground: UInt32
    let background: UInt32
    let anchor: Int
    let bold: Bool
    let flat: Bool
    let patch: CGImage?
    var plane: SignPlane? = nil
}

/// Click-through, non-activating overlay view for translated lines of one target window.
/// All public entry points are expected to be called on the main thread.
final class LensOverlay {
    // MARK: Caches and keys

    private struct RenderKey: Hashable {
        let text: String
        let bold: Bool
        let anchor: Int
        let foreground: UInt32
        let sizeQ: Int       // point size * 100
        let scaleQ: Int      // backing scale * 100
        let wrapQ: Int       // wrap width in 1/4 points
        let heightQ: Int
    }

    private struct RenderedText {
        let image: CGImage
        let pixelWidth: Int
        let pixelHeight: Int
        let scale: CGFloat
        let pad: CGFloat
        let inkWidth: CGFloat
        let inkHeight: CGFloat
        let topAbove: CGFloat

        var inkLeftInset: CGFloat { pad }
        var inkTopInset: CGFloat { CGFloat(pixelHeight) / scale - pad - inkHeight }
    }

    private struct InkKey: Hashable {
        let text: String
        let bold: Bool
    }

    private struct SourceKey: Hashable {
        let text: String
        let bold: Bool
        let widthQ: Int      // box width in 1/64 points
        let heightQ: Int     // box height in 1/64 points
    }

    private struct SourceMetrics {
        let sizeQ: Int       // point size * 100
        let baselineFromTop: CGFloat
    }

    private struct LineSignature: Equatable {
        let geometryVersion: Int
        let original: String
        let translation: String?
        let box: CGRect
        let room: CGRect
        let foreground: UInt32
        let background: UInt32
        let anchor: Int
        let bold: Bool
        let flat: Bool
        let repaired: Bool
        let plane: SignPlane?
    }

    private final class LineItem {
        let container = CALayer()
        let eraser = CALayer()
        let glyph = CALayer()
        let underline = CAShapeLayer()
        var signature: LineSignature?
        var lastLine: LensLine?
        var isReady = false

        init(id: Int) {
            container.name = "lens.line.\(id)"
            container.masksToBounds = false
            container.isHidden = true

            eraser.name = "eraser"
            eraser.isOpaque = true
            eraser.isHidden = true

            glyph.name = "glyph"
            glyph.isOpaque = false
            glyph.isHidden = true
            glyph.contentsGravity = .resize
            glyph.magnificationFilter = .linear
            glyph.minificationFilter = .linear
            glyph.masksToBounds = false

            underline.name = "underline"
            underline.isOpaque = false
            underline.isHidden = true
            underline.fillColor = nil
            underline.strokeColor = nil
            underline.lineCap = .round
            underline.lineJoin = .round
            underline.opacity = 1

            container.addSublayer(eraser)
            container.addSublayer(glyph)
            container.addSublayer(underline)
        }
    }

    // MARK: Layer constants and state

    private static let fontAttrKey = NSAttributedString.Key(rawValue: kCTFontAttributeName as String)
    private static let colorAttrKey = NSAttributedString.Key(rawValue: kCTForegroundColorAttributeName as String)
    private static let glintKey = "lens.glint"
    private static let blinkKey = "lens.blink"
    private static let refFontSize: CGFloat = 64.0
    private static let maxRenderCache = 256
    private static let maxSourceCache = 512

    private let panel: LensPanel
    private let contentView: LensContentView
    private let rootLayer: CALayer
    private let veilLayer = CALayer()
    private let contentLayer = CALayer()
    private let upperLid = CAShapeLayer()
    private let lowerLid = CAShapeLayer()
    private let colorSpace: CGColorSpace
    private let veilColor: CGColor
    private let paleBlueColor: CGColor
    private let lidColor: CGColor

    private var items: [Int: LineItem] = [:]
    private var colorCache: [UInt32: CGColor] = [:]

    private var hasGeometry = false
    private var deferredLines: [LensLine]?
    private var isShown = false
    private var windowSize: CGSize = .zero
    private var pixelSize: CGSize = .zero
    private var scaleX: CGFloat = 1
    private var scaleY: CGFloat = 1
    private var renderScale: CGFloat = 2
    private var renderScaleQ = 200
    private var geometryVersion = 0

    private var renderCache: [RenderKey: RenderedText] = [:]
    private var renderBytes = 0
    private var renderOrder: [RenderKey] = []
    private var renderFailures: Set<RenderKey> = []
    private var sourceCache: [SourceKey: SourceMetrics] = [:]
    private var refInkCache: [InkKey: CGRect] = [:]

    // MARK: Lifecycle

    init() {
        let space = CGColorSpace(name: CGColorSpace.sRGB) ?? CGColorSpaceCreateDeviceRGB()
        colorSpace = space
        // Same subtle veil as the Windows app: RGB 70,118,205 at alpha 26/255.
        veilColor = LensOverlay.makeColor(space: space, r: 70, g: 118, b: 205, a: 26)
        paleBlueColor = LensOverlay.makeColor(space: space, hex: 0x7DBCFF, alpha: 235)
        lidColor = LensOverlay.makeColor(space: space, r: 12, g: 14, b: 20, a: 255)

        let root = CALayer()
        root.name = "lens.root"
        root.masksToBounds = true
        root.isOpaque = false
        root.backgroundColor = nil

        let panel = LensPanel(contentRect: NSRect(x: 0, y: 0, width: 1, height: 1),
                              styleMask: [.borderless, .nonactivatingPanel],
                              backing: .buffered,
                              defer: false)
        panel.isFloatingPanel = true
        panel.becomesKeyOnlyIfNeeded = true
        panel.level = .floating
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.ignoresMouseEvents = true
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.isMovable = false
        panel.isMovableByWindowBackground = false
        panel.acceptsMouseMovedEvents = false
        panel.isExcludedFromWindowsMenu = true
        panel.isRestorable = false
        panel.animationBehavior = .none
        panel.tabbingMode = .disallowed

        let content = LensContentView(frame: NSRect(x: 0, y: 0, width: 1, height: 1), root: root)
        content.autoresizingMask = [.width, .height]
        panel.contentView = content

        self.panel = panel
        self.contentView = content
        self.rootLayer = root

        veilLayer.name = "lens.veil"
        veilLayer.backgroundColor = veilColor
        veilLayer.isOpaque = false
        veilLayer.isHidden = true

        contentLayer.name = "lens.content"
        contentLayer.backgroundColor = nil
        contentLayer.masksToBounds = false

        upperLid.name = "lens.lid.upper"
        lowerLid.name = "lens.lid.lower"
        for lid in [upperLid, lowerLid] {
            lid.fillColor = lidColor
            lid.strokeColor = nil
            lid.isHidden = true
            lid.opacity = 0
            lid.masksToBounds = false
        }

        let initial = CGRect(x: 0, y: 0, width: 1, height: 1)
        root.frame = initial
        veilLayer.frame = initial
        contentLayer.frame = initial
        upperLid.frame = initial
        lowerLid.frame = initial
        // Bottom to top: translated content, uniform blue veil above all of it, then eyelids.
        root.addSublayer(contentLayer)
        root.addSublayer(veilLayer)
        root.addSublayer(upperLid)
        root.addSublayer(lowerLid)
    }

    // MARK: Public API

    /// Positions the overlay over the target window and shows the (empty or retained) layer tree.
    /// windowRect is in global AppKit points; pixels is the captured window size in physical pixels.
    func show(_ windowRect: CGRect, pixels: CGSize) {
        let rect = windowRect.standardized
        guard rect.origin.x.isFinite, rect.origin.y.isFinite,
              rect.width.isFinite, rect.height.isFinite,
              pixels.width.isFinite, pixels.height.isFinite,
              rect.width > 0, rect.height > 0,
              rect.width <= 32_768, rect.height <= 32_768,
              pixels.width > 0, pixels.height > 0,
              pixels.width <= 65_536, pixels.height <= 65_536 else {
            hide()
            return
        }

        let backing = backingScale(for: rect)
        let scaleQ = max(100, Int((backing * 100.0).rounded()))
        let scale = CGFloat(scaleQ) / 100.0

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        CATransaction.setAnimationDuration(0)

        windowSize = rect.size
        pixelSize = pixels
        scaleX = rect.width / pixels.width
        scaleY = rect.height / pixels.height
        renderScaleQ = scaleQ
        renderScale = scale
        geometryVersion &+= 1
        hasGeometry = true

        panel.setFrame(rect, display: false)
        let local = CGRect(origin: .zero, size: rect.size)
        contentView.frame = local
        rootLayer.frame = local
        rootLayer.contentsScale = scale
        veilLayer.frame = local
        veilLayer.contentsScale = scale
        contentLayer.frame = local
        contentLayer.contentsScale = scale
        upperLid.frame = local
        upperLid.contentsScale = scale
        lowerLid.frame = local
        lowerLid.contentsScale = scale
        resetLidsLocked()

        isShown = true
        if let deferred = deferredLines {
            deferredLines = nil
            applyLinesLocked(deferred, force: true)
        } else if !items.isEmpty {
            applyLinesLocked(items.values.compactMap { $0.lastLine }, force: true)
        }
        CATransaction.commit()
        panel.orderFrontRegardless()
    }

    /// Only repositions the existing panel; layers keep their local geometry and caches.
    func move(_ windowRect: CGRect) {
        let origin = windowRect.origin
        guard origin.x.isFinite, origin.y.isFinite else { return }
        let current = panel.frame.origin
        guard current.x != origin.x || current.y != origin.y else { return }

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        CATransaction.setAnimationDuration(0)
        panel.setFrameOrigin(origin)
        CATransaction.commit()
    }

    /// Updates every line atomically. Layers are retained and reused per id; stale ids are evicted.
    func present(_ lines: [LensLine]) {
        guard hasGeometry else {
            deferredLines = lines
            return
        }
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        CATransaction.setAnimationDuration(0)
        applyLinesLocked(lines, force: false)
        CATransaction.commit()
    }

    /// Plays a short upper/lower eyelid close and open without touching retained content layers.
    func blink() {
        let bounds = rootLayer.bounds
        guard bounds.width > 0, bounds.height > 0 else { return }
        let upperOpen = upperLidPath(bounds: bounds, closed: 0)
        let upperClosed = upperLidPath(bounds: bounds, closed: 1)
        let lowerOpen = lowerLidPath(bounds: bounds, closed: 0)
        let lowerClosed = lowerLidPath(bounds: bounds, closed: 1)

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        CATransaction.setAnimationDuration(0)
        animateLid(upperLid, open: upperOpen, closed: upperClosed)
        animateLid(lowerLid, open: lowerOpen, closed: lowerClosed)
        CATransaction.commit()
    }

    /// Hides the overlay and resets transient effects (lids and pending glints).
    func hide() {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        CATransaction.setAnimationDuration(0)
        panel.orderOut(nil)
        isShown = false
        resetLidsLocked()
        for item in items.values {
            item.underline.removeAnimation(forKey: LensOverlay.glintKey)
        }
        CATransaction.commit()
    }

    // MARK: Presentation

    private func applyLinesLocked(_ lines: [LensLine], force: Bool) {
        var order: [Int] = []
        order.reserveCapacity(lines.count)
        var latest: [Int: LensLine] = [:]
        latest.reserveCapacity(lines.count)
        for line in lines {
            if latest[line.id] == nil { order.append(line.id) }
            latest[line.id] = line
        }

        let stale = items.keys.filter { latest[$0] == nil }
        for id in stale {
            guard let item = items.removeValue(forKey: id) else { continue }
            item.underline.removeAnimation(forKey: LensOverlay.glintKey)
            item.eraser.removeAllAnimations()
            item.glyph.removeAllAnimations()
            item.container.removeAllAnimations()
            item.glyph.contents = nil
            item.container.removeFromSuperlayer()
        }

        var anyReady = false
        for id in order {
            guard let line = latest[id] else { continue }
            let item: LineItem
            if let existing = items[id] {
                item = existing
            } else {
                let made = LineItem(id: id)
                items[id] = made
                contentLayer.addSublayer(made.container)
                item = made
            }

            let signature = LineSignature(geometryVersion: geometryVersion,
                                          original: line.original,
                                          translation: line.translation,
                                          box: line.box,
                                          room: line.room,
                                          foreground: line.foreground,
                                          background: line.background,
                                          anchor: line.anchor,
                                          bold: line.bold,
                                          flat: line.flat,
                                          repaired: line.patch != nil,plane:line.plane)
            if force || item.signature != signature || item.lastLine == nil {
                item.lastLine = line
                item.signature = signature
                item.isReady = applyLocked(line, to: item)
            }
            if item.isReady { anyReady = true }
        }

        // The uniform veil is only shown while at least one translated line is on screen,
        // so pending-only states leave the original window untouched apart from underlines.
        veilLayer.isHidden = !anyReady
    }

    /// Returns true when the line is showing a translated replacement.
    private func applyLocked(_ line: LensLine, to item: LineItem) -> Bool {
        if !CATransform3DIsIdentity(item.glyph.transform) {
            item.glyph.transform = CATransform3DIdentity
            item.glyph.anchorPoint = CGPoint(x:0.5,y:0.5)
        }
        let capture = CGRect(origin: .zero, size: pixelSize)
        let overlay = CGRect(origin: .zero, size: windowSize)
        guard windowSize.width > 0, windowSize.height > 0,
              pixelSize.width > 0, pixelSize.height > 0 else {
            hideItemLocked(item)
            return false
        }

        let rawBox = line.box.standardized
        guard isFiniteRect(rawBox), rawBox.width > 0, rawBox.height > 0 else {
            hideItemLocked(item)
            return false
        }
        let clippedBox = rawBox.intersection(capture)
        guard !clippedBox.isNull, isFiniteRect(clippedBox),
              clippedBox.width > 0, clippedBox.height > 0 else {
            hideItemLocked(item)
            return false
        }
        let boxT = mapRectToPoints(clippedBox)
        guard boxT.width > 0.0001, boxT.height > 0.0001 else {
            hideItemLocked(item)
            return false
        }

        guard let translation = line.translation else {
            return applyPendingLocked(boxT: boxT, to: item)
        }

        if let sign = line.plane, rawBox == clippedBox {
            let plane = sign.rectified(boxT.size)
            let metrics = sourceMetrics(for:line,boxWidth:plane.width,boxHeight:plane.height)
            let key = RenderKey(text:translation,bold:line.bold,anchor:0,foreground:line.foreground,
                sizeQ:metrics.sizeQ,scaleQ:renderScaleQ,wrapQ:Int(plane.width*4),heightQ:Int(plane.height*4))
            guard let text = renderedText(for:key) else { hideItemLocked(item); return false }
            let image = CGSize(width:CGFloat(text.pixelWidth)/text.scale,height:CGFloat(text.pixelHeight)/text.scale)
            let frame = rootRect(fromTopLeft:boxT)
            item.underline.removeAnimation(forKey:LensOverlay.glintKey)
            item.eraser.contents = line.patch
            item.eraser.backgroundColor = line.flat ? color(for:line.background) : nil
            setVisibleLayersLocked(item,eraser:(line.flat || line.patch != nil) ? frame : nil,
                                   glyph:frame,underline:nil)
            item.glyph.contents = text.image
            item.glyph.contentsScale = text.scale
            item.glyph.shadowOpacity = 0
            item.glyph.anchorPoint = .zero
            item.glyph.position = .zero
            item.glyph.bounds = CGRect(origin:.zero,size:image)
            item.glyph.transform = sign.transform(frame.size,plane:plane,image:image)
            return true
        }

        let rawRoom = line.room.standardized
        var roomT: CGRect
        if isFiniteRect(rawRoom), rawRoom.width > 0, rawRoom.height > 0 {
            roomT = mapRectToPoints(rawRoom).intersection(overlay)
        } else {
            roomT = boxT
        }
        guard !roomT.isNull, roomT.width > 0.0001, roomT.height > 0.0001,
              roomT.insetBy(dx: -0.001, dy: -0.001).contains(boxT) else {
            hideItemLocked(item)
            return false
        }

        let metrics = sourceMetrics(for: line, boxWidth: boxT.width, boxHeight: boxT.height)
        let baselineY = boxT.minY + metrics.baselineFromTop
        let anchor = normalizedAnchor(line.anchor)
        let wrapQ = Int((roomT.width * 4.0).rounded(.down))
        guard wrapQ > 0 else {
            hideItemLocked(item)
            return false
        }

        let key = RenderKey(text: translation,
                            bold: line.bold,
                            anchor: anchor,
                            foreground: line.foreground & 0x00FF_FFFF,
                            sizeQ: metrics.sizeQ,
                            scaleQ: renderScaleQ,
                            wrapQ: wrapQ,
                            heightQ: Int((roomT.height * 4).rounded(.down)))
        guard let rendered = renderedText(for: key),
              rendered.inkWidth <= roomT.width + 0.001,
              rendered.inkHeight <= roomT.height + 0.001 else {
            // No fit means no erase: hide both the glyph and any previous patch.
            hideItemLocked(item)
            return false
        }

        let anchorX: CGFloat
        if anchor < 0 { anchorX = boxT.minX }
        else if anchor > 0 { anchorX = boxT.maxX }
        else { anchorX = boxT.midX }

        let maxLeft = roomT.maxX - rendered.inkWidth
        guard maxLeft >= roomT.minX - 0.001 else {
            hideItemLocked(item)
            return false
        }
        var blockLeft: CGFloat
        if anchor < 0 { blockLeft = anchorX }
        else if anchor > 0 { blockLeft = anchorX - rendered.inkWidth }
        else { blockLeft = anchorX - rendered.inkWidth * 0.5 }
        blockLeft = min(max(blockLeft, roomT.minX), max(roomT.minX, maxLeft))

        // Keep the source baseline when possible; shift only as far as needed to stay in room.
        let desiredTop = baselineY - rendered.topAbove
        let maxTop = max(roomT.minY, roomT.maxY - rendered.inkHeight)
        let blockTop = min(max(desiredTop, roomT.minY), maxTop)

        let imageSize = CGSize(width: CGFloat(rendered.pixelWidth) / rendered.scale,
                               height: CGFloat(rendered.pixelHeight) / rendered.scale)
        let imageTopLeft = CGRect(x: blockLeft - rendered.inkLeftInset,
                                  y: blockTop - rendered.inkTopInset,
                                  width: imageSize.width,
                                  height: imageSize.height)
        // The texture is already rasterized at screen scale. Fractional placement
        // would apply a second bilinear filter to the text on every frame.
        var glyphFrame = rootRect(fromTopLeft: imageTopLeft)
        glyphFrame.origin.x = (glyphFrame.minX * rendered.scale).rounded()/rendered.scale
        glyphFrame.origin.y = (glyphFrame.minY * rendered.scale).rounded()/rendered.scale

        // Restore only the source glyph box plus 2 captured pixels of pad, clipped to room.
        var eraserFrame: CGRect?
        item.eraser.contents = nil
        item.eraser.backgroundColor = nil
        if line.flat {
            let padX = 2.0 * scaleX
            let padY = 2.0 * scaleY
            let x0 = max(boxT.minX - padX, roomT.minX)
            let y0 = max(boxT.minY - padY, roomT.minY)
            let x1 = min(boxT.maxX + padX, roomT.maxX)
            let y1 = min(boxT.maxY + padY, roomT.maxY)
            if x1 > x0, y1 > y0 {
                eraserFrame = rootRect(fromTopLeft: CGRect(x: x0, y: y0, width: x1 - x0, height: y1 - y0))
                item.eraser.backgroundColor = color(for: line.background)
            }
        } else if let patch = line.patch {
            eraserFrame = rootRect(fromTopLeft: boxT)
            item.eraser.contents = patch
            item.eraser.contentsGravity = .resize
        }

        item.glyph.contents = rendered.image
        item.glyph.contentsScale = rendered.scale
        item.glyph.contentsGravity = .resize
        item.glyph.shadowOffset = .zero
        if line.flat || line.patch != nil {
            item.glyph.shadowColor = nil
            item.glyph.shadowOpacity = 0
            item.glyph.shadowRadius = 0
        } else {
            // Complex backgrounds get no rectangular patch (and therefore no hard edge);
            // a tight background-coloured halo keeps the glyphs legible instead.
            let fontSize = CGFloat(metrics.sizeQ) / 100.0
            item.glyph.shadowColor = color(for: line.background)
            item.glyph.shadowOpacity = 0.9
            item.glyph.shadowRadius = max(1.25, min(4.0, fontSize * 0.12))
        }

        item.underline.removeAnimation(forKey: LensOverlay.glintKey)
        item.underline.path = nil
        setVisibleLayersLocked(item, eraser: eraserFrame, glyph: glyphFrame, underline: nil)
        return true
    }

    /// Pending translation: leave original pixels alone and draw only a pale-blue underline.
    private func applyPendingLocked(boxT: CGRect, to item: LineItem) -> Bool {
        let width = windowSize.width
        let height = windowSize.height
        let thickness = underlineThickness()
        let x0 = min(max(boxT.minX, 0), width)
        let x1 = min(max(boxT.maxX, 0), width)
        guard thickness > 0, height > 0, x1 - x0 > 0.01 else {
            hideItemLocked(item)
            return false
        }

        // Sit just under the glyph box when there is room; otherwise stay inside the bottom edge.
        let bottom = min(max(height - boxT.maxY - thickness, 0), max(0, height - thickness))
        let frame = CGRect(x: x0, y: bottom, width: x1 - x0, height: thickness)

        item.glyph.contents = nil
        item.glyph.shadowColor = nil
        item.glyph.shadowOpacity = 0
        item.glyph.shadowRadius = 0
        item.eraser.backgroundColor = nil

        item.underline.strokeColor = paleBlueColor
        item.underline.fillColor = nil
        item.underline.lineWidth = thickness
        item.underline.lineCap = .round
        item.underline.lineJoin = .round
        item.underline.opacity = 1
        let half = thickness * 0.5
        let path = CGMutablePath()
        path.move(to: CGPoint(x: half, y: half))
        path.addLine(to: CGPoint(x: max(half, frame.width - half), y: half))
        item.underline.path = path

        setVisibleLayersLocked(item, eraser: nil, glyph: nil, underline: frame)

        if item.underline.animation(forKey: LensOverlay.glintKey) == nil {
            let glint = CABasicAnimation(keyPath: "opacity")
            glint.fromValue = 0.55
            glint.toValue = 1.0
            glint.duration = 1.25
            glint.autoreverses = true
            glint.repeatCount = .infinity
            glint.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
            glint.isRemovedOnCompletion = false
            item.underline.add(glint, forKey: LensOverlay.glintKey)
        }
        return false
    }

    private func hideItemLocked(_ item: LineItem) {
        item.glyph.contents = nil
        item.glyph.shadowColor = nil
        item.glyph.shadowOpacity = 0
        item.glyph.shadowRadius = 0
        item.eraser.backgroundColor = nil
        item.underline.removeAnimation(forKey: LensOverlay.glintKey)
        item.underline.path = nil
        setVisibleLayersLocked(item, eraser: nil, glyph: nil, underline: nil)
    }

    /// Assigns root-space frames to the item's sublayers via a tight container frame.
    private func setVisibleLayersLocked(_ item: LineItem, eraser: CGRect?, glyph: CGRect?, underline: CGRect?) {
        item.eraser.isHidden = eraser == nil
        item.glyph.isHidden = glyph == nil
        item.underline.isHidden = underline == nil

        var union = CGRect.null
        for frame in [eraser, glyph, underline].compactMap({ $0 }) where frame.width > 0 && frame.height > 0 {
            union = union.union(frame)
        }
        guard !union.isNull, union.width > 0, union.height > 0 else {
            item.container.isHidden = true
            item.container.frame = .zero
            item.eraser.frame = .zero
            item.glyph.frame = .zero
            item.underline.frame = .zero
            return
        }

        item.container.isHidden = false
        item.container.frame = union
        let dx = -union.minX
        let dy = -union.minY
        item.eraser.frame = eraser.map { $0.offsetBy(dx: dx, dy: dy) } ?? .zero
        item.glyph.frame = glyph.map { $0.offsetBy(dx: dx, dy: dy) } ?? .zero
        item.underline.frame = underline.map { $0.offsetBy(dx: dx, dy: dy) } ?? .zero
    }

    // MARK: Geometry helpers

    private func normalizedAnchor(_ anchor: Int) -> Int {
        if anchor < 0 { return -1 }
        if anchor > 0 { return 1 }
        return 0
    }

    /// Pixel rect (top-left, captured physical pixels) -> local points (top-left, y down).
    private func mapRectToPoints(_ rect: CGRect) -> CGRect {
        CGRect(x: rect.minX * scaleX,
               y: rect.minY * scaleY,
               width: rect.width * scaleX,
               height: rect.height * scaleY)
    }

    /// Top-left local points -> unflipped CALayer coordinates (origin bottom-left).
    private func rootRect(fromTopLeft rect: CGRect) -> CGRect {
        CGRect(x: rect.minX,
               y: windowSize.height - rect.maxY,
               width: rect.width,
               height: rect.height)
    }

    private func isFiniteRect(_ rect: CGRect) -> Bool {
        rect.origin.x.isFinite && rect.origin.y.isFinite &&
        rect.width.isFinite && rect.height.isFinite
    }

    private func underlineThickness() -> CGFloat {
        let low = 1.0 / renderScale
        let high = 2.0 / renderScale
        let preferred = 2.0 * max(scaleX, scaleY)   // two captured pixels, mapped to points
        return min(max(preferred, low), high)
    }

    private func backingScale(for rect: CGRect) -> CGFloat {
        var best: NSScreen?
        var bestArea: CGFloat = 0
        for screen in NSScreen.screens {
            let intersection = screen.frame.intersection(rect)
            guard !intersection.isNull, intersection.width > 0, intersection.height > 0 else { continue }
            let area = intersection.width * intersection.height
            if area > bestArea {
                bestArea = area
                best = screen
            }
        }
        let screen = best ?? NSScreen.main ?? NSScreen.screens.first
        let scale = screen?.backingScaleFactor ?? 2.0
        return min(max(scale, 1.0), 4.0)
    }

    // MARK: Colors

    private func color(for hex: UInt32) -> CGColor {
        let key = hex & 0x00FF_FFFF
        if let cached = colorCache[key] { return cached }
        let made = LensOverlay.makeColor(space: colorSpace, hex: key, alpha: 255)
        if colorCache.count >= 128 { colorCache.removeAll(keepingCapacity: true) }
        colorCache[key] = made
        return made
    }

    private static func makeColor(space: CGColorSpace, hex: UInt32, alpha: CGFloat = 255) -> CGColor {
        let r = CGFloat((hex >> 16) & 0xFF)
        let g = CGFloat((hex >> 8) & 0xFF)
        let b = CGFloat(hex & 0xFF)
        return makeColor(space: space, r: r, g: g, b: b, a: alpha)
    }

    private static func makeColor(space: CGColorSpace, r: CGFloat, g: CGFloat, b: CGFloat, a: CGFloat) -> CGColor {
        let components: [CGFloat] = [r / 255.0, g / 255.0, b / 255.0, a / 255.0]
        return CGColor(colorSpace: space, components: components) ?? CGColor(gray: 0, alpha: 1)
    }

    // MARK: Fonts and caches

    private func makeFont(_ size: CGFloat, bold: Bool) -> NSFont {
        NSFont.systemFont(ofSize: size, weight: bold ? .bold : .regular)
    }

    /// True ink bounds from glyph paths, relative to the baseline with CoreText's y-up orientation.
    private func measureInk(text: String, font: NSFont) -> CGRect {
        guard !text.isEmpty else { return .zero }
        let attributed = NSAttributedString(string: text, attributes: [LensOverlay.fontAttrKey: font])
        let line = CTLineCreateWithAttributedString(attributed as CFAttributedString)
        let bounds = CTLineGetBoundsWithOptions(line, [.useGlyphPathBounds])
        guard !bounds.isNull, !bounds.isInfinite,
              bounds.origin.x.isFinite, bounds.origin.y.isFinite,
              bounds.width.isFinite, bounds.height.isFinite else {
            return .zero
        }
        return bounds
    }

    private func referenceInk(text: String, bold: Bool) -> CGRect {
        let key = InkKey(text: text, bold: bold)
        if let cached = refInkCache[key] { return cached }
        let ink = measureInk(text: text, font: makeFont(LensOverlay.refFontSize, bold: bold))
        if refInkCache.count >= 256 { refInkCache.removeAll(keepingCapacity: true) }
        refInkCache[key] = ink
        return ink
    }

    /// Estimates the source point size by fitting the original glyph ink bounds into the box,
    /// and returns the baseline position relative to the box top (descenders included).
    private func sourceMetrics(for line: LensLine, boxWidth: CGFloat, boxHeight: CGFloat) -> SourceMetrics {
        let widthQ = max(1, Int((boxWidth * 64.0).rounded()))
        let heightQ = max(1, Int((boxHeight * 64.0).rounded()))
        let key = SourceKey(text: line.original, bold: line.bold, widthQ: widthQ, heightQ: heightQ)
        if let cached = sourceCache[key] { return cached }

        let width = CGFloat(widthQ) / 64.0
        let height = CGFloat(heightQ) / 64.0
        let ref = referenceInk(text: line.original, bold: line.bold)
        let refSize = LensOverlay.refFontSize

        var rawSize = height * 0.78
        let widthFit = ref.width > 0.001 ? width * refSize / ref.width : CGFloat.infinity
        let heightFit = ref.height > 0.001 ? height * refSize / ref.height : CGFloat.infinity
        // A condensed source face should not make all Cyrillic letters tiny.
        // The contour height is a stronger signal than a font's advance.
        let fitted = min(max(widthFit,heightFit*0.93),heightFit)
        if fitted.isFinite { rawSize = fitted }
        rawSize = min(max(rawSize, 3.0), 256.0)

        let sizeQ = max(300, Int((rawSize * 100.0).rounded()))
        let fontSize = CGFloat(sizeQ) / 100.0
        let scale = fontSize / refSize
        let ink = CGRect(x: ref.minX * scale, y: ref.minY * scale,
                         width: ref.width * scale, height: ref.height * scale)
        let baseline: CGFloat
        if ink.height > 0.001 {
            baseline = (height - ink.height) * 0.5 + ink.maxY
        } else {
            baseline = height * 0.8
        }

        let metrics = SourceMetrics(sizeQ: sizeQ, baselineFromTop: baseline)
        if sourceCache.count >= LensOverlay.maxSourceCache { sourceCache.removeAll(keepingCapacity: true) }
        sourceCache[key] = metrics
        return metrics
    }

    private func renderedText(for key: RenderKey) -> RenderedText? {
        if let cached = renderCache[key] { return cached }
        if renderFailures.contains(key) { return nil }
        guard let rendered = renderTranslation(key) else {
            if renderFailures.count >= LensOverlay.maxRenderCache { renderFailures.removeAll(keepingCapacity: true) }
            renderFailures.insert(key)
            return nil
        }
        let bytes = rendered.image.bytesPerRow * rendered.pixelHeight
        if bytes > 4_194_304 { return rendered }
        while (renderCache.count >= LensOverlay.maxRenderCache || renderBytes + bytes > 20_971_520),
              !renderOrder.isEmpty {
            let old = renderOrder.removeFirst()
            if let removed = renderCache.removeValue(forKey: old) {
                renderBytes -= removed.image.bytesPerRow * removed.pixelHeight
            }
        }
        renderCache[key] = rendered
        renderBytes += bytes
        renderOrder.append(key)
        return rendered
    }

    /// Rasterises the wrapped translation at backing scale. The key excludes position on purpose.
    private func renderTranslation(_ key: RenderKey) -> RenderedText? {
        for reduction in [100,93,85,78] {
            if let text = renderAtSize(key, fontSize: CGFloat(key.sizeQ*reduction)/10_000.0) { return text }
        }
        return nil
    }

    private func renderAtSize(_ key: RenderKey, fontSize: CGFloat) -> RenderedText? {
        let scale = max(0.5, CGFloat(key.scaleQ) / 100.0)
        let wrapWidth = CGFloat(key.wrapQ) / 4.0
        let availableHeight = CGFloat(key.heightQ) / 4.0
        guard fontSize > 0, wrapWidth > 0 else { return nil }

        let font = makeFont(fontSize, bold: key.bold)
        let foreground = color(for: key.foreground)
        let attributes: [NSAttributedString.Key: Any] = [
            LensOverlay.fontAttrKey: font,
            LensOverlay.colorAttrKey: foreground
        ]
        let attributed = NSAttributedString(string: key.text, attributes: attributes)
        let length = attributed.length
        guard length > 0 else { return nil }
        let setter = CTTypesetterCreateWithAttributedString(attributed as CFAttributedString)

        var raw: [(line: CTLine, ink: CGRect)] = []
        var start = 0
        let single = CTTypesetterCreateLine(setter, CFRange(location:0,length:length))
        let natural = CTLineGetBoundsWithOptions(single,[.useGlyphPathBounds])
        var stretch = CGFloat(1)
        if natural.width > 0, natural.width.isFinite, natural.height <= availableHeight,
           natural.width*0.76 <= wrapWidth {
            stretch = min(1,wrapWidth/natural.width)
            raw.append((line:single,ink:natural))
            start = length
        } else if availableHeight < fontSize*1.35 {
            return nil
        }
        while start < length {
            var count = CTTypesetterSuggestLineBreak(setter, start, Double(wrapWidth))
            if count <= 0 { count = 1 }
            count = min(count, length - start)
            let line = CTTypesetterCreateLine(setter, CFRange(location: start, length: count))
            var ink = CTLineGetBoundsWithOptions(line, [.useGlyphPathBounds])
            if ink.isNull || ink.isInfinite ||
                !ink.origin.x.isFinite || !ink.origin.y.isFinite ||
                !ink.width.isFinite || !ink.height.isFinite {
                ink = .zero
            }
            raw.append((line: line, ink: ink))
            start += count
            if raw.count > 3 { return nil }
        }

        var blockWidth: CGFloat = 0
        for entry in raw where entry.ink.width > 0.0001 && entry.ink.height > 0.0001 {
            blockWidth = max(blockWidth, entry.ink.width)
        }
        guard blockWidth > 0.001, blockWidth*stretch <= wrapWidth + 0.001 else { return nil }

        let lineHeight = max(fontSize * 1.05, font.ascender - font.descender + font.leading)
        var topRel: CGFloat = -.greatestFiniteMagnitude
        var bottomRel: CGFloat = .greatestFiniteMagnitude
        for (index, entry) in raw.enumerated() where entry.ink.width > 0.0001 && entry.ink.height > 0.0001 {
            let shift = CGFloat(index) * lineHeight
            topRel = max(topRel, entry.ink.maxY - shift)
            bottomRel = min(bottomRel, entry.ink.minY - shift)
        }
        guard topRel.isFinite, bottomRel.isFinite, topRel > bottomRel else { return nil }
        let inkHeight = topRel - bottomRel
        guard inkHeight <= availableHeight else { return nil }

        let padPixels = 2
        let pixelWidth = Int((blockWidth * stretch * scale).rounded(.up)) + padPixels * 2
        let pixelHeight = Int((inkHeight * scale).rounded(.up)) + padPixels * 2
        guard pixelWidth > 4, pixelHeight > 4,
              pixelWidth <= 8192, pixelHeight <= 8192,
              pixelWidth * pixelHeight <= 8_000_000 else {
            return nil
        }

        let bitmapInfo = CGImageAlphaInfo.premultipliedLast.rawValue | CGBitmapInfo.byteOrder32Big.rawValue
        guard let context = CGContext(data: nil,
                                      width: pixelWidth,
                                      height: pixelHeight,
                                      bitsPerComponent: 8,
                                      bytesPerRow: 0,
                                      space: colorSpace,
                                      bitmapInfo: bitmapInfo) else {
            return nil
        }
        context.setShouldAntialias(true)
        context.setAllowsAntialiasing(true)
        context.setShouldSmoothFonts(false)
        context.scaleBy(x: scale * stretch, y: scale)
        context.textMatrix = .identity

        let pad = CGFloat(padPixels) / scale
        let firstBaselineY = pad - bottomRel   // y-up bitmap space
        for (index, entry) in raw.enumerated() where entry.ink.width > 0.0001 && entry.ink.height > 0.0001 {
            let alignedLeft: CGFloat
            if key.anchor < 0 {
                alignedLeft = 0
            } else if key.anchor > 0 {
                alignedLeft = blockWidth - entry.ink.width
            } else {
                alignedLeft = (blockWidth - entry.ink.width) * 0.5
            }
            context.textPosition = CGPoint(x: pad/stretch + alignedLeft - entry.ink.minX,
                                           y: firstBaselineY - CGFloat(index) * lineHeight)
            CTLineDraw(entry.line, context)
        }

        guard let image = context.makeImage() else { return nil }
        return RenderedText(image: image,
                            pixelWidth: pixelWidth,
                            pixelHeight: pixelHeight,
                            scale: scale,
                            pad: pad,
                            inkWidth: blockWidth * stretch,
                            inkHeight: inkHeight,
                            topAbove: topRel)
    }

    // MARK: Blink eyelids

    private func animateLid(_ lid: CAShapeLayer, open: CGPath, closed: CGPath) {
        lid.removeAnimation(forKey: LensOverlay.blinkKey)
        lid.isHidden = false
        lid.opacity = 1
        lid.path = open
        let animation = CAKeyframeAnimation(keyPath: "path")
        animation.values = [open, closed, open] as [Any]
        animation.keyTimes = [NSNumber(value: 0.0), NSNumber(value: 0.5), NSNumber(value: 1.0)]
        animation.timingFunctions = [CAMediaTimingFunction(name: .easeIn),
                                     CAMediaTimingFunction(name: .easeOut)]
        animation.duration = 0.37
        animation.calculationMode = .linear
        animation.isRemovedOnCompletion = true
        lid.add(animation, forKey: LensOverlay.blinkKey)
    }

    private func resetLidsLocked() {
        let bounds = rootLayer.bounds
        let upperOpen = upperLidPath(bounds: bounds, closed: 0)
        let lowerOpen = lowerLidPath(bounds: bounds, closed: 0)
        for (lid, path) in [(upperLid, upperOpen), (lowerLid, lowerOpen)] {
            lid.removeAnimation(forKey: LensOverlay.blinkKey)
            lid.isHidden = true
            lid.opacity = 0
            lid.path = path
        }
    }

    /// Upper lid: top edge plus a cubic lower edge that bows toward the vertical centre.
    private func upperLidPath(bounds: CGRect, closed: CGFloat) -> CGPath {
        let width = bounds.width
        let height = bounds.height
        let amount = min(max(closed, 0), 1)
        let baseY = height - amount * height * 0.5
        let bulge = amount * min(width, height) * 0.085
        let path = CGMutablePath()
        path.move(to: CGPoint(x: 0, y: height))
        path.addLine(to: CGPoint(x: width, y: height))
        path.addLine(to: CGPoint(x: width, y: baseY))
        path.addCurve(to: CGPoint(x: 0, y: baseY),
                      control1: CGPoint(x: width * 0.66, y: baseY - bulge),
                      control2: CGPoint(x: width * 0.34, y: baseY - bulge))
        path.closeSubpath()
        return path
    }

    /// Lower lid: bottom edge plus a mirrored cubic upper edge.
    private func lowerLidPath(bounds: CGRect, closed: CGFloat) -> CGPath {
        let width = bounds.width
        let height = bounds.height
        let amount = min(max(closed, 0), 1)
        let baseY = amount * height * 0.5
        let bulge = amount * min(width, height) * 0.085
        let path = CGMutablePath()
        path.move(to: CGPoint(x: 0, y: 0))
        path.addLine(to: CGPoint(x: width, y: 0))
        path.addLine(to: CGPoint(x: width, y: baseY))
        path.addCurve(to: CGPoint(x: 0, y: baseY),
                      control1: CGPoint(x: width * 0.66, y: baseY + bulge),
                      control2: CGPoint(x: width * 0.34, y: baseY + bulge))
        path.closeSubpath()
        return path
    }
}

extension LensOverlay {
    func prepareHiddenSurface(size:CGSize,scale:CGFloat) {
        pixelSize = size
        windowSize = CGSize(width:size.width/scale,height:size.height/scale)
        scaleX = 1/scale
        scaleY = 1/scale
        renderScaleQ = Int(scale*100)
        renderScale = scale
        rootLayer.frame = CGRect(origin:.zero,size:windowSize)
        contentLayer.frame = rootLayer.frame
        hasGeometry = true
    }

    func visibleTranslation(_ id:Int) -> Bool {
        guard let item = items[id] else { return false }
        return !item.glyph.isHidden && item.glyph.contents != nil && !item.container.isHidden
    }

    var pendingCount:Int { items.values.filter { !$0.underline.isHidden }.count }
    var layerCount:Int { items.count }

    // Kept distinct from the headless engine test. The panel never appears,
    // and no screen-capture or accessibility permission is requested.
    func testLayers() -> Bool {
        let size = CGSize(width:550,height:330)
        pixelSize = size
        windowSize = size
        rootLayer.frame = CGRect(origin:.zero,size:size)
        contentLayer.frame = rootLayer.frame
        hasGeometry = true
        let box = CGRect(x:52,y:78,width:86,height:18)
        let room = CGRect(x:34,y:63,width:348,height:53)
        func row(_ value: String?, _ dy: CGFloat) -> LensLine {
            LensLine(id:1,original:"Resume",translation:value,box:box.offsetBy(dx:0,dy:dy),
                     room:room.offsetBy(dx:0,dy:dy),foreground:0xFFFFFF,background:0x122040,
                     anchor:-1,bold:false,flat:true,patch:nil)
        }
        present([row(nil,0)])
        guard let item = items[1], !item.underline.isHidden, item.glyph.isHidden else { return false }
        present([row("Продолжить",0)])
        guard !item.glyph.isHidden, !item.eraser.isHidden, item.underline.isHidden,
              let image = item.glyph.contents, item.glyph.frame.height >= 17 else { return false }
        let pos = item.container.frame
        for n in 1...80 {
            let amount = CGFloat((n*17)%123)
            present([row("Продолжить",amount)])
            guard items[1] === item, !item.glyph.isHidden, (item.glyph.contents as AnyObject?) === (image as AnyObject),
                  abs(abs(item.container.frame.minY-pos.minY)-amount) < 0.1,
                  abs(item.container.frame.minX-pos.minX) < 0.1 else { return false }
        }
        present([])
        return items.isEmpty && item.container.superlayer == nil && !panel.isVisible && renderCache.count == 1
    }
}

// MARK: - Panel and content view

private final class LensPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }

    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect {
        frameRect
    }
}

private final class LensContentView: NSView {
    let root: CALayer

    init(frame: NSRect, root: CALayer) {
        self.root = root
        super.init(frame: frame)
        self.layer = root
        self.wantsLayer = true
    }

    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    override var isOpaque: Bool { false }
    override var acceptsFirstResponder: Bool { false }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }
}
