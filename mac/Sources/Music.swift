import AppKit
import Network
import ScreenCaptureKit

/// Plays songs in the Spotify app on this Mac for A.T.L.A.S., and tells him how the music sounds so his circle can move to it.
///
/// It asks the Spotify app itself, the way any script on this Mac can: no Spotify account, key or web service is involved.
/// Only loudness readings leave this file. Nothing is recorded. Same behavior as `app/src/Music.cs`.
final class Music {
    typealias Fail = ComputerControl.Fail
    static let spotify = "com.spotify.client"
    static let words: Set<String> = ["play", "pause", "resume", "volume", "duck", "now", "hear"]

    /// Its own line: starting a song can take seconds, and the page's other requests shouldn't wait for it.
    let q = DispatchQueue(label: "utter.music")
    private var full: Int?   // the volume to go back to once he's done talking
    private var ear: Ear?

    /// The switch went off, or the page is gone. The song keeps playing.
    func quiet() {
        q.async {
            self.ear?.stop()
            self.ear = nil
            if let v = self.full { self.full = nil; try? self.set(v) }
        }
    }

    func run(_ what: String, _ a: [String: Any]) throws -> [String: Any] {
        switch what {
        case "play":
            guard let id = a["track"] as? String, id.range(of: "^[A-Za-z0-9]{22}$", options: .regularExpression) != nil else { throw Fail(text: "That isn’t a Spotify song.") }
            try open()
            // Right after it opens, Spotify can miss the first request.
            let state = try script("""
                repeat 4 times
                    play track (item 1 of a)
                    repeat 20 times
                        if player state is playing then return "playing"
                        delay 0.15
                    end repeat
                end repeat
                return "silent"
                """, ["spotify:track:" + id], wait: 90)
            guard state == "playing" else { throw Fail(text: "Spotify won’t start it. Check that it’s signed in.") }
            return try now()
        case "pause": if running { _ = try script("pause") }
        case "resume":
            try open()
            _ = try script("play")
        case "volume":
            guard running else { throw Fail(text: "Spotify isn’t open.") }
            let to = max(0, min(100, try a["to"] as? Int ?? (full ?? level()) + (a["by"] as? Int ?? 0)))
            if full != nil { full = to } else { try set(to) }
            return ["volume": to]
        case "duck":
            if a["on"] as? Bool == true {
                guard full == nil, running else { break }
                let was = try level()
                try set(max(min(was, 6), was / 4))
                full = was
            } else if let v = full {
                full = nil
                try set(v)
            }
        case "now": return try now()
        default: throw Fail(text: "Unknown action.")
        }
        return [:]
    }

    /// Sends readings down this connection, one line at a time, until the page hangs up.
    func hear(_ c: NWConnection, _ head: Data) throws {
        guard running else { throw Fail(text: "Spotify isn’t open.") }
        ear?.stop()
        let e = Ear(c)
        e.gone = { [weak self, weak e] in self?.q.async { if let s = self, s.ear === e { s.ear = nil; if let v = s.full { s.full = nil; try? s.set(v) } } } }
        try e.start(head)
        ear = e
    }

    // ====================================================================== asking Spotify

    /// The Spotify that Utter opened. The Mac's list of open apps can take a moment to include it.
    private var opened: pid_t = 0
    private var running: Bool {
        !NSRunningApplication.runningApplications(withBundleIdentifier: Music.spotify).isEmpty || (opened > 0 && kill(opened, 0) == 0)
    }

    private func open() throws {
        if running { return }
        guard let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: Music.spotify) else { throw Fail(text: "Spotify isn’t installed on this Mac.") }
        let how = NSWorkspace.OpenConfiguration()
        how.activates = false
        how.hides = true
        final class Box { var pid: pid_t = 0 }
        let up = DispatchSemaphore(value: 0), box = Box()
        NSWorkspace.shared.openApplication(at: url, configuration: how) { app, _ in box.pid = app?.processIdentifier ?? 0; up.signal() }
        if up.wait(timeout: .now() + 20) == .success { opened = box.pid }
        for _ in 0..<40 {
            if (try? script("return player state as text")) != nil { return }
            usleep(250_000)
        }
        throw Fail(text: "Spotify didn’t open.")
    }

    private func level() throws -> Int { Int(try script("return sound volume")) ?? 50 }
    private func set(_ v: Int) throws { _ = try script("set sound volume to (item 1 of a) as integer", ["\(v)"]) }

    private func now() throws -> [String: Any] {
        guard running else { return ["running": false, "playing": false] }
        let r = try script("""
            set r to (player state as text) & linefeed & sound volume & linefeed & player position
            try
                set t to current track
                set r to r & linefeed & (duration of t) & linefeed & (name of t) & linefeed & (artist of t)
            end try
            return r
            """).components(separatedBy: "\n")
        // Some languages write 12,5 for 12.5.
        let number = { (i: Int) -> Double in r.count > i ? Double(r[i].replacingOccurrences(of: ",", with: ".")) ?? 0 : 0 }
        var out: [String: Any] = ["running": true, "playing": r[0] == "playing", "volume": full ?? Int(number(1)), "at": number(2)]
        if r.count > 5 {
            out["length"] = number(3) > 5000 ? number(3) / 1000 : number(3)   // thousandths, whatever its dictionary says
            out["title"] = r[4]
            out["artist"] = r[5]
        }
        return out
    }

    private func script(_ body: String, _ args: [String] = [], wait: Double = 60) throws -> String {
        let p = Process(), out = Pipe(), err = Pipe()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
        p.arguments = ["-e", "on run a\nwith timeout of 12 seconds\ntell application id \"\(Music.spotify)\"\n\(body)\nend tell\nend timeout\nend run"] + args
        p.standardOutput = out
        p.standardError = err
        try p.run()
        // The first time, macOS asks whether Utter may control Spotify, and this waits for the answer.
        let late = DispatchWorkItem { p.terminate() }
        DispatchQueue.global().asyncAfter(deadline: .now() + wait, execute: late)
        p.waitUntilExit()
        late.cancel()
        let said = { (h: Pipe) in String(decoding: h.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines) }
        if p.terminationStatus == 0 { return said(out) }
        let why = said(err)
        Log.write("music: \(why.prefix(300))")
        if why.contains("-1743") || why.contains("-1744") { throw Fail(text: "Your Mac won’t let Utter use Spotify. Turn Spotify on under Utter in System Settings, Privacy & Security, Automation.") }
        throw Fail(text: "Spotify didn’t answer.")
    }
}

