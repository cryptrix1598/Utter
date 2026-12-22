using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace Utter
{
    /// <summary>
    /// Global low-level keyboard hook on its own thread, so a busy UI can never lag the user's typing.
    /// Events are marshalled to the UI dispatcher.
    /// </summary>
    internal sealed class KeyHook : IDisposable
    {
        public volatile int Hotkey = Keys.RightCtrl;
        public volatile bool SwallowEscape;   // true while a recording is live

        public event Action Pressed, Released, Chord, Escape;
        /// <summary>Right Shift tapped on its own (not used for a capital letter): toggles the live coach.</summary>
        public event Action CoachTapped;
        public volatile bool CoachKeyEnabled = true;
        /// <summary>Stops A.T.L.A.S. when he's using the computer. True when there was something to stop.</summary>
        public Func<bool> StopComputer;
        public event Action<int> Captured;    // next key pressed while capturing (key picker)

        readonly Dispatcher _ui;
        Thread _thread;
        uint _threadId;
        IntPtr _hook;
        Native.LowLevelKeyboardProc _proc;    // must stay referenced while hooked
        volatile bool _hotDown, _capture;
        volatile int _swallowUpOf = -1;
        bool _coachDown, _coachClean;
        uint _coachAt;

        public KeyHook(Dispatcher ui) { _ui = ui; }

        public bool HotkeyDown { get { return _hotDown; } }

        public void Start()
        {
            var ready = new ManualResetEvent(false);
            _thread = new Thread(() =>
            {
                _threadId = Native.GetCurrentThreadId();
                _proc = Proc;
                _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
                if (_hook == IntPtr.Zero) Log.Write("hook failed: " + Marshal.GetLastWin32Error());
                ready.Set();
                Native.MSG msg;
                while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }
                if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
            }) { IsBackground = true, Name = "Utter keyboard", Priority = ThreadPriority.Highest };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.WaitOne(3000);
        }

        public void BeginCapture() { _capture = true; }
        public void CancelCapture() { _capture = false; }

        /// <summary>Used by the watchdog when a key-up was lost (secure desktop, sleep...).</summary>
        public void ForceRelease() { _hotDown = false; }

        void Post(Action a)
        {
            if (a != null) _ui.BeginInvoke(a);
        }

        IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0) return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
            var k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
            if (k.dwExtraInfo == Native.InjectedTag) return Native.CallNextHookEx(_hook, nCode, wParam, lParam);

            int msg = wParam.ToInt32();
            bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
            bool up = msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP;
            int vk = (int)k.vkCode;

            if (_capture && down)
            {
                _capture = false;
                _swallowUpOf = vk;
                var c = Captured;
                if (c != null) _ui.BeginInvoke(new Action(() => c(vk)));
                return new IntPtr(1);
            }
            if (up && vk == _swallowUpOf)
            {
                _swallowUpOf = -1;
                return new IntPtr(1);
            }

            int hot = Hotkey;
            // Live coach: a clean tap of Right Shift. Shift still works normally for typing.
            if (CoachKeyEnabled && hot != Keys.RightShift)
            {
                if (vk == Keys.RightShift)
                {
                    if (down && !_coachDown) { _coachDown = true; _coachClean = true; _coachAt = k.time; }
                    else if (up && _coachDown)
                    {
                        _coachDown = false;
                        if (_coachClean && unchecked(k.time - _coachAt) < 400) Post(CoachTapped);
                    }
                }
                else if (down && _coachDown) _coachClean = false;
            }

            if (vk == hot)
            {
                if (down && !_hotDown) { _hotDown = true; Post(Pressed); }
                else if (up && _hotDown) { _hotDown = false; Post(Released); }
                // Modifiers pass through so shortcuts like Right Ctrl+C keep working.
                if (!Keys.IsModifier(vk)) return new IntPtr(1);
                return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            if (down)
            {
                var stop = StopComputer;
                if (vk == Keys.Escape && stop != null && stop()) { _swallowUpOf = vk; return new IntPtr(1); }
                if (vk == Keys.Escape && SwallowEscape) { Post(Escape); return new IntPtr(1); }
                // Another key while the hotkey is held: the user is doing a shortcut, not dictating.
                if (_hotDown && Keys.IsModifier(hot)) Post(Chord);
            }
            return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            if (_threadId != 0) Native.PostThreadMessage(_threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
