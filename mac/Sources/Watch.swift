import AppKit
import ApplicationServices
import Carbon
import Network

/// Watches him do a job once, so A.T.L.A.S. can do it again: which button in which window, what he typed into which field.
///
/// Only while the page asked for it and is still listening, with a note on screen the whole time, and Esc ends it.
/// It never keeps a password or anything typed into a field that holds secrets, and it looks away in terminals
/// and password managers. Nothing is written down here: it goes to the page and is forgotten. Same behavior as `app/src/Watch.cs`.
final class Watcher {
    weak var control: ComputerControl?

    /// Fields nobody should write down, whatever the app says they are.
    private static let secret = "\\b(pass(word|code|phrase|key)s?|pin|cvv|cvc|csc|security code|card number|credit card|account number|routing number|ssn|social security|one[- ]time|verification code|(2fa|otp|mfa)( code)?|secret|api key|token)\\b"
    /// The Dock, Spotlight and the like: what he opens with those says itself.
    private static let shell = ["com.apple.dock", "com.apple.spotlight", "com.apple.controlcenter", "com.apple.systemuiserver", "com.apple.notificationcenterui", "com.apple.windowmanager"]
    private static let named: [Int: String] = ComputerControl.codes.filter { $0.key != "return" && $0.key != "esc" }.reduce(into: [:]) { $0[$1.value] = $1.key }

    private struct Typing { var e: AXUIElement; var spot: [String: Any]; var text = ""; var whole: Bool; var pasted = false; var changed = false; var at = Date() }

    // Read from any thread.
    private let lock = NSLock()
    private var _on = false, _round = 0
    private var round: Int { lock.lock(); defer { lock.unlock() }; return _round }
    private(set) var on: Bool { get { lock.lock(); defer { lock.unlock() }; return _on } set { lock.lock(); _on = newValue; lock.unlock() } }

    // Everything below belongs to this queue.
    private let q = DispatchQueue(label: "utter.watch")
    private var timer: DispatchSourceTimer?
    private var page: NWConnection?, heard = Date(), beat = Date.distantPast
    private var out: [[String: Any]] = []
    private var shown = Date.distantPast
    private var pid: pid_t = 0, app = "", title = ""
    private var away = false, saidSecret = false, menuOpen = false
    private var typing: Typing?
    private var tap: CFMachPort?   // the listening thread's

    // ====================================================================== on and off

    func start() {
        q.sync {
            guard !on else { return }
            out = []; heard = Date(); beat = .distantPast; shown = .distantPast
            pid = 0; app = ""; title = ""; away = false; saidSecret = false; menuOpen = false; typing = nil
            // An app that hangs must not hold up his mouse. No job runs meanwhile, so this can count for everything.
            AXUIElementSetMessagingTimeout(AXUIElementCreateSystemWide(), 0.4)
            lock.lock(); _on = true; _round += 1; let mine = _round; lock.unlock()
            let t = DispatchSource.makeTimerSource(queue: q)
            t.schedule(deadline: .now(), repeating: 0.3)
            t.setEventHandler { [weak self] in self?.tick() }
            t.resume()
            timer = t
            let ears = Thread { [weak self] in self?.listen(mine) }
            ears.name = "utter.watch.input"
            ears.qualityOfService = .userInteractive
            ears.start()
        }
    }

    /// From any thread, and it never waits. What he was still typing goes out first.
    func stop(_ why: String) {
        guard on else { return }
        q.async { [self] in
            guard on else { return }
            flush()
            emit(["end": why])
            on = false
            timer?.cancel(); timer = nil
            typing = nil
            AXUIElementSetMessagingTimeout(AXUIElementCreateSystemWide(), 0)
        }
    }

    // ====================================================================== the line to the page

    /// Sends what he does down this connection, one line each, until it's over or the page hangs up.
    func tell(_ c: NWConnection, _ head: Data) {
        q.async { [self] in
            page?.cancel()
            c.send(content: head, completion: .contentProcessed { _ in })
            guard on || !out.isEmpty else {
                c.send(content: Data("{\"error\":\"Nobody is being watched.\"}\n".utf8), isComplete: true, completion: .contentProcessed { _ in c.cancel() })
                return
            }
            page = c
            heard = Date()
            drain()
        }
    }

