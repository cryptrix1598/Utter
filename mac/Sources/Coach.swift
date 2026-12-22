import AppKit
import SwiftUI

/// Splits a live stream into sentences: speech starts above the room's noise, ends after a pause (or at 20 s).
final class Segmenter {
    private let rate = 16000, frame = 480, preRoll = 4800, maxSamples = 320_000, minSpeech = 7200
    private let pauseFrames: Int
    private var seg: [Float] = [], pre: [Float] = [], cur: [Float] = []
    private var silent = 0, voiced = 0, floor = 0.004, peak: Float = 0
    private(set) var speaking = false
    private(set) var level: Float = 0
    var sentence: (([Float], Float) -> Void)?

    init(pauseMs: Int) { pauseFrames = max(5, pauseMs / 30) }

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
            speaking = true; seg = pre; pre.removeAll(); silent = 0; voiced = 0; peak = 0
        }
        seg.append(contentsOf: cur)
        peak = max(peak, rms)
        if voicedNow { voiced += frame; silent = 0 } else { silent += 1 }
        if silent >= pauseFrames || seg.count >= maxSamples { close() }
    }

    private func close() {
        speaking = false
        let s = seg; seg.removeAll()
        if voiced >= minSpeech { sentence?(s, peak) }
    }

    func reset() { seg.removeAll(); pre.removeAll(); cur.removeAll(); speaking = false }
}

/// A live-coached call: hears both sides, keeps the whole call in memory (never on disk)
/// and asks AIOS2 what to say after every sentence from the prospect.
final class CoachSession {
    var heard: ((String) -> Void)?, suggestion: ((String, String) -> Void)?, status: ((String) -> Void)?
    private let engine: () -> WhisperEngine?
    private let them = SystemAudio(), me = Recorder()
    private let themSeg = Segmenter(pauseMs: 750), meSeg = Segmenter(pauseMs: 900)
    private let work = DispatchQueue(label: "utter.coach")
    private var lines: [[String: String]] = []
    private var themLoudUntil = Date.distantPast
    private(set) var running = false
    private var asking = false, askAgain = false, epoch = 0

    init(engine: @escaping () -> WhisperEngine?) {
        self.engine = engine
        them.samples = { [weak self] s in
            guard let self = self else { return }
            self.work.async {
                self.themSeg.feed(s)
                if self.themSeg.level > 0.012 { self.themLoudUntil = Date().addingTimeInterval(0.4) }
            }
        }
        me.samples = { [weak self] s in self?.work.async { self?.meSeg.feed(s) } }
        themSeg.sentence = { [weak self] pcm, peak in self?.handle("them", pcm, peak) }
        meSeg.sentence = { [weak self] pcm, peak in
            guard let self = self else { return }
            // With speakers instead of headphones the mic also hears the prospect: skip what overlaps them.
            if Date() < self.themLoudUntil || self.themSeg.speaking { return }
            self.handle("me", pcm, peak)
        }
    }

    func start() {
        guard !running else { return }
        running = true; epoch += 1
        work.async { self.lines.removeAll(); self.themSeg.reset(); self.meSeg.reset() }
        try? me.start(deviceUID: Settings.shared.microphone)
        status?("Listening")
        Task {
            do { try await them.start() }
            catch { await MainActor.run { self.status?((error as? UtterError)?.message ?? "Can’t hear the call") } }
        }
    }

    /// Stops listening and forgets the call.
    func stop() {
        guard running else { return }
        running = false; epoch += 1
        them.stop(); me.stop()
        work.async { self.lines.removeAll() }
    }

    /// Runs on the work queue: sentences are transcribed one at a time, in order.
    private func handle(_ who: String, _ pcm: [Float], _ peak: Float) {
        guard running else { return }
        guard let e = engine() else { DispatchQueue.main.async { self.status?("Speech model is still getting ready") }; return }
        let text = e.transcribe(Recorder.padded(pcm)).trimmingCharacters(in: .whitespaces)
        let t = text.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ".!?, -"))
        if t.isEmpty || (peak < 0.03 && ["you", "thank you", "thanks for watching", "bye", "so", "um", "uh"].contains(t)) { return }
        lines.append(["who": who, "text": String(text.prefix(2000))])
        Log.write("coach line \(who) \(text.count) chars")
        if who == "them" {
            let snapshot = Array(lines.suffix(600))
            DispatchQueue.main.async { self.heard?(text); self.ask(snapshot) }
        }
    }

    /// One request at a time; if more was said meanwhile, asks again with the newest call.
    private func ask(_ snapshot: [[String: String]]) {
        if asking { askAgain = true; return }
        asking = true
        let ep = epoch
        status?("Thinking")
        Task {
            let result = await CoachClient.ask(snapshot)
            await MainActor.run {
                self.asking = false
                guard self.running, ep == self.epoch else { return }
                switch result {
                case .success(let r): self.suggestion?(r.0, r.1); self.status?("Listening")
                case .failure(let e): self.status?((e as? UtterError)?.message ?? "Couldn’t reach AIOS2")
                }
                if self.askAgain { self.askAgain = false; self.work.async { let s = Array(self.lines.suffix(600)); DispatchQueue.main.async { self.ask(s) } } }
            }
        }
    }
}

enum CoachClient {
    static func ask(_ lines: [[String: String]]) async -> Result<(String, String), Error> {
        let s = Settings.shared
        guard !s.coachKey.trimmingCharacters(in: .whitespaces).isEmpty else { return .failure(UtterError(message: "Add your AIOS2 coach key")) }
        var req = URLRequest(url: URL(string: s.coachUrl.trimmingCharacters(in: CharacterSet(charactersIn: "/ ")) + "/api/coach/live")!)
        req.httpMethod = "POST"
        req.timeoutInterval = 25
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue(s.coachKey.trimmingCharacters(in: .whitespaces), forHTTPHeaderField: "x-coach-key")
        req.httpBody = try? JSONSerialization.data(withJSONObject: ["transcript": lines])
        do {
            let (data, res) = try await URLSession.shared.data(for: req)
            let code = (res as? HTTPURLResponse)?.statusCode ?? 0
            let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] ?? [:]
            guard obj["ok"] as? Bool == true, let d = obj["data"] as? [String: Any], let say = d["say"] as? String, !say.isEmpty else {
                return .failure(UtterError(message: code == 401 ? "Wrong coach key · copy it again from AIOS2" : (obj["error"] as? String) ?? "AIOS2 error \(code)"))
            }
            return .success((say, d["tip"] as? String ?? ""))
        } catch { return .failure(UtterError(message: "Couldn’t reach AIOS2")) }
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
