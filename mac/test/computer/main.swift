import AppKit
// The computer control on its own, for drive.py. Usage: computertest KEY
let key = CommandLine.arguments[1]
let control = ComputerControl(coachKey: { key }, coachUrl: { "https://aios2-cloud.vercel.app" })
let hook = KeyHook()
hook.stopComputer = { control.escape() }
control.note = { print("note:", $0) }
control.start()
print("key tap:", hook.start())
NSApplication.shared.setActivationPolicy(.accessory)
NSApplication.shared.run()