    private func drain() {
        guard let c = page else { return }
        for d in out {
            guard let line = try? JSONSerialization.data(withJSONObject: d) else { continue }
            let last = d["end"] != nil
            c.send(content: line + Data("\n".utf8), isComplete: last, completion: .contentProcessed { [weak self] err in
                if last { c.cancel() } else { self?.heardBy(c, err == nil) }
            })
            if last { page = nil }
        }
        out = []
    }

    private func heardBy(_ c: NWConnection, _ ok: Bool) {
        q.async { [self] in
            guard page === c else { return }
            if ok { heard = Date() } else { page = nil }
        }
    }

    private func emit(_ what: [String: Any]) {
        var d = what
        if d["end"] == nil {
            if d["app"] == nil { d["app"] = app; d["title"] = title }
            d["at"] = Int(Date().timeIntervalSince1970 * 1000)
            // What he does on A.T.L.A.S.'s own page isn't part of the job.
            if let site = control?.origin, !site.isEmpty, let url = d["url"] as? String, url.lowercased().hasPrefix(site.lowercased() + "/atlas") { return }
            if out.count >= 500 { return }
        }
        out.append(d)
        drain()
    }

    // ====================================================================== the clock

    private func tick() {
        guard on else { return }
        if Date().timeIntervalSince(heard) > 10 { return stop("gone") }
        if Date().timeIntervalSince(beat) > 2, let c = page {
            beat = Date()
            c.send(content: Data("{\"on\":true}\n".utf8), completion: .contentProcessed { [weak self] err in self?.heardBy(c, err == nil) })
        }
        look()
        // macOS hides every key press while a password box has the keyboard, Esc too, so this is how it knows.
        if IsSecureEventInputEnabled() { saySecret() }
        else if !away, let e = focus() {
            if isSecret(e) { saySecret() } else { saidSecret = false }
            if let t = typing, Date().timeIntervalSince(t.at) > 1.2 || !CFEqual(t.e, e) { flush() }
        }
        if Date().timeIntervalSince(shown) > 2 {
            shown = Date()
            let words = away || saidSecret ? "A.T.L.A.S. is looking away" : "A.T.L.A.S. is watching · Esc stops"
            DispatchQueue.main.async { [weak self] in self?.control?.note?(words) }
        }
    }

    /// Notices another app or window in front.
    private func look() {
        guard let c = control, let front = DispatchQueue.main.sync(execute: { NSWorkspace.shared.frontmostApplication }) else { return }
        let root = AXUIElementCreateApplication(front.processIdentifier)
        if front.processIdentifier == pid {
            if !away { title = heading(root) }
            return
        }
        flush()
        pid = front.processIdentifier
        let id = (front.bundleIdentifier ?? "").lowercased()
        // Utter's own window, or Spotlight.
        if pid == getpid() || Watcher.shell.contains(where: { id.hasPrefix($0) }) { away = true; return }
        do { try c.allowed(front.bundleIdentifier) } catch {
            // A password manager, a terminal, or the Mac asking for a password.
            if !away { emit(["did": "private", "app": "", "title": ""]) }
            away = true
            return
        }
        away = false
        c.wake(root, front.bundleIdentifier)
        app = front.localizedName ?? ""
        title = heading(root)
        var d: [String: Any] = ["did": "switch"]
        if let e = focus(), let url = address(e) { d["url"] = url }
        emit(d)
    }

    private func heading(_ root: AXUIElement) -> String {
        guard let c = control, let w = c.element(root, "AXFocusedWindow") ?? c.element(root, "AXMainWindow") else { return "" }
        return String(((c.attr(w, "AXTitle") as? String) ?? "").prefix(140))
    }

    // ====================================================================== what he uses

    private func focus() -> AXUIElement? { control?.element(AXUIElementCreateApplication(pid), "AXFocusedUIElement") }
    private func kind(_ n: ComputerControl.Node) -> String { n.sub == "AXSecureTextField" ? "password box" : n.sub == "AXSearchField" ? "search box" : ComputerControl.roles[n.role] ?? "" }

    private func isSecret(_ e: AXUIElement) -> Bool {
        guard let c = control else { return true }
        let n = c.node(e)
        return n.sub == "AXSecureTextField" || (isText(e, n) && c.name(e, n, "field").range(of: Watcher.secret, options: [.regularExpression, .caseInsensitive]) != nil)
    }

