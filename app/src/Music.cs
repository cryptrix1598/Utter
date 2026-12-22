using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace Utter
{
    /// <summary>
    /// Plays songs in the Spotify app on this PC for A.T.L.A.S., and tells him how the music sounds so his circle can move to it.
    ///
    /// It uses what Windows offers every program: Spotify's own links, the media keys and the volume mixer. No Spotify
    /// account, key or web service is involved. Only loudness readings leave this file. Nothing is recorded.
    /// Same behavior as mac/Sources/Music.swift, except that it hears everything the PC plays, not only Spotify.
    /// </summary>
    internal sealed class Music
    {
        public static readonly HashSet<string> Words = new HashSet<string> { "play", "pause", "resume", "volume", "duck", "now", "hear" };

        /// <summary>Its own lock: starting a song can take seconds, and the page's other requests shouldn't wait for it.</summary>
        readonly object _turn = new object();
        int? _full;   // the volume to go back to once he's done talking
        ManualResetEvent _ear;

        static ComputerControl.Fail No(string why) { return new ComputerControl.Fail(why); }

        /// <summary>The switch went off, or the page is gone. The song keeps playing.</summary>
        public void Quiet()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_turn)
                {
                    if (_ear != null) _ear.Set();
                    Restore();
                }
            });
        }

        void Restore()
        {
            if (_full == null) return;
            int v = _full.Value;
            _full = null;
            try { Level(v); } catch (Exception ex) { Log.Write("music: " + ex.Message); }
        }

        public Dictionary<string, object> Run(string what, Dictionary<string, object> a)
        {
            lock (_turn)
            {
                var none = new Dictionary<string, object>();
                object v;
                switch (what)
                {
                    case "play":
                        var id = (a.TryGetValue("track", out v) ? v as string : null) ?? "";
                        if (!Regex.IsMatch(id, "^[A-Za-z0-9]{22}$")) throw No("That isn’t a Spotify song.");
                        Play(id, (a.TryGetValue("title", out v) ? v as string : null) ?? "");
                        return Now();
                    case "pause": if (Playing(Title())) Send(PlayPause); return none;
                    case "resume": if (!Playing(Title())) Send(PlayPause); return none;
                    case "volume":
                        int by = a.TryGetValue("by", out v) ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : 0;
                        int to = a.TryGetValue("to", out v) ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : (_full ?? Level()) + by;
                        to = Math.Max(0, Math.Min(100, to));
                        if (_full != null) _full = to; else Level(to);
                        return new Dictionary<string, object> { { "volume", to } };
                    case "duck":
                        if (a.TryGetValue("on", out v) && v is bool && (bool)v)
                        {
                            if (_full != null || Hwnd() == IntPtr.Zero) return none;
                            int was = Level();
                            Level(Math.Max(Math.Min(was, 6), was / 4));
                            _full = was;
                        }
                        else Restore();
                        return none;
                    case "now": return Now();
                }
                throw No("Unknown action.");
            }
        }

        /// <summary>Sends readings down this connection, one line at a time, until the page hangs up.</summary>
        public void Hear(Stream page, byte[] head)
        {
            var done = new ManualResetEvent(false);
            lock (_turn)
            {
                if (_ear != null) _ear.Set();
                _ear = done;
            }
            page.Write(head, 0, head.Length);
            var sound = new Loopback();
            var spectrum = new Spectrum();
            sound.Samples += s =>
            {
                try
                {
                    foreach (var r in spectrum.Feed(s))
                    {
                        var line = Encoding.ASCII.GetBytes("[" + string.Join(",", r) + "]\n");
                        page.Write(line, 0, line.Length);
                    }
                }
                catch { done.Set(); }   // it hung up
            };
            string error;
            if (!sound.Start(out error))
            {
                Log.Write("music: can't hear: " + error);
                var line = Encoding.UTF8.GetBytes("{\"error\":\"I can’t hear this PC’s speakers, so I’ll dance from memory.\"}\n");
                page.Write(line, 0, line.Length);
            }
            else
            {
                done.WaitOne();
                sound.Stop();
            }
            lock (_turn) if (_ear == done) { _ear = null; Restore(); }
        }

        // ====================================================================== asking Spotify

        const int PlayPause = 14;

        /// <summary>`title` is what the song is called, to tell it from whatever was already on.</summary>
        void Play(string id, string title)
        {
            using (var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey("spotify")) if (k == null) throw No("Spotify isn’t installed on this PC.");
            var before = Native.GetForegroundWindow();
            bool cold = Hwnd() == IntPtr.Zero;
            var was = Title();
            using (Process.Start(new ProcessStartInfo("spotify:track:" + id) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized })) { }
            var clock = Stopwatch.StartNew();
            bool pressed = false;
            while (clock.ElapsedMilliseconds < (cold ? 30000 : 9000))
            {
                Thread.Sleep(120);
                PutAway(before);
                var t = Title();
                // The window is named after the song while one plays.
                if (Playing(t) && (t != was || Same(t, title))) return;
                if (!pressed && clock.ElapsedMilliseconds > (cold ? 9000 : 1500)) pressed = PressPlay(title);
            }
            throw No("Spotify opened the song but won’t start it. Check that it’s signed in.");
        }

        /// <summary>Whether a longer text has this song's name in it, leaving out "(feat. …)" and punctuation.</summary>
        static bool Same(string text, string title)
        {
            Func<string, string> plain = s => Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "");
            var t = plain(Regex.Replace(title, @"\s*[\(\[].*$", ""));
            return t != "" && plain(text).Contains(t);
        }

        /// <summary>Opening a link brings Spotify to the front. Put it away, so the screen stays his.</summary>
        static void PutAway(IntPtr before)
        {
            var front = Native.GetForegroundWindow();
            if (front == before || front != Hwnd()) return;
            ShowWindow(front, 7 /* minimized, without waking the next window */);
            if (before != IntPtr.Zero) Native.SetForegroundWindow(before);
        }

        /// <summary>Some versions show the song and wait. Its own play button is named after it; the one in the bottom bar isn't.</summary>
        static bool PressPlay(string title)
        {
            var w = Hwnd();
            try
            {
                // Buttons in a minimized window don't press. Bring it back without letting it take over, then put it away again.
                ShowWindow(w, 4 /* shown, not in charge */);
                Thread.Sleep(300);
                var root = AutomationElement.FromHandle(w);
                var all = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                var play = all.Cast<AutomationElement>().Where(b => b.Current.Name.StartsWith("Play", StringComparison.OrdinalIgnoreCase) && !b.Current.Name.StartsWith("Playlist", StringComparison.OrdinalIgnoreCase)).ToList();
                var b1 = play.FirstOrDefault(b => Same(b.Current.Name, title)) ?? play.FirstOrDefault(b => b.Current.Name.Length == 4) ?? play.FirstOrDefault();
                if (b1 == null) { Log.Write("music: no play button among " + all.Count); return false; }
                ((InvokePattern)b1.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                Thread.Sleep(300);
                return true;
            }
            catch (Exception ex) { Log.Write("music: press play: " + ex.Message); return false; }
            finally { ShowWindow(w, 7); }
        }

        Dictionary<string, object> Now()
        {
            var t = Title();
            bool playing = Playing(t);
            var r = new Dictionary<string, object> { { "running", t != "" }, { "playing", playing } };
            try { if (t != "") r["volume"] = _full ?? Level(); } catch (ComputerControl.Fail) { }
            if (playing)
            {
                int cut = t.IndexOf(" - ", StringComparison.Ordinal);
                r["artist"] = t.Substring(0, cut);
                r["title"] = t.Substring(cut + 3);
            }
            return r;
        }

        /// <summary>Spotify's title is "Artist - Song" while it plays, and just its own name when it doesn't.</summary>
        static bool Playing(string title) { return title.Contains(" - "); }

        static string Title()
        {
            var w = Hwnd();
            if (w == IntPtr.Zero) return "";
            var s = new StringBuilder(400);
            GetWindowText(w, s, 400);
            return s.ToString();
        }

        static HashSet<uint> Pids()
        {
            var r = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName("Spotify")) using (p) r.Add((uint)p.Id);
            return r;
        }

        static IntPtr Hwnd()
        {
            var pids = Pids();
            IntPtr found = IntPtr.Zero;
            if (pids.Count == 0) return found;
            EnumWindows((h, _) =>
            {
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains(pid) || GetWindow(h, 4 /* owner */) != IntPtr.Zero || GetWindowTextLength(h) == 0) return true;
                if ((Native.GetWindowLongPtr(h, -16).ToInt64() & 0xC00000) == 0) return true;   // no title bar: a helper window
                found = h;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        static void Send(int command)
        {
            var w = Hwnd();
            if (w == IntPtr.Zero) throw No("Spotify isn’t open.");
            IntPtr r;
            SendMessageTimeout(w, 0x319 /* WM_APPCOMMAND */, w, new IntPtr(command << 16), 2, 2000, out r);
        }

        // ====================================================================== its slider in the volume mixer

        static int Level() { return Mixer(v => { float x; Marshal.ThrowExceptionForHR(v.GetMasterVolume(out x)); return (int)Math.Round(x * 100); }); }

        static void Level(int to)
        {
            Mixer(v => { var none = Guid.Empty; Marshal.ThrowExceptionForHR(v.SetMasterVolume(to / 100f, ref none)); return to; });
        }

        /// <summary>Does something to every sound session Spotify has. Answers with the first one's value.</summary>
        static int Mixer(Func<ISimpleAudioVolume, int> f)
        {
            var pids = Pids();
            int? first = null;
            object o;
            Loopback.IMMDevice device;
            if (((Loopback.IMMDeviceEnumerator)new Loopback.MMDeviceEnumerator()).GetDefaultAudioEndpoint(0, 1, out device) != 0) throw No("This PC has no speakers on.");
            var iid = typeof(IAudioSessionManager2).GUID;
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, 23, IntPtr.Zero, out o));
            IAudioSessionEnumerator all;
            int n;
            Marshal.ThrowExceptionForHR(((IAudioSessionManager2)o).GetSessionEnumerator(out all));
            Marshal.ThrowExceptionForHR(all.GetCount(out n));
            for (int i = 0; i < n; i++)
            {
                IAudioSessionControl2 s;
                uint pid;
                if (all.GetSession(i, out s) != 0 || s.GetProcessId(out pid) != 0 || !pids.Contains(pid)) continue;
                int got = f((ISimpleAudioVolume)s);
                first = first ?? got;
            }
            if (first == null) throw No("Spotify isn’t playing anything yet.");
            return first.Value;
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr session, int flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr session, int flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator all);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int i, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
            [PreserveSig] int GetGroupingParam(out Guid group);
            [PreserveSig] int SetGroupingParam(IntPtr group, IntPtr context);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
            [PreserveSig] int GetSessionIdentifier(out IntPtr id);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
            [PreserveSig] int GetProcessId(out uint pid);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid context);
            [PreserveSig] int GetMasterVolume(out float level);
        }

        delegate bool EnumProc(IntPtr hwnd, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint which);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int how);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    }

    /// <summary>Turns 16 kHz sound into 24 loudness readings (0 to about 1000), lowest notes to highest, 31 times a second.</summary>
    internal sealed class Spectrum
    {
        public const int Bands = 24;
        const int Size = 1024, Hop = 512;
        /// <summary>Where each band starts, in steps of 15.6 Hz: 40 Hz up to 7.6 kHz.</summary>
        static readonly int[] Edges = MakeEdges();
        static readonly float[] Window = Enumerable.Range(0, Size).Select(i => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Size))).ToArray();
        readonly List<float> _buf = new List<float>();

        static int[] MakeEdges()
        {
            var e = new int[Bands + 1];
            for (int i = 0; i <= Bands; i++) e[i] = Math.Max((i > 0 ? e[i - 1] : 0) + 1, (int)Math.Round(40 * Math.Pow(190, (double)i / Bands) / 15.625));
            return e;
        }

        public List<int[]> Feed(float[] s)
        {
            _buf.AddRange(s);
            var all = new List<int[]>();
            while (_buf.Count >= Size)
            {
                var re = new float[Size];
                var im = new float[Size];
                for (int i = 0; i < Size; i++) re[i] = _buf[i] * Window[i];
                Fft(re, im);
                var r = new int[Bands];
                for (int b = 0; b < Bands; b++)
                {
                    double p = 0;
                    for (int k = Edges[b]; k < Edges[b + 1]; k++) p += re[k] * re[k] + im[k] * im[k];
                    r[b] = (int)Math.Round(Math.Sqrt(p) * 4000 / Size);
                }
                all.Add(r);
                _buf.RemoveRange(0, Hop);
            }
            return all;
        }

        static void Fft(float[] re, float[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { var t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double turn = -2 * Math.PI / len;
                int half = len / 2;
                for (int k = 0; k < half; k++)
                {
                    float wr = (float)Math.Cos(turn * k), wi = (float)Math.Sin(turn * k);
                    for (int u = k; u < n; u += len)
                    {
                        int v = u + half;
                        float tr = re[v] * wr - im[v] * wi, ti = re[v] * wi + im[v] * wr;
                        re[v] = re[u] - tr; im[v] = im[u] - ti;
                        re[u] += tr; im[u] += ti;
                    }
                }
            }
        }
    }
}
