import AppKit
import SwiftUI

/// Splits a live stream into sentences: speech starts above the room's noise, ends after a pause (or at 20 s).
final class Segmenter {
    private let rate = 16000, frame = 480, preRoll = 4800, maxSamples = 320_000, minSpeech = 7200
    private let pauseFrames: Int, draftFrames: Int
    private var drafted = false
    private var seg: [Float] = [], pre: [Float] = [], cur: [Float] = []
    private var silent = 0, voiced = 0, floor = 0.004, peak: Float = 0
    private(set) var speaking = false
    private(set) var level: Float = 0
    var sentence: (([Float], Float) -> Void)?
    /// A short pause: they may be done. Fires before `sentence`, with the same speech.
    var draft: (([Float], Float) -> Void)?
    /// They weren't done: the last draft is out of date.
    var resumed: (() -> Void)?

    init(pauseMs: Int, draftMs: Int = 0) { pauseFrames = max(5, pauseMs / 30); draftFrames = draftMs / 30 }

    func feed(_ s: [Float]) {
        for v in s { cur.append(v); if cur.count == frame { onFrame(); cur.removeAll(keepingCapacity: true) } }
    }

    private func onFrame() {
        var sum: Float = 0
        for v in cur { sum += v * v }
        let rms = (sum / Float(frame)).squareRoot()
        level = rms
        let voicedNow = Double(rms) > max(0.008, floor * 3)
        if !speaking {
            floor = floor * 0.97 + min(Double(rms), 0.05) * 0.03
            pre.append(contentsOf: cur); if pre.count > preRoll { pre.removeFirst(pre.count - preRoll) }
            guard voicedNow else { return }
            speaking = true; seg = pre; pre.removeAll(); silent = 0; voiced = 0; peak = 0; drafted = false
        }
        seg.append(contentsOf: cur)
        peak = max(peak, rms)
        if voicedNow {
            voiced += frame; silent = 0
            if drafted { drafted = false; resumed?() }
        } else { silent += 1 }
        if draftFrames > 0, silent == draftFrames, voiced >= minSpeech { drafted = true; draft?(seg, peak) }
        if silent >= pauseFrames || seg.count >= maxSamples { close() }
    }

    private func close() {
        speaking = false
        let s = seg; seg.removeAll()
        if voiced >= minSpeech { sentence?(s, peak) }
    }

    func reset() { seg.removeAll(); pre.removeAll(); cur.removeAll(); speaking = false; drafted = false }
}

/// A live-coached call: hears both sides, keeps the whole call in memory (never on disk)
/// and asks AIOS2 what to say every time the prospect pauses.
///
/// Speed matters more than anything here, so nothing waits its turn: the first short pause
/// already transcribes and asks, and the answer shows as it's written. If the prospect was
/// only taking a breath, the next pause asks again with everything they said.
final class CoachSession {
    var heard: ((String) -> Void)?, suggestion: ((String, String) -> Void)?, status: ((String) -> Void)?
    private let engine: () -> WhisperEngine?
    private let them = SystemAudio(), me = Recorder()
    private let themSeg = Segmenter(pauseMs: 750, draftMs: 270), meSeg = Segmenter(pauseMs: 900)
    private let work = DispatchQueue(label: "utter.coach", qos: .userInteractive)
    private let stt = DispatchQueue(label: "utter.coach.stt", qos: .userInteractive)
    private var lines: [[String: String]] = []
    private var themLoudUntil = Date.distantPast
    private(set) var running = false
    private var epoch = 0
    private var asking: Task<Void, Never>?, warming: Task<Void, Never>?

    /// What the prospect is saying right now. Only touched on `work`.
    private final class Turn { var text: String?; var current = true; var closed = false; let paused = Date() }
    private var turn: Turn?

    init(engine: @escaping () -> WhisperEngine?) {
        self.engine = engine
        them.samples = { [weak self] s in self?.hear(them: s) }
        me.samples = { [weak self] s in self?.work.async { self?.meSeg.feed(s) } }
        themSeg.draft = { [weak self] pcm, peak in self?.paused(pcm, peak) }
        themSeg.resumed = { [weak self] in self?.turn?.current = false; self?.turn = nil }
        themSeg.sentence = { [weak self] pcm, peak in self?.finished(pcm, peak) }
        meSeg.sentence = { [weak self] pcm, peak in
            guard let self = self else { return }
            // With speakers instead of headphones the mic also hears the prospect: skip what overlaps them.
            if Date() < self.themLoudUntil || self.themSeg.speaking { return }
            self.transcribe(pcm, peak) { if let t = $0 { self.add("me", t) } }
        }
    }