    /// Somewhere words go.
    private func isText(_ e: AXUIElement, _ n: ComputerControl.Node) -> Bool {
        if ["AXTextField", "AXTextArea", "AXComboBox"].contains(n.role) { return true }
        guard ComputerControl.roles[n.role] == nil else { return false }
        var can = DarwinBoolean(false)
        return AXUIElementIsAttributeSettable(e, "AXSelectedText" as CFString, &can) == .success && can.boolValue
    }

    /// The address of the web page it's in, if it's in one.
    private func address(_ e: AXUIElement) -> String? {
        guard let c = control else { return nil }
        var at: AXUIElement? = e
        for _ in 0..<40 {
            guard let x = at else { return nil }
            if (c.attr(x, "AXRole") as? String) == "AXWebArea", let u = c.address(x) { return u }
            at = c.element(x, "AXParent")
        }
        return nil
    }

    /// What it is, and enough of what's around it to find it again when it has moved.
    private func describe(_ e: AXUIElement) -> [String: Any] {
        guard let c = control else { return [:] }
        let end = Date().addingTimeInterval(0.14)
        var near: [String] = [], next: [String] = [], inside: [String] = []
        var at = e
        for _ in 0..<3 where near.count + next.count < 2 && Date() < end {
            guard let up = c.element(at, "AXParent") else { break }
            let kids = c.node(up).kids
            if let i = kids.firstIndex(where: { CFEqual($0, at) }) {
                neighbors(kids[..<i].reversed(), &near, end)
                neighbors(Array(kids[(i + 1)...]), &next, end)
            }
            at = up
        }
        var up = c.element(e, "AXParent")
        for _ in 0..<12 where inside.count < 3 && Date() < end {
            guard let x = up else { break }
            let n = c.node(x)
            if ["AXWindow", "AXWebArea", "AXApplication"].contains(n.role) { break }
            let name = String((n.title.isEmpty ? n.about : n.title).prefix(80))
            if !name.isEmpty && !inside.contains(name) { inside.append(name) }
            up = c.element(x, "AXParent")
        }
        let n = c.node(e), k = kind(n)
        var d: [String: Any] = ["kind": k, "name": c.name(e, n, k), "near": near, "next": next, "in": inside]
        if let u = address(e) { d["url"] = u }
        return d
    }

    private func neighbors(_ list: [AXUIElement], _ into: inout [String], _ end: Date) {
        guard let c = control else { return }
        for x in list.prefix(6) where into.count < 3 && Date() < end {
            let n = c.node(x)
            if n.sub == "AXSecureTextField" { continue }
            let k = kind(n), name = c.name(x, n, k.isEmpty ? "row" : k)
            if !name.isEmpty && !into.contains(name) { into.append(name) }
        }
    }

    private func saySecret() {
        typing = nil
        guard !saidSecret else { return }
        saidSecret = true
        if !away { emit(["did": "secret"]) }
    }

    // ====================================================================== clicks

    private func under(_ p: CGPoint) -> (AXUIElement, pid_t)? {
        var raw: AXUIElement?, owner: pid_t = 0
        guard AXUIElementCopyElementAtPosition(AXUIElementCreateSystemWide(), Float(p.x), Float(p.y), &raw) == .success, let e = raw, AXUIElementGetPid(e, &owner) == .success else { return nil }
        return (e, owner)
    }

    private func click(_ p: CGPoint, right: Bool, times: Int) {
        flush()
        look()
        menuOpen = false
        guard let c = control, let (e, owner) = under(p), owner != getpid() else { return }
        // A click on a window behind this one is the first thing he does there.
        var name = app, heads = title
        if owner != pid {
            guard let other = NSRunningApplication(processIdentifier: owner) else { return }
            let id = (other.bundleIdentifier ?? "").lowercased()
            if Watcher.shell.contains(where: { id.hasPrefix($0) }) { return }
            do { try c.allowed(other.bundleIdentifier) } catch { return }
            name = other.localizedName ?? ""
            heads = heading(AXUIElementCreateApplication(owner))
        } else if away { return }
        // The words or the picture on a button mean the button.
        var hit = e, up: AXUIElement? = e
        for _ in 0..<7 {
            guard let x = up else { break }
            let k = kind(c.node(x))
            if !k.isEmpty && k != "text" && k != "image" { hit = x; break }
            up = c.element(x, "AXParent")
        }
        let n = c.node(hit)
        if n.role == "AXMenuBarItem" || n.role == "AXMenuItem" { return choose(hit, name, heads, pressed: true) }
        if n.role == "AXPopUpButton" || n.role == "AXMenuButton" { menuOpen = true }
        if isSecret(hit) { return saySecret() }
        var d = describe(hit)
        d["did"] = "click"; d["app"] = name; d["title"] = heads
        if times > 1 { d["times"] = min(3, times) }
        if right { d["right"] = true }
        emit(d)
    }

