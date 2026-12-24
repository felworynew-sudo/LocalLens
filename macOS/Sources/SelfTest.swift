import Foundation
import CoreGraphics
import CoreText
import CoreVideo
import Vision

// Local smoke test for the packaged app, including its helper and model.
// Uses only drawn fixtures. Does not request screen access or register keys.
enum LensChecks {
    private static func testPage(offset:Int = 0, blank:Bool = false) -> CVPixelBuffer? {
        var pixelBuffer: CVPixelBuffer?
        let attrs = [kCVPixelBufferCGImageCompatibilityKey as String:true,
                     kCVPixelBufferCGBitmapContextCompatibilityKey as String:true] as CFDictionary
        let status = CVPixelBufferCreate(kCFAllocatorDefault,720,360,kCVPixelFormatType_32BGRA,attrs,&pixelBuffer)
        guard status == kCVReturnSuccess, let b = pixelBuffer,
              CVPixelBufferLockBaseAddress(b,[]) == kCVReturnSuccess else { return nil }
        defer { CVPixelBufferUnlockBaseAddress(b,[]) }
        let flags = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.premultipliedFirst.rawValue
        guard let ctx = CGContext(data:CVPixelBufferGetBaseAddress(b),width:720,height:360,bitsPerComponent:8,
            bytesPerRow:CVPixelBufferGetBytesPerRow(b),space:CGColorSpaceCreateDeviceRGB(),bitmapInfo:flags)
            else { return nil }
        ctx.setFillColor(red:0.06,green:0.09,blue:0.15,alpha:1)
        ctx.fill(CGRect(x:0,y:0,width:720,height:360))
        if blank { return b }
        let font = CTFontCreateWithName("Helvetica" as CFString,34,nil)
        let style: [NSAttributedString.Key:Any] = [
            NSAttributedString.Key(kCTFontAttributeName as String):font,
            NSAttributedString.Key(kCTForegroundColorAttributeName as String):CGColor(gray:1,alpha:1)
        ]
        for (i,str) in ["Settings","New Game","Controls","Inventory"].enumerated() {
            let y = 282-i*73-(i == 0 ? 0 : offset)
            ctx.setFillColor(red:0.10,green:0.16,blue:0.26,alpha:1)
            ctx.fill(CGRect(x:30,y:y-14,width:650,height:62))
            let line = CTLineCreateWithAttributedString(NSAttributedString(string:str,attributes:style))
            ctx.textPosition = CGPoint(x:52,y:y)
            CTLineDraw(line,ctx)
        }
        return b
    }

