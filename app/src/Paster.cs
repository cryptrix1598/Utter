using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace Utter
{
    /// <summary>
    /// Puts text where the cursor is: clipboard + Ctrl+V, then puts the user's clipboard back.
    /// Must be called on the STA UI thread.
    /// </summary>
    internal static class Paster
    {
        public static void Paste(string text)
        {
            DataObject backup = Snapshot();

            if (!TrySet(text)) { Log.Write("paste: clipboard busy"); return; }
            uint seq = Native.GetClipboardSequenceNumber();

            // Release any modifiers the user may still be holding so the app sees a clean Ctrl+V.
            var inputs = new List<Native.INPUT>();
            foreach (int vk in new[] { Keys.LeftShift, Keys.RightShift, Keys.LeftAlt, Keys.RightAlt, Keys.LeftWin, Keys.RightWin, Keys.RightCtrl })
                if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) inputs.Add(Native.Key((ushort)vk, true));
            inputs.Add(Native.Key(Keys.Ctrl, false));
            inputs.Add(Native.Key(0x56, false)); // V
            inputs.Add(Native.Key(0x56, true));
            inputs.Add(Native.Key(Keys.Ctrl, true));
            Native.Send(inputs.ToArray());

            if (backup == null) return;
            // Give the target app time to read the clipboard, then restore, unless something else changed it.
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
            t.Tick += (s, e) =>
            {
                t.Stop();
                if (Native.GetClipboardSequenceNumber() != seq) return;
                try { Clipboard.SetDataObject(backup, true); }
                catch (Exception ex) { Log.Write("clipboard restore: " + ex.Message); }
            };
            t.Start();
        }

        public static bool TrySet(string text)
        {
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true);
                    return true;
                }
                catch { Thread.Sleep(40); }
            }
            return false;
        }

        static DataObject Snapshot()
        {
            try
            {
                var src = Clipboard.GetDataObject();
                if (src == null) return null;
                var copy = new DataObject();
                int kept = 0;
                foreach (var f in src.GetFormats(false))
                {
                    try
                    {
                        var d = src.GetData(f, false);
                        if (d != null) { copy.SetData(f, d, false); kept++; }
                    }
                    catch { }
                }
                return kept > 0 ? copy : null;
            }
            catch { return null; }
        }
    }
}
