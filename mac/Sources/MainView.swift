import AppKit
import SwiftUI

/// Colour tokens, the same as the Windows app and the website. Follow the Mac's light/dark setting.
enum T {
    private static func c(_ light: UInt32, _ dark: UInt32) -> Color {
        Color(NSColor(name: nil) { a in
            let v = a.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light
            return NSColor(srgbRed: CGFloat((v >> 16) & 255) / 255, green: CGFloat((v >> 8) & 255) / 255, blue: CGFloat(v & 255) / 255, alpha: 1)
        })
    }
    static let bg = c(0xFFFFFF, 0x161616), surface = c(0xFAFAFA, 0x1E1E1E), line = c(0xEBEBEB, 0x2E2E2E), lineStrong = c(0xD9D9D9, 0x3A3A3A)
    static let ink = c(0x171717, 0xEDEDED), muted = c(0x666666, 0xA1A1A1), faint = c(0x8F8F8F, 0x707070)
    static let solid = c(0x171717, 0xEDEDED), onSolid = c(0xFFFFFF, 0x111111), hover = c(0xF5F5F5, 0x232323), accent = c(0x0A72EF, 0x3B82F6)
    static let keyTop = c(0xFFFFFF, 0x2A2A2A), keySide = c(0xDADADA, 0x0E0E0E)
}

private extension Text {
    func h1() -> some View { font(.system(size: 22, weight: .semibold)).foregroundColor(T.ink) }
    func body() -> some View { font(.system(size: 14)).foregroundColor(T.muted).lineSpacing(3) }
    func label() -> some View { font(.system(size: 13.5, weight: .medium)).foregroundColor(T.ink) }
    func small() -> some View { font(.system(size: 12.5)).foregroundColor(T.faint) }
}

/// Everything the window shows. The app controller owns it and updates it.
final class UIModel: ObservableObject {
    enum Page { case setup, tryIt, home }
    @Published var page: Page = .setup
    @Published var hotkey = Keys.rightOption
    @Published var keyPressed = false
    @Published var waitingForKey = false
    @Published var model = "base.en"
    @Published var modelLine = "Preparing speech model…"
    @Published var modelPct = ""
    @Published var progress: Double = 0
    @Published var showProgress = false
    @Published var statusTitle = "Ready"
    @Published var statusLine = ""
    @Published var statusKind = "ready"
    @Published var mic = ""
    @Published var mics: [(String, String)] = []
    @Published var openAtLogin = true
    @Published var trailingSpace = true
    @Published var recent: [String] = []
    @Published var permissionsOK = true
    @Published var tryText = ""

    var keyName: String { Keys.name(hotkey) }

    var chooseKey: ((Int) -> Void)?, captureKey: (() -> Void)?, chooseModel: ((String) -> Void)?, chooseMic: ((String) -> Void)?
    var setLogin: ((Bool) -> Void)?, setSpace: ((Bool) -> Void)?, start: (() -> Void)?, done: (() -> Void)?, quit: (() -> Void)?, close: (() -> Void)?, askAccess: (() -> Void)?
}