    /// Something in a menu. One from the bar at the top is told with its whole path, because that bar isn't in any window.
    private func choose(_ e: AXUIElement, _ name: String, _ heads: String, pressed: Bool) {
        guard let c = control else { return }
        let n = c.node(e)
        // The bar itself, or something that only opens another menu.
        if n.role == "AXMenuBarItem" || !n.kids.isEmpty { menuOpen = true; return }
        menuOpen = false
        guard n.enabled else { return }
        var path: [String] = [], bar = false, at: AXUIElement? = e
        for _ in 0..<12 {
            guard let x = at else { break }
            let m = c.node(x)
            if m.role == "AXMenuItem" || m.role == "AXMenuBarItem" { path.insert(m.title.isEmpty ? m.about : m.title, at: 0) }
            if m.role == "AXMenuBarItem" { bar = true; break }
            at = c.element(x, "AXParent")
        }
        if bar { return emit(["did": "menu", "path": path, "app": name, "title": heads]) }
        var d = describe(e)
        d["did"] = "click"; d["app"] = name; d["title"] = heads
        emit(d)
    }

    /// Menus also work by holding the button down and letting go on the right one.
    private func release(_ p: CGPoint) {
        guard menuOpen, !away, let c = control, let (e, owner) = under(p), owner == pid, c.node(e).role == "AXMenuItem" else { return }
        choose(e, app, title, pressed: false)
    }

    // ====================================================================== keys

    private func letters(_ s: String, back: Bool = false) {
        guard !away, !IsSecureEventInputEnabled() else { return }
        if typing == nil {
            guard let c = control, let e = focus() else { return }
            if isSecret(e) { return saySecret() }
            if !isText(e, c.node(e)) {
                // A letter that does something by itself, like C for a new email.
                emit(["did": "keys", "keys": back ? "backspace" : s == " " ? "space" : s.lowercased()])
                return
            }
            begin(e)
        }
        typing?.at = Date()
        typing?.changed = true
        if !back { typing?.text += s } else if typing?.text.isEmpty == false { typing?.text.removeLast() }
    }

    private func begin(_ e: AXUIElement) {
        var spot = describe(e)
        if (spot["kind"] as? String ?? "").isEmpty { spot["kind"] = "text box" }
        // In a small field, what's in it at the end is what he meant. In a long text only what he adds is.
        let was = control?.attr(e, "AXValue") as? String
        let small = (spot["kind"] as? String) != "text box"
        typing = Typing(e: e, spot: spot, whole: was.map { small || $0.trimmingCharacters(in: .whitespacesAndNewlines).count <= 1 } ?? false)
    }