/// One page listening to the music.
private final class Ear {
    var gone: (() -> Void)?
    private let c: NWConnection
    private let sound = SystemAudio(only: Music.spotify)
    private var spectrum = Spectrum()

    init(_ c: NWConnection) { self.c = c }

    func start(_ head: Data) throws {
        final class Box { var error: Error? }
        let up = DispatchSemaphore(value: 0), box = Box()
        sound.samples = { [weak self] s in
            guard let me = self else { return }
            for r in me.spectrum.feed(s) { me.c.send(content: Data("[\(r.map(String.init).joined(separator: ","))]\n".utf8), completion: .contentProcessed { _ in }) }
        }
        sound.ended = { [weak self] in self?.stop() }
        // The header has to go out before the first reading.
        c.send(content: head, completion: .contentProcessed { _ in })
        Task { [sound] in
            do { try await sound.start() } catch { box.error = error }
            up.signal()
        }
        up.wait()
        if let e = box.error {
            Log.write("music: can't hear: \(e.localizedDescription)")
            c.send(content: Data("{\"error\":\"Turn on Utter in System Settings, Privacy & Security, Screen & System Audio Recording, and I’ll move to the music.\"}\n".utf8), isComplete: true, completion: .contentProcessed { [c] _ in c.cancel() })
            return
        }
        watch()
    }

    /// The page never says anything more on this connection, so anything here means it hung up.
    private func watch() {
        c.receive(minimumIncompleteLength: 1, maximumLength: 1024) { [weak self] _, _, ended, err in
            if ended || err != nil { self?.stop(); self?.gone?() } else { self?.watch() }
        }
    }

    func stop() {
        sound.samples = nil
        sound.stop()
        c.cancel()
    }
}

/// Turns 16 kHz sound into 24 loudness readings (0 to about 1000), lowest notes to highest, 31 times a second.
struct Spectrum {
    static let bands = 24
    private static let size = 1024, hop = 512
    /// Where each band starts, in steps of 15.6 Hz: 40 Hz up to 7.6 kHz.
    private static let edges: [Int] = {
        var e = [Int]()
        for i in 0...bands {
            let hz: Double = 40 * pow(190, Double(i) / Double(bands))
            e.append(max((e.last ?? 0) + 1, Int((hz / 15.625).rounded())))
        }
        return e
    }()
    private static let window: [Float] = {
        var w = [Float](repeating: 0, count: size)
        for i in 0..<size {
            let turn: Double = 2 * Double.pi * Double(i) / Double(size)
            w[i] = Float(0.5 - 0.5 * cos(turn))
        }
        return w
    }()
    private var buf: [Float] = []

    mutating func feed(_ s: [Float]) -> [[Int]] {
        buf += s
        var out: [[Int]] = []
        while buf.count >= Spectrum.size {
            var re = [Float](repeating: 0, count: Spectrum.size)
            var im = re
            for i in 0..<Spectrum.size { re[i] = buf[i] * Spectrum.window[i] }
            Spectrum.fft(&re, &im)
            var reading = [Int](repeating: 0, count: Spectrum.bands)
            for b in 0..<Spectrum.bands {
                var p: Float = 0
                for k in Spectrum.edges[b]..<Spectrum.edges[b + 1] {
                    let r = re[k], i = im[k]
                    p += r * r + i * i
                }
                let loud: Float = p.squareRoot() * 4000 / Float(Spectrum.size)
                reading[b] = Int(loud.rounded())
            }
            out.append(reading)
            buf.removeFirst(Spectrum.hop)
        }
        return out
    }

    private static func fft(_ re: inout [Float], _ im: inout [Float]) {
        let n = re.count
        var j = 0
        for i in 1..<n {
            var bit = n >> 1
            while j & bit != 0 { j ^= bit; bit >>= 1 }
            j ^= bit
            if i < j { re.swapAt(i, j); im.swapAt(i, j) }
        }
        var len = 2
        while len <= n {
            let turn = -2 * Float.pi / Float(len), half = len / 2
            for k in 0..<half {
                let wr = cos(turn * Float(k)), wi = sin(turn * Float(k))
                for u in stride(from: k, to: n, by: len) {
                    let v = u + half
                    let tr = re[v] * wr - im[v] * wi, ti = re[v] * wi + im[v] * wr
                    re[v] = re[u] - tr; im[v] = im[u] - ti
                    re[u] += tr; im[u] += ti
                }
            }
            len <<= 1
        }
    }
}
