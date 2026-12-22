import AppKit
import ApplicationServices
import Carbon

/// Mac key codes, names, and the global key tap (needs Accessibility permission).
enum Keys {
    static let rightOption = 61, rightCommand = 54, rightControl = 62, rightShift = 60
    static let leftOption = 58, leftCommand = 55, leftControl = 59, leftShift = 56, capsLock = 57, fn = 63, escape = 53

    /// Device-specific modifier bits in CGEventFlags, so left and right are told apart.
    static let mask: [Int: UInt64] = [
        61: 0x40, 58: 0x20, 54: 0x10, 55: 0x08, 60: 0x04, 56: 0x02, 62: 0x2000, 59: 0x01, 57: 0x10000, 63: 0x800000,
    ]
    static func isModifier(_ k: Int) -> Bool { mask[k] != nil }

    static let names: [Int: String] = [
        61: "Right Option", 58: "Left Option", 54: "Right Command", 55: "Left Command", 60: "Right Shift", 56: "Left Shift",
        62: "Right Control", 59: "Left Control", 57: "Caps Lock", 63: "Fn", 53: "Esc", 49: "Space", 36: "Return", 48: "Tab", 51: "Delete",
        122: "F1", 120: "F2", 99: "F3", 118: "F4", 96: "F5", 97: "F6", 98: "F7", 100: "F8", 101: "F9", 109: "F10", 103: "F11", 111: "F12",
        105: "F13", 107: "F14", 113: "F15", 106: "F16", 64: "F17", 79: "F18", 80: "F19", 123: "Left", 124: "Right", 125: "Down", 126: "Up",
    ]
    static func name(_ k: Int) -> String {
        if let n = names[k] { return n }
        if let src = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue(),
           let raw = TISGetInputSourceProperty(src, kTISPropertyUnicodeKeyLayoutData) {
            let data = Unmanaged<CFData>.fromOpaque(raw).takeUnretainedValue() as Data
            var dead: UInt32 = 0, len = 0
            var chars = [UniChar](repeating: 0, count: 4)
            let ok = data.withUnsafeBytes { p -> Bool in
                guard let layout = p.baseAddress?.assumingMemoryBound(to: UCKeyboardLayout.self) else { return false }
                return UCKeyTranslate(layout, UInt16(k), UInt16(kUCKeyActionDisplay), 0, UInt32(LMGetKbdType()), OptionBits(kUCKeyTranslateNoDeadKeysBit), &dead, 4, &len, &chars) == noErr
            }
            if ok && len > 0 { return String(utf16CodeUnits: chars, count: len).uppercased() }
        }
        return "Key \(k)"
    }
}

/// Global keyboard tap on the main run loop. Mirrors the Windows hook: hold or tap the
/// dictation key, Esc cancels, and a clean tap of Right Shift opens the live coach.
final class KeyHook {
    var hotkey = Keys.rightOption
    var swallowEscape = false
    var capturing = false
    var coachEnabled = true
    var pressed: (() -> Void)?, released: (() -> Void)?, chord: (() -> Void)?, escape: (() -> Void)?, coachTapped: (() -> Void)?
    var captured: ((Int) -> Void)?
    /// Stops A.T.L.A.S. when he's using the computer. True when there was something to stop.
    var stopComputer: (() -> Bool)?
    private(set) var hotDown = false
    private var tap: CFMachPort?
    private var coachDown = false, coachClean = false, coachAt: CGEventTimestamp = 0
    private var swallowUpOf = -1

    static var trusted: Bool { AXIsProcessTrusted() }
    static func askForAccess() {
        let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(opts)
    }

    var running: Bool { tap != nil }

    @discardableResult
    func start() -> Bool {
        if tap != nil { return true }
        let types: [CGEventType] = [.keyDown, .keyUp, .flagsChanged]
        let mask = types.reduce(CGEventMask(0)) { $0 | (CGEventMask(1) << $1.rawValue) }
        guard let t = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .headInsertEventTap, options: .defaultTap, eventsOfInterest: mask,
                                        callback: { _, type, event, refcon in
                                            let me = Unmanaged<KeyHook>.fromOpaque(refcon!).takeUnretainedValue()
                                            return me.handle(type, event)
                                        }, userInfo: Unmanaged.passUnretained(self).toOpaque()) else { return false }
        tap = t
        CFRunLoopAddSource(CFRunLoopGetMain(), CFMachPortCreateRunLoopSource(nil, t, 0), .commonModes)
        CGEvent.tapEnable(tap: t, enable: true)
        return true
    }

    func forceRelease() { hotDown = false }

    private func handle(_ type: CGEventType, _ e: CGEvent) -> Unmanaged<CGEvent>? {
        let pass = Unmanaged.passUnretained(e)
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput { if let t = tap { CGEvent.tapEnable(tap: t, enable: true) }; return pass }
        if e.getIntegerValueField(.eventSourceUserData) == Paster.tag { return pass }
        let k = Int(e.getIntegerValueField(.keyboardEventKeycode))
        var down = false, up = false
        if type == .flagsChanged {
            guard let m = Keys.mask[k] else { return pass }
            if k == Keys.capsLock { down = true; up = false }   // Caps Lock reports one event per press
            else { let on = (e.flags.rawValue & m) != 0; down = on; up = !on }
        } else {
            down = type == .keyDown; up = type == .keyUp
            if down && e.getIntegerValueField(.keyboardEventAutorepeat) != 0 {
                return (k == hotkey && !Keys.isModifier(k)) ? nil : pass
            }
        }

        if capturing && down { capturing = false; swallowUpOf = k; captured?(k); return Keys.isModifier(k) ? pass : nil }
        if up && k == swallowUpOf { swallowUpOf = -1; return Keys.isModifier(k) ? pass : nil }

        if coachEnabled && hotkey != Keys.rightShift {
            if k == Keys.rightShift {
                if down && !coachDown { coachDown = true; coachClean = true; coachAt = e.timestamp }
                else if up && coachDown {
                    coachDown = false
                    if coachClean && e.timestamp &- coachAt < 400_000_000 { coachTapped?() }
                }
            } else if down && coachDown { coachClean = false }
        }

        if k == hotkey {
            if k == Keys.capsLock {
                // Caps Lock can't be held: every press toggles, like a tap.
                pressed?(); released?(); return pass
            }
            if down && !hotDown { hotDown = true; pressed?() }
            else if up && hotDown { hotDown = false; released?() }
            return Keys.isModifier(k) ? pass : nil
        }
        if down {
            if k == Keys.escape && stopComputer?() == true { swallowUpOf = k; return nil }
            if k == Keys.escape && swallowEscape { escape?(); return nil }
            if hotDown && Keys.isModifier(hotkey) { chord?() }
        }
        return pass
    }
}
