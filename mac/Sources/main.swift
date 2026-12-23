import AppKit
import SwiftUI
import AVFoundation
import ServiceManagement

final class AppController: NSObject, NSApplicationDelegate, NSWindowDelegate {
    static let version = "3.1.1"
    enum State { case idle, holding, locked, working }

    let s = Settings.shared
    let ui = UIModel()
    let hook = KeyHook()
    let rec = Recorder()
    let overlay = Overlay()
    var window: NSWindow!
    var status: NSStatusItem!
    var pauseItem: NSMenuItem!
    var engine: WhisperEngine?
    var engineModel: ModelInfo?
    var download: ModelDownload?
    var pending: ModelInfo?
    var modelError: String?
    var loading = false
    var state = State.idle
    var pressAt = Date()
    var epoch = 0
    var paused = false
    var coachPanel: CoachPanel?
    var coach: CoachSession?
    var permissionTimer: Timer?
    /// macOS services that can be slow to answer. Never ask them on the main thread: the window freezes until they do.
    private let audioQ = DispatchQueue(label: "utter.mics", qos: .userInitiated), loginQ = DispatchQueue(label: "utter.login")
    let computer = ComputerControl(coachKey: { Settings.shared.coachKey }, coachUrl: { Settings.shared.coachUrl })

    func applicationDidFinishLaunching(_ n: Notification) {
        let atLogin = AppController.openedAtLogin
        Log.write("start \(AppController.version)\(atLogin ? " at login" : "")")
        watchMain()
        buildMenu()
        buildEditMenu()
        buildWindow()
        wireUI()
        // The window comes first. There's no Dock icon, so without it opening Utter looks like nothing happened.
        ui.page = s.setupDone ? .home : .setup
        ui.permissionsOK = KeyHook.trusted
        if !atLogin || !s.setupDone { showWindow() }
        Log.write("window up")

        hook.hotkey = s.hotkey
        hook.pressed = { [weak self] in self?.onPressed() }
        hook.released = { [weak self] in self?.onReleased() }
        hook.chord = { [weak self] in if self?.state == .holding { self?.cancel() } }
        hook.escape = { [weak self] in if let st = self?.state, st == .holding || st == .locked { self?.cancel() } }
        hook.captured = { [weak self] k in self?.setHotkey(k) }
        hook.coachTapped = { [weak self] in self?.toggleCoach() }
        rec.level = { [weak self] l in DispatchQueue.main.async { self?.overlay.setLevel(l) } }
        overlay.cancelClicked = { [weak self] in self?.cancel() }
        overlay.stopClicked = { [weak self] in self?.finish() }

        hook.stopComputer = { [weak self] in self?.computer.escape() ?? false }
        computer.note = { [weak self] t in if self?.state == .idle { self?.overlay.showMessage(t, ms: 2600) } }
        computer.start()

        askForPermissions()
        applyLogin(s.openAtLogin)
        prepareModel()
        refreshSettings()
        Log.write("launched")
        if CommandLine.arguments.contains("--coach") { toggleCoach() }   // used by the build's own test
    }

    /// Opened by macOS when he signed in, not by him.
    static var openedAtLogin: Bool {
        guard let e = NSAppleEventManager.shared().currentAppleEvent, e.eventID == AEEventID(kAEOpenApplication) else { return false }
        return e.paramDescriptor(forKeyword: AEKeyword(keyAEPropData))?.enumCodeValue == OSType(keyAELaunchedAsLogInItem)
    }

    /// For the first two minutes, notes in the log whenever the window stops answering, and for how long.
    func watchMain() {
        let t = Thread {
            let end = Date().addingTimeInterval(120)
            while Date() < end {
                let sent = Date(), back = DispatchSemaphore(value: 0)
                DispatchQueue.main.async { back.signal() }
                if back.wait(timeout: .now() + 1.5) == .timedOut {
                    Log.write("frozen")
                    back.wait()
                    Log.write(String(format: "answering again after %.1f s", Date().timeIntervalSince(sent)))
                }
                Thread.sleep(forTimeInterval: 1)
            }
        }
        t.name = "Utter watch"
        t.start()
    }

