import CoreGraphics
import Foundation
// Clicks the coach's key box, presses Cmd+V, then Return.
let w = CGDisplayBounds(CGMainDisplayID()).width, src = CGEventSource(stateID: .hidSystemState)
let at = CGPoint(x: w / 2 - 60, y: Double(CommandLine.arguments[1])!)
for t in [CGEventType.leftMouseDown, .leftMouseUp] { CGEvent(mouseEventSource: src, mouseType: t, mouseCursorPosition: at, mouseButton: .left)?.post(tap: .cghidEventTap); usleep(80000) }
usleep(300000)
for (k, f) in [(CGKeyCode(9), CGEventFlags.maskCommand), (36, [])] {
    for down in [true, false] { let e = CGEvent(keyboardEventSource: src, virtualKey: k, keyDown: down); e?.flags = f; e?.post(tap: .cghidEventTap); usleep(80000) }
    usleep(300000)
}
