import Foundation
// Plays spoken questions into the live coach in real time and times the answer. The Windows one is app/test/CoachTest.cs.
// Args: model.bin, then file.wav=lastword for each question.
func pcm(_ path: String) -> [Float] {
    let d = try! Data(contentsOf: URL(fileURLWithPath: path))
    let at = d.range(of: Data("data".utf8))!.upperBound + 4
    return d[at...].withUnsafeBytes { raw in stride(from: 0, to: raw.count - 1, by: 2).map { Float(raw.loadUnaligned(fromByteOffset: $0, as: Int16.self)) / 32768 } }
}
let args = CommandLine.arguments
Settings.shared.coachKey = "coach_test1234567890"
Settings.shared.coachUrl = "http://127.0.0.1:8899"
let engine = try! WhisperEngine(path: args[1], multilingual: false)
_ = engine.transcribe([Float](repeating: 0, count: 32000))
let coach = CoachSession(engine: { engine })
var spokeUntil = Date(), heard = "", said = "", want = "", first = -1, done = false, failed: Int32 = 0
coach.heard = { heard = $0 }
coach.status = { if $0 == "Listening" { if first >= 0 { done = true } } else if $0 != "Thinking" { print("STATUS", $0) } }
coach.suggestion = { say, tip in
    said = say + (tip.isEmpty ? "" : " [tip: \(tip)]")
    // An answer to half the question doesn't count.
    if first < 0, heard.localizedCaseInsensitiveContains(want) { first = max(0, Int(Date().timeIntervalSince(spokeUntil) * 1000)) }
}
DispatchQueue.global().async {
    DispatchQueue.main.sync { coach.start(listen: false) }
    sleep(1)
    for a in args.dropFirst(2) {
        let parts = a.components(separatedBy: "=")
        let s = pcm(parts[0]), end = s.lastIndex { abs($0) > 0.02 }! + 1
        let began = Date()
        DispatchQueue.main.sync { want = parts[1]; heard = ""; said = ""; first = -1; done = false; spokeUntil = began.addingTimeInterval(Double(end) / 16000) }
        // The question, then silence until it's answered.
        for i in stride(from: 0, to: end + 16000 * 20, by: 320) {
            let due = began.addingTimeInterval(Double(i) / 16000)
            if due > Date() { Thread.sleep(until: due) }
            let n = max(0, min(320, end - i))
            coach.hear(them: (n > 0 ? Array(s[i..<i + n]) : []) + [Float](repeating: 0, count: 320 - n))
            if i > end + 16000, DispatchQueue.main.sync(execute: { done }) { break }
        }
        DispatchQueue.main.sync {
            if !done { failed += 1 }
            print((done ? "FIRST WORDS \(first) ms after they stopped" : "NO ANSWER") + "\nHEARD  \(heard)\nSAY    \(said)\n")
        }
    }
    sleep(1); exit(failed)
}
RunLoop.main.run()
