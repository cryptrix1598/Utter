import Foundation

/// Plain settings in UserDefaults. Transcripts are never written to disk.
final class Settings {
    static let shared = Settings()
    private let d = UserDefaults.standard
    private init() {}

    var hotkey: Int { get { d.object(forKey: "hotkey") as? Int ?? Keys.rightOption } set { d.set(newValue, forKey: "hotkey") } }
    var model: String { get { d.string(forKey: "model") ?? "base.en" } set { d.set(newValue, forKey: "model") } }
    var microphone: String { get { d.string(forKey: "microphone") ?? "" } set { d.set(newValue, forKey: "microphone") } }   // "" = system default
    var openAtLogin: Bool { get { d.object(forKey: "openAtLogin") as? Bool ?? true } set { d.set(newValue, forKey: "openAtLogin") } }
    var trailingSpace: Bool { get { d.object(forKey: "trailingSpace") as? Bool ?? true } set { d.set(newValue, forKey: "trailingSpace") } }
    var setupDone: Bool { get { d.bool(forKey: "setupDone") } set { d.set(newValue, forKey: "setupDone") } }
    /// The version that ran last, so an update can be told apart from an ordinary start.
    var lastVersion: String { get { d.string(forKey: "lastVersion") ?? "" } set { d.set(newValue, forKey: "lastVersion") } }
    var coachKey: String { get { d.string(forKey: "coachKey") ?? "" } set { d.set(newValue, forKey: "coachKey") } }
    var coachUrl: String { get { d.string(forKey: "coachUrl") ?? "https://aios2-cloud.vercel.app" } set { d.set(newValue, forKey: "coachUrl") } }
}

enum Paths {
    static let support: URL = {
        let u = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Utter")
        try? FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
        return u
    }()
    static let models = support.appendingPathComponent("models")
    static let log = support.appendingPathComponent("log.txt")
}

enum Log {
    private static let q = DispatchQueue(label: "utter.log")
    static func write(_ s: String) {
        let line = ISO8601DateFormatter().string(from: Date()) + " " + s + "\n"
        q.async {
            if let a = try? FileManager.default.attributesOfItem(atPath: Paths.log.path), (a[.size] as? Int ?? 0) > 512 * 1024 { try? FileManager.default.removeItem(at: Paths.log) }
            if let h = try? FileHandle(forWritingTo: Paths.log) { h.seekToEndOfFile(); h.write(line.data(using: .utf8)!); try? h.close() }
            else { try? line.data(using: .utf8)!.write(to: Paths.log) }
        }
    }
}
