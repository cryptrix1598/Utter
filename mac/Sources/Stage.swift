import AppKit
import SwiftUI

/// What you see while A.T.L.A.S. uses the computer: a glow around the screen, a ring that rides on the mouse with a
/// few words on what he's doing, a box around what he's about to press, and a card when he needs your yes.
///
/// It's drawn over everything, takes no clicks (except the card) and never takes the keyboard, so whatever he's
/// working in stays in front. Every call can come from any thread. Same looks as `app/src/Stage.cs`.
final class Stage {
    private static let blue = NSColor(srgbRed: 0.25, green: 0.45, blue: 1, alpha: 1)
    private static let ink = NSColor(srgbRed: 0.02, green: 0.03, blue: 0.07, alpha: 0.95)

    private var panel: NSPanel?, card: NSPanel?
    private var timer: Timer?
    private let glow = CALayer(), ring = CAShapeLayer(), arc = CAShapeLayer(), trail = CAShapeLayer(), box = CAShapeLayer()
    private let tag = CALayer(), words = CATextLayer(), bar = CALayer(), line = CATextLayer()
    private var path: [CGPoint] = [], spin: CGFloat = 0, thinking = false
    private var answer: ((Bool?) -> Void)?
    private var alive = Date()
    private var on = false

    private func main(_ f: @escaping () -> Void) { DispatchQueue.main.async(execute: f) }

    // ====================================================================== from the driver

    func begin(_ task: String) {
        main { [self] in
            on = true; alive = Date(); path = []
            build()
            write(line, task.isEmpty ? "A.T.L.A.S. is driving   ·   Esc stops" : "A.T.L.A.S.   \(task.prefix(90))\(task.count > 90 ? "…" : "")   ·   Esc stops")
            place()
            box.opacity = 0; tag.opacity = 0
            panel?.alphaValue = 0
            panel?.orderFrontRegardless()
            NSAnimationContext.runAnimationGroup { c in c.duration = 0.3; panel?.animator().alphaValue = 1 }
            if timer == nil {
                let t = Timer(timeInterval: 1.0 / 60, repeats: true) { [weak self] _ in self?.tick() }
                RunLoop.main.add(t, forMode: .common)
                timer = t
            }
        }
    }

    func end() {
        main { [self] in
            guard on else { return }
            on = false
            settle(nil)
            timer?.invalidate(); timer = nil
            NSAnimationContext.runAnimationGroup({ c in c.duration = 0.25; panel?.animator().alphaValue = 0 }, completionHandler: { [weak self] in if self?.on == false { self?.panel?.orderOut(nil) } })
        }
    }

    /// Still being talked to. Without this for a while, the page is gone and so is the glow.
    func touch() { main { [self] in alive = Date() } }

    /// The words next to the mouse. `busy` turns the ring, for when he's looking or thinking.
    func say(_ text: String, busy: Bool = false) {
        main { [self] in
            guard on else { return }
            thinking = busy
            write(words, text)
            if busy { box.opacity = 0 }
            tag.opacity = text.isEmpty ? 0 : 1
        }
    }

    /// A box around what he's going for, in the top-left coordinates macOS gives for things on screen.
    func aim(_ r: CGRect, _ text: String) {
        say(text)
        main { [self] in
            guard on, let p = panel else { return }
            let f = flip(r).offsetBy(dx: -p.frame.minX, dy: -p.frame.minY).insetBy(dx: -5, dy: -5)
            guard f.width < p.frame.width * 0.9 || f.height < p.frame.height * 0.7 else { box.opacity = 0; return }
            still { box.path = CGPath(roundedRect: f, cornerWidth: min(9, f.height / 2), cornerHeight: min(9, f.height / 2), transform: nil); box.opacity = 1 }
            let a = CABasicAnimation(keyPath: "opacity")
            a.fromValue = 0; a.duration = 0.18
            box.add(a, forKey: "in")
        }
    }