    /// To macOS an update is a different app. The old permission still looks switched on, but it no longer works and
    /// the dictation key goes dead. Clearing Utter's own entry lets macOS ask again.
    func askForPermissions() {
        let updated = s.lastVersion != AppController.version, renew = updated && s.setupDone && !KeyHook.trusted
        let first = !s.setupDone
        s.lastVersion = AppController.version
        startHookWhenAllowed()
        audioQ.async {
            if renew {
                for service in CGPreflightScreenCaptureAccess() ? ["Accessibility"] : ["Accessibility", "ScreenCapture"] {
                    let p = Process()
                    p.executableURL = URL(fileURLWithPath: "/usr/bin/tccutil")
                    p.arguments = ["reset", service, Bundle.main.bundleIdentifier ?? "app.utter.mac"]
                    p.standardOutput = FileHandle.nullDevice; p.standardError = FileHandle.nullDevice
                    do { try p.run(); p.waitUntilExit(); Log.write("asked again for \(service): \(p.terminationStatus)") }
                    catch { Log.write("tccutil: \(error.localizedDescription)") }
                }
            }
            // One question at a time: the microphone, then the keyboard.
            AVCaptureDevice.requestAccess(for: .audio) { _ in
                DispatchQueue.main.async { if (renew || first) && !KeyHook.trusted { KeyHook.askForAccess() } }
            }
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool { showWindow(); return false }

    // ====================================================================== window and menu

    func buildWindow() {
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 440, height: 640), styleMask: [.titled, .closable, .fullSizeContentView], backing: .buffered, defer: false)
        window.titlebarAppearsTransparent = true
        window.titleVisibility = .hidden
        for b in [NSWindow.ButtonType.closeButton, .miniaturizeButton, .zoomButton] { window.standardWindowButton(b)?.isHidden = true }
        window.isMovableByWindowBackground = true
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.contentView = NSHostingView(rootView: MainView(m: ui))
        window.center()
    }

