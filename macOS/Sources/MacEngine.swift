import Foundation
import Darwin
import Dispatch

// MacEngine keeps all dictionary/cache/request state on the main thread. A
// single Worker owns one serial queue for the long-lived helper process, its
// pipes, timers, and batch protocol; the main thread is never blocked by I/O.
final class MacEngine {
    private struct Waiter {
        let requestID: UInt64
        let original: String
    }

    private struct RequestState {
        let completion: ([String: String]) -> Void
        var unresolved: Int
    }

    private static let cacheLimit = 2048
    // Fit a full 140-line tracker snapshot plus an in-flight batch.
    private static let queueLimit = 160
    private static let modelBatchLimit = 4
    private static let listenerLimit = 32

    private var dictionary: [String: String] = [:]
    private var cache: [String: String] = [:]
    private var cacheOrder: [String] = []

    // waitQueue holds unique normalized labels. One batch of at most four
    // is in flight. Bound per-label listeners too, including repeated polls.
    private var pending: [String: [Waiter]] = [:]
    private var waitQueue: [String] = []
    private var activeBatchID: UInt64 = 0
    private var nextBatchID: UInt64 = 0
    private var nextBatchSize = 1

    private var requests: [UInt64: RequestState] = [:]
    private var nextRequestID: UInt64 = 0
    private var worker: Worker?
    private var isShutdown = false

    init() {
        loadDictionary()
        // Constructing the Worker does not launch node; launch is lazy.
        worker = Worker(
            onSuccess: { [weak self] batchID, keys, translations in
                DispatchQueue.main.async { [weak self] in
                    self?.batchSucceeded(batchID, keys: keys, translations: translations)
                }
            },
            onFailure: { [weak self] batchID, keys in
                DispatchQueue.main.async { [weak self] in
                    self?.batchFailed(batchID, keys: keys)
                }
            })
    }

    deinit {
        let oldWorker = worker
        worker = nil
        oldWorker?.shutdown()
    }

    // Pure in-memory lookup: dictionary first (exact then decoration-peeled),
    // then the bounded model-translation cache. No word-by-word derivation.
    func lookup(_ text: String) -> String? {
        guard !isShutdown, text.utf8.count <= 1024 else { return nil }
        let key = canonicalEnglish(text)
        guard !key.isEmpty else { return nil }
        if let value = dictionary[key] { return value }
        if let translated = decorated(text.trimmingCharacters(in: .whitespacesAndNewlines), depth: 0) {
            return translated
        }
        return cache[key]
    }

    // Preserve visible punctuation, including the distinction between an
    // ellipsis glyph and three dots. Only peel complete wrapper pairs.
    private func decorated(_ raw: String, depth: Int) -> String? {
        guard depth < 6, let first = raw.first, let last = raw.last else { return nil }
        let l: Int, r: Int
        if last == ":" || last == "…" { l = 0; r = 1 }
        else if raw.hasSuffix("...") { l = 0; r = 3 }
        else if (first == "(" && last == ")") || (first == "[" && last == "]") ||
                (first == "{" && last == "}") || (first == "<" && last == ">") {
            l = 1; r = 1
        } else { return nil }
        let middle = raw.dropFirst(l).dropLast(r)
        guard let start = middle.firstIndex(where: { !$0.isWhitespace }),
              let end = middle.lastIndex(where: { !$0.isWhitespace }) else { return nil }
        let inner = String(middle[start...end])
        guard let translated = dictionary[canonicalEnglish(inner)] ?? decorated(inner, depth: depth + 1) else { return nil }
        return String(raw[..<start]) + translated + String(raw[raw.index(after: end)...])
    }

    // Called on the main thread. Each distinct input appears exactly once in
    // the partial replies on the main queue, with "" for invalid inputs,
    // evictions or engine failures. Empty input yields [:]. Calling shutdown()
    // cancels delivery, including callbacks already scheduled on that queue.
    func request(_ texts: [String], completion: @escaping ([String: String]) -> Void) {
        guard !isShutdown else { return }

        var hits: [String: String] = [:]
        var misses: [(key: String, original: String)] = []
        var seenOriginals = Set<String>()

        for original in texts {
            guard seenOriginals.insert(original).inserted else { continue }
            guard original.utf8.count <= 1024 else {
                hits[original] = ""
                continue
            }
            if let value = lookup(original) {
                hits[original] = value
                continue
            }
            let key = canonicalEnglish(original)
            if isModelCandidate(key) {
                misses.append((key, original))
            } else {
                hits[original] = ""
            }
        }

        guard !misses.isEmpty else {
            deliver(hits, to: completion)
            return
        }

        nextRequestID &+= 1
        let requestID = nextRequestID
        requests[requestID] = RequestState(completion: completion, unresolved: misses.count)

        // Dictionary/cache hits are sent immediately, without waiting for
        // model misses from the same request.
        if !hits.isEmpty { deliver(hits, to: completion) }

        // Put the latest viewport first, preserving its natural reading order.
        // Otherwise a fast scroll can leave dozens of offscreen lines ahead.
        for miss in misses.reversed() {
            addWaiter(key: miss.key, waiter: Waiter(requestID: requestID, original: miss.original))
        }
        pump()
    }

