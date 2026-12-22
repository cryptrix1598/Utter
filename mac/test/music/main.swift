import AppKit
import AVFoundation

// A pretend Spotify for test.py: it answers the same requests and plays a low note while a "song" is on.
let engine = AVAudioEngine(), tone = AVAudioPlayerNode()
var volume = 80, state = "kPSS", began = Date(), song = ""

func code(_ s: String) -> NSNumber { NSNumber(value: s.utf8.reduce(UInt32(0)) { $0 << 8 | UInt32($1) }) }
func sound(_ on: Bool) {
    if !engine.isRunning {
        let f = AVAudioFormat(standardFormatWithSampleRate: 44100, channels: 1)!
        engine.attach(tone)
        engine.connect(tone, to: engine.mainMixerNode, format: f)
        let b = AVAudioPCMBuffer(pcmFormat: f, frameCapacity: 44100)!
        b.frameLength = 44100
        for i in 0..<44100 { b.floatChannelData![0][i] = 0.6 * sin(2 * .pi * 100 * Float(i) / 44100) }
        do { try engine.start() } catch { return print("no sound on this machine: \(error)") }
        tone.scheduleBuffer(b, at: nil, options: .loops)
    }
    engine.mainMixerNode.outputVolume = Float(volume) / 100
    if on { tone.play() } else { tone.pause() }
}

@objc(FakeTrack) final class FakeTrack: NSObject {
    @objc var name: String { song }
    @objc var artist: String { "Test Artist" }
    @objc var duration: NSNumber { 200_000 }
    override var objectSpecifier: NSScriptObjectSpecifier? {
        NSPropertySpecifier(containerClassDescription: NSApp.classDescription as! NSScriptClassDescription, containerSpecifier: nil, key: "fakeTrack")
    }
}
let track = FakeTrack()

extension NSApplication {
    @objc var fakeTrack: FakeTrack { track }
    @objc var fakeState: NSNumber { code(state) }
    @objc var fakePosition: NSNumber { NSNumber(value: state == "kPSP" ? Date().timeIntervalSince(began) : 0) }
    @objc var fakeVolume: NSNumber { get { NSNumber(value: volume) } set { volume = newValue.intValue; engine.mainMixerNode.outputVolume = Float(volume) / 100 } }
}
@objc(PlayTrack) final class PlayTrack: NSScriptCommand {
    override func performDefaultImplementation() -> Any? {
        song = "Song " + String((directParameter as? String ?? "").suffix(4))
        state = "kPSP"; began = Date(); sound(true)
        return nil
    }
}
@objc(PlayCommand) final class PlayCommand: NSScriptCommand { override func performDefaultImplementation() -> Any? { state = "kPSP"; sound(true); return nil } }
@objc(PauseCommand) final class PauseCommand: NSScriptCommand { override func performDefaultImplementation() -> Any? { state = "kPSp"; sound(false); return nil } }

_ = NSApplication.shared
NSApp.setActivationPolicy(.regular)
let w = NSWindow(contentRect: NSRect(x: 80, y: 80, width: 320, height: 160), styleMask: [.titled, .miniaturizable], backing: .buffered, defer: false)
w.title = "Spotify"
w.orderFront(nil)
NSApp.run()
