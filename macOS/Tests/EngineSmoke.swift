// Build with MacEngine.swift as a separate test-only app executable.
// Run a second copy with Resources but no Helpers/node and --missing-worker.
import Foundation
import Darwin

@main
struct EngineSmoke {
    static func main() {
        let engine = MacEngine()
        var failures = 0
        func check(_ pass: Bool, _ label: String) {
            print((pass ? "OK " : "FAIL ") + label)
            if !pass { failures += 1 }
        }
        check(engine.lookup("Settings") == "Настройки", "exact menu")
        check(engine.lookup("   resume ") == "Продолжить", "case and whitespace")
        check(engine.lookup("New   Game") == "Новая игра", "multiple spaces")
        check(engine.lookup("Map") == "Карта", "short label")
        check(engine.lookup("Settings…") == "Настройки…", "ellipsis")
        check(engine.lookup("[ Settings… ]:") == "[ Настройки… ]:", "nested decorations")
        check(engine.lookup("   ") == nil, "ignore blank line")
        check(engine.lookup("Уже переведено") == nil, "target language")
        let a = "We repair the wooden pier before the strongest autumn storm."
        let b = "There is a wooden door beyond the small garden."
        let start = Date()
        var answers: [String:String] = [:]
        var refused = false
        var mainThread = true
        var duplicate = false
        var duplicateKey = false
        var batchOrder = [String]()
        let invalid = ["", "12345", "Уже переведено", "https://example.com", String(repeating: "A", count: 1025)]
        if CommandLine.arguments.contains("--missing-worker") {
            let crowded = (0..<190).map { "We repair a quiet fishing boat number \($0)" }
            var concurrent = 0
            engine.request([a]) { reply in
                answers.merge(reply) { _, rhs in duplicateKey = true; return rhs }
            }
            engine.request(crowded) { reply in
                answers.merge(reply) { _, rhs in duplicateKey = true; return rhs }
            }
            for _ in 0..<45 {
                engine.request([a]) { reply in
                    if reply[a] == "" { concurrent += 1 }
                }
            }
            while Date().timeIntervalSince(start) < 6 && (answers.count < crowded.count + 1 || concurrent < 45) {
                RunLoop.main.run(until: Date().addingTimeInterval(0.02))
            }
            check(answers.count == crowded.count + 1 && answers.values.allSatisfy({ $0.isEmpty }), "missing helper drains queue")
            check(concurrent == 45 && !duplicateKey, "every listener and evicted request completed exactly once")
            check(engine.lookup("Settings") == "Настройки", "dictionary survives worker failure")
            engine.shutdown()
            print("MacEngine failures \(failures)")
            exit(failures == 0 ? 0 : 1)
        }
        let deadline = start.addingTimeInterval(35)
        engine.request(["Settings",a,b,a]) { result in
            mainThread = mainThread && Thread.isMainThread
            batchOrder.append(contentsOf: result.keys)
            answers.merge(result) { _, rhs in duplicateKey = true; return rhs }
        }
        engine.request([a]) { second in
            mainThread = mainThread && Thread.isMainThread
            duplicate = duplicate || second[a] != nil
        }
        engine.request(invalid) { result in
            mainThread = mainThread && Thread.isMainThread
            refused = invalid.allSatisfy({ result[$0] == "" }) && result.count == invalid.count
        }
        check(Date().timeIntervalSince(start) < 0.5, "model work is asynchronous")
        while Date() < deadline && (answers.count < 3 || !duplicate || !refused) {
            RunLoop.main.run(until: Date().addingTimeInterval(0.02))
        }
        check(answers["Settings"] == "Настройки" && batchOrder.first == "Settings", "immediate hit in mixed batch")
        check(!duplicateKey && answers.count == 3, "one completion per unique key")
        check(duplicate, "coalesced duplicate reaches both callers")
        check(refused, "invalid and already translated inputs")
        check(mainThread, "main thread callback")
        for (index, phrase) in [a,b].enumerated() {
            let translated = answers[phrase]
            check(translated?.range(of: "[А-Яа-яЁё]", options: .regularExpression) != nil, "offline phrase \(index+1)")
            check(translated != nil && engine.lookup(phrase) == translated, "in-memory model cache \(index+1)")
        }
        var stale = false
        engine.request(["The summer festival starts tomorrow morning."]) { _ in stale = true }
        engine.shutdown()
        engine.shutdown()
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))
        check(!stale, "pending results discarded on shutdown")
        print("MacEngine failures \(failures)")
        exit(failures == 0 ? 0 : 1)
    }
}