    func shutdown() {
        guard !isShutdown else { return }
        isShutdown = true
        dictionary.removeAll(keepingCapacity: false)
        cache.removeAll(keepingCapacity: false)
        cacheOrder.removeAll(keepingCapacity: false)
        pending.removeAll(keepingCapacity: false)
        waitQueue.removeAll(keepingCapacity: false)
        requests.removeAll(keepingCapacity: false)
        activeBatchID = 0

        // Worker keeps itself alive until its serial queue has stopped the
        // child and closed its own pipes, even if the engine is deallocating.
        let oldWorker = worker
        worker = nil
        oldWorker?.shutdown()
    }

    // MARK: - Main-thread request management

    private func addWaiter(key: String, waiter: Waiter) {
        if var existing = pending[key] {
            if existing.count >= MacEngine.listenerLimit {
                drainWaiters([existing.removeFirst()])
            }
            existing.append(waiter)
            pending[key] = existing
            // Polling a still-visible queued label refreshes its recency.
            if let index = waitQueue.firstIndex(of: key) {
                waitQueue.remove(at: index)
                waitQueue.insert(key, at: 0)
            }
            return
        }

        // Keep the queue bounded by evicting the least-recently requested
        // queued labels; the active batch is never evicted.
        while pending.count >= MacEngine.queueLimit, let evicted = waitQueue.last {
            waitQueue.removeLast()
            if let dropped = pending.removeValue(forKey: evicted) {
                drainWaiters(dropped)
            }
        }
        if pending.count >= MacEngine.queueLimit {
            drainWaiters([waiter])
            return
        }
        pending[key] = [waiter]
        waitQueue.insert(key, at: 0)
    }

    private func drainWaiters(_ waiters: [Waiter]) {
        var dropped: [UInt64: [String: String]] = [:]
        for waiter in waiters {
            dropped[waiter.requestID, default: [:]][waiter.original] = ""
        }
        finish(dropped)
    }

    private func finish(_ results: [UInt64: [String: String]]) {
        for (requestID, values) in results {
            guard var state = requests[requestID] else { continue }
            state.unresolved -= values.count
            if state.unresolved <= 0 {
                requests.removeValue(forKey: requestID)
            } else {
                requests[requestID] = state
            }
            deliver(values, to: state.completion)
        }
    }

    private func pump() {
        guard !isShutdown, activeBatchID == 0, !waitQueue.isEmpty, let worker = worker else { return }
        let count = min(nextBatchSize, waitQueue.count)
        let keys = Array(waitQueue.prefix(count))
        waitQueue.removeFirst(count)
        nextBatchID &+= 1
        let batchID = nextBatchID
        activeBatchID = batchID
        // Deduplicate by normalized key but preserve capitalization and names
        // in text sent to the local model.
        let inputs = keys.map { pending[$0]?.last?.original ?? $0 }
        worker.submit(batchID: batchID, keys: keys, inputs: inputs)
    }

    private func batchSucceeded(_ batchID: UInt64, keys: [String], translations: [String]) {
        guard !isShutdown, activeBatchID == batchID else { return }
        guard translations.count == keys.count else {
            batchFailed(batchID, keys: keys)
            return
        }

        activeBatchID = 0
        nextBatchSize = MacEngine.modelBatchLimit

        var results: [UInt64: [String: String]] = [:]

        for (index, key) in keys.enumerated() {
            guard let waiters = pending.removeValue(forKey: key) else { continue }
            let translation = translations[index].trimmingCharacters(in: .whitespacesAndNewlines)
            if !translation.isEmpty {
                storeInCache(key: key, translation: translation)
            }
            for waiter in waiters {
                results[waiter.requestID, default: [:]][waiter.original] = translation
            }
        }

        finish(results)
        pump()
    }