struct MainView: View {
    @ObservedObject var m: UIModel

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                ZStack {
                    RoundedRectangle(cornerRadius: 6).fill(T.solid).frame(width: 22, height: 22)
                    HStack(alignment: .center, spacing: 1.5) {
                        ForEach([4.0, 9, 12, 6], id: \.self) { h in RoundedRectangle(cornerRadius: 1).fill(T.onSolid).frame(width: 2, height: h) }
                    }
                }
                Text("Utter").font(.system(size: 14, weight: .semibold)).foregroundColor(T.ink)
                Spacer()
                Button(action: { m.close?() }) {
                    Image(systemName: "xmark").font(.system(size: 11, weight: .medium)).foregroundColor(T.muted).frame(width: 32, height: 32)
                }.buttonStyle(HoverStyle(radius: 8)).help("Close (Utter keeps running)")
            }
            .padding(.leading, 20).padding(.trailing, 12).frame(height: 52)

            ScrollView {
                Group {
                    switch m.page {
                    case .setup: setup
                    case .tryIt: tryIt
                    case .home: home
                    }
                }.padding(.horizontal, 24).padding(.top, 4).padding(.bottom, 24)
            }
        }
        .frame(width: 440)
        .background(T.bg)
        .ignoresSafeArea()   // our own title bar replaces the system one
    }

    // ------------------------------------------------------------------ setup

    private var setup: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text("Choose your dictation key").h1()
            Text("Hold it in any app and talk. Let go, and your words are typed where your cursor is.").body().padding(.top, 6).padding(.bottom, 18).fixedSize(horizontal: false, vertical: true)
            VStack(spacing: 14) {
                Keycap(name: m.waitingForKey ? "Press a key…" : m.keyName, pressed: m.keyPressed)
                Text(m.permissionsOK ? "Press it now to try it out" : "Allow Utter in Accessibility first").small()
            }
            .frame(maxWidth: .infinity).frame(height: 148)
            .background(RoundedRectangle(cornerRadius: 14).fill(T.surface)).overlay(RoundedRectangle(cornerRadius: 14).stroke(T.line))

            if !m.permissionsOK { permissionCard.padding(.top, 14) }

            VStack(spacing: 8) {
                Choice(title: "Right Option", tag: "Recommended", on: m.hotkey == Keys.rightOption) { m.chooseKey?(Keys.rightOption) }
                Choice(title: "Right Command", tag: nil, on: m.hotkey == Keys.rightCommand) { m.chooseKey?(Keys.rightCommand) }
                Choice(title: "Caps Lock", tag: nil, on: m.hotkey == Keys.capsLock) { m.chooseKey?(Keys.capsLock) }
                Choice(title: "Another key…", tag: nil, on: ![Keys.rightOption, Keys.rightCommand, Keys.capsLock].contains(m.hotkey)) { m.captureKey?() }
            }.padding(.top, 14)

            HStack { Text(m.modelLine).small(); Spacer(); Text(m.modelPct).small() }.padding(.top, 10)
            Bar(value: m.progress).padding(.top, 6).padding(.bottom, 18)

            Button("Start dictating") { m.start?() }.buttonStyle(PrimaryStyle())
            Text("Runs entirely on this Mac. Nothing you say leaves it.").small().frame(maxWidth: .infinity).padding(.top, 12)
        }
    }

    private var permissionCard: some View {
        HStack(alignment: .top, spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text("Allow keyboard access").label()
                Text("macOS asks once. Turn on Utter in Privacy & Security › Accessibility so your key works in every app.").small().fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            Button("Open") { m.askAccess?() }.buttonStyle(GhostStyle())
        }
        .padding(EdgeInsets(top: 12, leading: 14, bottom: 12, trailing: 14))
        .background(RoundedRectangle(cornerRadius: 10).fill(T.bg)).overlay(RoundedRectangle(cornerRadius: 10).stroke(T.line))
    }

    // ------------------------------------------------------------------ try it

    private var tryIt: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text("You’re all set").h1()
            Text("Click the box, hold \(m.keyName), and say something.").body().padding(.top, 6).padding(.bottom, 18)
            TextEditor(text: $m.tryText).font(.system(size: 14)).foregroundColor(T.ink).scrollContentBackground(.hidden)
                .padding(8).frame(height: 132)
                .background(RoundedRectangle(cornerRadius: 10).fill(T.surface)).overlay(RoundedRectangle(cornerRadius: 10).stroke(T.line))
            VStack(alignment: .leading, spacing: 10) {
                Tip(key: m.keyName, strong: "Hold", rest: " to talk, release to type")
                Tip(key: m.keyName, strong: "Tap", rest: " for hands-free, tap again to finish")
                Tip(key: "Esc", strong: "", rest: "Cancel a dictation")
            }.padding(.top, 18).padding(.bottom, 22)
            Button("Done") { m.done?() }.buttonStyle(PrimaryStyle())
            Text("Utter lives in your menu bar. Click its icon to change settings.").small().frame(maxWidth: .infinity).padding(.top, 12)
        }
    }

    // ------------------------------------------------------------------ home / settings

    private var home: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 14) {
                ZStack {
                    Circle().fill(dot.opacity(0.25)).frame(width: 19, height: 19)
                    Circle().fill(dot).frame(width: 10, height: 10)
                }.frame(width: 10, height: 10).padding(.top, 5).padding(.leading, 2)
                VStack(alignment: .leading, spacing: 2) {
                    Text(m.statusTitle).font(.system(size: 14.5, weight: .medium)).foregroundColor(T.ink)
                    Text(m.statusLine).font(.system(size: 13)).foregroundColor(T.muted).fixedSize(horizontal: false, vertical: true)
                    if m.showProgress { Bar(value: m.progress).padding(.top, 10).padding(.bottom, 2) }
                }
                Spacer(minLength: 0)
            }
            .padding(EdgeInsets(top: 14, leading: 16, bottom: 14, trailing: 16))
            .background(RoundedRectangle(cornerRadius: 12).fill(T.surface)).overlay(RoundedRectangle(cornerRadius: 12).stroke(T.line))

            if !m.permissionsOK { permissionCard.padding(.top, 14) }

            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Dictation key").label()
                    Text(m.waitingForKey ? "Press the key you want to use" : "Hold to talk, tap for hands-free").small()
                }
                Spacer()
                Chip(text: m.waitingForKey ? "…" : m.keyName, size: 12.5)
                Button("Change") { m.captureKey?() }.buttonStyle(GhostStyle()).padding(.leading, 8)
            }.padding(.top, 20)

            Divider16()

            HStack {
                Text("Microphone").label()
                Spacer()
                Picker("", selection: Binding(get: { m.mic }, set: { m.chooseMic?($0) })) {
                    Text("Default").tag("")
                    ForEach(m.mics, id: \.0) { Text($0.1).tag($0.0) }
                }.labelsHidden().frame(width: 200)
            }

            Divider16()

            Text("Speech model").label()
            Text("Bigger models are more accurate but take longer.").small().padding(.top, 2).padding(.bottom, 10)
            LazyVGrid(columns: [GridItem(.flexible(), spacing: 8), GridItem(.flexible(), spacing: 8)], spacing: 8) {
                ForEach(ModelInfo.all) { info in ModelCard(info: info, on: m.model == info.id) { m.chooseModel?(info.id) } }
            }

            Rectangle().fill(T.line).frame(height: 1).padding(.top, 10).padding(.bottom, 16)

            SwitchRow(on: Binding(get: { m.openAtLogin }, set: { m.setLogin?($0) })) { Text("Open at login").label() }.padding(.bottom, 14)
            SwitchRow(on: Binding(get: { m.trailingSpace }, set: { m.setSpace?($0) })) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Add a space after each dictation").label()
                    Text("So back-to-back sentences don’t run together").small()
                }
            }

            Divider16()

            Text("Recent").label()
            if m.recent.isEmpty {
                Text("Your last few dictations appear here until you quit. They’re never saved to disk.").small().padding(.top, 4).fixedSize(horizontal: false, vertical: true)
            } else {
                VStack(spacing: 6) {
                    ForEach(Array(m.recent.enumerated()), id: \.offset) { _, t in RecentRow(text: t) }
                }.padding(.top, 8)
            }

            HStack {
                Text("Utter \(AppController.version)").small()
                Spacer()
                Button("Quit Utter") { m.quit?() }.buttonStyle(GhostStyle())
            }.padding(.top, 18)
        }
    }

    private var dot: Color {
        switch m.statusKind {
        case "error": return Color(red: 0.94, green: 0.27, blue: 0.27)
        case "busy": return Color(red: 0.96, green: 0.62, blue: 0.04)
        case "paused": return Color(white: 0.6)
        default: return Color(red: 0.13, green: 0.77, blue: 0.37)
        }
    }
}

