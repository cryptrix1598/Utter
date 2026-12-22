import Foundation
// Plays spoken questions into the live coach in real time and times the answer. Args: model.bin a.wav b.wav …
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
var spokeUntil = Date(), waiting = false, heard = "", last = ""
coach.heard = { heard = $0 }
coach.status = { if $0 != "Listening" && $0 != "Thinking" { print("STATUS", $0) } }
coach.suggestion = { say, tip in
    if waiting && Date() > spokeUntil { waiting = false; print("FIRST WORDS \(Int(Date().timeIntervalSince(spokeUntil) * 1000)) ms after they stopped") }
    last = say + (tip.isEmpty ? "" : " [tip: \(tip)]")
}
DispatchQueue.global().async {
    DispatchQueue.main.sync { coach.start(listen: false) }
    sleep(1)
    for f in args.dropFirst(2) {
        let s = pcm(f) , end = s.lastIndex { abs($0) > 0.02 }!
        let began = Date()
        DispatchQueue.main.sync { spokeUntil = began.addingTimeInterval(Double(end) / 16000); waiting = true }
        let all = s[0...end] + [Float](repeating: 0, count: 16000 * 3)
        for i in stride(from: 0, to: all.count, by: 320) {
            let due = began.addingTimeInterval(Double(i) / 16000)
            if due > Date() { Thread.sleep(until: due) }
            coach.hear(them: Array(all[i..<min(all.count, i + 320)]))
        }
        DispatchQueue.main.sync { print("HEARD  \(heard)\nSAY    \(last)\n") }
    }
    sleep(1); exit(0)
}
RunLoop.main.run()
