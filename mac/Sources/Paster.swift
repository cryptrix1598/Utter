import AppKit

/// Types text by pasting it (Cmd+V) and putting the clipboard back afterwards.
enum Paster {
    static let tag: Int64 = 0x5554_5452   // marks our own key events so the hook ignores them

    static func paste(_ text: String) {
        let pb = NSPasteboard.general
        let saved = pb.pasteboardItems?.map { item -> NSPasteboardItem in
            let copy = NSPasteboardItem()
            for t in item.types { if let d = item.data(forType: t) { copy.setData(d, forType: t) } }
            return copy
        } ?? []
        pb.clearContents()
        pb.setString(text, forType: .string)
        let src = CGEventSource(stateID: .combinedSessionState)
        src?.userData = tag
        for down in [true, false] {
            let e = CGEvent(keyboardEventSource: src, virtualKey: 9 /* V */, keyDown: down)
            e?.flags = .maskCommand
            e?.post(tap: .cghidEventTap)
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) {
            guard pb.string(forType: .string) == text else { return }
            pb.clearContents()
            if !saved.isEmpty { pb.writeObjects(saved) }
        }
    }
}