// ---------------------------------------------------------------------- pieces

private struct Divider16: View { var body: some View { Rectangle().fill(T.line).frame(height: 1).padding(.vertical, 16) } }

private struct Bar: View {
    let value: Double
    var body: some View {
        GeometryReader { g in
            ZStack(alignment: .leading) {
                RoundedRectangle(cornerRadius: 1.5).fill(T.line)
                RoundedRectangle(cornerRadius: 1.5).fill(T.ink).frame(width: g.size.width * CGFloat(max(0, min(1, value))))
            }
        }.frame(height: 3)
    }
}

private struct Keycap: View {
    let name: String, pressed: Bool
    var body: some View {
        ZStack(alignment: .top) {
            RoundedRectangle(cornerRadius: 12).fill(T.keySide).padding(.top, 5)
            Text(name).font(.system(size: 19, weight: .semibold)).foregroundColor(T.ink)
                .padding(.horizontal, 26).padding(.vertical, 15).frame(minWidth: 148)
                .background(RoundedRectangle(cornerRadius: 12).fill(T.keyTop)).overlay(RoundedRectangle(cornerRadius: 12).stroke(T.lineStrong))
                .offset(y: pressed ? 4 : 0).padding(.bottom, 5)
        }
        .fixedSize()
        .animation(.easeOut(duration: 0.08), value: pressed)
    }
}

