import AppKit
import ApplicationServices
import Carbon
import CryptoKit
import Network

/// Lets A.T.L.A.S., a page in AIOS2, use this Mac: look at the window in front, click, type, scroll, open things.
///
/// It only listens on this computer, only answers AIOS2's own web address, and only with a key made from the
/// coach key. The page has to switch it on first, and Esc stops a job at once. It never types into password
/// boxes and stays out of terminals and password managers. Same behavior as `app/src/Computer.cs`.
final class ComputerControl {
    static let port: UInt16 = 47600
    struct Fail: Error { let text: String; var stopped = false }

    /// Shows a short note on screen. Called on the main thread.
    var note: ((String) -> Void)?

    private let coachKey: () -> String, coachUrl: () -> String
    private let q = DispatchQueue(label: "utter.computer")
    private let music = Music()
    private let watcher = Watcher()
    private let stage = Stage()
    private var quick = false   // no show: straight to it
    private var listener: NWListener?
    private var on = false, lastSeen = Date.distantPast
    private var items: [AXUIElement] = []
    private var looked: pid_t = 0   // the app those items are in
    private var page: String?       // the address, when it's a web page
    private var pageBox: [Int]?      // where the web page sits in the window, in percent: left, top, right, bottom
    // Read by the key tap too.
    private let lock = NSLock()
    private var _working = false, _stopped = false
    private var working: Bool { get { lock.lock(); defer { lock.unlock() }; return _working } set { lock.lock(); _working = newValue; lock.unlock(); if !newValue { stage.end() } } }
    private var stopped: Bool { get { lock.lock(); defer { lock.unlock() }; return _stopped } set { lock.lock(); _stopped = newValue; lock.unlock() } }

    init(coachKey: @escaping () -> String, coachUrl: @escaping () -> String) {
        self.coachKey = coachKey; self.coachUrl = coachUrl
        watcher.control = self
    }

    /// Esc was pressed. True when it stopped a job, or the watching, so nothing else should react to the key.
    func escape() -> Bool {
        if watcher.on {
            watcher.stop("esc")
            note?("A.T.L.A.S. stopped watching")
            return true
        }
        guard working, !stopped else { return false }
        stopped = true
        stage.end()
        note?("A.T.L.A.S. stopped")
        return true
    }

    // ====================================================================== the local door

