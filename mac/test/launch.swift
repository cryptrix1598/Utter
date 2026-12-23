import AppKit
import ApplicationServices
// Watches a freshly opened Utter for 9 s: when its window shows, and whether it answers.
let began = Date()
var window = -1.0, frozen = 0, asked = 0
while Date().timeIntervalSince(began) < 9 {
    if let app = NSRunningApplication.runningApplications(withBundleIdentifier: "app.utter.mac").first {
        let list = CGWindowListCopyWindowInfo(.optionOnScreenOnly, kCGNullWindowID) as? [[String: Any]] ?? []
        if window < 0, list.contains(where: { ($0["kCGWindowOwnerPID"] as? Int32) == app.processIdentifier && ($0["kCGWindowLayer"] as? Int) == 0 }) { window = Date().timeIntervalSince(began) }
        let ax = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(ax, 1)
        var v: CFTypeRef?
        let sent = Date()
        let silent = AXUIElementCopyAttributeValue(ax, kAXWindowsAttribute as CFString, &v) == .cannotComplete
        asked += 1
        // An app that's still starting says no at once. A frozen one leaves you waiting the whole second.
        if silent { print(String(format: "  no answer at %.1fs, after waiting %.2fs", sent.timeIntervalSince(began), Date().timeIntervalSince(sent))) }
        if silent && Date().timeIntervalSince(sent) > 0.5 { frozen += 1 }
    }
    usleep(150_000)
    RunLoop.current.run(until: Date())
}
print("window=\(window < 0 ? "never" : String(format: "%.1fs", window)) frozen=\(frozen)/\(asked)")
let good = window >= 0 && window < 4 && frozen == 0
exit(CommandLine.arguments.contains("--must") && !good ? 1 : 0)