    private func batchFailed(_ batchID: UInt64, keys: [String]) {
        guard !isShutdown, activeBatchID == batchID else { return }
        activeBatchID = 0
        // After any failure, restart with one phrase for the quickest reply.
        nextBatchSize = 1

        // Resolve every outstanding input. Later requests start a fresh
        // process after the worker's bounded backoff.
        let dropped = pending.values.flatMap { $0 }
        waitQueue.removeAll()
        pending.removeAll()
        drainWaiters(dropped)
    }

    private func storeInCache(key: String, translation: String) {
        if cache[key] == nil {
            if cache.count >= MacEngine.cacheLimit, !cacheOrder.isEmpty {
                let oldest = cacheOrder.removeFirst()
                cache.removeValue(forKey: oldest)
            }
            cacheOrder.append(key)
        }
        cache[key] = translation
    }

    private func deliver(_ result: [String: String], to completion: @escaping ([String: String]) -> Void) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, !self.isShutdown else { return }
            completion(result)
        }
    }

    // MARK: - Dictionary loading and normalization

    private func loadDictionary() {
        guard let resourceURL = Bundle.main.resourceURL else { return }
        // Later files and later lines overwrite earlier entries.
        for name in ["phrases.tsv", "game.tsv", "ui.tsv", "game-ui.tsv"] {
            let url = resourceURL.appendingPathComponent(name, isDirectory: false)
            guard let data = try? Data(contentsOf: url),
                  let decoded = String(data: data, encoding: .utf8) else { continue }
            var text = decoded
            if text.hasPrefix("\u{FEFF}") { text.removeFirst() }
            text = text.replacingOccurrences(of: "\r\n", with: "\n")
                       .replacingOccurrences(of: "\r", with: "\n")
            for rawLine in text.split(separator: "\n", omittingEmptySubsequences: false) {
                let line = String(rawLine)
                let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
                if trimmed.isEmpty || trimmed.hasPrefix("#") { continue }
                let parts = line.split(separator: "\t", maxSplits: 1, omittingEmptySubsequences: false)
                guard parts.count == 2 else { continue }
                let key = canonicalEnglish(String(parts[0]))
                let value = String(parts[1]).trimmingCharacters(in: .whitespacesAndNewlines)
                if !key.isEmpty && !value.isEmpty { dictionary[key] = value }
            }
        }
    }
}

// MARK: - Text normalization

private func normalizeCurlyPunctuation(_ text: String) -> String {
    var result = ""
    result.reserveCapacity(text.count)
    for character in text {
        switch character {
        case "\u{2018}", "\u{2019}", "\u{201A}", "\u{201B}", "\u{2032}":
            result.append("'")
        case "\u{201C}", "\u{201D}", "\u{201E}", "\u{201F}", "\u{2033}":
            result.append("\"")
        case "\u{2026}":
            result.append("...")
        case "\u{2010}", "\u{2011}", "\u{2012}", "\u{2013}", "\u{2014}", "\u{2015}", "\u{2212}":
            result.append("-")
        case "\u{FEFF}":
            break
        default:
            result.append(character)
        }
    }
    return result
}

private func canonicalEnglish(_ text: String) -> String {
    let normalized = normalizeCurlyPunctuation(text)
    let collapsed = normalized.split(whereSeparator: { $0.isWhitespace }).joined(separator: " ")
    return collapsed.lowercased()
}

// MARK: - Model-input validation

private func isModelCandidate(_ key: String) -> Bool {
    if key.isEmpty || key.count > 250 { return false }
    if looksLikeURL(key) { return false }
    var hasLatinLetter = false
    for scalar in key.unicodeScalars where scalar.properties.isAlphabetic {
        if isLatinLetter(scalar) {
            hasLatinLetter = true
        } else {
            return false
        }
    }
    // Rejects blank, punctuation-only, numeric-only, and non-Latin inputs.
    return hasLatinLetter
}

private func isLatinLetter(_ scalar: Unicode.Scalar) -> Bool {
    let value = scalar.value
    return (value >= 0x41 && value <= 0x5A) ||
           (value >= 0x61 && value <= 0x7A) ||
           (value >= 0xC0 && value <= 0xFF && value != 0xD7 && value != 0xF7) ||
           (value >= 0x100 && value <= 0x24F) ||
           (value >= 0x1E00 && value <= 0x1EFF) ||
           (value >= 0x2C60 && value <= 0x2C7F) ||
           (value >= 0xA720 && value <= 0xA7FF) ||
           (value >= 0xAB30 && value <= 0xAB6F)
}