    func start() {
        let p = NWParameters.tcp
        p.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: NWEndpoint.Port(rawValue: ComputerControl.port)!)
        p.allowLocalEndpointReuse = true
        guard let l = try? NWListener(using: p) else { Log.write("computer: can't listen"); return }
        l.newConnectionHandler = { [weak self] c in
            guard let self = self else { return c.cancel() }
            c.start(queue: self.q)
            self.read(c, Data())
        }
        l.stateUpdateHandler = { s in if case .failed(let e) = s { Log.write("computer: \(e)") } }
        l.start(queue: q)
        listener = l
    }

    private func read(_ c: NWConnection, _ sofar: Data) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] d, _, ended, err in
            guard let self = self else { return c.cancel() }
            let data = sofar + (d ?? Data())
            if let cut = data.range(of: Data("\r\n\r\n".utf8)) {
                let lines = String(decoding: data[..<cut.lowerBound], as: UTF8.self).components(separatedBy: "\r\n")
                var head: [String: String] = [:]
                for l in lines.dropFirst() { if let i = l.firstIndex(of: ":") { head[l[..<i].lowercased()] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces) } }
                let length = Int(head["content-length"] ?? "0") ?? 0
                if length < 0 || length > 100_000 { return c.cancel() }
                let body = data[cut.upperBound...]
                if body.count >= length {
                    guard let (code, json) = self.answer(String(lines[0].split(separator: " ").first ?? ""), head, Data(body.prefix(length)), c) else { return }
                    return self.reply(c, code, json)
                }
            }
            if ended || err != nil || data.count > 200_000 { return c.cancel() }
            self.read(c, data)
        }
    }

    private func reply(_ c: NWConnection, _ code: Int, _ json: [String: Any]?) {
        let body = json.flatMap { try? JSONSerialization.data(withJSONObject: $0) } ?? Data()
        c.send(content: head(code, "application/json\r\nContent-Length: \(body.count)") + body, completion: .contentProcessed { _ in c.cancel() })
    }

    private func head(_ code: Int, _ kind: String) -> Data {
        var h = "HTTP/1.1 \(code) \(code < 300 ? "OK" : "No")\r\nContent-Type: \(kind)\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n"
        if code != 403 {
            h += "Access-Control-Allow-Origin: \(origin)\r\nVary: Origin\r\nAccess-Control-Allow-Methods: POST\r\nAccess-Control-Allow-Headers: content-type, x-atlas-key\r\n"
            h += "Access-Control-Allow-Private-Network: true\r\nAccess-Control-Allow-Local-Network: true\r\nAccess-Control-Max-Age: 600\r\n"
        }
        return Data((h + "\r\n").utf8)
    }

    var origin: String {
        guard let u = URL(string: coachUrl()), let s = u.scheme, let h = u.host else { return "" }
        return "\(s)://\(h)" + (u.port.map { ":\($0)" } ?? "")
    }

    /// Nil when the answer comes later, from another thread.
    private func answer(_ method: String, _ head: [String: String], _ body: Data, _ c: NWConnection) -> (Int, [String: Any]?)? {
        // Only AIOS2's page, and only by this address: other sites can't talk to it, even through a fake domain.
        guard head["host"] == "127.0.0.1:\(ComputerControl.port)", !origin.isEmpty, head["origin"] == origin else { return (403, nil) }
        if method == "OPTIONS" { return (204, nil) }
        guard method == "POST" else { return (405, nil) }
        let secret = coachKey()
        guard !secret.isEmpty else { return (401, ["ok": false, "error": "no key"]) }
        let want = HMAC<SHA256>.authenticationCode(for: Data("atlas-computer-v1".utf8), using: SymmetricKey(data: Data(secret.utf8))).map { String(format: "%02x", $0) }.joined()
        guard ComputerControl.same(want, head["x-atlas-key"] ?? "") else { return (401, ["ok": false, "error": "wrong key"]) }
        guard let a = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any], let what = a["do"] as? String else { return (400, ["ok": false, "error": "bad request"]) }
        if Music.words.contains(what) || what == "watched" {
            fresh()
            guard on else { return (200, ["ok": false, "error": "The computer switch is off."]) }
            if what == "watched" { watcher.tell(c, self.head(200, "application/x-ndjson")); return nil }
            music.q.async { self.play(what, a, c) }
            return nil
        }
        // His yes can take a while, so it's answered later. The card is his to press: nothing A.T.L.A.S. does reaches it.
        if what == "ask" || what == "answered" {
            fresh()
            guard on, working, !stopped else { return (200, ["ok": false, "error": "No job is running.", "stopped": true]) }
            if what == "answered" { stage.unask(); return (200, ["ok": true]) }
            stage.ask(String((a["text"] as? String ?? "").prefix(260))) { [weak self] yes in
                guard let self = self else { return }
                let halted = self.stopped
                self.q.async { self.reply(c, 200, halted ? ["ok": false, "error": "Stopped with Esc.", "stopped": true] : yes.map { ["ok": true, "yes": $0] } ?? ["ok": true]) }
            }
            return nil
        }
        do {
            var out = try run(what, a)
            out["ok"] = true
            return (200, out)
        } catch let e as Fail {
            return (200, ["ok": false, "error": e.text, "stopped": e.stopped])
        } catch { return (200, ["ok": false, "error": error.localizedDescription]) }
    }

    /// Music needs the switch on, but it isn't a job: nothing is clicked or typed.
    private func play(_ what: String, _ a: [String: Any], _ c: NWConnection) {
        do {
            if what == "hear" { return try music.hear(c, head(200, "application/x-ndjson")) }
            var out = try music.run(what, a)
            out["ok"] = true
            reply(c, 200, out)
        } catch { reply(c, 200, ["ok": false, "error": (error as? Fail)?.text ?? error.localizedDescription]) }
    }

    private static func same(_ a: String, _ b: String) -> Bool {
        let x = Array(a.utf8), y = Array(b.utf8)
        return x.count == y.count && zip(x, y).reduce(UInt8(0)) { $0 | ($1.0 ^ $1.1) } == 0
    }

    // ====================================================================== what he can do

    /// The page checks in while the switch is on. If it goes quiet, the switch goes off.
    private func fresh() {
        if on && Date().timeIntervalSince(lastSeen) > 90 { on = false; working = false; music.quiet(); watcher.stop("off") }
        lastSeen = Date()
        stage.touch()
    }

    private func run(_ what: String, _ a: [String: Any]) throws -> [String: Any] {
        fresh()
        switch what {
        case "on":
            on = true
            return ["os": "mac", "allowed": AXIsProcessTrusted()]
        case "off":
            on = false; working = false; items = []
            music.quiet()
            watcher.stop("off")
            return [:]
        case "ping": return ["on": on]
        default: break
        }
        guard on else { throw Fail(text: "The computer switch is off.") }
        switch what {
        case "watch":
            guard !working else { throw Fail(text: "One thing at a time: he’s using the computer right now.") }
            guard AXIsProcessTrusted() else { throw Fail(text: "Allow Utter in System Settings, Privacy & Security, Accessibility.") }
            watcher.start()
            return [:]
        case "unwatch":
            watcher.stop("done")
            return [:]
        case "begin":
            watcher.stop("done")
            guard AXIsProcessTrusted() else { throw Fail(text: "Allow Utter in System Settings, Privacy & Security, Accessibility.") }
            guard !IsSecureEventInputEnabled() else { throw Fail(text: ComputerControl.secret, stopped: true) }
            stopped = false; working = true
            quick = a["pace"] as? String == "quick"
            stage.begin((a["task"] as? String ?? "").replacingOccurrences(of: "\n", with: " "))
            return [:]
        case "end":
            working = false; items = []; looked = 0
            return [:]
        default: break
        }
        try going()
        switch what {
        case "see":
            stage.say("Looking", busy: true)
            defer { stage.say("Thinking", busy: true) }
            return try see(all: a["all"] as? Bool ?? false)
        case "open": try open(a)
        case "switch": try bring(a)
        case "menu": try menu(a)
        case "click": try click(a)
        case "type": try type(a["text"] as? String ?? "")
        case "keys": try keys(a["keys"] as? String ?? "")
        case "scroll": try scroll(a)
        default: throw Fail(text: "Unknown action.")
        }
        try going()
        return [:]
    }

    private func going() throws {
        if stopped { throw Fail(text: "Stopped with Esc.", stopped: true) }
        if !working { throw Fail(text: "No job is running.", stopped: true) }
        // macOS hides every key press while a password box has the keyboard, so Esc couldn't stop him there.
        if IsSecureEventInputEnabled() { working = false; throw Fail(text: ComputerControl.secret, stopped: true) }
    }

    private static let secret = "A password box has the keyboard. That part is yours, then ask me again."
    private static let offLimits = ["com.apple.terminal", "com.googlecode.iterm2", "dev.warp.warp", "com.mitchellh.ghostty", "net.kovidgoyal.kitty", "org.alacritty", "io.alacritty", "co.zeit.hyper",
                                    "com.apple.keychainaccess", "com.apple.passwords", "com.1password", "com.agilebits.onepassword", "com.bitwarden", "com.lastpass", "com.dashlane", "com.apple.scripteditor", "com.apple.automator"]
    private static let prompts = ["com.apple.usernotificationcenter", "com.apple.securityagent", "com.apple.localauthentication", "com.apple.loginwindow"]
    func allowed(_ bundle: String?) throws {
        let id = (bundle ?? "").lowercased()
        if ComputerControl.prompts.contains(where: { id.hasPrefix($0) }) { throw Fail(text: "Your Mac is asking for permission or a password. Only its owner can answer that.") }
        if ComputerControl.offLimits.contains(where: { id.hasPrefix($0) }) { throw Fail(text: "That app is off limits: terminals, script editors and password managers are yours alone.") }
    }

    private func front() throws -> NSRunningApplication {
        guard let app = DispatchQueue.main.sync(execute: { NSWorkspace.shared.frontmostApplication }) else { throw Fail(text: "No app is in front.") }
        try allowed(app.bundleIdentifier)
        return app
    }

    // ====================================================================== seeing

    static let roles: [String: String] = [
        "AXButton": "button", "AXLink": "link", "AXTextField": "field", "AXTextArea": "text box", "AXComboBox": "field", "AXCheckBox": "checkbox", "AXRadioButton": "option",
        "AXPopUpButton": "menu", "AXMenuButton": "menu", "AXMenuItem": "menu item", "AXMenuBarItem": "menu", "AXSlider": "slider", "AXDisclosureTriangle": "arrow",
        "AXRow": "row", "AXCell": "row", "AXStaticText": "text", "AXHeading": "text", "AXImage": "image",
    ]
    private static let chromium = ["com.google.chrome", "com.microsoft.edgemac", "com.brave.browser", "company.thebrowser", "com.operasoftware", "com.vivaldi", "org.chromium"]
    private static let wanted = ["AXRole", "AXSubrole", "AXTitle", "AXDescription", "AXValue", "AXPosition", "AXSize", "AXChildren", "AXEnabled", "AXPlaceholderValue"] as CFArray

    struct Node { var role = "", sub = "", title = "", about = "", value = "", hint = "", rect = CGRect.null, kids: [AXUIElement] = [], enabled = true }

    func node(_ e: AXUIElement) -> Node {
        var n = Node(), raw: CFArray?
        guard AXUIElementCopyMultipleAttributeValues(e, ComputerControl.wanted, [], &raw) == .success, let v = raw as? [AnyObject], v.count == 10 else { return n }
        let s = { (i: Int) -> String in ((v[i] as? String) ?? "").replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespaces) }
        n.role = s(0); n.sub = s(1); n.title = s(2); n.about = s(3)
        n.value = v[4] is String ? s(4) : (v[4] as? NSNumber).map { "\($0)" } ?? ""
        var p = CGPoint.zero, z = CGSize.zero
        if CFGetTypeID(v[5]) == AXValueGetTypeID(), CFGetTypeID(v[6]) == AXValueGetTypeID(), AXValueGetValue(v[5] as! AXValue, .cgPoint, &p), AXValueGetValue(v[6] as! AXValue, .cgSize, &z) { n.rect = CGRect(origin: p, size: z) }
        n.kids = (v[7] as? [AXUIElement]) ?? []
        n.enabled = (v[8] as? Bool) ?? true
        n.hint = s(9)
        return n
    }

    func attr(_ e: AXUIElement, _ name: String) -> AnyObject? {
        var v: AnyObject?
        return AXUIElementCopyAttributeValue(e, name as CFString, &v) == .success ? v : nil
    }
    func element(_ e: AXUIElement, _ name: String) -> AXUIElement? {
        guard let v = attr(e, name), CFGetTypeID(v) == AXUIElementGetTypeID() else { return nil }
        return (v as! AXUIElement)
    }

    /// The words inside something that has no name of its own, like a row in a list.
    func words(_ kids: [AXUIElement], _ depth: Int = 0) -> String {
        var out: [String] = []
        for k in kids.prefix(12) {
            let n = node(k)
            if n.role == "AXStaticText" || n.role == "AXTextField" { out.append(n.value.isEmpty ? n.title : n.value) }
            else if depth < 3 { out.append(n.about.isEmpty ? words(n.kids, depth + 1) : n.about) }
            if out.joined().count > 90 { break }
        }
        return out.filter { !$0.isEmpty }.joined(separator: " · ")
    }

    /// Chrome and apps built on it only describe what's inside them once asked.
    @discardableResult
    func wake(_ root: AXUIElement, _ bundle: String?) -> Bool {
        let id = (bundle ?? "").lowercased()
        return AXUIElementSetAttributeValue(root, (ComputerControl.chromium.contains { id.hasPrefix($0) } ? "AXEnhancedUserInterface" : "AXManualAccessibility") as CFString, kCFBooleanTrue) == .success
    }

    /// What an item is called. The watcher uses it too, so a recipe and the screen speak of the same things.
    func name(_ e: AXUIElement, _ n: Node, _ kind: String) -> String {
        let isField = kind == "field" || kind == "text box"
        var name = [n.title, n.about, n.hint].first { !$0.isEmpty } ?? ""
        if name.isEmpty && kind == "text" { name = n.value }
        if name.isEmpty && !isField { name = words(n.kids) }
        if name.isEmpty && !isField { name = (attr(e, "AXHelp") as? String) ?? "" }
        return String(name.prefix(110))
    }

    /// A web page's address without what comes after the page: that part can hold keys and names.
    func address(_ area: AXUIElement) -> String? {
        guard let u = attr(area, "AXURL") as? URL, let s = u.scheme, s == "https" || s == "http", let h = u.host else { return nil }
        let site = "\(s)://\(h)" + (u.port.map { ":\($0)" } ?? "")
        return u.path.count > 400 ? site : site + u.path
    }

    /// `all`: everything in view, for a page that sorts it out itself. Without it, the short list older ones expect.
    private func see(all: Bool) throws -> [String: Any] {
        let app = try front()
        looked = app.processIdentifier
        let root = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(root, 0.8)
        let asked = wake(root, app.bundleIdentifier)
        var list = look(root, all)
        if asked && list.count < 25 { usleep(500_000); list = look(root, all) }
        let window = element(root, "AXFocusedWindow") ?? element(root, "AXMainWindow")
        var seen: [String: Any] = ["app": app.localizedName ?? "", "title": String((window.flatMap { attr($0, "AXTitle") as? String } ?? "").prefix(140)), "items": list]
        if let u = page { seen["url"] = u }
        if all, let b = pageBox { seen["page"] = b }
        return seen
    }

    private func look(_ root: AXUIElement, _ all: Bool) -> [[String: Any]] {
        items = []; page = nil; pageBox = nil
        let most = all ? 700 : 170, words = all ? 320 : 70
        guard let window = element(root, "AXFocusedWindow") ?? element(root, "AXMainWindow") ?? (attr(root, "AXWindows") as? [AXUIElement])?.first else { return [] }
        let focus = element(root, "AXFocusedUIElement")
        let area = node(window).rect
        guard area.width > 1 else { return [] }
        var out: [[String: Any]] = [], texts = 0, visited = 0
        let end = Date().addingTimeInterval(2)
        // Reading order: top to bottom, the way the app lists its parts. An open menu comes first.
        var stack = [window]
        for k in (attr(root, "AXChildren") as? [AXUIElement]) ?? [] where (attr(k, "AXRole") as? String) == "AXMenu" { stack.append(k) }
        while let e = stack.popLast(), visited < 5000, out.count < most, Date() < end {
            visited += 1
            let n = node(e)
            let isMenu = n.role == "AXMenu" || n.role == "AXMenuItem"
            if !n.rect.isNull && n.rect.width > 0 && !isMenu && !n.rect.intersects(area) { continue }   // scrolled out of view
            if n.role == "AXWebArea" && page == nil { page = address(e) }
            // Where the web page sits, so the browser's own buttons can be told apart from the page's.
            if n.role == "AXWebArea" && pageBox == nil && !n.rect.isNull && n.rect.width > area.width * 0.4 {
                let b = n.rect.intersection(area)
                pageBox = [(b.minX - area.minX) / area.width, (b.minY - area.minY) / area.height, (b.maxX - area.minX) / area.width, (b.maxY - area.minY) / area.height].map { Int(($0 * 100).rounded()) }
            }
            var into = true
            if let kind = ComputerControl.roles[n.role], n.rect.width > 2, n.rect.height > 2 {
                let secure = n.sub == "AXSecureTextField"
                let name = self.name(e, n, kind)
                let plain = kind == "text" || kind == "image"
                if !(plain && (name.isEmpty || texts >= words)) && !(kind == "row" && name.isEmpty) {
                    if plain { texts += 1 }
                    var it: [String: Any] = ["i": items.count, "role": secure ? "password box" : n.sub == "AXSearchField" ? "search box" : kind, "name": name,
                                             "x": Int((n.rect.midX - area.minX) / area.width * 100), "y": Int((n.rect.midY - area.minY) / area.height * 100)]
                    if secure { it["value"] = "(hidden)" } else if !plain && !n.value.isEmpty && String(n.value.prefix(110)) != name { it["value"] = String(n.value.prefix(300)) }
                    if !n.enabled { it["off"] = true }
                    if let f = focus, CFEqual(f, e) { it["focused"] = true }
                    out.append(it); items.append(e)
                }
                into = !["button", "link", "text", "menu item", "option", "checkbox"].contains(kind) || (kind == "menu item" && !n.kids.isEmpty)
            }
            if into { stack.append(contentsOf: n.kids.reversed()) }
        }
        return out
    }

    /// Answering a question in the browser puts the browser in front: go back to the app he was looking at.
    private func back() throws -> NSRunningApplication {
        let now = { DispatchQueue.main.sync { NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0 } }
        if looked != 0, now() != looked, NSRunningApplication(processIdentifier: looked) != nil {
            AXUIElementSetAttributeValue(AXUIElementCreateApplication(looked), "AXFrontmost" as CFString, kCFBooleanTrue)
            for _ in 0..<20 where now() != looked { usleep(50_000) }
            usleep(150_000)
        }
        return try front()
    }

    // ====================================================================== doing

    private func source() -> CGEventSource? {
        let s = CGEventSource(stateID: .combinedSessionState)
        s?.userData = Paster.tag
        return s
    }

    /// macOS's own questions: "are you sure you want to open it?", passwords, permissions. They can sit on top of the
    /// window he's working in, and answering them is never his job.
    private static let guards: Set<String> = ["coreservicesuiagent", "securityagent", "usernotificationcenter", "universalaccessauthwarn", "loginwindow", "coreautha", "localauthenticationremoteservice"]
    /// The program behind a window, by its file. macOS can be slow to say which app a new one is, but never which file.
    private func program(_ pid: pid_t) -> String {
        var path = [CChar](repeating: 0, count: 4096)
        return proc_pidpath(pid, &path, 4096) > 0 ? (String(cString: path) as NSString).lastPathComponent.lowercased() : ""
    }
    /// `p` is where he's about to click. Without one, for keys: they go to whichever box is listening, so then any of them counts.
    private func notGuarded(_ p: CGPoint? = nil) throws {
        guard let all = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return }
        for w in all {
            guard let pid = w[kCGWindowOwnerPID as String] as? pid_t, pid != getpid(), let b = w[kCGWindowBounds as String] as? NSDictionary, let r = CGRect(dictionaryRepresentation: b), p.map(r.contains) ?? (r.width > 150 && r.height > 80),
                  ComputerControl.guards.contains(program(pid)), p != nil || program(pid) != "loginwindow" else { continue }
            throw Fail(text: "macOS is asking him something in a box of its own. Only he may answer it.")
        }
    }

    private func target(_ a: [String: Any]) throws -> CGPoint {
        guard let i = a["i"] as? Int, items.indices.contains(i) else { throw Fail(text: "That isn’t on screen any more. Look again.") }
        // It may have moved since he looked.
        let r = node(items[i]).rect
        guard !r.isNull, r.width > 0 else { throw Fail(text: "That isn’t on screen any more. Look again.") }
        let p = CGPoint(x: r.midX, y: r.midY)
        var count: UInt32 = 0
        guard CGGetDisplaysWithPoint(p, 0, nil, &count) == .success, count > 0 else { throw Fail(text: "That’s scrolled out of view.") }
        return p
    }

    /// Moves the pointer the way a hand does: off gently, a slight curve, and slowing into the spot.
    private func glide(to p: CGPoint) throws {
        let from = CGEvent(source: nil)?.location ?? p
        let dx = Double(p.x - from.x), dy = Double(p.y - from.y), far = (dx * dx + dy * dy).squareRoot()
        let time: Double = quick ? 0.12 : far < 4 ? 0 : min(1, 0.34 + far / 1700)
        let bend: Double = far < 40 ? 0 : min(56, far * 0.09) * (dx * dy < 0 ? -1 : 1) / far
        let start = Date()
        while true {
            let t: Double = time == 0 ? 1 : min(1, Date().timeIntervalSince(start) / time)
            let e: Double = t * t * t * (t * (t * 6 - 15) + 10)
            let side: Double = t >= 1 ? 0 : sin(Double.pi * e) * bend
            let at = CGPoint(x: Double(from.x) + dx * e - dy * side, y: Double(from.y) + dy * e + dx * side)
            let m = CGEvent(mouseEventSource: source(), mouseType: .mouseMoved, mouseCursorPosition: at, mouseButton: .left)
            m?.flags = []
            m?.post(tap: .cghidEventTap)
            if t >= 1 { break }
            usleep(8_000)
            if stopped { break }
        }
        try going()
    }
    private func beat(_ seconds: Double) { if !quick { usleep(UInt32(seconds * 1_000_000)) } }

    private func click(_ a: [String: Any]) throws {
        _ = try back()
        let p = try target(a), right = a["right"] as? Bool ?? false, times = max(1, min(3, a["times"] as? Int ?? 1))
        if let i = a["i"] as? Int {
            let n = node(items[i]), kind = ComputerControl.roles[n.role] ?? "", name = String(self.name(items[i], n, kind).prefix(44))
            stage.aim(n.rect, (kind == "field" || kind == "text box" ? "Going to" : "Clicking") + (name.isEmpty ? " here" : " “\(name)”"))
        }
        try glide(to: p)
        beat(0.14)
        try going()
        try notGuarded(p)
        stage.press()
        for n in 1...times {
            for down in [true, false] {
                let e = CGEvent(mouseEventSource: source(), mouseType: right ? (down ? .rightMouseDown : .rightMouseUp) : (down ? .leftMouseDown : .leftMouseUp), mouseCursorPosition: p, mouseButton: right ? .right : .left)
                e?.setIntegerValueField(.mouseEventClickState, value: Int64(n))
                e?.flags = []   // macOS may still think Cmd is down from a moment ago, and then a link opens in the background
                e?.post(tap: .cghidEventTap)
                usleep(28_000)
            }
        }
        usleep(260_000)
    }

    /// Refuses to type while a password box is waiting for it.
    private func notSecret(_ app: NSRunningApplication) throws {
        let f = element(AXUIElementCreateApplication(app.processIdentifier), "AXFocusedUIElement")
        if IsSecureEventInputEnabled() || f.flatMap({ attr($0, "AXSubrole") as? String }) == "AXSecureTextField" { throw Fail(text: "That’s a password box. You type that one yourself.") }
    }

    private func press(_ code: Int, _ flags: CGEventFlags = []) {
        for down in [true, false] {
            let e = CGEvent(keyboardEventSource: source(), virtualKey: CGKeyCode(code), keyDown: down)
            e?.flags = flags
            e?.post(tap: .cghidEventTap)
            usleep(9_000)
        }
    }

    private func type(_ text: String) throws {
        guard !text.isEmpty, text.count <= 4000 else { throw Fail(text: "Nothing to type, or too much at once.") }
        try notSecret(try back())
        try notGuarded()
        stage.say("Typing")
        try write(text)
        usleep(150_000)
    }

    /// Letter by letter, at the speed of someone who types well. Long texts go faster, so nobody waits.
    private func write(_ text: String, most: Double = 7) throws {
        let clean = text.replacingOccurrences(of: "\r", with: ""), each = quick ? 0.001 : min(0.046, most / Double(max(1, clean.count)))
        // By the clock, so a slow app doesn't add up.
        var some: [UniChar] = [], due = 0.0
        let start = Date()
        var checked = Date.distantPast
        func ahead() -> Double { due - Date().timeIntervalSince(start) }
        func flush() throws {
            guard !some.isEmpty else { return }
            try going()
            // Such a box can pop up halfway through a sentence.
            if Date().timeIntervalSince(checked) > 0.2 { try notGuarded(); checked = Date() }
            for down in [true, false] {
                let e = CGEvent(keyboardEventSource: source(), virtualKey: 0, keyDown: down)
                e?.flags = []
                e?.keyboardSetUnicodeString(stringLength: some.count, unicodeString: some)
                e?.post(tap: .cghidEventTap)
            }
            some = []
            usleep(UInt32(max(0.003, min(0.3, ahead())) * 1_000_000))
        }
        for ch in clean {
            if ch == "\n" { try flush(); try notGuarded(); press(36); continue }
            some += Array(String(ch).utf16)
            due += each * (ch == " " ? 1.5 : Double.random(in: 0.55...1.4))
            // One letter at a time, or a few when each would take less than a blink.
            if ahead() >= 0.012 || some.count >= 16 { try flush() }
        }
        try flush()
    }

    static let codes: [String: Int] = [
        "enter": 36, "return": 36, "tab": 48, "space": 49, "escape": 53, "esc": 53, "backspace": 51, "delete": 117, "up": 126, "down": 125, "left": 123, "right": 124, "home": 115, "end": 119, "pageup": 116, "pagedown": 121,
        "a": 0, "b": 11, "c": 8, "d": 2, "e": 14, "f": 3, "g": 5, "h": 4, "i": 34, "j": 38, "k": 40, "l": 37, "m": 46, "n": 45, "o": 31, "p": 35, "q": 12, "r": 15, "s": 1, "t": 17, "u": 32, "v": 9, "w": 13, "x": 7, "y": 16, "z": 6,
        "0": 29, "1": 18, "2": 19, "3": 20, "4": 21, "5": 23, "6": 22, "7": 26, "8": 28, "9": 25, "-": 27, "=": 24, ",": 43, ".": 47, "/": 44, "[": 33, "]": 30, "f1": 122, "f2": 120, "f3": 99, "f4": 118, "f5": 96, "f6": 97, "f11": 103, "f12": 111,
    ]

    private func keys(_ combo: String) throws {
        let parts = combo.lowercased().replacingOccurrences(of: " ", with: "").components(separatedBy: "+").filter { !$0.isEmpty }
        var flags: CGEventFlags = [], code: Int?
        for p in parts {
            switch p {
            case "mod", "cmd", "command", "meta": flags.insert(.maskCommand)
            case "ctrl", "control": flags.insert(.maskControl)
            case "alt", "option", "opt": flags.insert(.maskAlternate)
            case "shift": flags.insert(.maskShift)
            default: code = ComputerControl.codes[p]
            }
        }
        guard let k = code else { throw Fail(text: "I don’t know the keys “\(combo.prefix(30))”.") }
        if k == 49 && !flags.isDisjoint(with: [.maskCommand, .maskAlternate]) { throw Fail(text: "Use open to start an app.") }
        try notSecret(try back())
        try notGuarded()
        stage.say("Pressing " + parts.map { $0 == "mod" ? "Cmd" : $0.capitalized }.joined(separator: " + "))
        beat(0.2)
        press(k, flags)
        usleep(280_000)
    }

    private func scroll(_ a: [String: Any]) throws {
        let app = try back()
        var p = CGPoint.zero
        if a["i"] is Int { p = try target(a) }
        else if let w = element(AXUIElementCreateApplication(app.processIdentifier), "AXFocusedWindow") { let r = node(w).rect; p = CGPoint(x: r.midX, y: r.midY) }
        let up = (a["to"] as? String) == "up"
        stage.say(up ? "Scrolling up" : "Scrolling down")
        try glide(to: p)
        for _ in 0..<25 {
            let s = CGEvent(scrollWheelEvent2Source: source(), units: .pixel, wheelCount: 1, wheel1: up ? 22 : -22, wheel2: 0, wheel3: 0)
            s?.flags = []
            s?.post(tap: .cghidEventTap)
            usleep(quick ? 5_000 : 18_000)
        }
        usleep(260_000)
    }

    /// Brings an app that's already open to the front, with that window on top when it has one by that title.
    private func bring(_ a: [String: Any]) throws {
        let name = (a["app"] as? String ?? "").trimmingCharacters(in: .whitespaces), title = (a["title"] as? String ?? "").trimmingCharacters(in: .whitespaces)
        guard name.count > 1 else { throw Fail(text: "Switch to what?") }
        let found = DispatchQueue.main.sync { NSWorkspace.shared.runningApplications.first { $0.activationPolicy == .regular && ($0.localizedName ?? "").caseInsensitiveCompare(name) == .orderedSame } }
        guard let app = found else { throw Fail(text: "\(name) isn’t open.") }
        try allowed(app.bundleIdentifier)
        looked = 0
        let root = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(root, 0.8)
        let windows = (attr(root, "AXWindows") as? [AXUIElement]) ?? []
        // Opening an app that has no window gives it one. This can't.
        guard !windows.isEmpty else { throw Fail(text: "\(name) has no window open.") }
        if !title.isEmpty, let w = windows.first(where: { (attr($0, "AXTitle") as? String)?.caseInsensitiveCompare(title) == .orderedSame }) {
            AXUIElementSetAttributeValue(w, "AXMinimized" as CFString, kCFBooleanFalse)
            AXUIElementPerformAction(w, "AXRaise" as CFString)
        }
        AXUIElementSetAttributeValue(root, "AXFrontmost" as CFString, kCFBooleanTrue)
        for _ in 0..<30 {
            if DispatchQueue.main.sync(execute: { NSWorkspace.shared.frontmostApplication?.processIdentifier }) == app.processIdentifier { break }
            usleep(50_000)
        }
        usleep(200_000)
    }

    /// Chooses something from the menu bar at the top of the screen, by name: ["File", "Export…"]. That bar isn't in any window, so `see` doesn't list it.
    private func menu(_ a: [String: Any]) throws {
        let path = (a["path"] as? [String] ?? []).filter { !$0.isEmpty }
        let app = try back()
        guard path.count > 1, let bar = element(AXUIElementCreateApplication(app.processIdentifier), "AXMenuBar") else { throw Fail(text: "There’s no menu like that here.") }
        var at = bar
        for (n, want) in path.enumerated() {
            // A menu takes a moment to open, and until then its items are nowhere on screen.
            var found: AXUIElement?
            for turn in 0..<8 {
                var kids = node(at).kids
                if n > 0 { kids = kids.flatMap { k -> [AXUIElement] in let m = node(k); return m.role == "AXMenu" ? m.kids : [k] } }
                found = kids.first { node($0).title == want }
                if let f = found, node(f).rect.width > 0 { break }
                if turn < 7 { usleep(90_000) }
            }
            guard let next = found else {
                if n > 0 { press(53); usleep(260_000) }
                throw Fail(text: "There’s no “\(want.prefix(40))” in the menu.")
            }
            guard node(next).enabled else {
                if n > 0 { press(53); usleep(260_000) }
                throw Fail(text: "“\(want.prefix(40))” is greyed out in the menu.")
            }
            items = [next]
            try click(["i": 0])
            at = next
        }
        items = []
    }

    private func isBar(_ e: AXUIElement) -> Bool {
        let kind = attr(e, "AXRole") as? String
        return (kind == "AXTextField" || kind == "AXComboBox") && (attr(e, "AXSubrole") as? String) != "AXSecureTextField"
    }
    /// The address bar: the widest box to type in that isn't part of the page.
    private func addressBar(_ root: AXUIElement) -> AXUIElement? {
        guard let w = element(root, "AXFocusedWindow") ?? (attr(root, "AXWindows") as? [AXUIElement])?.first else { return nil }
        var next = [w], best: (AXUIElement, CGFloat)?, seen = 0
        while !next.isEmpty, seen < 500 {
            let e = next.removeFirst(), n = node(e)
            seen += 1
            if n.role == "AXWebArea" { continue }
            if isBar(e), n.rect.width > max(150, best?.1 ?? 0) { best = (e, n.rect.width) }
            next += n.kids
        }
        return best?.0
    }

    /// Goes to an address the way you would: a new tab, up to the bar, type it, Enter. False when no browser is open for it.
    private func visit(_ u: URL) throws -> Bool {
        guard !quick else { return false }
        let known = ComputerControl.chromium + ["com.apple.safari", "org.mozilla.firefox"]
        let isBrowser = { (id: String?) in known.contains { (id ?? "").lowercased().hasPrefix($0) } }
        let app: NSRunningApplication? = DispatchQueue.main.sync {
            if let f = NSWorkspace.shared.frontmostApplication, isBrowser(f.bundleIdentifier) { return f }
            guard let d = NSWorkspace.shared.urlForApplication(toOpen: u).flatMap({ Bundle(url: $0)?.bundleIdentifier }), isBrowser(d) else { return nil }
            return NSWorkspace.shared.runningApplications.first { $0.bundleIdentifier == d }
        }
        guard let b = app else { return false }
        let root = AXUIElementCreateApplication(b.processIdentifier)
        AXUIElementSetMessagingTimeout(root, 0.8)
        wake(root, b.bundleIdentifier)
        guard let windows = attr(root, "AXWindows") as? [AXUIElement], !windows.isEmpty else { return false }
        looked = b.processIdentifier
        defer { looked = 0 }
        _ = try back()
        try notGuarded()
        stage.say("Opening a new tab")
        beat(0.25)
        press(17, .maskCommand)
        var bar: AXUIElement?
        for n in 0..<20 where bar == nil {
            usleep(110_000)
            try going()
            // Not every browser puts the cursor up there by itself, or says that it did.
            if n == 6 || n == 13 { press(37, .maskCommand) }
            bar = [element(root, "AXFocusedUIElement")].compactMap { $0 }.first(where: isBar) ?? (n > 6 ? addressBar(root) : nil)
        }
        guard let field = bar else {
            press(13, .maskCommand)   // nothing to type in: close that tab, and let macOS open the page
            usleep(200_000)
            return false
        }
        let spot = node(field).rect, host = (u.host ?? "").replacingOccurrences(of: "www.", with: "")
        if spot.width > 20 {
            stage.aim(spot, "Going to \(host)")
            try glide(to: CGPoint(x: spot.minX + min(spot.width * 0.3, 180), y: spot.midY))
        }
        // What people type, unless it matters.
        var text = u.absoluteString
        if text.hasPrefix("https://") { text = String(text.dropFirst(8)) }
        if text.hasSuffix("/"), text.filter({ $0 == "/" }).count == 1 { text = String(text.dropLast()) }
        try write(text, most: 3)
        press(117)   // the browser may have guessed the rest of an address he's been to
        beat(0.12)
        try notGuarded()
        press(36)
        usleep(1_500_000)
        return true
    }

    private func open(_ a: [String: Any]) throws {
        looked = 0
        let before = DispatchQueue.main.sync { NSWorkspace.shared.frontmostApplication?.processIdentifier }
        if let raw = a["url"] as? String {
            let text = raw.contains("://") ? raw : "https://" + raw
            guard let u = URL(string: text), let s = u.scheme?.lowercased(), s == "https" || s == "http", u.host != nil else { throw Fail(text: "That isn’t a web address.") }
            if try visit(u) { return }
            stage.say("Opening \(u.host ?? "it")")
            DispatchQueue.main.sync { _ = NSWorkspace.shared.open(u) }
            usleep(1_600_000)
            return
        }
        let name = (a["app"] as? String ?? "").lowercased().trimmingCharacters(in: .whitespaces)
        guard name.count > 1 else { throw Fail(text: "Open what?") }
        let fm = FileManager.default
        var found: [(String, URL)] = []
        for dir in ["/Applications", "/System/Applications", "/System/Applications/Utilities", "/Applications/Utilities", NSHomeDirectory() + "/Applications", "/System/Library/CoreServices"] {
            for f in (try? fm.contentsOfDirectory(atPath: dir)) ?? [] {
                let path = dir + "/" + f
                if f.hasSuffix(".app") { found.append((String(f.dropLast(4)).lowercased(), URL(fileURLWithPath: path))) }
                else if dir == "/Applications", let inner = try? fm.contentsOfDirectory(atPath: path) { for g in inner where g.hasSuffix(".app") { found.append((String(g.dropLast(4)).lowercased(), URL(fileURLWithPath: path + "/" + g))) } }
            }
        }
        // The exact name first, then the shortest one that contains it: "chrome" is Google Chrome.
        guard let app = found.first(where: { $0.0 == name }) ?? found.filter({ $0.0.contains(name) }).min(by: { $0.0.count < $1.0.count }) else { throw Fail(text: "There’s no app called \(name) on this Mac.") }
        try allowed(Bundle(url: app.1)?.bundleIdentifier)
        stage.say("Opening \(app.1.deletingPathExtension().lastPathComponent)")
        let c = NSWorkspace.OpenConfiguration()
        c.activates = true
        let done = DispatchSemaphore(value: 0)
        var opened: NSRunningApplication?
        NSWorkspace.shared.openApplication(at: app.1, configuration: c) { r, _ in opened = r; done.signal() }
        guard done.wait(timeout: .now() + 12) == .success, let r = opened else { throw Fail(text: "\(name) wouldn’t open.") }
        for _ in 0..<40 {
            usleep(100_000)
            if DispatchQueue.main.sync(execute: { NSWorkspace.shared.frontmostApplication?.processIdentifier }) == r.processIdentifier { break }
        }
        usleep(before == r.processIdentifier ? 200_000 : 700_000)
    }
}
