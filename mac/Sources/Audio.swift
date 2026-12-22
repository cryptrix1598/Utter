import AVFoundation
import CoreAudio
import AudioToolbox
import ScreenCaptureKit

struct UtterError: LocalizedError { let message: String; var errorDescription: String? { message } }

/// Microphone capture at 16 kHz mono, the format whisper wants.
final class Recorder {
    static let rate = 16000.0
    var level: ((Float) -> Void)?
    var samples: (([Float]) -> Void)?
    private var engine: AVAudioEngine?
    private var buffer: [Float] = []
    private let lock = NSLock()
    private(set) var peak: Float = 0
    var isRunning: Bool { engine != nil }

    /// Input devices: (uid, name).
    static func devices() -> [(String, String)] {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size) == noErr else { return [] }
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size, &ids) == noErr else { return [] }
        return ids.compactMap { id in
            var a = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreams, mScope: kAudioDevicePropertyScopeInput, mElement: kAudioObjectPropertyElementMain)
            var s: UInt32 = 0
            guard AudioObjectGetPropertyDataSize(id, &a, 0, nil, &s) == noErr, s > 0 else { return nil }
            return (string(id, kAudioDevicePropertyDeviceUID), string(id, kAudioObjectPropertyName))
        }
    }

    private static func string(_ id: AudioDeviceID, _ sel: AudioObjectPropertySelector) -> String {
        var a = AudioObjectPropertyAddress(mSelector: sel, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var v: Unmanaged<CFString>?
        var s = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(id, &a, 0, nil, &s, &v) == noErr, let r = v else { return "" }
        return r.takeRetainedValue() as String
    }

    private static func deviceID(uid: String) -> AudioDeviceID? {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size)
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
        AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size, &ids)
        return ids.first { string($0, kAudioDevicePropertyDeviceUID) == uid }
    }

    func start(deviceUID: String) throws {
        if engine != nil { return }
        lock.lock(); buffer.removeAll(keepingCapacity: true); peak = 0; lock.unlock()
        let e = AVAudioEngine()
        let input = e.inputNode
        if !deviceUID.isEmpty, var id = Recorder.deviceID(uid: deviceUID), let unit = input.audioUnit {
            AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &id, UInt32(MemoryLayout<AudioDeviceID>.size))
        }
        let inFmt = input.outputFormat(forBus: 0)
        guard inFmt.sampleRate > 0, inFmt.channelCount > 0 else { throw UtterError(message: "No microphone found") }
        let outFmt = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: Recorder.rate, channels: 1, interleaved: false)!
        guard let conv = AVAudioConverter(from: inFmt, to: outFmt) else { throw UtterError(message: "Microphone unavailable") }
        input.installTap(onBus: 0, bufferSize: 1024, format: inFmt) { [weak self] buf, _ in
            let cap = AVAudioFrameCount(Double(buf.frameLength) * Recorder.rate / inFmt.sampleRate) + 64
            guard let out = AVAudioPCMBuffer(pcmFormat: outFmt, frameCapacity: cap) else { return }
            var fed = false
            var err: NSError?
            conv.convert(to: out, error: &err) { _, status in
                if fed { status.pointee = .noDataNow; return nil }
                fed = true; status.pointee = .haveData; return buf
            }
            guard let p = out.floatChannelData?[0], out.frameLength > 0 else { return }
            self?.consume(Array(UnsafeBufferPointer(start: p, count: Int(out.frameLength))))
        }
        e.prepare()
        do { try e.start() } catch { input.removeTap(onBus: 0); throw UtterError(message: "Microphone unavailable") }
        engine = e
    }

    /// Stops and returns everything recorded.
    @discardableResult
    func stop() -> [Float] {
        guard let e = engine else { return [] }
        e.inputNode.removeTap(onBus: 0)
        e.stop()
        engine = nil
        lock.lock(); defer { lock.unlock() }
        return buffer
    }

    private func consume(_ s: [Float]) {
        var sum: Float = 0
        for v in s { sum += v * v }
        let rms = (sum / Float(max(1, s.count))).squareRoot()
        lock.lock()
        if rms > peak { peak = rms }
        if buffer.count < Int(Recorder.rate) * 600 { buffer.append(contentsOf: s) }
        lock.unlock()
        let db = 20 * log10(max(rms, 1e-6))
        level?(max(0, min(1, (db + 55) / 45)))
        samples?(s)
    }

    /// Pads so whisper always sees at least ~1.2 s, plus a little trailing silence.
    static func padded(_ pcm: [Float]) -> [Float] {
        let tail = Int(rate) / 4, minLen = Int(rate * 1.2)
        var f = pcm
        f.append(contentsOf: [Float](repeating: 0, count: max(tail, minLen - pcm.count)))
        return f
    }
}

/// What the Mac is playing (the other side of a Zoom or Meet call), or just one app, via ScreenCaptureKit.
/// Needs Screen Recording permission. Nothing is stored.
final class SystemAudio: NSObject, SCStreamOutput, SCStreamDelegate {
    var samples: (([Float]) -> Void)?
    /// macOS ended it, for example because the permission was taken away.
    var ended: (() -> Void)?
    private let only: String?
    private var stream: SCStream?
    private let queue = DispatchQueue(label: "utter.systemaudio")

    /// `only` is the start of an app's bundle ID. Without it, everything the Mac plays.
    init(only: String? = nil) { self.only = only }

    func start() async throws {
        if stream != nil { return }
        let content: SCShareableContent
        // A hidden app has no window on screen, but it can still be playing.
        do { content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: only == nil) }
        catch { throw UtterError(message: "Allow Screen Recording for Utter to hear the call") }
        guard let display = content.displays.first else { throw UtterError(message: "No display found") }
        let filter: SCContentFilter
        if let id = only {
            let apps = content.applications.filter { $0.bundleIdentifier.hasPrefix(id) }
            guard !apps.isEmpty else { throw UtterError(message: "\(id) isn’t open") }
            filter = SCContentFilter(display: display, including: apps, exceptingWindows: [])
        } else { filter = SCContentFilter(display: display, excludingApplications: [], exceptingWindows: []) }
        let cfg = SCStreamConfiguration()
        cfg.capturesAudio = true
        cfg.excludesCurrentProcessAudio = true
        cfg.sampleRate = 16000
        cfg.channelCount = 1
        cfg.width = 2; cfg.height = 2
        cfg.minimumFrameInterval = CMTime(value: 1, timescale: 1)
        let s = SCStream(filter: filter, configuration: cfg, delegate: self)
        try s.addStreamOutput(self, type: .audio, sampleHandlerQueue: queue)
        try await s.startCapture()
        stream = s
    }

    func stop() {
        guard let s = stream else { return }
        stream = nil
        s.stopCapture { _ in }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sb: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .audio, sb.isValid else { return }
        var abl = AudioBufferList()
        var block: CMBlockBuffer?
        let st = CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(sb, bufferListSizeNeededOut: nil, bufferListOut: &abl,
                                                                         bufferListSize: MemoryLayout<AudioBufferList>.size, blockBufferAllocator: nil,
                                                                         blockBufferMemoryAllocator: nil, flags: 0, blockBufferOut: &block)
        guard st == noErr, let data = abl.mBuffers.mData else { return }
        let n = Int(abl.mBuffers.mDataByteSize) / MemoryLayout<Float>.size
        samples?(Array(UnsafeBufferPointer(start: data.assumingMemoryBound(to: Float.self), count: n)))
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) { Log.write("system audio stopped: \(error.localizedDescription)"); self.stream = nil; ended?() }
}