private func looksLikeURL(_ key: String) -> Bool {
    if key.contains("://") { return true }
    let edge = CharacterSet(charactersIn: "()[]{}<>\"'.,!?;:")
    for rawToken in key.split(whereSeparator: { $0.isWhitespace }) {
        var token = String(rawToken).trimmingCharacters(in: edge).lowercased()
        if token.isEmpty { continue }
        if token.hasPrefix("www.") || token.hasPrefix("mailto:") || token.hasPrefix("tel:") {
            return true
        }
        if token.contains("@") && token.contains(".") { return true }
        if let cut = token.firstIndex(where: { $0 == "/" || $0 == "?" || $0 == "#" }) {
            token = String(token[..<cut])
        }
        if let port = token.firstIndex(of: ":") {
            token = String(token[..<port])
        }
        let labels = token.split(separator: ".", omittingEmptySubsequences: false)
        guard labels.count >= 2 else { continue }
        var validLabels = true
        for label in labels {
            if label.isEmpty { validLabels = false; break }
            for character in label where !(character.isLetter || character.isNumber || character == "-") {
                validLabels = false
                break
            }
            if !validLabels { break }
        }
        if validLabels, let tld = labels.last, tld.count >= 2,
           tld.allSatisfy({ $0.isLetter }) {
            return true
        }
    }
    return false
}

// MARK: - Worker process

// Worker is the only owner of process state. Every mutation happens on its one
// serial queue. It starts node lazily, keeps one long-lived child at a time,
// permits one outstanding request batch, and closes only its own child/pipes
// on failure, timeout, malformed output, or shutdown.
private final class Worker {
    private struct Batch {
        let id: UInt64
        let keys: [String]
        let inputs: [String]
    }

    private enum WorkerError: Error {
        case unavailable
    }

    private let queue = DispatchQueue(label: "MacEngine.worker")
    private let onSuccess: (UInt64, [String], [String]) -> Void
    private let onFailure: (UInt64, [String]) -> Void

    private var process: Process?
    private var stdinPipe: Pipe?
    private var stdoutPipe: Pipe?
    private var readSource: DispatchSourceRead?
    private var readBuffer = Data()
    private var activeBatch: Batch?
    private var pendingBatch: Batch?
    private var timeoutTimer: DispatchSourceTimer?
    private var retryTimer: DispatchSourceTimer?
    private var backoffUntil: DispatchTime?
    private var failureCount = 0
    private var processGeneration: UInt64 = 0
    private var isStopped = false

    private let batchTimeout: TimeInterval = 25
    private let maxReplyBytes = 64 * 1024
    private let backoffSteps: [Double] = [0.5, 1, 2, 4, 8]

    init(onSuccess: @escaping (UInt64, [String], [String]) -> Void,
         onFailure: @escaping (UInt64, [String]) -> Void) {
        self.onSuccess = onSuccess
        self.onFailure = onFailure
    }

    func submit(batchID: UInt64, keys: [String], inputs: [String]) {
        queue.async { [weak self] in
            self?.handleSubmit(batchID: batchID, keys: keys, inputs: inputs)
        }
    }

    func shutdown() {
        // Strong capture guarantees the stop block runs even if MacEngine is
        // already deallocating; the child is never left orphaned.
        queue.async { self.stop() }
    }

    // MARK: Worker queue

    private func handleSubmit(batchID: UInt64, keys: [String], inputs: [String]) {
        guard !isStopped else { return }
        guard activeBatch == nil, pendingBatch == nil else {
            // The owner sends only one batch at a time; reject defensively.
            onFailure(batchID, keys)
            return
        }
        pendingBatch = Batch(id: batchID, keys: keys, inputs: inputs)
        tryStartPending()
    }

    private func tryStartPending() {
        guard !isStopped, activeBatch == nil, let batch = pendingBatch else { return }

        if let until = backoffUntil {
            if until.uptimeNanoseconds > DispatchTime.now().uptimeNanoseconds {
                scheduleRetryIfNeeded()
                return
            }
            backoffUntil = nil
        }

        do {
            try ensureProcess()
        } catch {
            failPendingBatch()
            return
        }
        guard let input = stdinPipe else {
            failPendingBatch()
            return
        }

        let payload: Data
        do {
            var data = try JSONEncoder().encode(batch.inputs)
            data.append(0x0A)
            payload = data
        } catch {
            failPendingBatch()
            return
        }

        pendingBatch = nil
        activeBatch = batch
        readBuffer.removeAll(keepingCapacity: true)
        startTimeout(for: batch.id)
        do {
            try input.fileHandleForWriting.write(contentsOf: payload)
        } catch {
            failActiveBatch()
        }
    }

