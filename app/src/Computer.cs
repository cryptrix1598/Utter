using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace Utter
{
    /// <summary>
    /// Lets A.T.L.A.S., a page in AIOS2, use this PC: look at the window in front, click, type, scroll, open things.
    ///
    /// It only listens on this computer, only answers AIOS2's own web address, and only with a key made from the
    /// coach key. The page has to switch it on first, and Esc stops a job at once. It never types into password
    /// boxes and stays out of terminals and password managers. Same behavior as mac/Sources/Computer.swift.
    /// </summary>
    internal sealed class ComputerControl : IDisposable
    {
        public const int Port = 47600;

        internal sealed class Fail : Exception
        {
            public readonly bool Stopped;
            public Fail(string text, bool stopped = false) : base(text) { Stopped = stopped; }
        }

        /// <summary>Shows a short note on screen. Called from any thread.</summary>
        public Action<string> Note;

        readonly Func<string> _coachKey, _coachUrl;
        readonly object _turn = new object();   // one action at a time
        readonly Music _music = new Music();
        readonly Watcher _watch;
        TcpListener _listener;
        volatile bool _on, _working, _stopped;
        DateTime _seen = DateTime.MinValue, _shown = DateTime.MinValue;
        List<AutomationElement> _items = new List<AutomationElement>();
        Front _looked;   // the window those items are in

        public ComputerControl(Func<string> coachKey, Func<string> coachUrl) { _coachKey = coachKey; _coachUrl = coachUrl; _watch = new Watcher(Say, Origin); }

        /// <summary>Esc was pressed. True when it stopped a job, or the watching, so nothing else should react to the key.</summary>
        public bool Escape()
        {
            if (_watch.On) { _watch.Stop("esc"); Say("A.T.L.A.S. stopped watching"); return true; }
            if (!_working || _stopped) return false;
            _stopped = true;
            Say("A.T.L.A.S. stopped");
            return true;
        }

        void Say(string text) { var n = Note; if (n != null) n(text); }

        // ====================================================================== the local door

        public void Start()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Start();
            }
            catch (Exception ex) { Log.Write("computer: can't listen: " + ex.Message); return; }
            new Thread(() =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = _listener.AcceptTcpClient(); } catch { return; }
                    Task.Run(() => { using (c) { try { Serve(c); } catch (Exception ex) { Log.Write("computer: " + ex.Message); } } });
                }
            }) { IsBackground = true, Name = "Utter computer" }.Start();
        }

        public void Dispose() { _watch.Stop("off"); try { if (_listener != null) _listener.Stop(); } catch { } }

        void Serve(TcpClient c)
        {
            c.ReceiveTimeout = c.SendTimeout = 8000;
            var s = c.GetStream();
            var data = new List<byte>();
            var buf = new byte[8192];
            int cut = -1, length = 0;
            string[] lines = null;
            var head = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                int n = s.Read(buf, 0, buf.Length);
                if (n <= 0) return;
                data.AddRange(buf.Take(n));
                if (data.Count > 200000) return;
                if (cut < 0)
                {
                    for (int i = 3; i < data.Count && cut < 0; i++) if (data[i] == 10 && data[i - 1] == 13 && data[i - 2] == 10 && data[i - 3] == 13) cut = i + 1;
                    if (cut < 0) continue;
                    lines = Encoding.UTF8.GetString(data.GetRange(0, cut).ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
                    foreach (var l in lines.Skip(1)) { int k = l.IndexOf(':'); if (k > 0) head[l.Substring(0, k)] = l.Substring(k + 1).Trim(); }
                    string len; if (head.TryGetValue("content-length", out len) && (!int.TryParse(len, out length) || length < 0 || length > 100000)) return;
                }
                if (data.Count >= cut + length) break;
            }
            int code; Dictionary<string, object> json, music;
            lock (_turn) code = Answer(lines[0].Split(' ')[0], head, Encoding.UTF8.GetString(data.GetRange(cut, length).ToArray()), out json, out music);
            if (music != null && Str(music, "do") == "watched") { _watch.Tell(s, Head(200, "application/x-ndjson")); return; }
            if (music != null)
            {
                // Music needs the switch on, but it isn't a job: nothing is clicked or typed.
                if (Str(music, "do") == "hear") { _music.Hear(s, Head(200, "application/x-ndjson")); return; }
                try { json = _music.Run(Str(music, "do"), music); json["ok"] = true; }
                catch (Fail e) { json = Bad(e.Message); }
                catch (Exception e) { Log.Write("music: " + e); json = Bad(e.Message); }
            }
            var body = json == null ? new byte[0] : Encoding.UTF8.GetBytes(new JavaScriptSerializer { MaxJsonLength = 4000000 }.Serialize(json));
            var hb = Head(code, "application/json\r\nContent-Length: " + body.Length);
            s.Write(hb, 0, hb.Length);
            s.Write(body, 0, body.Length);
            s.Flush();
        }

        byte[] Head(int code, string kind)
        {
            var h = "HTTP/1.1 " + code + (code < 300 ? " OK" : " No") + "\r\nContent-Type: " + kind + "\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n";
            if (code != 403)
                h += "Access-Control-Allow-Origin: " + Origin() + "\r\nVary: Origin\r\nAccess-Control-Allow-Methods: POST\r\nAccess-Control-Allow-Headers: content-type, x-atlas-key\r\n"
                   + "Access-Control-Allow-Private-Network: true\r\nAccess-Control-Allow-Local-Network: true\r\nAccess-Control-Max-Age: 600\r\n";
            return Encoding.ASCII.GetBytes(h + "\r\n");
        }

        string Origin()
        {
            Uri u;
            return Uri.TryCreate(_coachUrl(), UriKind.Absolute, out u) ? u.GetLeftPart(UriPartial.Authority) : "";
        }

        static string Get(Dictionary<string, string> h, string k) { string v; return h.TryGetValue(k, out v) ? v : ""; }

        /// <summary>`music` is set when it's a request for the music, or for what he's doing, which are answered outside the lock.</summary>
        int Answer(string method, Dictionary<string, string> head, string body, out Dictionary<string, object> json, out Dictionary<string, object> music)
        {
            json = music = null;
            // Only AIOS2's page, and only by this address: other sites can't talk to it, even through a fake domain.
            var origin = Origin();
            if (Get(head, "host") != "127.0.0.1:" + Port || origin == "" || Get(head, "origin") != origin) return 403;
            if (method == "OPTIONS") return 204;
            if (method != "POST") return 405;
            var secret = _coachKey() ?? "";
            if (secret == "") { json = Bad("no key"); return 401; }
            string want;
            using (var mac = new HMACSHA256(Encoding.UTF8.GetBytes(secret))) want = string.Concat(mac.ComputeHash(Encoding.UTF8.GetBytes("atlas-computer-v1")).Select(b => b.ToString("x2")));
            if (!Same(want, Get(head, "x-atlas-key"))) { json = Bad("wrong key"); return 401; }
            Dictionary<string, object> a = null;
            try { a = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(body); } catch { }
            if (a == null || !(Val(a, "do") is string)) { json = Bad("bad request"); return 400; }
            if (Music.Words.Contains(Str(a, "do")) || Str(a, "do") == "watched")
            {
                Fresh();
                if (_on) music = a; else json = Bad("The computer switch is off.");
                return 200;
            }
            try
            {
                json = Run((string)Val(a, "do"), a);
                json["ok"] = true;
            }
            catch (Fail e) { json = Bad(e.Message); json["stopped"] = e.Stopped; }
            catch (Exception e) { Log.Write("computer: " + e); json = Bad(e.Message); }
            return 200;
        }

        static Dictionary<string, object> Bad(string why) { return new Dictionary<string, object> { { "ok", false }, { "error", why } }; }
        static object Val(Dictionary<string, object> a, string k) { object v; return a.TryGetValue(k, out v) ? v : null; }
        static string Str(Dictionary<string, object> a, string k) { return Val(a, k) as string ?? ""; }
        static bool Same(string a, string b)
        {
            if (a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        // ====================================================================== what he can do

        /// <summary>The page checks in while the switch is on. If it goes quiet, the switch goes off.</summary>
        void Fresh()
        {
            if (_on && (DateTime.UtcNow - _seen).TotalSeconds > 90) { _on = false; _working = false; _music.Quiet(); _watch.Stop("off"); }
            _seen = DateTime.UtcNow;
        }

        Dictionary<string, object> Run(string what, Dictionary<string, object> a)
        {
            var none = new Dictionary<string, object>();
            Fresh();
            switch (what)
            {
                case "on": _on = true; return new Dictionary<string, object> { { "os", "windows" }, { "allowed", true } };
                case "off": _on = false; _working = false; _items.Clear(); _music.Quiet(); _watch.Stop("off"); return none;
                case "ping": return new Dictionary<string, object> { { "on", _on } };
            }
            if (!_on) throw new Fail("The computer switch is off.");
            switch (what)
            {
                case "watch":
                    if (_working) throw new Fail("One thing at a time: he’s using the computer right now.");
                    _watch.Start();
                    return none;
                case "unwatch": _watch.Stop("done"); return none;
                case "begin": _watch.Stop("done"); _stopped = false; _working = true; _shown = DateTime.MinValue; Tell(); return none;
                case "end": _working = false; _items.Clear(); _looked = new Front(); return none;
            }
            Going();
            Tell();
            switch (what)
            {
                case "see": return See();
                case "open": Open(a); break;
                case "switch": Switch(a); break;
                case "click": Click(a); break;
                case "type": Type(Str(a, "text")); break;
                case "keys": Combo(Str(a, "keys")); break;
                case "scroll": Scroll(a); break;
                default: throw new Fail("Unknown action.");
            }
            Going();
            return none;
        }

        void Going()
        {
            if (_stopped) throw new Fail("Stopped with Esc.", true);
            if (!_working) throw new Fail("No job is running.", true);
        }

        void Tell()
        {
            if ((DateTime.UtcNow - _shown).TotalSeconds < 2) return;
            _shown = DateTime.UtcNow;
            Say("A.T.L.A.S. is driving · Esc stops");
        }

        static readonly string[] OffLimits = {
            "cmd", "powershell", "powershell_ise", "pwsh", "windowsterminal", "openconsole", "conhost", "wsl", "wslhost", "ubuntu", "mintty", "git-bash", "alacritty", "wezterm-gui", "hyper", "warp", "putty",
            "regedit", "mmc", "wscript", "cscript", "mshta", "1password", "bitwarden", "keepass", "keepassxc", "lastpass", "dashlane",
        };
        static readonly string[] Prompts = { "consent", "credentialuibroker", "logonui", "lockapp" };
        internal static void Allowed(string process)
        {
            if (Prompts.Contains((process ?? "").ToLowerInvariant())) throw new Fail("Windows is asking for permission or a password. Only its owner can answer that.");
            if (OffLimits.Contains((process ?? "").ToLowerInvariant())) throw new Fail("That app is off limits: terminals, script editors and password managers are yours alone.");
        }

        internal struct Front { public IntPtr Hwnd; public int Pid; public string Process; }

        internal static Front InFront()
        {
            var f = new Front { Hwnd = Native.GetForegroundWindow() };
            if (f.Hwnd == IntPtr.Zero) throw new Fail("No app is in front.");
            uint pid;
            GetWindowThreadProcessId(f.Hwnd, out pid);
            f.Pid = (int)pid;
            try { using (var p = Process.GetProcessById(f.Pid)) f.Process = p.ProcessName; } catch { f.Process = ""; }
            // A console window belongs to the program inside it, so go by the kind of window as well.
            var cls = new StringBuilder(80);
            GetClassName(f.Hwnd, cls, 80);
            if (cls.ToString() == "ConsoleWindowClass" || cls.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS") Allowed("cmd");
            Allowed(f.Process);
            return f;
        }

        // ====================================================================== seeing

        internal static readonly Dictionary<ControlType, string> Roles = new Dictionary<ControlType, string> {
            { ControlType.Button, "button" }, { ControlType.SplitButton, "button" }, { ControlType.Hyperlink, "link" }, { ControlType.Edit, "field" }, { ControlType.Document, "text box" }, { ControlType.ComboBox, "menu" },
            { ControlType.CheckBox, "checkbox" }, { ControlType.RadioButton, "option" }, { ControlType.TabItem, "option" }, { ControlType.MenuItem, "menu item" }, { ControlType.Slider, "slider" },
            { ControlType.ListItem, "row" }, { ControlType.TreeItem, "row" }, { ControlType.DataItem, "row" }, { ControlType.Text, "text" }, { ControlType.Image, "image" },
        };

        static CacheRequest Ask()
        {
            var r = new CacheRequest { TreeFilter = Automation.ControlViewCondition, AutomationElementMode = AutomationElementMode.Full, TreeScope = TreeScope.Element };
            foreach (var p in new AutomationProperty[] { AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.BoundingRectangleProperty, AutomationElement.IsEnabledProperty,
                AutomationElement.IsPasswordProperty, AutomationElement.HasKeyboardFocusProperty, AutomationElement.HelpTextProperty, ValuePattern.ValueProperty }) r.Add(p);
            return r;
        }

        Dictionary<string, object> See()
        {
            var f = InFront();
            // A frozen app must not freeze him too.
            var job = Task.Run(() => Look(f));
            if (!job.Wait(9000)) throw new Fail("That app isn’t answering.");
            var r = job.Result;
            if (((List<object>)r["items"]).Count < 12)
            {
                // Browsers start describing the page only once someone asks.
                Thread.Sleep(700);
                job = Task.Run(() => Look(f));
                if (job.Wait(9000)) r = job.Result;
            }
            return r;
        }

        Dictionary<string, object> Look(Front f)
        {
            var window = AutomationElement.FromHandle(f.Hwnd);
            var area = window.Current.BoundingRectangle;
            var wanted = new AndCondition(new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                new OrCondition(Roles.Keys.Select(k => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, k)).ToArray()));
            var found = new List<AutomationElement>();
            using (Ask().Activate())
            {
                // Open menus and pop-ups are windows of their own, so they come first.
                try
                {
                    foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, f.Pid)))
                        if (found.Count < 60 && w.Cached.ControlType != ControlType.Window && !w.Equals(window) && !w.Cached.BoundingRectangle.IsEmpty)
                            found.AddRange(w.FindAll(TreeScope.Descendants, wanted).Cast<AutomationElement>().Take(60));
                }
                catch (ElementNotAvailableException) { }
                found.AddRange(window.FindAll(TreeScope.Descendants, wanted).Cast<AutomationElement>());
            }
            var items = new List<AutomationElement>();
            var list = new List<object>();
            int texts = 0;
            string last = null, url = null;
            foreach (var e in found)
            {
                if (items.Count >= 170) break;
                try
                {
                    var c = e.Cached;
                    var r = c.BoundingRectangle;
                    if (r.IsEmpty || r.Width <= 2 || r.Height <= 2) continue;
                    // A web page says its own address as its value.
                    if (url == null && c.ControlType == ControlType.Document) url = Address(e.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string);
                    string kind = Roles[c.ControlType], name = Clean(c.Name, 110);
                    bool plain = kind == "text" || kind == "image", field = kind == "field" || kind == "text box";
                    if (name == "" && !plain) name = Clean(c.HelpText, 110);
                    if (plain && (name == "" || texts >= 70 || name == last)) continue;
                    if (kind == "row" && name == "") continue;
                    if (plain) texts++;
                    last = name;
                    var it = new Dictionary<string, object> {
                        { "i", items.Count }, { "role", c.IsPassword ? "password box" : kind }, { "name", name },
                        { "x", (int)((r.X + r.Width / 2 - area.X) / Math.Max(1, area.Width) * 100) }, { "y", (int)((r.Y + r.Height / 2 - area.Y) / Math.Max(1, area.Height) * 100) },
                    };
                    if (c.IsPassword) it["value"] = "(hidden)";
                    else if (!plain)
                    {
                        var v = Clean(e.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string, 300);
                        object tp;
                        if (v == "" && field && e.TryGetCurrentPattern(TextPattern.Pattern, out tp)) v = Clean(((TextPattern)tp).DocumentRange.GetText(300), 300);
                        if (v != "" && v != name) it["value"] = v;
                    }
                    if (!c.IsEnabled) it["off"] = true;
                    if (c.HasKeyboardFocus) it["focused"] = true;
                    items.Add(e);
                    list.Add(it);
                }
                catch (ElementNotAvailableException) { }
                catch (InvalidOperationException) { }
                catch (COMException) { }
            }
            _items = items;
            _looked = f;
            var seen = new Dictionary<string, object> { { "app", AppName(f) }, { "title", Clean(window.Current.Name, 140) }, { "items", list } };
            if (url != null) seen["url"] = url;
            return seen;
        }

        internal static string AppName(Front f)
        {
            // Store apps all run inside the same frame, so theirs is the name on the window.
            if (string.Equals(f.Process, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) { var t = Title(f.Hwnd); if (t != "") return Clean(t, 60); }
            string app = f.Process;
            try { using (var p = Process.GetProcessById(f.Pid)) app = Clean(p.MainModule.FileVersionInfo.FileDescription, 60); } catch { }
            return app == "" ? f.Process : app;
        }

        internal static string Title(IntPtr hwnd)
        {
            var t = new StringBuilder(300);
            GetWindowText(hwnd, t, 300);
            return Clean(t.ToString(), 140);
        }

        /// <summary>A web address without what comes after the page: that part can hold keys and names. Null when it isn't one.</summary>
        internal static string Address(string text)
        {
            Uri u;
            if (!Uri.TryCreate(text ?? "", UriKind.Absolute, out u) || (u.Scheme != "https" && u.Scheme != "http")) return null;
            var s = u.GetLeftPart(UriPartial.Path);
            return s.Length > 500 ? u.GetLeftPart(UriPartial.Authority) : s;
        }

        internal static string Clean(string s, int max)
        {
            s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return s.Length > max ? s.Substring(0, max) : s;
        }

        /// <summary>Answering a question in the browser puts the browser in front: go back to the window he was looking at.</summary>
        void Back()
        {
            uint pid;
            var now = Native.GetForegroundWindow();
            GetWindowThreadProcessId(now, out pid);
            if (_looked.Hwnd != IntPtr.Zero && now != _looked.Hwnd && pid != _looked.Pid && IsWindow(_looked.Hwnd))
                Raise(_looked.Hwnd);
            InFront();
        }

        static void Raise(IntPtr hwnd)
        {
            // Windows only lets a program change windows while a key is down.
            Native.Send(Native.Key(0x12, false));
            Native.SetForegroundWindow(hwnd);
            Native.Send(Native.Key(0x12, true));
            for (int k = 0; k < 20 && Native.GetForegroundWindow() != hwnd; k++) Thread.Sleep(50);
            Thread.Sleep(150);
        }

        // ====================================================================== doing

        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int how);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        delegate bool EachWindow(IntPtr hwnd, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EachWindow each, IntPtr l);

        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);

        const uint MoveTo = 0x0001 | 0x8000 | 0x4000;   // move, absolute, across all screens

        static Native.INPUT Mouse(uint flags, int x = 0, int y = 0, int data = 0)
        {
            var i = new Native.INPUT { type = 0 };
            if ((flags & 0x8000) != 0)
            {
                int l = GetSystemMetrics(76), t = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);
                x = (int)Math.Round((x - l) * 65535.0 / Math.Max(1, w - 1));
                y = (int)Math.Round((y - t) * 65535.0 / Math.Max(1, h - 1));
            }
            i.u.mi = new Native.MOUSEINPUT { dx = x, dy = y, mouseData = unchecked((uint)data), dwFlags = flags, dwExtraInfo = Native.InjectedTag };
            return i;
        }

        System.Windows.Point Target(Dictionary<string, object> a)
        {
            var i = Val(a, "i") as int?;
            if (i == null || i < 0 || i >= _items.Count) throw new Fail("That isn’t on screen any more. Look again.");
            System.Windows.Rect r;
            // It may have moved since he looked.
            try { r = _items[i.Value].Current.BoundingRectangle; } catch { throw new Fail("That isn’t on screen any more. Look again."); }
            if (r.IsEmpty || r.Width <= 0) throw new Fail("That’s scrolled out of view.");
            var p = new System.Windows.Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            if (Native.MonitorFromPoint(new Native.POINT { X = (int)p.X, Y = (int)p.Y }, 0) == IntPtr.Zero) throw new Fail("That’s scrolled out of view.");
            return p;
        }

        /// <summary>Slides the pointer over, so you can see where he's going.</summary>
        void Glide(System.Windows.Point p)
        {
            Native.POINT from;
            Native.GetCursorPos(out from);
            for (int k = 1; k <= 14; k++)
            {
                double t = k / 14.0, e = t * t * (3 - 2 * t);
                Native.Send(Mouse(MoveTo, (int)Math.Round(from.X + (p.X - from.X) * e), (int)Math.Round(from.Y + (p.Y - from.Y) * e)));
                Thread.Sleep(11);
            }
            Going();
        }

        void Click(Dictionary<string, object> a)
        {
            Back();
            var p = Target(a);
            bool right = Val(a, "right") as bool? ?? false;
            int times = Math.Max(1, Math.Min(3, Val(a, "times") as int? ?? 1));
            Glide(p);
            for (int n = 0; n < times; n++)
            {
                Native.Send(Mouse(right ? 0x0008u : 0x0002u)); Thread.Sleep(28);
                Native.Send(Mouse(right ? 0x0010u : 0x0004u)); Thread.Sleep(28);
            }
            Thread.Sleep(260);
        }

        /// <summary>Refuses to type while a password box is waiting for it.</summary>
        static void NotSecret()
        {
            bool secret = false;
            var t = Task.Run(() => { try { var e = AutomationElement.FocusedElement; secret = e != null && e.Current.IsPassword; } catch { } });
            if (!t.Wait(3000)) throw new Fail("That app isn’t answering.");
            if (secret) throw new Fail("That’s a password box. You type that one yourself.");
        }

        static void Press(ushort vk, params ushort[] mods)
        {
            var list = mods.Select(m => Native.Key(m, false)).ToList();
            foreach (bool up in new[] { false, true })
            {
                var k = Native.Key(vk, up);
                if (vk >= 0x21 && vk <= 0x2E) k.u.ki.dwFlags |= Native.KEYEVENTF_EXTENDEDKEY;   // arrows, Home, End, Delete
                list.Add(k);
            }
            list.AddRange(mods.Reverse().Select(m => Native.Key(m, true)));
            Native.Send(list.ToArray());
            Thread.Sleep(18);
        }

        void Type(string text)
        {
            if (text == "" || text.Length > 4000) throw new Fail("Nothing to type, or too much at once.");
            Back();
            NotSecret();
            int n = 0;
            foreach (char ch in text.Replace("\r", ""))
            {
                if (n++ % 12 == 0) Going();
                if (ch == '\n') { Press(0x0D); continue; }
                var pair = new Native.INPUT[2];
                for (int k = 0; k < 2; k++)
                {
                    pair[k] = new Native.INPUT { type = Native.INPUT_KEYBOARD };
                    pair[k].u.ki = new Native.KEYBDINPUT { wScan = ch, dwFlags = 0x4u | (k == 1 ? Native.KEYEVENTF_KEYUP : 0), dwExtraInfo = Native.InjectedTag };
                }
                Native.Send(pair);
                if (n % 4 == 0) Thread.Sleep(8);
            }
            Thread.Sleep(150);
        }

        static readonly Dictionary<string, ushort> Codes = new Dictionary<string, ushort> {
            { "enter", 0x0D }, { "return", 0x0D }, { "tab", 0x09 }, { "space", 0x20 }, { "escape", 0x1B }, { "esc", 0x1B }, { "backspace", 0x08 }, { "delete", 0x2E }, { "up", 0x26 }, { "down", 0x28 }, { "left", 0x25 }, { "right", 0x27 },
            { "home", 0x24 }, { "end", 0x23 }, { "pageup", 0x21 }, { "pagedown", 0x22 }, { "-", 0xBD }, { "=", 0xBB }, { ",", 0xBC }, { ".", 0xBE }, { "/", 0xBF }, { "[", 0xDB }, { "]", 0xDD },
            { "f1", 0x70 }, { "f2", 0x71 }, { "f3", 0x72 }, { "f4", 0x73 }, { "f5", 0x74 }, { "f6", 0x75 }, { "f11", 0x7A }, { "f12", 0x7B },
        };

        void Combo(string combo)
        {
            var mods = new List<ushort>();
            ushort code = 0;
            foreach (var p in combo.ToLowerInvariant().Replace(" ", "").Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (p == "mod" || p == "ctrl" || p == "control" || p == "cmd" || p == "command") mods.Add(0x11);
                else if (p == "alt" || p == "option") mods.Add(0x12);
                else if (p == "shift") mods.Add(0x10);
                // The Windows key opens Run and the power menu, which can start anything.
                else if (p == "win" || p == "meta") throw new Fail("Use open to start an app.");
                else if (!Codes.TryGetValue(p, out code) && p.Length == 1 && char.IsLetterOrDigit(p[0]) && p[0] < 128) code = char.ToUpperInvariant(p[0]);
            }
            if (code == 0) throw new Fail("I don’t know the keys “" + Clean(combo, 30) + "”.");
            if (code == 0x1B && mods.Contains(0x11)) throw new Fail("Use open to start an app.");
            Back();
            NotSecret();
            Press(code, mods.Distinct().ToArray());
            Thread.Sleep(280);
        }

        void Scroll(Dictionary<string, object> a)
        {
            Back();
            var f = InFront();
            System.Windows.Point p;
            if (Val(a, "i") is int) p = Target(a);
            else { var r = AutomationElement.FromHandle(f.Hwnd).Current.BoundingRectangle; p = new System.Windows.Point(r.X + r.Width / 2, r.Y + r.Height / 2); }
            Glide(p);
            for (int k = 0; k < 5; k++) { Native.Send(Mouse(0x0800, 0, 0, Str(a, "to") == "up" ? 120 : -120)); Thread.Sleep(24); }
            Thread.Sleep(260);
        }

        /// <summary>Brings a window that's already open to the front: the one with that title if there is one, or else the app's newest.</summary>
        void Switch(Dictionary<string, object> a)
        {
            string name = Str(a, "app").Trim(), title = Str(a, "title").Trim();
            if (name.Length < 2) throw new Fail("Switch to what?");
            var open = new List<Front>();
            var names = new Dictionary<int, string>();
            EnumWindows((h, l) =>
            {
                uint pid;
                if (!IsWindowVisible(h) || Title(h) == "") return true;
                GetWindowThreadProcessId(h, out pid);
                var f = new Front { Hwnd = h, Pid = (int)pid };
                string n;
                try
                {
                    using (var p = Process.GetProcessById(f.Pid)) f.Process = p.ProcessName;
                    bool frame = string.Equals(f.Process, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
                    if (frame || !names.TryGetValue(f.Pid, out n)) n = AppName(f);
                    if (!frame) names[f.Pid] = n;
                }
                catch { return true; }
                if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) open.Add(f);
                return true;
            }, IntPtr.Zero);
            if (open.Count == 0) throw new Fail(name + " isn’t open.");
            var hit = open.FirstOrDefault(f => title != "" && string.Equals(Title(f.Hwnd), title, StringComparison.OrdinalIgnoreCase));
            if (hit.Hwnd == IntPtr.Zero) hit = open[0];
            Allowed(hit.Process);
            _looked = new Front();
            if (IsIconic(hit.Hwnd)) ShowWindow(hit.Hwnd, 9);
            if (Native.GetForegroundWindow() != hit.Hwnd) Raise(hit.Hwnd);
            InFront();
        }

        void Open(Dictionary<string, object> a)
        {
            var before = Native.GetForegroundWindow();
            _looked = new Front();
            if (Val(a, "url") is string)
            {
                var text = Str(a, "url");
                Uri u;
                if (!Uri.TryCreate(text.Contains("://") ? text : "https://" + text, UriKind.Absolute, out u) || (u.Scheme != "https" && u.Scheme != "http") || u.Host == "") throw new Fail("That isn’t a web address.");
                Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
                Thread.Sleep(1600);
                return;
            }
            var name = Str(a, "app").Trim().ToLowerInvariant();
            if (name.Length < 2) throw new Fail("Open what?");
            // Everything in the Start menu, store apps included.
            var apps = new List<KeyValuePair<string, string>>();
            Exception bad = null;
            var t = new Thread(() =>
            {
                try
                {
                    dynamic shell = Activator.CreateInstance(System.Type.GetTypeFromProgID("Shell.Application"));
                    foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items()) apps.Add(new KeyValuePair<string, string>(((string)item.Name).ToLowerInvariant(), (string)item.Path));
                }
                catch (Exception ex) { bad = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            if (!t.Join(8000) || (bad != null && apps.Count == 0)) throw new Fail("Windows wouldn’t list its apps.");
            // The exact name first, then the shortest one that contains it: "chrome" is Google Chrome.
            var hit = apps.Where(x => x.Key == name).Concat(apps.Where(x => x.Key.Contains(name) && !x.Key.StartsWith("uninstall")).OrderBy(x => x.Key.Length)).FirstOrDefault();
            if (hit.Value == null) throw new Fail("There’s no app called " + name + " on this PC.");
            foreach (var w in new[] { "powershell", "terminal", "command prompt", "ubuntu", "git bash", "git cmd", "registry editor", "1password", "bitwarden", "keepass", "lastpass", "dashlane" }) if (hit.Key.Contains(w)) Allowed("cmd");
            Allowed(Path.GetFileNameWithoutExtension(hit.Value.Split('\\').Last()));
            Process.Start(new ProcessStartInfo("explorer.exe", "\"shell:AppsFolder\\" + hit.Value.Replace("\"", "") + "\"") { UseShellExecute = true });
            for (int k = 0; k < 80 && Native.GetForegroundWindow() == before; k++) Thread.Sleep(100);
            Thread.Sleep(700);
        }
    }
}
