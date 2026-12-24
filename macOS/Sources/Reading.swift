import Foundation
import CoreGraphics
import CoreVideo
import Vision

// Physical pixels, top left origin. Vision uses a normalized bottom left origin.
struct ReadLine {
    let text: String
    let sample: InkSample
    let plane: SignPlane?
}

enum Reader {
    static func usable(_ raw: String) -> Bool {
        guard raw.count >= 2, raw.count <= 160, !raw.contains("://"), !raw.contains("@") else { return false }
        var latin = 0
        for scalar in raw.unicodeScalars {
            switch scalar.value {
            case 65...90, 97...122: latin += 1
            case 0x400...0x52f: return false
            default: break
            }
        }
        return latin >= 2
    }

    static func scan(_ buffer: CVPixelBuffer, pixels: LensPixels, refined: Bool) throws -> [ReadLine] {
        let request = VNRecognizeTextRequest()
        request.recognitionLevel = refined ? .accurate : .fast
        request.recognitionLanguages = ["en-US"]
        request.usesLanguageCorrection = refined
        request.minimumTextHeight = max(0.002, 7 / Float(pixels.height))
        try VNImageRequestHandler(cvPixelBuffer: buffer, orientation: .up, options: [:]).perform([request])
        var output: [ReadLine] = []
        for observation in request.results ?? [] {
            guard output.count < 120, let candidate = observation.topCandidates(1).first,
                  candidate.confidence >= 0.30 else { continue }
            let source = candidate.string.trimmingCharacters(in: .whitespacesAndNewlines)
            guard usable(source) else { continue }
            let r = observation.boundingBox
            let rect = CGRect(x: r.minX * CGFloat(pixels.width), y: (1 - r.maxY) * CGFloat(pixels.height),
                              width: r.width * CGFloat(pixels.width), height: r.height * CGFloat(pixels.height))
            guard let ink = pixels.sample(rect.integral) else { continue }
            let plane = SignPlane(observation.bottomLeft,observation.bottomRight,observation.topRight,
                observation.topLeft,pixels:CGSize(width:pixels.width,height:pixels.height))
            output.append(ReadLine(text: source, sample: ink,plane:plane))
        }
        return output
    }
}

// Video and Vision have separate serial queues. At most one Vision read is in
// flight. A late read has to pass against the most recent pixels before use.
final class LensTracking {
    private struct Track {
        let id: Int
        let word: ReadLine
        var box: CGRect
        var speed = CGPoint.zero
        var hiddenAt: TimeInterval?
        var answer: String?
        var retried = false
        var repaired = false
        var patch: CGImage?
    }
    private let queue: DispatchQueue
    private let vision = DispatchQueue(label: "LocalLens.Vision", qos: .userInitiated)
    private let repair = DispatchQueue(label: "LocalLens.Ink", qos: .utility)
    private var repairing = false
    // Both queues only read this snapshot. LensPixels holds the read-only
    // base-address lock and retains the backing surface for its whole lifetime.
    private struct Snapshot: @unchecked Sendable {
        let buffer: CVPixelBuffer
        let pixels: LensPixels
    }
    private var latest: Snapshot?
    private var tracks: [Track] = []
    private var running = false
    private var stopped = false
    private var needsScan = false
    private var refine = false
    private var serial = 0
    private var stamp: UInt64?
    private var lastScan: TimeInterval = -100
    private var lastChange: TimeInterval = -100
    private var lastFrame: TimeInterval = -100
    private var unchangedScans = 0
    private var pendingWork: DispatchWorkItem?
    private var outstanding = Set<String>()
    private var failed = [String:TimeInterval]()
    private var dirty = false
    var paint: (([LensLine]) -> Void)?
    var translate: (([String]) -> Void)?
    var onError: ((String) -> Void)?

    init(queue: DispatchQueue) { self.queue = queue }