    static func run() -> Bool {
        var errors = 0
        func check(_ success: Bool, _ info: String) {
            print((success ? "OK " : "FAIL ")+info)
            if !success { errors += 1 }
        }
        check(LensPixels.selfTest(),"pixel tracking and scene change")
        check(SignPlane.test(),"all perspective corners and rejection of degenerate and level signs")
        check(Reader.usable("New Game") && !Reader.usable("Настройки") && !Reader.usable("https://example.com"),
              "English label filtering")
        let size = FocusWindow.captureSize(frame:CGRect(x:-1280,y:15,width:1440,height:900),scale:2)
        check(size.width==2880 && size.height==1800,"Retina size with negative display origin")
        let large = FocusWindow.captureSize(frame:CGRect(x:0,y:0,width:3840,height:2160),scale:2)
        check(large.width<=3200 && large.height<=2160,"bounded scan size")
        let engine = MacEngine()
        defer { engine.shutdown() }
        check(engine.lookup("Settings")=="Настройки","bundled English to Russian dictionary")
        guard let b = testPage(),let pixels = LensPixels(b) else {
            check(false,"BGRA capture surface")
            return false
        }
        var successful = false
        var repaired = false
        for accurate in [false,true] {
            let start = ProcessInfo.processInfo.systemUptime
            do {
                let result = try Reader.scan(b,pixels:pixels,refined:accurate)
                if let sample = result.first?.sample,
                   let mask = InkRepair.make(pixels,box:sample.box,ink:sample) {
                    repaired = mask.width == Int(sample.box.width) && mask.height == Int(sample.box.height)
                }
                let verified = result.filter { word in
                    engine.lookup(word.text) != nil &&
                        pixels.locate(word.sample,near:word.sample.box,velocity:.zero) != nil
                }.count
                let ms = Int((ProcessInfo.processInfo.systemUptime-start)*1000)
                print("Vision refined=\(accurate) read=\(result.count) tracked=\(verified) elapsedMs=\(ms)")
                if verified >= 3 { successful = true }
            } catch { print("Vision error \(error.localizedDescription)") }
        }
        check(successful,"Vision and revalidation on four synthetic menu lines")
        check(repaired,"stroke repair matches the source pixel bounds")
        let phrase = "We repair the wooden pier before the strongest autumn storm."
        var response: String?
        let deadline = Date().addingTimeInterval(45)
        let started = ProcessInfo.processInfo.systemUptime
        engine.request([phrase]) { answers in response = answers[phrase] ?? "" }
        while response == nil && Date() < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.03))
        }
        print("Model coldMs=\(Int((ProcessInfo.processInfo.systemUptime-started)*1000)) output=\(response ?? "")")
        check(response?.range(of:"[А-Яа-яЁё]",options:.regularExpression) != nil,
              "packaged local model returned Russian")
        check(response != nil && response == engine.lookup(phrase),"translation cache")
        print("LocalLens self-test failures=\(errors)")
        return errors == 0
    }

    // Real Vision -> tracker -> engine -> Core Animation on synthetic BGRA
    // buffers. Timings for scrolling exclude frame generation and display sync.
    static func pipeline(scale:CGFloat) -> Bool {
        let offsets = [0,4,13,24,32,14,0,21,3,22,10,26,0]
        let frames = offsets.compactMap { testPage(offset:$0) }
        guard frames.count == offsets.count,let blank = testPage(blank:true) else { return false }
        let engine = MacEngine()
        let panel = LensOverlay()
        panel.prepareHiddenSurface(size:CGSize(width:720,height:360),scale:scale)
        let tracker = LensTracking(queue:.main)
        defer { tracker.stop(); engine.shutdown() }
        var current = [LensLine]()
        var sawPending = false
        var first:TimeInterval?
        let start = ProcessInfo.processInfo.systemUptime
        tracker.paint = { lines in
            current = lines
            panel.present(lines)
            if panel.pendingCount > 0 { sawPending = true }
            if first == nil && lines.contains(where:{ panel.visibleTranslation($0.id) }) {
                first = ProcessInfo.processInfo.systemUptime-start
            }
        }
        tracker.translate = { texts in
            engine.request(texts) { [weak tracker] result in
                tracker?.resolve(Array(result.keys),answers:result)
            }
        }
        func translated() -> [LensLine] {
            current.filter { line in
                panel.visibleTranslation(line.id) && line.translation == engine.lookup(line.original) &&
                    line.translation?.range(of:"[А-Яа-яЁё]",options:.regularExpression) != nil
            }
        }
        tracker.consume(frames[0])
        let deadline = Date().addingTimeInterval(6)
        while translated().count < 4 && Date() < deadline {
            RunLoop.current.run(until:Date().addingTimeInterval(0.01))
        }
        let initial = translated()
        let pinned = initial.filter { $0.box.midY < 95 }
        print("Scale=\(scale) firstMs=\(Int((first ?? -1)*1000)) pending=\(sawPending) lines=\(initial.map { $0.original })")
        guard initial.count >= 3, pinned.count == 1, sawPending else { return false }
        var times = [Double]()
        var checked = 0
        for _ in 0..<8 {
            for i in 1..<offsets.count {
                let t = ProcessInfo.processInfo.systemUptime
                tracker.consume(frames[i])
                times.append((ProcessInfo.processInfo.systemUptime-t)*1000)
                for old in initial {
                    let dy = old.id == pinned[0].id ? CGFloat(0) : CGFloat(offsets[i])
                    guard let next = current.first(where:{ $0.id == old.id }),
                          next.box == old.box.offsetBy(dx:0,dy:dy),
                          next.translation == old.translation,panel.visibleTranslation(old.id) else {
                        print("Position mismatch for \(old.original), offset \(offsets[i])")
                        return false
                    }
                    checked += 1
                }
            }
        }
        times.sort()
        print(String(format:"Scroll frames=%d verified=%d p50Ms=%.3f p95Ms=%.3f",
                     times.count,checked,times[times.count/2],times[times.count*95/100]))
        tracker.consume(blank)
        return current.isEmpty && panel.layerCount == 0
    }
}