    func hear(them s: [Float]) {
        work.async {
            self.themSeg.feed(s)
            if self.themSeg.level > 0.012 { self.themLoudUntil = Date().addingTimeInterval(0.4) }
        }
    }

    func start(listen: Bool = true) {
        guard !running else { return }
        running = true; epoch += 1
        work.async { self.lines.removeAll(); self.turn = nil; self.themSeg.reset(); self.meSeg.reset() }
        status?("Listening")
        // Keeps the connection open and AIOS2 awake, so the first question isn't the slow one.
        warming = Task { while !Task.isCancelled { await CoachClient.warm(); try? await Task.sleep(nanoseconds: 25_000_000_000) } }
        guard listen else { return }
        try? me.start(deviceUID: Settings.shared.microphone)
        Task {
            do { try await them.start() }
            catch { await MainActor.run { self.status?((error as? UtterError)?.message ?? "Can’t hear the call") } }
        }
    }

    /// Stops listening and forgets the call.
    func stop() {
        guard running else { return }
        running = false; epoch += 1
        asking?.cancel(); warming?.cancel()
        them.stop(); me.stop()
        work.async { self.lines.removeAll(); self.turn = nil }
    }

    // MARK: on the work queue

    private func paused(_ pcm: [Float], _ peak: Float) {
        let t = Turn()
        turn = t
        transcribe(pcm, peak) { text in
            // Moved on, unless the turn ended meanwhile: then it still belongs in the call.
            guard t.current, let text = text else { t.current = false; return }
            t.text = text
            let call = self.lines + [["who": "them", "text": text]]
            if t.closed { self.add("them", text) }
            self.ask(call, text, since: t.paused)
        }
    }

    private func finished(_ pcm: [Float], _ peak: Float) {
        if let t = turn {   // the pause already did the work
            t.closed = true; turn = nil
            if let text = t.text { add("them", text) }
            return
        }
        let end = Date()    // 20 s without a pause
        transcribe(pcm, peak) { text in
            guard let text = text else { return }
            self.add("them", text)
            self.ask(self.lines, text, since: end)
        }
    }

    private func add(_ who: String, _ text: String) {
        guard running else { return }
        lines.append(["who": who, "text": text])
        Log.write("coach line \(who) \(text.count) chars")
    }

    /// One at a time, in order, off the work queue so listening never stalls. Answers on `work`; nil when it wasn't speech.
    private func transcribe(_ pcm: [Float], _ peak: Float, _ done: @escaping (String?) -> Void) {
        let ep = epoch
        stt.async {
            guard self.running else { return }
            guard let e = self.engine() else { DispatchQueue.main.async { self.status?("Speech model is still getting ready") }; return }
            let text = e.transcribe(Recorder.padded(pcm)).trimmingCharacters(in: .whitespaces)
            let t = text.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ".!?, -"))
            let noise = t.isEmpty || (peak < 0.03 && ["you", "thank you", "thanks for watching", "bye", "so", "um", "uh"].contains(t))
            self.work.async { if ep == self.epoch { done(noise ? nil : String(text.prefix(2000))) } }
        }
    }

    /// The newest question wins: an older answer still on its way is dropped.
    private func ask(_ call: [[String: String]], _ text: String, since: Date) {
        let snapshot = Array(call.suffix(600)), ep = epoch, transcribed = Date()
        DispatchQueue.main.async {
            guard self.running, ep == self.epoch else { return }
            self.heard?(text)
            self.status?("Thinking")
            self.asking?.cancel()
            self.asking = Task { @MainActor in
                var first: Date?
                do {
                    for try await (say, tip) in CoachClient.ask(snapshot) {
                        guard !Task.isCancelled, self.running, ep == self.epoch else { return }
                        if first == nil { first = Date() }
                        self.suggestion?(say, tip)
                    }
                    guard !Task.isCancelled else { return }
                    self.status?("Listening")
                    let ms = { (a: Date, b: Date) in Int(b.timeIntervalSince(a) * 1000) }
                    Log.write("coach timing: text \(ms(since, transcribed)) ms, first words \(ms(transcribed, first ?? Date())) ms, whole answer \(ms(transcribed, Date())) ms")
                } catch {
                    guard !Task.isCancelled, self.running, ep == self.epoch else { return }
                    self.status?((error as? UtterError)?.message ?? "Couldn’t reach AIOS2")
                }
            }
        }
    }
}

