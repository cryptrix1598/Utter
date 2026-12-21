import Foundation
import CryptoKit

/// whisper.cpp (Metal on Apple silicon). One context; calls are serialized.
final class WhisperEngine {
    static let defaultPrompt = "Hi, thanks for getting back to me. I'll take a look today. Does that work for you?"
    private var ctx: OpaquePointer?
    private let lock = NSLock()
    let multilingual: Bool

    init(path: String, multilingual: Bool) throws {
        self.multilingual = multilingual
        var cp = whisper_context_default_params()
        cp.use_gpu = true
        ctx = whisper_init_from_file_with_params(path, cp)
        if ctx == nil { throw UtterError(message: "Couldn’t load the speech model") }
    }

    deinit { if let c = ctx { whisper_free(c) } }

    /// 16 kHz mono samples to text. Blocking; call off the main thread.
    func transcribe(_ pcm: [Float]) -> String {
        lock.lock(); defer { lock.unlock() }
        guard let c = ctx else { return "" }
        var p = whisper_full_default_params(WHISPER_SAMPLING_GREEDY)
        p.n_threads = Int32(max(1, min(8, ProcessInfo.processInfo.activeProcessorCount - 2)))
        p.print_progress = false; p.print_realtime = false; p.print_timestamps = false; p.print_special = false
        p.no_timestamps = true; p.no_context = true
        let lang = multilingual ? "auto" : "en"
        let rc: Int32 = lang.withCString { l in
            WhisperEngine.defaultPrompt.withCString { pr in
                p.language = l
                p.initial_prompt = pr
                return pcm.withUnsafeBufferPointer { whisper_full(c, p, $0.baseAddress, Int32(pcm.count)) }
            }
        }
        guard rc == 0 else { return "" }
        var s = ""
        for i in 0..<whisper_full_n_segments(c) { if let t = whisper_full_get_segment_text(c, i) { s += String(cString: t) } }
        return WhisperEngine.clean(s)
    }

    private static let bracketed = try! NSRegularExpression(pattern: #"\[[^\]]*\]|\*[^*]*\*"#)
    private static let nonSpeech = try! NSRegularExpression(pattern: #"\((?:[^)]*\b(?:music|silence|applause|laugh\w*|noise|inaudible|blank|static|sigh\w*|cough\w*|breath\w*|clears throat)\b[^)]*)\)"#, options: .caseInsensitive)
    private static let spaces = try! NSRegularExpression(pattern: #"\s+"#)

    /// Removes whisper's non-speech annotations and tidies whitespace. No rewriting.
    static func clean(_ raw: String) -> String {
        var s = raw
        for r in [bracketed, nonSpeech] { s = r.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "") }
        s = spaces.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: " ")
        return s.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

/// The speech models, same as the Windows app.
struct ModelInfo: Identifiable, Equatable {
    let id: String, name: String, blurb: String, file: String, size: Int64, sha256: String
    var multilingual = false
    var url: URL { Paths.models.appendingPathComponent(file) }
    var installed: Bool { ((try? FileManager.default.attributesOfItem(atPath: url.path))?[.size] as? Int64) == size }
    var sizeLabel: String { size >= 1_000_000_000 ? String(format: "%.1f GB", Double(size) / 1e9) : "\(Int((Double(size) / 1e6).rounded())) MB" }

    static let all: [ModelInfo] = [
        ModelInfo(id: "tiny.en", name: "Fast", blurb: "Quickest. Good for short notes.", file: "ggml-tiny.en-q5_1.bin", size: 32166155, sha256: "c77c5766f1cef09b6b7d47f21b546cbddd4157886b3b5d6d4f709e91e66c7c2b"),
        ModelInfo(id: "base.en", name: "Balanced", blurb: "Fast and accurate. Recommended.", file: "ggml-base.en-q5_1.bin", size: 59721011, sha256: "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f"),
        ModelInfo(id: "small.en", name: "Accurate", blurb: "Better with names and long sentences.", file: "ggml-small.en-q5_1.bin", size: 190098681, sha256: "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30"),
        ModelInfo(id: "large-v3-turbo", name: "Best", blurb: "Highest quality, any language. Quick on Apple silicon.", file: "ggml-large-v3-turbo-q5_0.bin", size: 574041195, sha256: "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2", multilingual: true),
    ]
    static func find(_ id: String) -> ModelInfo? { all.first { $0.id == id } }
}

/// Downloads a model with progress and checks its SHA-256 before using it.
final class ModelDownload: NSObject, URLSessionDownloadDelegate {
    private let model: ModelInfo
    private let progress: (Double) -> Void
    private let done: (Error?) -> Void
    private var session: URLSession?

    init(_ m: ModelInfo, progress: @escaping (Double) -> Void, done: @escaping (Error?) -> Void) {
        model = m; self.progress = progress; self.done = done
        super.init()
        let s = URLSession(configuration: .default, delegate: self, delegateQueue: nil)
        session = s
        s.downloadTask(with: URL(string: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + m.file)!).resume()
    }

    func cancel() { session?.invalidateAndCancel() }

    func urlSession(_ s: URLSession, downloadTask: URLSessionDownloadTask, didWriteData _: Int64, totalBytesWritten w: Int64, totalBytesExpectedToWrite t: Int64) {
        let total = t > 0 ? t : model.size
        DispatchQueue.main.async { self.progress(Double(w) / Double(total)) }
    }

    func urlSession(_ s: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        var err: Error?
        do {
            guard try sha256(location) == model.sha256 else { throw UtterError(message: "The download was damaged. Try again.") }
            try FileManager.default.createDirectory(at: Paths.models, withIntermediateDirectories: true)
            try? FileManager.default.removeItem(at: model.url)
            try FileManager.default.moveItem(at: location, to: model.url)
        } catch { err = error }
        s.finishTasksAndInvalidate()
        DispatchQueue.main.async { self.done(err) }
    }

    func urlSession(_ s: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        guard let e = error else { return }
        DispatchQueue.main.async { self.done(e) }
    }

    private func sha256(_ url: URL) throws -> String {
        let h = try FileHandle(forReadingFrom: url)
        defer { try? h.close() }
        var hasher = SHA256()
        while true {
            let d = h.readData(ofLength: 4 << 20)
            if d.isEmpty { break }
            hasher.update(data: d)
        }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }
}