    /// The press itself: a ring that runs outward from the mouse.
    func press() {
        main { [self] in
            guard on, let host = panel?.contentView?.layer else { return }
            let r = CAShapeLayer()
            r.path = CGPath(ellipseIn: CGRect(x: -20, y: -20, width: 40, height: 40), transform: nil)
            r.fillColor = Stage.blue.withAlphaComponent(0.22).cgColor; r.strokeColor = NSColor.white.cgColor; r.lineWidth = 2
            r.position = here(); r.opacity = 0
            host.addSublayer(r)
            let s = CABasicAnimation(keyPath: "transform.scale"), o = CABasicAnimation(keyPath: "opacity"), g = CAAnimationGroup()
            s.fromValue = 0.4; s.toValue = 2.4; o.fromValue = 0.95; o.toValue = 0
            g.animations = [s, o]; g.duration = 0.5; g.timingFunction = CAMediaTimingFunction(name: .easeOut)
            r.add(g, forKey: "out")
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.55) { r.removeFromSuperlayer() }
            still { box.opacity = 0 }
        }
    }

    /// Asks for a yes, right on the screen. `done` hears true, false, or nil when it was closed another way.
    func ask(_ text: String, _ done: @escaping (Bool?) -> Void) {
        main { [self] in
            guard on else { return done(nil) }
            settle(nil)
            answer = done
            say("Waiting for your yes", busy: false)
            let size = NSSize(width: 400, height: 178)
            let c = Quiet(contentRect: NSRect(origin: .zero, size: size), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
            c.isOpaque = false; c.backgroundColor = .clear; c.hasShadow = false; c.level = .screenSaver
            c.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
            c.contentView = Ready(rootView: Card(text: text, answer: { [weak self] yes in
                // A press he made himself. His own clicks carry a mark.
                if NSApp.currentEvent?.cgEvent?.getIntegerValueField(.eventSourceUserData) == Paster.tag { return }
                self?.settle(yes)
            }))
            let f = screen().visibleFrame
            c.setFrameOrigin(NSPoint(x: f.midX - size.width / 2, y: f.midY - size.height / 2 + f.height * 0.1))
            c.orderFrontRegardless()
            card = c
        }
    }

    /// Answered somewhere else, or not needed any more.
    func unask() { main { [self] in settle(nil) } }

    private func settle(_ yes: Bool?) {
        card?.orderOut(nil); card = nil
        let a = answer
        answer = nil
        a?(yes)
    }

    // ====================================================================== drawing

    private final class Quiet: NSPanel { override var canBecomeKey: Bool { false } }
    private final class Ready<V: View>: NSHostingView<V> { override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true } }

    private func still(_ f: () -> Void) { CATransaction.begin(); CATransaction.setDisableActions(true); f(); CATransaction.commit() }
    private func screen() -> NSScreen { NSScreen.screens.first { NSMouseInRect(NSEvent.mouseLocation, $0.frame, false) } ?? NSScreen.main ?? NSScreen.screens[0] }
    private func flip(_ r: CGRect) -> CGRect { CGRect(x: r.minX, y: (NSScreen.screens.first?.frame.maxY ?? 0) - r.maxY, width: r.width, height: r.height) }
    private func here() -> CGPoint {
        let m = NSEvent.mouseLocation, f = panel?.frame ?? .zero
        return CGPoint(x: m.x - f.minX, y: m.y - f.minY)
    }

    private func build() {
        guard panel == nil else { return }
        let p = Quiet(contentRect: screen().frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        p.isOpaque = false; p.backgroundColor = .clear; p.hasShadow = false; p.ignoresMouseEvents = true; p.level = .screenSaver
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        let v = NSView()
        v.wantsLayer = true
        p.contentView = v
        let host = v.layer!, blue = Stage.blue.cgColor

        for side in 0..<4 {
            let g = CAGradientLayer()
            g.colors = [Stage.blue.withAlphaComponent(0.5).cgColor, Stage.blue.withAlphaComponent(0.12).cgColor, Stage.blue.withAlphaComponent(0).cgColor]
            g.locations = [0, 0.35, 1]
            g.startPoint = [CGPoint(x: 0, y: 0.5), CGPoint(x: 1, y: 0.5), CGPoint(x: 0.5, y: 0), CGPoint(x: 0.5, y: 1)][side]
            g.endPoint = [CGPoint(x: 1, y: 0.5), CGPoint(x: 0, y: 0.5), CGPoint(x: 0.5, y: 1), CGPoint(x: 0.5, y: 0)][side]
            glow.addSublayer(g)
        }
        let breathe = CABasicAnimation(keyPath: "opacity")
        breathe.fromValue = 0.65; breathe.toValue = 1; breathe.duration = 1.8; breathe.autoreverses = true; breathe.repeatCount = .infinity
        glow.add(breathe, forKey: "breathe")

        trail.fillColor = nil; trail.strokeColor = Stage.blue.withAlphaComponent(0.55).cgColor; trail.lineWidth = 3; trail.lineCap = .round; trail.lineJoin = .round
        box.fillColor = Stage.blue.withAlphaComponent(0.12).cgColor; box.strokeColor = blue; box.lineWidth = 2; box.opacity = 0
        box.shadowColor = blue; box.shadowOpacity = 0.9; box.shadowRadius = 9; box.shadowOffset = .zero
        ring.path = CGPath(ellipseIn: CGRect(x: -23, y: -23, width: 46, height: 46), transform: nil)
        ring.fillColor = Stage.blue.withAlphaComponent(0.10).cgColor; ring.strokeColor = Stage.blue.withAlphaComponent(0.95).cgColor; ring.lineWidth = 2
        ring.shadowColor = blue; ring.shadowOpacity = 1; ring.shadowRadius = 10; ring.shadowOffset = .zero
        let sweep = CGMutablePath()
        for k in 0..<3 { let a = CGFloat(k) * 2.094; sweep.move(to: CGPoint(x: 30 * cos(a), y: 30 * sin(a))); sweep.addArc(center: .zero, radius: 30, startAngle: a, endAngle: a + 1.1, clockwise: false) }
        arc.path = sweep; arc.fillColor = nil; arc.strokeColor = NSColor.white.withAlphaComponent(0.85).cgColor; arc.lineWidth = 1.5; arc.lineCap = .round

        for (l, t) in [(tag, words), (bar, line)] {
            l.backgroundColor = Stage.ink.cgColor; l.borderWidth = 1; l.borderColor = Stage.blue.withAlphaComponent(0.65).cgColor
            t.font = NSFont.systemFont(ofSize: 13, weight: .medium); t.fontSize = 13; t.foregroundColor = NSColor(white: 0.96, alpha: 1).cgColor; t.truncationMode = .end
            l.addSublayer(t)
        }
        for l in [glow, trail, box, ring, arc, bar, tag] { host.addSublayer(l) }
        panel = p
    }

    /// Fits the drawing to the screen the mouse is on.
    private func place() {
        guard let p = panel else { return }
        let s = screen(), f = s.frame, d: CGFloat = 70
        p.setFrame(f, display: true)
        still {
            glow.frame = CGRect(origin: .zero, size: f.size)
            let sides = [CGRect(x: 0, y: 0, width: d, height: f.height), CGRect(x: f.width - d, y: 0, width: d, height: f.height), CGRect(x: 0, y: 0, width: f.width, height: d), CGRect(x: 0, y: f.height - d, width: f.width, height: d)]
            for (g, r) in zip(glow.sublayers ?? [], sides) { g.frame = r }
            for l in [words, line] { l.contentsScale = s.backingScaleFactor }
            bar.position = CGPoint(x: f.width / 2, y: s.visibleFrame.minY - f.minY + 40)
        }
    }

    private func write(_ t: CATextLayer, _ text: String) {
        guard let l = t.superlayer else { return }
        let short = text.count > 120 ? String(text.prefix(119)) + "…" : text
        let w = min(620, ceil((short as NSString).size(withAttributes: [.font: NSFont.systemFont(ofSize: 13, weight: .medium)]).width)) + 4
        still {
            t.string = short
            l.bounds = CGRect(x: 0, y: 0, width: w + 26, height: 30)
            l.cornerRadius = 15
            t.frame = CGRect(x: 13, y: 6, width: w, height: 18)
        }
    }

    private func tick() {
        guard on, let p = panel else { return }
        if Date().timeIntervalSince(alive) > 75 { return end() }
        if !NSMouseInRect(NSEvent.mouseLocation, p.frame, false) { path = []; place() }
        let m = here()
        path.append(m)
        if path.count > 16 { path.removeFirst() }
        spin += thinking ? 0.13 : 0.02
        still {
            for l in [ring, arc] { l.position = m }
            arc.transform = CATransform3DMakeRotation(spin, 0, 0, 1)
            let t = CGMutablePath()
            if let a = path.first, hypot(a.x - m.x, a.y - m.y) > 6 { t.move(to: a); for q in path.dropFirst() { t.addLine(to: q) } }
            trail.path = t
            // Beside the mouse, on whichever side has room.
            let w = tag.bounds.width, right = m.x + 44 + w < p.frame.width - 12, up = m.y > 70
            tag.position = CGPoint(x: right ? m.x + 44 + w / 2 : max(w / 2 + 12, m.x - 44 - w / 2), y: up ? m.y - 34 : m.y + 34)
        }
    }
}