    func stop() {
        dispatchPrecondition(condition: .onQueue(queue))
        stopped = true
        pendingWork?.cancel()
        pendingWork = nil
        latest = nil
        tracks.removeAll()
        paint = nil
        translate = nil
        onError = nil
    }

    func consume(_ frame: CVPixelBuffer) {
        guard !stopped, let pixels = LensPixels(frame) else { return }
        let now = ProcessInfo.processInfo.systemUptime
        latest = Snapshot(buffer:frame,pixels:pixels)
        let sig = pixels.signature
        // ScreenCaptureKit may deliver just one frame for a new short
        // caption. A sparse fingerprint alone could miss it forever.
        let changed = stamp != sig || now - lastFrame > 0.25
        lastFrame = now
        if changed {
            stamp = sig
            lastChange = now
            needsScan = true
            refine = true
        }
        var moved = false
        for i in tracks.indices {
            let t = tracks[i]
            if let next = pixels.follow(t.word.sample, from: t.box, velocity: t.speed) {
                let speed = CGPoint(x: next.minX-t.box.minX, y: next.minY-t.box.minY)
                tracks[i].speed = speed
                if t.hiddenAt != nil || next != t.box {
                    moved = true
                    tracks[i].box = next
                    tracks[i].hiddenAt = nil
                    dirty = true
                }
            } else if t.hiddenAt == nil {
                tracks[i].hiddenAt = now
                needsScan = true
                unchangedScans = 0
                dirty = true
            }
        }
        tracks.removeAll { $0.hiddenAt.map { now - $0 > 0.16 } ?? false }
        if moved { needsScan = true; refine = true; lastChange = now; unchangedScans = 0 }
        flush()
        // A sparse fingerprint can miss a newly appearing short caption.
        if now-lastScan >= 1.1 { needsScan = true }
        schedule()
    }

    private func schedule() {
        guard !stopped, !running, let snapshot = latest, needsScan || refine else { return }
        let now = ProcessInfo.processInfo.systemUptime
        let refineNow = refine && now-lastChange >= 0.32
        let gap: TimeInterval = unchangedScans >= 3 ? 0.50 : (tracks.isEmpty ? 0.14 : 0.22)
        let due = needsScan ? lastScan + gap : lastChange + 0.32
        if !refineNow && now < due {
            if pendingWork == nil {
                let work = DispatchWorkItem { [weak self] in
                    self?.pendingWork = nil
                    self?.schedule()
                }
                pendingWork = work
                queue.asyncAfter(deadline: .now()+max(0.01,due-now), execute: work)
            }
            return
        }
        pendingWork?.cancel()
        pendingWork = nil
        lastScan = now
        running = true
        needsScan = false
        if refineNow { refine = false }
        vision.async { [weak self] in
            guard let self = self else { return }
            let result = autoreleasepool { Result { try Reader.scan(snapshot.buffer,pixels:snapshot.pixels,refined:refineNow) } }
            self.queue.async { [weak self] in
                guard let self = self, !self.stopped else { return }
                self.running = false
                switch result {
                case .success(let words): self.accept(words,refined:refineNow)
                case .failure: self.onError?("Не удалось распознать кадр")
                }
                self.schedule()
            }
        }
    }

    private func accept(_ words: [ReadLine], refined: Bool) {
        guard let pixels = latest?.pixels else { return }
        let before = serial
        for word in words {
            guard let b = pixels.follow(word.sample, from: word.sample.box, velocity: .zero) else { continue }
            let matches = tracks.indices.filter { i in
                let old = tracks[i].box
                let overlap = b.intersection(old)
                return !overlap.isNull && overlap.width >= min(b.width,old.width)*0.45 &&
                    overlap.height >= min(b.height,old.height)*0.5
            }
            if matches.contains(where: { tracks[$0].hiddenAt == nil && tracks[$0].word.text == word.text &&
                b.height <= tracks[$0].box.height*1.14 }) { continue }
            if matches.contains(where: { i in
                let t = tracks[i]
                return t.hiddenAt == nil && (!refined || t.answer != nil) &&
                    b.height*b.width <= t.box.height*t.box.width*1.24
            }) { continue }
            for i in matches.reversed() { tracks.remove(at: i) }
            if tracks.count >= 140 { break }
            serial += 1
            tracks.append(Track(id: serial,word: word,box:b))
            dirty = true
        }
        unchangedScans = before == serial ? min(3, unchangedScans + 1) : 0
        flush()
        requestVisible()
    }