enum CoachClient {
    private static func request(_ body: [String: Any]) throws -> URLRequest {
        let s = Settings.shared, key = s.coachKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !key.isEmpty else { throw UtterError(message: "Add your AIOS2 coach key") }
        guard let url = URL(string: s.coachUrl.trimmingCharacters(in: CharacterSet(charactersIn: "/ ")) + "/api/coach/live") else { throw UtterError(message: "The AIOS2 address isn’t right") }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 25
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue("identity", forHTTPHeaderField: "Accept-Encoding")   // compression would hold words back
        req.setValue(key, forHTTPHeaderField: "x-coach-key")
        req.httpBody = try JSONSerialization.data(withJSONObject: body)
        return req
    }

    static func warm() async {
        guard let req = try? request(["warm": true]) else { return }
        _ = try? await URLSession.shared.data(for: req)
    }

    /// What to say, growing as AIOS2 writes it: one JSON object per line.
    static func ask(_ lines: [[String: String]]) -> AsyncThrowingStream<(String, String), Error> {
        AsyncThrowingStream { out in
            let task = Task {
                do {
                    let (bytes, res) = try await URLSession.shared.bytes(for: request(["transcript": lines, "stream": true]))
                    let code = (res as? HTTPURLResponse)?.statusCode ?? 0
                    var said = false
                    for try await line in bytes.lines {
                        guard let o = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any] else { continue }
                        if let e = o["error"] as? String { throw UtterError(message: code == 401 ? "Wrong coach key · copy it again from AIOS2" : e) }
                        let d = o["data"] as? [String: Any] ?? o
                        if let say = d["say"] as? String, !say.isEmpty { said = true; out.yield((say, d["tip"] as? String ?? "")) }
                    }
                    guard said else { throw UtterError(message: "AIOS2 error \(code)") }
                    out.finish()
                } catch let e as UtterError { out.finish(throwing: e) }
                catch { out.finish(throwing: UtterError(message: "Couldn’t reach AIOS2")) }
            }
            out.onTermination = { _ in task.cancel() }
        }
    }
}

final class CoachModel: ObservableObject {
    @Published var status = "Listening"
    @Published var say = "Waiting for them to talk…"
    @Published var tip = ""
    @Published var heard = ""
    @Published var needsKey = false
    @Published var keyText = ""
}

/// Borderless panels refuse the keyboard by default. This one takes it only while the key is being entered.
private final class KeyablePanel: NSPanel {
    var takesKeyboard = false
    override var canBecomeKey: Bool { takesKeyboard }
}

/// The clear blue glass panel at the top of the screen. Never takes focus; hidden from screen shares.
final class CoachPanel {
    let model = CoachModel()
    var closed: (() -> Void)?, keySaved: ((String) -> Void)?
    private var panel: KeyablePanel!

