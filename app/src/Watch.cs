using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace Utter
{
    /// <summary>
    /// Watches him do a job once, so A.T.L.A.S. can do it again: which button in which window, what he typed into which field.
    ///
    /// Only while the page asked for it and is still listening, with a note on screen the whole time, and Esc ends it.
    /// It never keeps a password or anything typed into a field that holds secrets, and it looks away in terminals
    /// and password managers. Nothing is written down here: it goes to the page and is forgotten. Same behavior as mac/Sources/Watch.swift.
    /// </summary>
    internal sealed class Watcher
    {
        /// <summary>Fields nobody should write down, whatever the app says they are.</summary>
        static readonly Regex Secret = new Regex(@"\b(pass(word|code|phrase|key)s?|pin|cvv|cvc|csc|security code|card number|credit card|account number|routing number|ssn|social security|one[- ]time|verification code|(2fa|otp|mfa)( code)?|secret|api key|token)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly Action<string> _note;
        readonly Func<string> _site;
        volatile bool _on, _ending;
        volatile int _round;
        public bool On { get { return _on; } }

        // Everything below belongs to the worker thread, except where it says so.
        BlockingCollection<Action> _work;
        readonly object _line = new object();
        readonly Queue<Dictionary<string, object>> _out = new Queue<Dictionary<string, object>>();   // under _line
        int _listener;                                    // under _line: the newest connection
        DateTime _heard;                                  // under _line: when the page last took something
        DateTime _shown, _clickAt;
        IntPtr _window;
        int _pid;
        string _app = "", _title = "";
        bool _private, _secretSaid;
        Typing _typing;
        AutomationElement _clicked;
        int _clicks;

        sealed class Typing { public AutomationElement E; public Dictionary<string, object> Where; public StringBuilder Text = new StringBuilder(); public bool Whole, Pasted, Changed; public DateTime At; }

        public Watcher(Action<string> note, Func<string> site) { _note = note; _site = site; }

        // ====================================================================== on and off

        public void Start()
        {
            // The last one may still be sending its last words.
            for (int k = 0; k < 20 && _on && _ending; k++) Thread.Sleep(25);
            if (_on) return;
            int mine = ++_round;
            _on = true; _ending = false;
            lock (_line) { _out.Clear(); _heard = DateTime.UtcNow; }
            var work = _work = new BlockingCollection<Action>();
            _shown = _clickAt = DateTime.MinValue;
            _window = IntPtr.Zero; _pid = 0; _app = _title = "";
            _private = _secretSaid = false;
            _typing = null; _clicked = null; _clicks = 0;
            new Thread(() =>
            {
                Try(Tick);
                var next = DateTime.UtcNow.AddMilliseconds(300);
                while ((_on && _round == mine) || work.Count > 0)
                {
                    Action a;
                    if (work.TryTake(out a, Math.Max(1, (int)(next - DateTime.UtcNow).TotalMilliseconds))) Try(a);
                    if (DateTime.UtcNow < next) continue;
                    if (_on && _round == mine) Try(Tick);
                    next = DateTime.UtcNow.AddMilliseconds(300);
                }
            }) { IsBackground = true, Name = "Utter watching" }.Start();
            new Thread(() => Listen(mine)) { IsBackground = true, Name = "Utter watching input", Priority = ThreadPriority.Highest }.Start();
        }

        /// <summary>From any thread, and it never waits. What he was still typing goes out first.</summary>
        public void Stop(string why)
        {
            if (!_on || _ending) return;
            _ending = true;
            Post(() =>
            {
                Try(Flush);
                Emit(new Dictionary<string, object> { { "end", why } });
                _on = false;
            });
        }

        void Post(Action a) { var w = _work; if (w != null) try { w.Add(a); } catch (InvalidOperationException) { } }

        /// <summary>Runs it on the worker and waits a moment, so the window is read before the click changes it. Windows drops a hook that takes too long.</summary>
        void Before(Action a)
        {
            var done = new ManualResetEventSlim();
            Post(() => { try { a(); } finally { done.Set(); } });
            done.Wait(220);
        }

        static void Try(Action a)
        {
            try { a(); }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            catch (COMException) { }
            catch (Exception ex) { Log.Write("watching: " + ex.GetType().Name); }   // never what he was doing
        }

        // ====================================================================== the line to the page

        /// <summary>Sends what he does down this connection, one line each, until it's over or the page hangs up.</summary>
        public void Tell(Stream page, byte[] head)
        {
            int me;
            lock (_line) { me = ++_listener; _heard = DateTime.UtcNow; }
            page.Write(head, 0, head.Length);
            var json = new JavaScriptSerializer();
            if (!_on) { Line(page, "{\"error\":\"Nobody is being watched.\"}"); return; }
            var beat = DateTime.MinValue;
            while (true)
            {
                Dictionary<string, object> next = null;
                lock (_line)
                {
                    if (_listener != me) return;
                    if (_out.Count == 0) Monitor.Wait(_line, 500);
                    if (_out.Count > 0) next = _out.Dequeue();
                }
                if (next != null)
                {
                    Line(page, json.Serialize(next));
                    if (next.ContainsKey("end")) return;
                }
                else if (!_on) return;
                else if ((DateTime.UtcNow - beat).TotalSeconds > 2) { Line(page, "{\"on\":true}"); beat = DateTime.UtcNow; }
            }
        }

        void Line(Stream page, string text)
        {
            var b = Encoding.UTF8.GetBytes(text + "\n");
            page.Write(b, 0, b.Length);   // throws once the page is gone
            page.Flush();
            lock (_line) _heard = DateTime.UtcNow;
        }

        void Emit(Dictionary<string, object> what)
        {
            if (!what.ContainsKey("end"))
            {
                if (!what.ContainsKey("app")) { what["app"] = _app; what["title"] = _title; }
                what["at"] = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds;
                // What he does on A.T.L.A.S.'s own page isn't part of the job.
                object url;
                var site = _site();
                if (site != "" && what.TryGetValue("url", out url) && url is string && ((string)url).StartsWith(site + "/atlas", StringComparison.OrdinalIgnoreCase)) return;
            }
            lock (_line)
            {
                if (_out.Count < 500 || what.ContainsKey("end")) _out.Enqueue(what);
                Monitor.PulseAll(_line);
            }
        }

        // ====================================================================== the clock

        void Tick()
        {
            bool gone;
            lock (_line) gone = (DateTime.UtcNow - _heard).TotalSeconds > 10;
            if (gone) { Stop("gone"); return; }
            Look();
            if ((DateTime.UtcNow - _shown).TotalSeconds > 2)
            {
                _shown = DateTime.UtcNow;
                _note(_private || _secretSaid ? "A.T.L.A.S. is looking away" : "A.T.L.A.S. is watching · Esc stops");
            }
            if (_private) return;
            var e = AutomationElement.FocusedElement;
            if (e == null) return;
            if (IsSecret(e)) SaySecret(); else _secretSaid = false;
            if (_typing != null && ((DateTime.UtcNow - _typing.At).TotalSeconds > 1.2 || !Same(_typing.E, e))) Flush();
        }

        /// <summary>Notices another app or window in front.</summary>
        void Look()
        {
            var h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return;
            if (h == _window && _pid != 0) { _title = ComputerControl.Title(h); return; }
            _window = h;
            ComputerControl.Front f;
            try { f = ComputerControl.InFront(); }
            catch (ComputerControl.Fail)
            {
                // A password manager, a terminal, or Windows asking for a password.
                _pid = -1;
                if (_private) return;
                Flush();
                _private = true; _typing = null;
                Emit(new Dictionary<string, object> { { "did", "private" }, { "app", "" }, { "title", "" } });
                return;
            }
            // Utter's own window, or the taskbar and the Start menu: what he opens with those says itself.
            if (f.Pid == Process.GetCurrentProcess().Id || IsShell(h, f.Process)) { Flush(); _private = true; _pid = -1; return; }
            bool moved = f.Pid != _pid || _private;
            if (moved) Flush();
            _private = false;
            _pid = f.Pid;
            _app = ComputerControl.AppName(f);
            _title = ComputerControl.Title(h);
            if (moved) { var it = new Dictionary<string, object> { { "did", "switch" } }; var url = Page(AutomationElement.FocusedElement); if (url != null) it["url"] = url; Emit(it); }
        }

        // ====================================================================== what he uses

        static bool Same(AutomationElement a, AutomationElement b) { try { return a != null && b != null && Automation.Compare(a, b); } catch { return false; } }

        static string Kind(AutomationElement e)
        {
            string k;
            var c = e.Current;
            if (c.IsPassword) return "password box";
            return ComputerControl.Roles.TryGetValue(c.ControlType, out k) ? k : "";
        }
        static string Name(AutomationElement e)
        {
            var n = ComputerControl.Clean(e.Current.Name, 110);
            return n != "" ? n : ComputerControl.Clean(e.Current.HelpText, 110);
        }
        static bool IsSecret(AutomationElement e) { return e.Current.IsPassword || (IsText(e) && Secret.IsMatch(Name(e))); }

        /// <summary>Somewhere words go. The page of a browser also calls itself a document, but nobody can type in it.</summary>
        static bool IsText(AutomationElement e)
        {
            object p;
            if (e.TryGetCurrentPattern(ValuePattern.Pattern, out p)) return !((ValuePattern)p).Current.IsReadOnly;
            var t = e.Current.ControlType;
            return t == ControlType.Edit || (t == ControlType.Document && e.TryGetCurrentPattern(TextPattern.Pattern, out p));
        }

        static string Value(AutomationElement e)
        {
            object p;
            if (e.TryGetCurrentPattern(ValuePattern.Pattern, out p)) return ((ValuePattern)p).Current.Value;
            return e.TryGetCurrentPattern(TextPattern.Pattern, out p) ? ((TextPattern)p).DocumentRange.GetText(4001) : null;
        }

        /// <summary>The address of the web page it's in, if it's in one.</summary>
        static string Page(AutomationElement e)
        {
            var w = TreeWalker.ControlViewWalker;
            for (int k = 0; e != null && k < 40; k++, e = w.GetParent(e))
            {
                object p;
                if (e.Current.ControlType != ControlType.Document || !e.TryGetCurrentPattern(ValuePattern.Pattern, out p)) continue;
                var url = ComputerControl.Address(((ValuePattern)p).Current.Value);
                if (url != null) return url;
            }
            return null;
        }

        /// <summary>What it is, and enough of what's around it to find it again when it has moved.</summary>
        static Dictionary<string, object> Describe(AutomationElement e)
        {
            var w = TreeWalker.ControlViewWalker;
            var end = DateTime.UtcNow.AddMilliseconds(140);
            List<string> near = new List<string>(), next = new List<string>(), inside = new List<string>();
            var at = e;
            for (int up = 0; up < 3 && at != null && near.Count + next.Count < 2 && DateTime.UtcNow < end; up++)
            {
                Neighbors(at, w.GetPreviousSibling, near, end);
                Neighbors(at, w.GetNextSibling, next, end);
                at = w.GetParent(at);
            }
            at = w.GetParent(e);
            for (int up = 0; up < 12 && at != null && inside.Count < 3 && DateTime.UtcNow < end; up++, at = w.GetParent(at))
            {
                var t = at.Current.ControlType;
                if (t == ControlType.Window || t == ControlType.Document) break;
                var n = ComputerControl.Clean(at.Current.Name, 80);
                if (n != "" && !inside.Contains(n)) inside.Add(n);
            }
            var it = new Dictionary<string, object> { { "kind", Kind(e) }, { "name", Name(e) }, { "near", near }, { "next", next }, { "in", inside } };
            var url = Page(e);
            if (url != null) it["url"] = url;
            return it;
        }

        static void Neighbors(AutomationElement e, Func<AutomationElement, AutomationElement> step, List<string> into, DateTime end)
        {
            var x = step(e);
            for (int k = 0; k < 6 && x != null && into.Count < 3 && DateTime.UtcNow < end; k++, x = step(x))
            {
                if (x.Current.IsPassword) continue;
                var n = Name(x);
                if (n == "") { var first = TreeWalker.ControlViewWalker.GetFirstChild(x); if (first != null && !first.Current.IsPassword) n = Name(first); }
                if (n != "" && !into.Contains(n)) into.Add(n);
            }
        }

        static Dictionary<string, object> With(Dictionary<string, object> where, string did)
        {
            var d = where == null ? new Dictionary<string, object>() : new Dictionary<string, object>(where);
            d["did"] = did;
            return d;
        }

        void SaySecret()
        {
            _typing = null;
            if (_secretSaid) return;
            _secretSaid = true;
            Emit(new Dictionary<string, object> { { "did", "secret" } });
        }

        // ====================================================================== clicks

        void Click(Native.POINT p, bool right)
        {
            Flush();
            Look();
            var e = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
            if (e == null) return;
            if (e.Current.ProcessId == Process.GetCurrentProcess().Id) return;
            // A click on a window behind this one is the first thing he does there. Its menus are windows too, but they belong to the same app.
            string app = _app, title = _title;
            var root = GetAncestor(WindowFromPoint(p), 2);
            uint owner;
            GetWindowThreadProcessId(root, out owner);
            if (root != _window && (int)owner != _pid)
            {
                var f = new ComputerControl.Front { Hwnd = root, Pid = (int)owner };
                using (var x = Process.GetProcessById(f.Pid)) f.Process = x.ProcessName;
                if (IsShell(root, f.Process)) return;
                try { ComputerControl.Allowed(f.Process); } catch (ComputerControl.Fail) { return; }
                app = ComputerControl.AppName(f);
                title = ComputerControl.Title(root);
            }
            else if (_private) return;
            // The words or the picture on a button mean the button.
            var hit = e;
            var up = e;
            for (int k = 0; k < 7 && up != null; k++, up = TreeWalker.ControlViewWalker.GetParent(up))
            {
                var kind = Kind(up);
                if (kind == "" || kind == "text" || kind == "image") continue;
                if (kind != "text box" || k == 0 || IsText(up)) hit = up;
                break;
            }
            var it = With(Describe(hit), "click");
            if (IsSecret(hit)) { SaySecret(); return; }
            if ((string)it["kind"] == "text box" && !IsText(hit)) { it["kind"] = ""; it["name"] = ""; }   // an empty spot on the page
            _clicks = Same(hit, _clicked) && (DateTime.UtcNow - _clickAt).TotalMilliseconds < GetDoubleClickTime() ? _clicks + 1 : 1;
            _clicked = hit; _clickAt = DateTime.UtcNow;
            if (_clicks > 1) it["times"] = Math.Min(3, _clicks);
            if (right) it["right"] = true;
            it["app"] = app; it["title"] = title;
            Emit(it);
        }

        static readonly HashSet<string> Shell = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "ShellExperienceHost" };
        /// <summary>The taskbar, the desktop, the Start menu and its search.</summary>
        static bool IsShell(IntPtr hwnd, string process)
        {
            if (Shell.Contains(process ?? "")) return true;
            if (!string.Equals(process, "explorer", StringComparison.OrdinalIgnoreCase)) return false;
            var c = new StringBuilder(80);
            GetClassName(hwnd, c, 80);
            return c.ToString() != "CabinetWClass" && c.ToString() != "#32770";   // folders, and the questions they ask
        }

        // ====================================================================== keys

        void Letters(string text, bool back)
        {
            if (_private) return;
            if (_typing == null)
            {
                var e = AutomationElement.FocusedElement;
                if (e == null) return;
                if (IsSecret(e)) { SaySecret(); return; }
                if (!IsText(e))
                {
                    // A letter that does something by itself, like C for a new email.
                    var name = back ? "backspace" : text == " " ? "space" : text.ToLowerInvariant();
                    if (name.Length == 1 || back || text == " ") Emit(new Dictionary<string, object> { { "did", "keys" }, { "keys", name } });
                    return;
                }
                Begin(e);
            }
            _typing.At = DateTime.UtcNow;
            _typing.Changed = true;
            if (!back) _typing.Text.Append(text);
            else if (_typing.Text.Length > 0) _typing.Text.Length--;
        }

        void Begin(AutomationElement e)
        {
            var where = Describe(e);
            if ((string)where["kind"] == "" || (string)where["kind"] == "menu") where["kind"] = "field";
            // In a small field, what's in it at the end is what he meant. In a long text only what he adds is.
            var was = Value(e);
            bool small = (string)where["kind"] != "text box";
            _typing = new Typing { E = e, Where = where, At = DateTime.UtcNow, Whole = was != null && (small || was.Trim().Length <= 1) };
        }

        /// <summary>He left the field, or paused: says what he typed.</summary>
        void Flush()
        {
            var t = _typing;
            _typing = null;
            if (t == null || !t.Changed) return;
            if (IsSecret(t.E)) { SaySecret(); return; }
            var text = t.Text.ToString();
            bool whole = false;
            if (t.Whole) { var v = Value(t.E); if (v != null && v.Length <= 4000 && (v != "" || text == "")) { text = v; whole = true; } }
            if (text.Trim() == "" && !whole) return;
            var it = With(t.Where, "type");
            it["text"] = text.Length > 4000 ? text.Substring(0, 4000) : text;
            if (whole) it["whole"] = true;
            if (t.Pasted) it["pasted"] = true;
            Emit(it);
        }

        void Special(string combo, bool paste, bool his)
        {
            if (_private) return;
            var e = AutomationElement.FocusedElement;
            if (e != null && IsSecret(e)) { SaySecret(); return; }
            bool text = e != null && IsText(e);
            if (text && Regex.IsMatch(combo, @"^(shift\+)?(up|down|left|right|home|end|delete)$")) { if (_typing != null) _typing.At = DateTime.UtcNow; else if (combo == "delete") { Begin(e); _typing.Changed = true; } return; }
            Flush();
            // Words he dictated arrive as a paste too, but they're his own.
            if (his) { var it = text ? With(Describe(e), "keys") : With(null, "keys"); it["keys"] = combo; Emit(it); }
            if (paste && text) { Begin(e); _typing.Changed = true; _typing.Pasted = his; }
        }

        // ====================================================================== the hooks

        void Listen(int mine)
        {
            Native.LowLevelKeyboardProc mouse = Mouse, keys = Keyboard;
            IntPtr a = Native.SetWindowsHookEx(14, mouse, Native.GetModuleHandle(null), 0), b = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keys, Native.GetModuleHandle(null), 0);
            if (a == IntPtr.Zero || b == IntPtr.Zero) Log.Write("watching: hook failed: " + Marshal.GetLastWin32Error());
            // A timer message wakes this loop up, so it notices when the watching ends.
            var timer = SetTimer(IntPtr.Zero, IntPtr.Zero, 200, IntPtr.Zero);
            Native.MSG msg;
            while (_on && _round == mine && Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }
            KillTimer(IntPtr.Zero, timer);
            if (a != IntPtr.Zero) Native.UnhookWindowsHookEx(a);
            if (b != IntPtr.Zero) Native.UnhookWindowsHookEx(b);
            GC.KeepAlive(mouse); GC.KeepAlive(keys);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSLLHOOKSTRUCT { public Native.POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }
        [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
        [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hwnd, IntPtr id);
        [DllImport("user32.dll")] static extern uint GetDoubleClickTime();
        [DllImport("user32.dll")] static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Native.POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint how);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder text, int max, uint flags, IntPtr layout);

        IntPtr Mouse(int code, IntPtr w, IntPtr l)
        {
            int m = w.ToInt32();
            if (code >= 0 && _on && (m == 0x0201 || m == 0x0204))   // left down, right down
            {
                var e = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
                if (e.dwExtraInfo != Native.InjectedTag) Before(() => Click(e.pt, m == 0x0204));
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        static bool Down(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

        static readonly Dictionary<int, string> Named = new Dictionary<int, string> {
            { 0x0D, "enter" }, { 0x09, "tab" }, { 0x08, "backspace" }, { 0x2E, "delete" }, { 0x26, "up" }, { 0x28, "down" }, { 0x25, "left" }, { 0x27, "right" }, { 0x24, "home" }, { 0x23, "end" }, { 0x21, "pageup" }, { 0x22, "pagedown" }, { 0x20, "space" },
            { 0xBD, "-" }, { 0xBB, "=" }, { 0xBC, "," }, { 0xBE, "." }, { 0xBF, "/" }, { 0xDB, "[" }, { 0xDD, "]" }, { 0x70, "f1" }, { 0x71, "f2" }, { 0x72, "f3" }, { 0x73, "f4" }, { 0x74, "f5" }, { 0x75, "f6" }, { 0x7A, "f11" }, { 0x7B, "f12" },
        };

        IntPtr Keyboard(int code, IntPtr w, IntPtr l)
        {
            int m = w.ToInt32();
            if (code >= 0 && _on && (m == Native.WM_KEYDOWN || m == Native.WM_SYSKEYDOWN))
            {
                var k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(Native.KBDLLHOOKSTRUCT));
                int vk = (int)k.vkCode;
                bool ctrl = Down(0x11), alt = Down(0x12), shift = Down(0x10), win = Down(0x5B) || Down(0x5C), mine = k.dwExtraInfo == Native.InjectedTag;
                if (mine) { if (vk == 0x56 && ctrl) Post(() => Special("mod+v", true, false)); }   // Utter pasting what he dictated
                else if (!Keys.IsModifier(vk) && vk != Keys.CapsLock && vk != Keys.Escape && !win && !(alt && vk == 0x09)) Key(vk, k.scanCode, ctrl, alt, shift);
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        void Key(int vk, uint scan, bool ctrl, bool alt, bool shift)
        {
            string name;
            Named.TryGetValue(vk, out name);
            // Ctrl and Alt together make letters on some keyboards.
            if (ctrl == alt && (vk == 0x20 || vk == 0x08 || name == null || name.Length == 1))
            {
                if (vk == 0x08) { Post(() => Letters("", true)); return; }
                var state = new byte[256];
                foreach (int v in new[] { 0x10, 0x11, 0x12 }) if (Down(v)) state[v] = 0x80;
                if ((GetKeyState(Keys.CapsLock) & 1) != 0) state[Keys.CapsLock] = 1;
                var text = new StringBuilder(8);
                // 4: leave accents he's in the middle of typing alone.
                int n = ToUnicodeEx((uint)vk, scan, state, text, 8, 4, GetKeyboardLayout(GetWindowThreadProcessId(Native.GetForegroundWindow(), IntPtr.Zero)));
                if (n > 0 && !char.IsControl(text[0])) { var s = text.ToString(0, n); Post(() => Letters(s, false)); return; }
            }
            if (name == null && ((vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A))) name = ((char)vk).ToString().ToLowerInvariant();
            if (name == null) return;
            var combo = (ctrl ? "mod+" : "") + (alt ? "alt+" : "") + (shift ? "shift+" : "") + name;
            // Read the field before Enter empties it.
            Before(() => Special(combo, combo == "mod+v" || combo == "mod+shift+v", true));
        }
    }
}