private struct Choice: View {
    let title: String, tag: String?, on: Bool, action: () -> Void
    @State private var hover = false
    var body: some View {
        Button(action: action) {
            HStack(spacing: 0) {
                ZStack {
                    Circle().stroke(on ? T.ink : T.lineStrong, lineWidth: 1.5).frame(width: 16, height: 16)
                    Circle().fill(T.ink).frame(width: 8, height: 8).scaleEffect(on ? 1 : 0.3).opacity(on ? 1 : 0)
                }.padding(.trailing, 12)
                Text(title).font(.system(size: 13.5)).foregroundColor(T.ink)
                Spacer()
                if let tag = tag {
                    Text(tag).font(.system(size: 11.5, weight: .medium)).foregroundColor(T.muted).padding(.horizontal, 8).padding(.vertical, 2)
                        .background(RoundedRectangle(cornerRadius: 6).fill(T.hover))
                }
            }
            .padding(.horizontal, 14).padding(.vertical, 10).frame(minHeight: 44)
            .background(RoundedRectangle(cornerRadius: 10).fill(hover ? T.surface : T.bg))
            .overlay(RoundedRectangle(cornerRadius: 10).stroke(on ? T.ink : T.line))
            .contentShape(Rectangle())
            .animation(.easeOut(duration: 0.15), value: on)
        }.buttonStyle(.plain).onHover { hover = $0 }
    }
}

private struct ModelCard: View {
    let info: ModelInfo, on: Bool, action: () -> Void
    @State private var hover = false
    var body: some View {
        Button(action: action) {
            VStack(alignment: .leading, spacing: 3) {
                HStack {
                    Text(info.name).font(.system(size: 13.5, weight: .medium)).foregroundColor(T.ink)
                    Spacer()
                    Text(info.sizeLabel).font(.system(size: 11.5)).foregroundColor(T.faint)
                }
                Text(info.blurb).font(.system(size: 12)).foregroundColor(T.muted).fixedSize(horizontal: false, vertical: true).multilineTextAlignment(.leading)
            }
            .padding(12).frame(maxWidth: .infinity, minHeight: 74, alignment: .topLeading)
            .background(RoundedRectangle(cornerRadius: 10).fill(hover ? T.surface : T.bg))
            .overlay(RoundedRectangle(cornerRadius: 10).stroke(on ? T.ink : T.line))
            .contentShape(Rectangle())
        }.buttonStyle(.plain).onHover { hover = $0 }
    }
}

