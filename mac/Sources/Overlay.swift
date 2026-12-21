import AppKit
import SwiftUI

final class PillModel: ObservableObject {
    enum Mode { case hidden, listening, locked, working, message }
    @Published var mode: Mode = .hidden
    @Published var message = ""
    @Published var bars = [CGFloat](repeating: 3, count: 11)
    var level: Float = 0
}

/// The small pill near the bottom of the screen. Never takes focus, so text lands where you were typing.
final class Overlay {
    let model = PillModel()
    var cancelClicked: (() -> Void)?, stopClicked: (() -> Void)?
    private let panel: NSPanel
    private var timer: Timer?, hideTimer: Timer?
    private let profile: [CGFloat] = (0..<11).map { i in let d = (Double(i) - 5) / (11 * 0.3); return CGFloat(0.4 + 0.6 * exp(-d * d)) }

    init() {
        panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 280, height: 100), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isOpaque = false; panel.backgroundColor = .clear; panel.hasShadow = false
        panel.level = .statusBar; panel.ignoresMouseEvents = true
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        panel.contentView = NSHostingView(rootView: PillView(model: model, cancel: { [weak self] in self?.cancelClicked?() }, stop: { [weak self] in self?.stopClicked?() }))
    }

    var visible: Bool { model.mode != .hidden }

    func setLevel(_ l: Float) { model.level = l }

    func showListening() { hideTimer?.invalidate(); model.level = 0; set(.listening); appear() }
    func showLocked() { set(.locked) }
    func showWorking() { set(.working) }

    func showMessage(_ text: String, ms: Int) {
        model.message = text
        set(.message); appear()
        hideTimer?.invalidate()
        hideTimer = Timer.scheduledTimer(withTimeInterval: Double(ms) / 1000, repeats: false) { [weak self] _ in self?.hide() }
    }

    func hide() {
        guard model.mode != .hidden else { return }
        hideTimer?.invalidate()
        set(.hidden)
        NSAnimationContext.runAnimationGroup({ c in c.duration = 0.14; panel.animator().alphaValue = 0 }, completionHandler: { [weak self] in
            guard let self = self, self.model.mode == .hidden else { return }
            self.panel.orderOut(nil); self.timer?.invalidate(); self.timer = nil
        })
    }

    private func set(_ m: PillModel.Mode) {
        withAnimation(.timingCurve(0.23, 1, 0.32, 1, duration: 0.22)) { model.mode = m }
        panel.ignoresMouseEvents = m != .locked
    }

    private func appear() {
        if let screen = NSScreen.screens.first(where: { NSMouseInRect(NSEvent.mouseLocation, $0.frame, false) }) ?? NSScreen.main {
            let f = screen.visibleFrame
            panel.setFrameOrigin(NSPoint(x: f.midX - 140, y: f.minY + 24))
        }
        panel.alphaValue = 1
        panel.orderFrontRegardless()
        if timer == nil {
            timer = Timer.scheduledTimer(withTimeInterval: 1.0 / 60, repeats: true) { [weak self] _ in self?.tick() }
        }
    }

    private func tick() {
        let t = Date().timeIntervalSinceReferenceDate
        let lv = CGFloat(model.mode == .listening || model.mode == .locked ? model.level : 0)
        var b = model.bars
        for i in 0..<11 {
            let wobble = 0.75 + 0.25 * sin(t * 9 + Double(i) * 1.3)
            let target = model.mode == .working ? 3 + 5 * CGFloat(0.5 + 0.5 * sin(t * 6 - Double(i) * 0.6)) : 3 + 19 * lv * profile[i] * CGFloat(wobble)
            b[i] += (target - b[i]) * (target > b[i] ? 0.45 : 0.18)
        }
        model.bars = b
    }
}

private struct PillView: View {
    @ObservedObject var model: PillModel
    let cancel: () -> Void, stop: () -> Void

    private var width: CGFloat {
        switch model.mode {
        case .locked: return 176
        case .working: return 84
        case .message: return CGFloat(model.message.count) * 6.6 + 36
        default: return 112
        }
    }

    var body: some View {
        ZStack {
            Capsule().fill(Color(red: 0.07, green: 0.07, blue: 0.07))
                .overlay(Capsule().stroke(Color.white.opacity(0.17), lineWidth: 1))
                .shadow(color: .black.opacity(0.32), radius: 11, y: 6)
            if model.mode == .message {
                Text(model.message).font(.system(size: 12.5)).foregroundColor(Color(white: 0.93)).lineLimit(1).transition(.opacity)
            } else {
                HStack(spacing: 3) {
                    ForEach(0..<11, id: \.self) { i in RoundedRectangle(cornerRadius: 1.5).fill(Color.white).frame(width: 3, height: model.bars[i]) }
                }.frame(height: 22)
            }
            if model.mode == .locked {
                HStack {
                    Button(action: cancel) {
                        Image(systemName: "xmark").font(.system(size: 9, weight: .bold)).foregroundColor(Color(white: 0.93))
                            .frame(width: 26, height: 26).background(Circle().fill(Color.white.opacity(0.18)))
                    }.buttonStyle(.plain).help("Cancel (Esc)")
                    Spacer()
                    Button(action: stop) {
                        RoundedRectangle(cornerRadius: 2).fill(Color.white).frame(width: 9, height: 9)
                            .frame(width: 26, height: 26).background(Circle().fill(Color(red: 0.94, green: 0.27, blue: 0.27)))
                    }.buttonStyle(.plain).help("Finish")
                }.padding(.horizontal, 5).transition(.opacity)
            }
        }
        .frame(width: width, height: 38)
        .clipShape(Capsule())
        .opacity(model.mode == .hidden ? 0 : 1)
        .padding(.bottom, 18)
        .frame(width: 280, height: 100, alignment: .bottom)
    }
}