    func showWindow() {
        refreshSettings()
        if let screen = NSScreen.main { window.setContentSize(NSSize(width: 440, height: min(720, screen.visibleFrame.height - 48))) }
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    func buildMenu() {
        status = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        setTrayIcon(recording: false)
        let menu = NSMenu()
        menu.addItem(withTitle: "Open Utter", action: #selector(openFromMenu), keyEquivalent: "").target = self
        pauseItem = menu.addItem(withTitle: "Pause dictation", action: #selector(togglePause), keyEquivalent: "")
        pauseItem.target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: "Quit Utter", action: #selector(quit), keyEquivalent: "q").target = self
        status.menu = menu
    }

    /// Never shown (menu bar app), but without it macOS ignores Cmd+V, Cmd+C and Cmd+A in text boxes.
    func buildEditMenu() {
        let main = NSMenu(), item = NSMenuItem(), edit = NSMenu(title: "Edit")
        edit.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        edit.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        item.submenu = edit
        main.addItem(NSMenuItem()); main.addItem(item)
        NSApp.mainMenu = main
    }

    func setTrayIcon(recording: Bool) {
        let name = recording ? "waveform.circle.fill" : paused ? "pause.circle" : "waveform"
        let img = NSImage(systemSymbolName: name, accessibilityDescription: "Utter")
        img?.isTemplate = true
        status.button?.image = img
        status.button?.toolTip = paused ? "Utter · paused" : engine == nil ? "Utter · getting ready" : "Utter · hold \(Keys.name(s.hotkey)) to dictate"
    }

    @objc func openFromMenu() { ui.page = s.setupDone ? .home : .setup; showWindow() }
    @objc func togglePause() { paused.toggle(); pauseItem.title = paused ? "Resume dictation" : "Pause dictation"; if paused { cancel() }; setTrayIcon(recording: false); updateStatus() }
    @objc func quit() { coach?.stop(); NSApp.terminate(nil) }

    func wireUI() {
        ui.chooseKey = { [weak self] k in self?.setHotkey(k) }
        ui.captureKey = { [weak self] in self?.ui.waitingForKey = true; self?.hook.capturing = true }
        ui.chooseModel = { [weak self] id in self?.s.model = id; self?.ui.model = id; self?.prepareModel() }
        ui.chooseMic = { [weak self] uid in self?.s.microphone = uid; self?.ui.mic = uid }
        ui.setLogin = { [weak self] on in self?.s.openAtLogin = on; self?.ui.openAtLogin = on; self?.applyLogin(on) }
        ui.setSpace = { [weak self] on in self?.s.trailingSpace = on; self?.ui.trailingSpace = on }
        ui.start = { [weak self] in self?.ui.page = .tryIt }
        ui.done = { [weak self] in
            guard let self = self else { return }
            self.s.setupDone = true; self.ui.page = .home; self.window.orderOut(nil)
        }
        ui.quit = { [weak self] in self?.quit() }
        ui.close = { [weak self] in self?.window.orderOut(nil) }
        ui.askAccess = {
            KeyHook.askForAccess()
            NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!)
        }
    }

    func refreshSettings() {
        ui.hotkey = s.hotkey; ui.model = s.model; ui.mic = s.microphone;
        audioQ.async { [weak self] in
            let mics = Recorder.devices()
            DispatchQueue.main.async { self?.ui.mics = mics }
        }
        ui.openAtLogin = s.openAtLogin; ui.trailingSpace = s.trailingSpace; ui.permissionsOK = KeyHook.trusted
        updateStatus()
    }

    func setHotkey(_ k: Int) {
        if k == Keys.escape { ui.waitingForKey = false; return }
        s.hotkey = k; hook.hotkey = k; ui.hotkey = k; ui.waitingForKey = false
        setTrayIcon(recording: false); updateStatus()
    }

    func applyLogin(_ on: Bool) {
        loginQ.async {
            do { if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() } }
            catch { Log.write("login item: \(error.localizedDescription)") }
        }
    }

    /// The key tap needs Accessibility; keep checking until it's allowed.
    func startHookWhenAllowed() {
        if KeyHook.trusted && hook.start() { ui.permissionsOK = true; return }
        ui.permissionsOK = false
        permissionTimer?.invalidate()
        permissionTimer = Timer.scheduledTimer(withTimeInterval: 1.5, repeats: true) { [weak self] t in
            guard let self = self, KeyHook.trusted, self.hook.start() else { return }
            t.invalidate(); self.ui.permissionsOK = true; self.updateStatus()
        }
    }

    // ====================================================================== dictation

    func onPressed() {
        if window.isVisible && ui.page == .setup { ui.keyPressed = true; return }
        if paused { return }
        if state == .idle { startRecording() } else if state == .locked { finish() }
    }

    func onReleased() {
        if window.isVisible && ui.page == .setup { ui.keyPressed = false; return }
        guard state == .holding else { return }
        if Date().timeIntervalSince(pressAt) < 0.25 || s.hotkey == Keys.capsLock { state = .locked; overlay.showLocked() }
        else { finish() }
    }

    func startRecording() {
        guard engine != nil else {
            if pending != nil && download != nil { overlay.showMessage("Getting ready · \(Int(ui.progress * 100))%", ms: 1600) }
            else if modelError != nil { overlay.showMessage("Speech model unavailable", ms: 1800); prepareModel() }
            else { overlay.showMessage("Getting ready…", ms: 1400) }
            return
        }
        do { try rec.start(deviceUID: s.microphone) }
        catch { overlay.showMessage((error as? UtterError)?.message ?? "Microphone unavailable", ms: 1800); return }
        state = .holding; pressAt = Date(); epoch += 1
        hook.swallowEscape = true
        overlay.showListening()
        setTrayIcon(recording: true)
    }

    func finish() {
        guard state == .holding || state == .locked else { return }
        hook.swallowEscape = false
        let pcm = rec.stop(), peak = rec.peak
        setTrayIcon(recording: false)
        let secs = Double(pcm.count) / Recorder.rate
        if secs < 0.35 { state = .idle; overlay.hide(); return }
        if peak < 0.0035 { state = .idle; overlay.showMessage("Didn’t hear anything · check your mic", ms: 1800); return }
        state = .working
        overlay.showWorking()
        let ep = epoch, e = engine!, samples = Recorder.padded(pcm), started = Date()
        DispatchQueue.global(qos: .userInitiated).async {
            let text = e.transcribe(samples)
            DispatchQueue.main.async {
                guard ep == self.epoch, self.state == .working else { return }
                self.state = .idle
                Log.write(String(format: "dictation %.1fs -> %d chars in %d ms", secs, text.count, Int(Date().timeIntervalSince(started) * 1000)))
                if AppController.isPhantom(text, peak) { self.overlay.showMessage("Didn’t catch that", ms: 1300); return }
                self.overlay.hide()
                Paster.paste(self.s.trailingSpace ? text + " " : text)
                self.ui.recent.insert(text, at: 0)
                if self.ui.recent.count > 10 { self.ui.recent.removeLast() }
            }
        }
    }

    func cancel() {
        guard state == .holding || state == .locked else { return }
        hook.swallowEscape = false
        rec.stop()
        state = .idle; epoch += 1
        setTrayIcon(recording: false)
        overlay.hide()
    }

    static func isPhantom(_ text: String, _ peak: Float) -> Bool {
        let t = text.trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: ".!?,")).trimmingCharacters(in: .whitespaces)
        if t.trimmingCharacters(in: CharacterSet(charactersIn: ". -")).isEmpty { return true }
        return peak < 0.02 && ["you", "thank you", "thanks", "thanks for watching", "thank you for watching", "bye", "okay", "so", "uh", "um"].contains(t.lowercased())
    }

    // ====================================================================== model

    func prepareModel() {
        let m = ModelInfo.find(s.model) ?? ModelInfo.find("base.en")!
        if engine != nil && engineModel == m { download?.cancel(); download = nil; updateStatus(); return }
        if pending == m && (download != nil || loading) { return }
        download?.cancel(); download = nil
        pending = m; modelError = nil
        if m.installed { loadEngine(m) } else { fetch(m) }
        updateStatus()
    }

    func fetch(_ m: ModelInfo) {
        ui.progress = 0
        download = ModelDownload(m, progress: { [weak self] p in
            guard let self = self, self.pending == m else { return }
            self.ui.progress = p; self.updateStatus()
        }, done: { [weak self] err in
            guard let self = self, self.pending == m, self.download != nil else { return }
            self.download = nil
            if let err = err {
                self.modelError = err.localizedDescription; Log.write("download: \(err.localizedDescription)")
                self.updateStatus()
                DispatchQueue.main.asyncAfter(deadline: .now() + 30) { if self.engine == nil || self.engineModel != m { self.prepareModel() } }
                return
            }
            self.loadEngine(m)
        })
    }

    func loadEngine(_ m: ModelInfo) {
        loading = true; updateStatus()
        DispatchQueue.global(qos: .userInitiated).async {
            let result = Result { try WhisperEngine(path: m.url.path, multilingual: m.multilingual) }
            DispatchQueue.main.async {
                self.loading = false
                guard self.pending == m else { return }
                switch result {
                case .success(let e): self.engine = e; self.engineModel = m; self.pending = nil; Log.write("model \(m.id) loaded")
                case .failure(let err): self.modelError = err.localizedDescription; try? FileManager.default.removeItem(at: m.url)
                }
                self.setTrayIcon(recording: false); self.updateStatus()
            }
        }
    }

    func updateStatus() {
        let key = Keys.name(s.hotkey)
        ui.showProgress = false
        if !ui.permissionsOK {
            set("Needs permission", "Allow Utter in Accessibility so \(key) works in every app.", "error")
        } else if paused {
            set("Paused", "Dictation is paused. Resume it from the menu bar icon.", "paused")
        } else if let err = modelError, engine == nil {
            set("Speech model unavailable", err + " Retrying soon.", "error")
        } else if let p = pending, download != nil {
            let mb = p.sizeLabel
            ui.showProgress = true
            if let cur = engineModel { set("Ready", "Downloading \(p.name) (\(mb)). Using \(cur.name) until it’s done.", "ready") }
            else { set("Getting ready", "Downloading the \(p.name) speech model (\(mb)). This happens once.", "busy") }
        } else if loading || engine == nil {
            set("Getting ready", "Loading the speech model…", "busy")
        } else {
            set("Ready", "Hold \(key) in any app to dictate. Tap Right Shift on a call for the live coach.", "ready")
        }
        ui.modelLine = engine != nil && pending == nil ? "Speech model ready" : download != nil ? "Downloading speech model (\(pending?.sizeLabel ?? ""))…" : "Preparing speech model…"
        ui.modelPct = download != nil ? "\(Int(ui.progress * 100))%" : ""
        if engine != nil && pending == nil { ui.progress = 1 }
    }

    private func set(_ title: String, _ line: String, _ kind: String) { ui.statusTitle = title; ui.statusLine = line; ui.statusKind = kind }

    // ====================================================================== live coach

    /// Right Shift: open the live coach, or close it and forget the call.
    func toggleCoach() {
        if hook.capturing { return }
        if coachPanel == nil {
            let p = CoachPanel()
            p.closed = { [weak self] in self?.stopCoach() }
            p.keySaved = { [weak self] k in self?.s.coachKey = k; self?.startCoach() }
            coachPanel = p
        }
        guard let p = coachPanel else { return }
        if p.isOpen { stopCoach(); return }
        let needsKey = s.coachKey.trimmingCharacters(in: .whitespaces).isEmpty
        p.show(needsKey: needsKey)
        if !needsKey { startCoach() }
    }

    func startCoach() {
        if coach == nil {
            let c = CoachSession(engine: { [weak self] in self?.engine })
            c.heard = { [weak self] t in self?.coachPanel?.model.heard = t }
            c.suggestion = { [weak self] say, tip in self?.coachPanel?.model.say = say; self?.coachPanel?.model.tip = tip }
            c.status = { [weak self] st in self?.coachPanel?.model.status = st }
            coach = c
        }
        coach?.start()
        if engine == nil { coachPanel?.model.status = "Speech model is still getting ready" }
        Log.write("coach on")
    }

    func stopCoach() { coach?.stop(); coachPanel?.hide(); Log.write("coach off") }

    func windowShouldClose(_ sender: NSWindow) -> Bool { sender.orderOut(nil); return false }
}

let app = NSApplication.shared
let controller = AppController()
app.delegate = controller
app.setActivationPolicy(.accessory)
app.run()
