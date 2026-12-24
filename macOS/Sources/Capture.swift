import AppKit
import ScreenCaptureKit
import CoreMedia
import CoreVideo
import QuartzCore

struct FocusWindow {
    let id: CGWindowID
    let pid: pid_t
    let frame: CGRect

    static func find(_ pid: pid_t) -> FocusWindow? {
        guard let desktopTop = NSScreen.screens.first?.frame.maxY,
              let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly,.excludeDesktopElements],
                                                        kCGNullWindowID) as? [[String:Any]] else { return nil }
        for item in list {
            guard (item[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value == pid,
                  (item[kCGWindowLayer as String] as? NSNumber)?.intValue == 0,
                  ((item[kCGWindowAlpha as String] as? NSNumber)?.floatValue ?? 1) > 0.1,
                  let number = item[kCGWindowNumber as String] as? NSNumber,
                  let bounds = item[kCGWindowBounds as String] as? NSDictionary,
                  let r = CGRect(dictionaryRepresentation: bounds as CFDictionary),
                  r.width >= 64, r.height >= 44, r.width*r.height <= 32_000_000 else { continue }
            return FocusWindow(id: number.uint32Value, pid: pid,
                frame: CGRect(x:r.minX,y:desktopTop-r.maxY,width:r.width,height:r.height))
        }
        return nil
    }

    static func captureSize(frame: CGRect, scale: CGFloat) -> CGSize {
        // Keep enough resolution for small menu glyphs on Retina without
        // pushing a 5K image through Vision each time a list changes.
        let ratio = min(scale, min(3200/max(1,frame.width),2160/max(1,frame.height)))
        return CGSize(width:max(2,round(frame.width*ratio)),height:max(2,round(frame.height*ratio)))
    }
}

final class LensCapture: NSObject, SCStreamOutput, SCStreamDelegate {
    private let queue = DispatchQueue(label:"LocalLens.Capture", qos:.userInteractive)
    private lazy var tracker = LensTracking(queue:queue)
    private var stream: SCStream?
    private var stopped = false            // main thread
    private var firstFrame = true          // video queue
    private var ending = false             // video queue
    private let engine: MacEngine
    var paint: (([LensLine]) -> Void)?
    var ready: ((CGSize) -> Void)?
    var failed: ((String) -> Void)?

    init(engine: MacEngine) {
        self.engine = engine
        super.init()
        tracker.paint = { [weak self] lines in
            DispatchQueue.main.async { [weak self] in self?.paint?(lines) }
        }
        tracker.translate = { [weak self] texts in
            DispatchQueue.main.async { [weak self] in self?.translate(texts) }
        }
        tracker.onError = { [weak self] problem in
            DispatchQueue.main.async { [weak self] in self?.failed?(problem) }
        }
    }

    func begin(_ target: FocusWindow) {
        SCShareableContent.getExcludingDesktopWindows(true, onScreenWindowsOnly: true) { [weak self] content, _ in
            DispatchQueue.main.async { [weak self] in
                guard let self = self, !self.stopped else { return }
                guard let window = content?.windows.first(where: { $0.windowID == target.id &&
                    $0.owningApplication?.processID == target.pid }) else {
                    self.failed?("Окно недоступно для захвата")
                    return
                }
                self.start(window, frame:target.frame)
            }
        }
    }

    private func start(_ window: SCWindow, frame: CGRect) {
        let filter = SCContentFilter(desktopIndependentWindow: window)
        let config = SCStreamConfiguration()
        let screen = NSScreen.screens.max { a,b in
            let x = a.frame.intersection(frame), y = b.frame.intersection(frame)
            return x.width*x.height < y.width*y.height
        }
        let size = FocusWindow.captureSize(frame:frame,scale:screen?.backingScaleFactor ?? 1)
        config.width = Int(size.width)
        config.height = Int(size.height)
        config.pixelFormat = kCVPixelFormatType_32BGRA
        config.showsCursor = false
        config.capturesAudio = false
        config.queueDepth = 4
        config.minimumFrameInterval = CMTime(value:1,timescale:45)
        if #available(macOS 14.0, *) {
            config.ignoreShadowsSingleWindow = true
        }
        let capture = SCStream(filter:filter,configuration:config,delegate:self)
        do {
            try capture.addStreamOutput(self,type:.screen,sampleHandlerQueue:queue)
            stream = capture
            capture.startCapture { [weak self] error in
                if error != nil {
                    DispatchQueue.main.async { [weak self] in self?.failed?("Захват не запустился. Проверьте доступ к записи экрана.") }
                }
            }
        } catch { failed?("Не удалось создать поток захвата") }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard !ending, type == .screen, sampleBuffer.isValid else { return }
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer,createIfNecessary:false)
            as? [[SCStreamFrameInfo:Any]], let raw = attachments.first?[.status] as? Int,
            let status = SCFrameStatus(rawValue:raw), status != .complete {
            if status == .blank || status == .suspended {
                ending = true
                DispatchQueue.main.async { [weak self] in self?.failed?("Окно скрыто или защищено") }
            }
            return
        }
        guard let buffer = sampleBuffer.imageBuffer else { return }
        if firstFrame {
            firstFrame = false
            let size = CGSize(width:CVPixelBufferGetWidth(buffer),height:CVPixelBufferGetHeight(buffer))
            DispatchQueue.main.async { [weak self] in self?.ready?(size) }
        }
        autoreleasepool { tracker.consume(buffer) }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        DispatchQueue.main.async { [weak self] in self?.failed?("Поток остановлен. Выберите доступное окно.") }
    }

    private func translate(_ texts: [String]) {
        guard !stopped else { return }
        // The engine delivers dictionary hits and then partial batches. Only
        // retire keys actually included in this callback.
        engine.request(texts) { [weak self] answers in
            guard let self = self,!self.stopped else { return }
            self.deliver(Array(answers.keys), answers)
        }
    }

    private func deliver(_ requested:[String],_ answers:[String:String]) {
        queue.async { [weak self] in self?.tracker.resolve(requested,answers:answers) }
    }

    func stop() {
        if stopped { return }
        stopped = true
        failed = nil; ready = nil; paint = nil
        queue.async { [weak self] in self?.ending = true; self?.tracker.stop() }
        if let capture = stream {
            try? capture.removeStreamOutput(self,type:.screen)
            capture.stopCapture { _ in }
            stream = nil
        }
    }
}