private struct Card: View {
    let text: String, answer: (Bool) -> Void
    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("BEFORE I DO THIS").font(.system(size: 11, weight: .semibold)).kerning(1.2).foregroundColor(Color(red: 0.55, green: 0.68, blue: 1))
            Text(text).font(.system(size: 15.5, weight: .medium)).foregroundColor(Color(white: 0.97)).lineLimit(3).fixedSize(horizontal: false, vertical: true).frame(maxWidth: .infinity, alignment: .leading)
            Spacer(minLength: 0)
            HStack(spacing: 10) {
                Button { answer(true) } label: { Text("Yes, do it").frame(maxWidth: .infinity).frame(height: 38).background(RoundedRectangle(cornerRadius: 10).fill(Color(red: 0.25, green: 0.45, blue: 1))) }
                Button { answer(false) } label: { Text("No").frame(maxWidth: .infinity).frame(height: 38).background(RoundedRectangle(cornerRadius: 10).fill(Color.white.opacity(0.12))) }
            }.buttonStyle(.plain).font(.system(size: 14, weight: .semibold)).foregroundColor(.white)
        }
        .padding(18)
        .frame(width: 380, height: 158)
        .background(RoundedRectangle(cornerRadius: 18).fill(Color(red: 0.02, green: 0.03, blue: 0.07).opacity(0.985)))
        .overlay(RoundedRectangle(cornerRadius: 18).stroke(Color(red: 0.25, green: 0.45, blue: 1).opacity(0.8), lineWidth: 1))
        .shadow(color: Color(red: 0.25, green: 0.45, blue: 1).opacity(0.45), radius: 9)
        .frame(width: 400, height: 178)
    }
}