private struct SwitchRow<Content: View>: View {
    @Binding var on: Bool
    @ViewBuilder let content: Content
    var body: some View {
        Button(action: { on.toggle() }) {
            HStack(alignment: .center) {
                content
                Spacer()
                ZStack(alignment: on ? .trailing : .leading) {
                    Capsule().fill(on ? T.accent : T.lineStrong).frame(width: 36, height: 20)
                    Circle().fill(Color.white).frame(width: 16, height: 16).padding(.horizontal, 2).shadow(color: .black.opacity(0.15), radius: 1, y: 1)
                }.animation(.timingCurve(0.23, 1, 0.32, 1, duration: 0.2), value: on)
            }.contentShape(Rectangle())
        }.buttonStyle(.plain)
    }
}

private struct Chip: View {
    let text: String; var size: CGFloat = 12
    var body: some View {
        Text(text).font(.system(size: size, weight: .semibold)).foregroundColor(T.ink).padding(.horizontal, 8).padding(.top, 2).padding(.bottom, 3)
            .background(RoundedRectangle(cornerRadius: 6).fill(T.keyTop)).overlay(RoundedRectangle(cornerRadius: 6).stroke(T.lineStrong))
    }
}

private struct Tip: View {
    let key: String, strong: String, rest: String
    var body: some View {
        HStack(spacing: 10) {
            Chip(text: key)
            (Text(strong).foregroundColor(T.ink) + Text(rest).foregroundColor(T.muted)).font(.system(size: 14))
        }
    }
}

private struct RecentRow: View {
    let text: String
    @State private var copied = false
    var body: some View {
        Button(action: {
            NSPasteboard.general.clearContents(); NSPasteboard.general.setString(text, forType: .string)
            copied = true; DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { copied = false }
        }) {
            HStack(alignment: .top) {
                Text(text).font(.system(size: 13)).foregroundColor(T.ink).lineLimit(2).multilineTextAlignment(.leading)
                Spacer()
                Text(copied ? "Copied" : "Copy").font(.system(size: 12)).foregroundColor(T.faint)
            }
            .padding(.horizontal, 12).padding(.vertical, 9)
            .background(RoundedRectangle(cornerRadius: 8).fill(T.surface)).overlay(RoundedRectangle(cornerRadius: 8).stroke(T.line))
            .contentShape(Rectangle())
        }.buttonStyle(.plain)
    }
}

private struct PrimaryStyle: ButtonStyle {
    func makeBody(configuration c: Configuration) -> some View {
        c.label.font(.system(size: 14, weight: .semibold)).foregroundColor(T.onSolid)
            .frame(maxWidth: .infinity).frame(height: 44)
            .background(RoundedRectangle(cornerRadius: 10).fill(T.solid).opacity(c.isPressed ? 0.86 : 1))
            .scaleEffect(c.isPressed ? 0.98 : 1).animation(.easeOut(duration: 0.1), value: c.isPressed)
    }
}

private struct GhostStyle: ButtonStyle {
    func makeBody(configuration c: Configuration) -> some View { GhostBody(c: c) }
    private struct GhostBody: View {
        let c: ButtonStyleConfiguration
        @State private var hover = false
        var body: some View {
            c.label.font(.system(size: 13, weight: .medium)).foregroundColor(T.ink).padding(.horizontal, 12).frame(height: 32)
                .background(RoundedRectangle(cornerRadius: 8).fill(hover ? T.hover : T.bg))
                .overlay(RoundedRectangle(cornerRadius: 8).stroke(hover ? T.lineStrong : T.line))
                .scaleEffect(c.isPressed ? 0.97 : 1).onHover { hover = $0 }
        }
    }
}

private struct HoverStyle: ButtonStyle {
    let radius: CGFloat
    func makeBody(configuration c: Configuration) -> some View { HoverBody(c: c, radius: radius) }
    private struct HoverBody: View {
        let c: ButtonStyleConfiguration, radius: CGFloat
        @State private var hover = false
        var body: some View { c.label.background(RoundedRectangle(cornerRadius: radius).fill(hover ? T.hover : Color.clear)).onHover { hover = $0 } }
    }
}