    init() {
        let p = KeyablePanel(contentRect: NSRect(x: 0, y: 0, width: 480, height: 200), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        p.isOpaque = false; p.backgroundColor = .clear; p.hasShadow = false
        p.level = .statusBar; p.isMovableByWindowBackground = true; p.hidesOnDeactivate = false
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.sharingType = .none   // left out of screen shares and recordings
        let host = NSHostingView(rootView: CoachView(model: model, close: { [weak self] in self?.closed?() }, save: { [weak self] k in self?.panel.takesKeyboard = false; self?.panel.resignKey(); self?.keySaved?(k) }))
        host.autoresizingMask = [.width, .height]
        p.contentView = host
        panel = p
    }

    var isOpen: Bool { panel.isVisible }

    func show(needsKey: Bool) {
        model.say = "Waiting for them to talk…"; model.tip = ""; model.heard = ""
        model.needsKey = needsKey; model.status = needsKey ? "Setup" : "Listening"
        let fit = (panel.contentView as? NSHostingView<CoachView>)?.fittingSize ?? NSSize(width: 480, height: 200)
        if let screen = NSScreen.main {
            let f = screen.visibleFrame
            panel.setFrame(NSRect(x: f.midX - 240, y: f.maxY - fit.height - 16, width: 480, height: max(160, fit.height)), display: true)
        }
        panel.takesKeyboard = needsKey
        panel.isMovableByWindowBackground = !needsKey   // so a click lands in the box instead of dragging
        if needsKey { NSApp.activate(ignoringOtherApps: true); panel.makeKeyAndOrderFront(nil) } else { panel.orderFrontRegardless() }
    }

    func hide() { panel.orderOut(nil) }
}

private struct CoachView: View {
    @ObservedObject var model: CoachModel
    @FocusState private var typing: Bool
    let close: () -> Void
    let save: (String) -> Void
    private let soft = Color(red: 0.84, green: 0.89, blue: 1)

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Circle().fill(dotColor).frame(width: 7, height: 7)
                Text(model.status).font(.system(size: 12, weight: .medium)).foregroundColor(soft)
                Spacer()
                Text("Right Shift to close").font(.system(size: 11)).foregroundColor(soft.opacity(0.7))
                Button(action: close) {
                    Image(systemName: "xmark").font(.system(size: 9, weight: .bold)).foregroundColor(.white)
                        .frame(width: 24, height: 24).background(Circle().fill(Color.white.opacity(0.2)))
                }.buttonStyle(.plain)
            }.padding(.bottom, 12)
            if model.needsKey {
                Text("Paste your coach key").font(.system(size: 17, weight: .semibold)).foregroundColor(.white)
                Text("In AIOS2, open Assumptions and copy the key under “Live coach (Utter)”. You only do this once.")
                    .font(.system(size: 13)).foregroundColor(soft).padding(.top, 6).fixedSize(horizontal: false, vertical: true)
                TextField("coach_…", text: $model.keyText, onCommit: submit)
                    .focused($typing).onAppear { DispatchQueue.main.async { typing = true } }
                    .textFieldStyle(.plain).font(.system(size: 13)).foregroundColor(.white).padding(8)
                    .background(RoundedRectangle(cornerRadius: 6).fill(Color.black.opacity(0.2)))
                    .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.white.opacity(0.4)))
                    .padding(.vertical, 10)
                HStack(spacing: 8) {
                    Button("Paste key") { model.keyText = NSPasteboard.general.string(forType: .string) ?? ""; submit() }
                    Button("Save key", action: submit)
                }
            } else {
                Text(model.say).font(.system(size: 20, weight: .semibold)).foregroundColor(.white).lineSpacing(5).fixedSize(horizontal: false, vertical: true)
                if !model.tip.isEmpty { Text(model.tip).font(.system(size: 13)).foregroundColor(soft).padding(.top, 8) }
                if !model.heard.isEmpty {
                    Text("THEY SAID").font(.system(size: 10.5, weight: .semibold)).foregroundColor(soft.opacity(0.7)).padding(.top, 14).padding(.bottom, 3)
                    Text(model.heard).font(.system(size: 13)).foregroundColor(soft.opacity(0.7)).fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .padding(EdgeInsets(top: 16, leading: 20, bottom: 20, trailing: 20))
        .frame(width: 456, alignment: .leading)
        .background(
            RoundedRectangle(cornerRadius: 18)
                .fill(LinearGradient(colors: [Color(red: 0.12, green: 0.23, blue: 0.54).opacity(0.72), Color(red: 0.15, green: 0.39, blue: 0.92).opacity(0.6)], startPoint: .top, endPoint: .bottom))
                .background(VisualBlur().clipShape(RoundedRectangle(cornerRadius: 18)))
                .overlay(RoundedRectangle(cornerRadius: 18).stroke(Color(red: 0.58, green: 0.77, blue: 0.99).opacity(0.5), lineWidth: 1))
                .shadow(color: .black.opacity(0.28), radius: 12, y: 6)
        )
        .padding(12)
    }

    private var dotColor: Color {
        switch model.status {
        case "Listening", "Setup": return Color(red: 0.49, green: 0.83, blue: 0.99)
        case "Thinking": return Color(red: 0.99, green: 0.9, blue: 0.54)
        default: return Color(red: 0.99, green: 0.65, blue: 0.65)
        }
    }

    private func submit() {
        let k = model.keyText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard k.hasPrefix("coach_"), k.count >= 10 else { model.status = "That doesn’t look like a key"; return }
        model.needsKey = false; model.status = "Listening"
        save(k)
    }
}

/// macOS frosted glass behind the blue tint.
struct VisualBlur: NSViewRepresentable {
    func makeNSView(context: Context) -> NSVisualEffectView {
        let v = NSVisualEffectView(); v.material = .hudWindow; v.blendingMode = .behindWindow; v.state = .active; return v
    }
    func updateNSView(_ v: NSVisualEffectView, context: Context) {}
}