    private func requestVisible() {
        let now = ProcessInfo.processInfo.systemUptime
        var todo = [String]()
        for t in tracks where t.hiddenAt == nil && t.answer == nil {
            let key = t.word.text
            if now < (failed[key] ?? 0) { continue }
            if outstanding.insert(key).inserted { todo.append(key) }
        }
        if !todo.isEmpty { translate?(todo) }
    }

    // Called on the same serial queue as consume. No view is touched here.
    func resolve(_ requested: [String], answers: [String:String]) {
        if stopped { return }
        let now = ProcessInfo.processInfo.systemUptime
        var retry = Set<String>()
        for key in requested {
            outstanding.remove(key)
            if let answer = answers[key], !answer.isEmpty {
                failed.removeValue(forKey:key)
                for i in tracks.indices where tracks[i].word.text == key {
                    tracks[i].answer = answer
                    dirty = true
                }
            } else {
                failed[key] = now + 3
                for i in tracks.indices where tracks[i].word.text == key {
                    tracks[i].answer = key
                    if !tracks[i].retried { retry.insert(key) }
                    dirty = true
                }
            }
        }
        if failed.count > 240 { failed = failed.filter { $0.value > now } }
        flush()
        if !retry.isEmpty {
            queue.asyncAfter(deadline: .now()+3.05) { [weak self, retry] in
                guard let self = self, !self.stopped else { return }
                for i in self.tracks.indices {
                    let t = self.tracks[i]
                    guard t.hiddenAt == nil, !t.retried, retry.contains(t.word.text),
                          t.answer == t.word.text, self.failed[t.word.text] != nil else { continue }
                    self.tracks[i].retried = true
                    self.tracks[i].answer = nil
                    self.dirty = true
                }
                self.flush()
                self.requestVisible()
            }
        }
    }

    // At most one extra video surface can be retained. No patch work blocks
    // translation, drawing, or tracking and it is never repeated on scroll.
    private func repairNext() {
        guard !repairing, !stopped, let pixels = latest?.pixels,
              let i = tracks.firstIndex(where: { t in
                  !t.repaired && t.hiddenAt == nil && !t.word.sample.flat &&
                    t.answer != nil && t.answer != t.word.text
              }) else { return }
        tracks[i].repaired = true
        let t = tracks[i]
        repairing = true
        repair.async { [weak self] in
            let image = InkRepair.make(pixels,box:t.box,ink:t.word.sample)
            self?.queue.async { [weak self] in
                guard let self = self, !self.stopped else { return }
                self.repairing = false
                if let image = image, let ix = self.tracks.firstIndex(where: { $0.id == t.id }) {
                    self.tracks[ix].patch = image
                    self.dirty = true
                    self.flush()
                }
                self.repairNext()
            }
        }
    }

    private func flush() {
        guard dirty else { return }
        dirty = false
        var lines = [LensLine]()
        for t in tracks where t.hiddenAt == nil && t.answer != t.word.text {
            let ink = t.word.sample
            let room = ink.room.offsetBy(dx: t.box.minX-ink.box.minX,dy:t.box.minY-ink.box.minY)
            lines.append(LensLine(id:t.id, original:t.word.text, translation:t.answer, box:t.box,
                                  room:room, foreground:ink.foreground, background:ink.background,
                                  anchor:ink.anchor,bold:ink.bold,flat:ink.flat,patch:t.patch,plane:t.word.plane))
        }
        paint?(lines)
        repairNext()
    }
}