    private func ensureProcess() throws {
        if let process = process, process.isRunning,
           stdinPipe != nil, stdoutPipe != nil, readSource != nil {
            return
        }
        closeProcess()

        let bundle = Bundle.main
        guard let resourceURL = bundle.resourceURL else { throw WorkerError.unavailable }
        let engineDirectory = resourceURL.appendingPathComponent("engine", isDirectory: true)
        let scriptURL = engineDirectory.appendingPathComponent("local.cjs", isDirectory: false)
        let nodeURL = bundle.bundleURL.appendingPathComponent("Contents/Helpers/node", isDirectory: false)

        let inputPipe = Pipe()
        let outputPipe = Pipe()
        // Do not change signal handling in the rest of the app. A closed
        // worker should fail only the current request, never kill the UI.
        let inputFD = inputPipe.fileHandleForWriting.fileDescriptor
        guard Darwin.fcntl(inputFD, F_SETNOSIGPIPE, 1) != -1 else { throw WorkerError.unavailable }
        let child = Process()
        child.executableURL = nodeURL
        child.arguments = [scriptURL.path, "--from", "en", "--to", "ru", "--dir", engineDirectory.path]
        child.currentDirectoryURL = engineDirectory
        child.environment = ["LANG": "en_US.UTF-8"]
        child.standardInput = inputPipe
        child.standardOutput = outputPipe
        child.standardError = FileHandle.nullDevice

        processGeneration &+= 1
        let generation = processGeneration
        let workerQueue = queue

        child.terminationHandler = { [weak self] _ in
            workerQueue.async { [weak self] in
                self?.handleProcessEnd(generation: generation)
            }
        }

        do {
            try child.run()
        } catch {
            child.terminationHandler = nil
            closePipe(inputPipe)
            closePipe(outputPipe)
            throw error
        }

        process = child
        stdinPipe = inputPipe
        stdoutPipe = outputPipe

        let descriptor = outputPipe.fileHandleForReading.fileDescriptor
        let source = DispatchSource.makeReadSource(fileDescriptor: descriptor, queue: queue)
        let handle = outputPipe.fileHandleForReading
        source.setCancelHandler { try? handle.close() }
        source.setEventHandler { [weak self] in
            self?.handleReadable(generation: generation)
        }
        readSource = source
        source.resume()
    }

    // Reads at most one chunk per readiness event; the source is level
    // triggered, so partial lines and remaining bytes arrive in later events.
    private func handleReadable(generation: UInt64) {
        guard !isStopped, generation == processGeneration, let pipe = stdoutPipe else { return }
        let descriptor = pipe.fileHandleForReading.fileDescriptor
        var bytes = [UInt8](repeating: 0, count: 8192)
        let count = bytes.withUnsafeMutableBytes { (raw: UnsafeMutableRawBufferPointer) -> Int in
            Darwin.read(descriptor, raw.baseAddress!, raw.count)
        }
        if count > 0 {
            handleIncoming(Data(bytes[0..<count]))
        } else if count == 0 {
            handleProcessEnd(generation: generation)
        } else {
            let code = errno
            if code == EINTR || code == EAGAIN || code == EWOULDBLOCK { return }
            handleProcessEnd(generation: generation)
        }
    }

    private func handleIncoming(_ data: Data) {
        guard !isStopped else { return }
        guard activeBatch != nil else {
            // A helper must never talk while no batch is outstanding. Closing
            // it prevents stale bytes from being mis-routed to a later batch.
            noteFailureAndClose()
            return
        }

        readBuffer.append(data)
        guard readBuffer.count <= maxReplyBytes else {
            failActiveBatch()
            return
        }
        guard let newline = readBuffer.firstIndex(of: 0x0A) else { return }

        let line = readBuffer.subdata(in: readBuffer.startIndex..<newline)
        let after = readBuffer.index(after: newline)
        let hasExtraBytes = after < readBuffer.endIndex
        readBuffer.removeAll(keepingCapacity: true)

        // Exactly one reply line is valid for one outstanding batch. Extra
        // bytes would desynchronize the protocol, so drop the worker.
        if hasExtraBytes {
            failActiveBatch()
            return
        }
        guard let batch = activeBatch else { return }

        let translations: [String]
        do {
            translations = try JSONDecoder().decode([String].self, from: line)
        } catch {
            failActiveBatch()
            return
        }
        guard translations.count == batch.keys.count else {
            failActiveBatch()
            return
        }

        cancelTimeout()
        activeBatch = nil
        failureCount = 0
        backoffUntil = nil
        onSuccess(batch.id, batch.keys, translations)
    }