    /// He left the field, or paused: says what he typed.
    private func flush() {
        guard let t = typing else { return }
        typing = nil
        guard t.changed else { return }
        if isSecret(t.e) { return saySecret() }
        var text = t.text, whole = false
        if t.whole, let v = control?.attr(t.e, "AXValue") as? String, v.count <= 4000, !v.isEmpty || text.isEmpty { text = v; whole = true }
        if !whole && text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return }
        var d = t.spot
        d["did"] = "type"; d["text"] = String(text.prefix(4000))
        if whole { d["whole"] = true }
        if t.pasted { d["pasted"] = true }
        emit(d)
    }

    private func special(_ combo: String, paste: Bool, his: Bool) {
        guard !away, let c = control else { return }
        if IsSecureEventInputEnabled() { return saySecret() }
        let e = focus()
        if let e = e, isSecret(e) { return saySecret() }
        let text = e.map { isText($0, c.node($0)) } ?? false
        if text, let e = e, combo.range(of: "^(shift\\+)?(up|down|left|right|home|end|delete)$", options: .regularExpression) != nil {
            if typing != nil { typing?.at = Date() } else if combo == "delete" { begin(e); typing?.changed = true }
            return
        }
        flush()
        // Words he dictated arrive as a paste too, but they're his own.
        if his {
            var d: [String: Any] = text ? describe(e!) : [:]
            d["did"] = "keys"; d["keys"] = combo
            emit(d)
        }
        if paste, text, let e = e { begin(e); typing?.changed = true; typing?.pasted = his }
    }

    // ====================================================================== the mouse and the keyboard

    /// Its own thread, so his typing never waits for the rest of the app.
    private func listen(_ mine: Int) {
        let types: [CGEventType] = [.leftMouseDown, .leftMouseUp, .rightMouseDown, .keyDown]
        let mask = types.reduce(CGEventMask(0)) { $0 | (CGEventMask(1) << $1.rawValue) }
        guard let t = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .headInsertEventTap, options: .defaultTap, eventsOfInterest: mask,
                                        callback: { _, type, event, refcon in
                                            Unmanaged<Watcher>.fromOpaque(refcon!).takeUnretainedValue().saw(type, event)
                                            return Unmanaged.passUnretained(event)
                                        }, userInfo: Unmanaged.passUnretained(self).toOpaque()) else { Log.write("watching: no event tap"); return stop("off") }
        tap = t
        CFRunLoopAddSource(CFRunLoopGetCurrent(), CFMachPortCreateRunLoopSource(nil, t, 0), .commonModes)
        CGEvent.tapEnable(tap: t, enable: true)
        while on && round == mine { CFRunLoopRunInMode(.defaultMode, 0.25, false) }
        CFMachPortInvalidate(t)
    }

    /// Runs it and waits a moment, so the window is read before the click changes it. macOS drops a tap that takes too long.
    private func before(_ work: @escaping () -> Void) {
        let done = DispatchSemaphore(value: 0)
        q.async { [self] in if on { work() }; done.signal() }
        _ = done.wait(timeout: .now() + 0.4)
    }

    private func saw(_ type: CGEventType, _ e: CGEvent) {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput { if let t = tap { CGEvent.tapEnable(tap: t, enable: true) }; return }
        guard on else { return }
        let mine = e.getIntegerValueField(.eventSourceUserData) == Paster.tag
        let p = e.location
        switch type {
        case .leftMouseDown, .rightMouseDown:
            if mine { return }
            let times = Int(e.getIntegerValueField(.mouseEventClickState)), right = type == .rightMouseDown
            before { self.click(p, right: right, times: times) }
        case .leftMouseUp:
            if !mine { before { self.release(p) } }
        case .keyDown: key(e, mine)
        default: break
        }
    }

    private func key(_ e: CGEvent, _ mine: Bool) {
        let code = Int(e.getIntegerValueField(.keyboardEventKeycode)), f = e.flags
        let cmd = f.contains(.maskCommand), ctrl = f.contains(.maskControl)
        if mine {
            if code == 9 && cmd { q.async { self.special("mod+v", paste: true, his: false) } }   // Utter pasting what he dictated
            return
        }
        // Esc ends the watching, and Command with Tab or Space opens another app, which says itself.
        if code == Keys.escape || (cmd && (code == 48 || code == 49 || code == 50)) { return }
        let name = Watcher.named[code]
        if !cmd && !ctrl && (code == 49 || code == 51 || name == nil || name!.count == 1) {
            if code == 51 { return q.async { self.letters("", back: true) } }
            var n = 0, chars = [UniChar](repeating: 0, count: 8)
            e.keyboardGetUnicodeString(maxStringLength: 8, actualStringLength: &n, unicodeString: &chars)
            let s = String(utf16CodeUnits: chars, count: n)
            // The F keys and the like arrive as letters from a private corner of Unicode.
            guard n > 0, let first = s.unicodeScalars.first, first.value >= 32, !(0xF700...0xF8FF).contains(first.value) else { return }
            return q.async { self.letters(s) }
        }
        guard let key = name else { return }
        let combo = (cmd ? "mod+" : "") + (ctrl ? "ctrl+" : "") + (f.contains(.maskAlternate) ? "alt+" : "") + (f.contains(.maskShift) ? "shift+" : "") + key
        // Read the field before Enter empties it.
        before { self.special(combo, paste: code == 9 && cmd, his: true) }
    }
}