    private func handleProcessEnd(generation: UInt64) {
        guard !isStopped, generation == processGeneration else { return }
        if activeBatch != nil {
            failActiveBatch()
        } else {
            // Unexpected exit while idle: close and apply bounded backoff
            // before any queued or later batch may relaunch the helper.
            noteFailureAndClose()
        }
    }

    // MARK: Failure handling and timers

    private func failActiveBatch() {
        guard let batch = activeBatch else { return }
        activeBatch = nil
        cancelTimeout()
        registerFailureAndClose()
        onFailure(batch.id, batch.keys)
        scheduleRetryIfNeeded()
    }

    private func failPendingBatch() {
        guard let batch = pendingBatch else { return }
        pendingBatch = nil
        registerFailureAndClose()
        onFailure(batch.id, batch.keys)
    }

    private func noteFailureAndClose() {
        registerFailureAndClose()
        scheduleRetryIfNeeded()
    }

    private func registerFailureAndClose() {
        let index = min(failureCount, backoffSteps.count - 1)
        failureCount = min(failureCount + 1, backoffSteps.count)
        backoffUntil = DispatchTime.now() + backoffSteps[index]
        closeProcess()
    }

    private func startTimeout(for batchID: UInt64) {
        cancelTimeout()
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + batchTimeout, leeway: .milliseconds(100))
        timer.setEventHandler { [weak self] in
            guard let self = self, let batch = self.activeBatch, batch.id == batchID else { return }
            self.failActiveBatch()
        }
        timeoutTimer = timer
        timer.resume()
    }

    private func cancelTimeout() {
        timeoutTimer?.setEventHandler {}
        timeoutTimer?.cancel()
        timeoutTimer = nil
    }

    private func scheduleRetryIfNeeded() {
        guard !isStopped, activeBatch == nil, pendingBatch != nil, retryTimer == nil else { return }
        guard let until = backoffUntil else {
            tryStartPending()
            return
        }
        let now = DispatchTime.now()
        guard until.uptimeNanoseconds > now.uptimeNanoseconds else {
            backoffUntil = nil
            tryStartPending()
            return
        }

        let delay = Double(until.uptimeNanoseconds - now.uptimeNanoseconds) / 1_000_000_000.0
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + delay, leeway: .milliseconds(50))
        timer.setEventHandler { [weak self] in
            guard let self = self else { return }
            self.retryTimer?.cancel()
            self.retryTimer = nil
            guard !self.isStopped, self.activeBatch == nil, self.pendingBatch != nil else { return }
            self.backoffUntil = nil
            self.tryStartPending()
        }
        retryTimer = timer
        timer.resume()
    }

    private func cancelRetry() {
        retryTimer?.setEventHandler {}
        retryTimer?.cancel()
        retryTimer = nil
    }

    // MARK: Process ownership

    private func closePipe(_ pipe: Pipe) {
        try? pipe.fileHandleForWriting.close()
        try? pipe.fileHandleForReading.close()
    }

    private func closeProcess() {
        // Invalidate every event/timer callback belonging to the old child.
        processGeneration &+= 1
        readSource?.setEventHandler {}
        readSource?.cancel()
        readSource = nil
        readBuffer.removeAll(keepingCapacity: true)

        let oldProcess = process
        let oldInput = stdinPipe
        process = nil
        stdinPipe = nil
        stdoutPipe = nil
        oldProcess?.terminationHandler = nil

        if let oldProcess = oldProcess, oldProcess.isRunning {
            oldProcess.terminate()
        }
        if let oldInput = oldInput { closePipe(oldInput) }
        // Dispatch owns the read descriptor until its cancellation handler.
    }

    private func stop() {
        guard !isStopped else { return }
        isStopped = true
        cancelTimeout()
        cancelRetry()
        activeBatch = nil
        pendingBatch = nil
        backoffUntil = nil
        readBuffer.removeAll(keepingCapacity: true)
        closeProcess()
    }
}
