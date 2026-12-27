using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Utter
{
    internal sealed partial class App
    {
        public const string Version = "3.2.0";

        enum State { Idle, Holding, Locked, Working }

        Application _app;
        Dispatcher _ui;
        Settings _s;
        KeyHook _hook;
        ComputerControl _computer;
        Recorder _rec;
        Overlay _overlay;
        MainWindow _main;
        CoachWindow _coachWin;
        CoachSession _coach;
        Forms.NotifyIcon _tray;
        Forms.ToolStripMenuItem _pauseItem;
        DispatcherTimer _watchdog, _retry;

        WhisperEngine _engine;
        ModelInfo _engineModel, _pending;
        CancellationTokenSource _dlCts;
        double _dlFraction;
        string _modelError;
        bool _loading;

        CancellationTokenSource _gpuCts;
        double _gpuFraction;
        string _gpuError;
        DispatcherTimer _restartTimer;

        State _state;
        DateTime _pressAt;
        int _epoch, _looseChecks;
        bool _paused, _capturing;
        readonly List<string> _recent = new List<string>();

        // ======================================================================== entry

        [STAThread]
        static int Main(string[] args)
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; } catch { }
            var a = new HashSet<string>(args, StringComparer.OrdinalIgnoreCase);
            try
            {
                if (a.Contains("--uninstall")) { Installer.Uninstall(a.Contains("--quiet")); return 0; }

                string self = Process.GetCurrentProcess().MainModule.FileName;
                if (!a.Contains("--portable") && !Installer.SamePath(self, Paths.InstalledExe))
                {
                    // This is the file the user downloaded: install (or update) per-user, then hand over.
                    Installer.QuitRunningInstance();
                    Installer.Install(self);
                    DeleteFile(Paths.InstalledExe + ":Zone.Identifier"); // already approved once; don't warn again
                    Process.Start(new ProcessStartInfo(Paths.InstalledExe, "--welcome") { UseShellExecute = false, WorkingDirectory = Paths.InstallDir });
                    return 0;
                }

                // Dev aid: render the screens without touching a running copy (no single-instance lock, no key hook).
                if (a.Contains("--snapshot")) { new App().Run(a); return 0; }

                bool created;
                using (var mutex = new Mutex(true, Installer.MutexName, out created))
                {
                    // A restart (to switch to the graphics card) starts before the old copy has finished quitting.
                    if (!created && a.Contains("--relaunch"))
                    {
                        try { created = mutex.WaitOne(TimeSpan.FromSeconds(20)); }
                        catch (AbandonedMutexException) { created = true; }
                    }
                    if (!created)
                    {
                        EventWaitHandle ev;
                        if (EventWaitHandle.TryOpenExisting(Installer.ShowEventName, out ev)) { ev.Set(); ev.Dispose(); }
                        return 0;
                    }
                    Installer.EnsureNatives(Path.GetDirectoryName(self));
                    new App().Run(a);
                    mutex.ReleaseMutex();
                }
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("fatal: " + ex);
                MessageBox.Show("Utter couldn't start.\n\n" + ex.Message, "Utter", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool DeleteFile(string path);

        void Run(HashSet<string> args)
        {
            Log.Write("start " + Version + " args=" + string.Join(" ", args));
            string forced = Environment.GetEnvironmentVariable("UTTER_THEME");
            bool dark = forced == "light" ? false : forced == "dark" ? true : Theme.Dark;
            _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            _app.Resources = Theme.Parse<ResourceDictionary>(MainWindow.ReadResource("Utter.Styles.xaml"), dark);
            _app.DispatcherUnhandledException += (s, e) => { Log.Write("ui: " + e.Exception); e.Handled = true; };
            _ui = _app.Dispatcher;
            _s = Settings.Load();
            if (!ChooseNatives()) { StartAgain(args.Contains("--background")); return; }

            _rec = new Recorder();
            _overlay = new Overlay();
            _rec.Level += l => _overlay.SetLevel(l);
            _overlay.CancelClicked += () => Cancel();
            _overlay.StopClicked += Finish;

            _main = new MainWindow(dark);
            WireWindow();
            BuildTray();

            _hook = new KeyHook(_ui) { Hotkey = _s.HotkeyVk };
            _hook.Pressed += OnPressed;
            _hook.Released += OnReleased;
            _hook.Chord += () => { if (_state == State.Holding) Cancel(); };
            _hook.Escape += () => { if (_state == State.Holding || _state == State.Locked) Cancel(); };
            _hook.Captured += OnCaptured;
            _hook.CoachKeyEnabled = _s.CoachEnabled;
            _hook.CoachTapped += ToggleCoach;
            _computer = new ComputerControl(() => _s.CoachKey, () => _s.CoachUrl, _ui)
            {
                Note = t => _ui.BeginInvoke(new Action(() => { if (_state == State.Idle) _overlay.ShowMessage(t, 2600); })),
            };
            _hook.StopComputer = _computer.Escape;
            if (!args.Contains("--snapshot")) { _hook.Start(); _computer.Start(); }

            _watchdog = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromMilliseconds(120) };
            _watchdog.Tick += Watchdog;
            _retry = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(30) };
            _retry.Tick += (s, e) => { _retry.Stop(); PrepareModel(); };

            string[] raw = Environment.GetCommandLineArgs();
            int snap = Array.FindIndex(raw, x => x.Equals("--snapshot", StringComparison.OrdinalIgnoreCase));
            if (snap >= 0 && snap + 1 < raw.Length)
            {
                Snapshot(raw[snap + 1]);
                _app.Run();
                return;
            }

            Installer.SetStartup(_s.StartWithWindows);
            ListenForSignals();
            PrepareModel();

            _main.SetSettings(_s, _mics);
            if (!_s.SetupDone) { _main.ShowPage("SetupPage"); _main.Show(); }
            else if (!args.Contains("--background")) ShowHome();
            FindMics();
            WatchWindow();

            _app.Run();
        }

        // ======================================================================== dictation

        void OnPressed()
        {
            if (_capturing) return;
            if (_main.Win.IsVisible && _main.Page == "SetupPage") { _main.KeyVisual(true); return; }
            if (_paused) return;
            if (_state == State.Idle) StartRecording();
            else if (_state == State.Locked) Finish();
        }

        void OnReleased()
        {
            if (_main.Win.IsVisible && _main.Page == "SetupPage") { _main.KeyVisual(false); return; }
            if (_state != State.Holding) return;
            if ((DateTime.UtcNow - _pressAt).TotalMilliseconds < 250)
            {
                // A quick tap means hands-free: keep listening until the next tap.
                _state = State.Locked;
                _overlay.ShowLocked();
            }
            else Finish();
        }

        void StartRecording()
        {
            if (_engine == null)
            {
                if (_pending != null && _dlCts != null) _overlay.ShowMessage("Getting ready · " + Math.Floor(_dlFraction * 100) + "%", 1600);
                else if (_modelError != null) { _overlay.ShowMessage("Speech model unavailable", 1800); PrepareModel(); }
                else _overlay.ShowMessage("Getting ready…", 1400);
                return;
            }
            string err;
            if (!_rec.Start(_s.Microphone, out err))
            {
                _overlay.ShowMessage(err ?? "Microphone unavailable", 1800);
                return;
            }
            _state = State.Holding;
            _pressAt = DateTime.UtcNow;
            _epoch++;
            _looseChecks = 0;
            _hook.SwallowEscape = true;
            _overlay.ShowListening();
            _tray.Icon = AppIcon.Tray(true, false);
            // Tapping Alt or Win alone opens menus; an unassigned key in between prevents that.
            if (Keys.NeedsMask(_s.HotkeyVk)) Native.Send(Native.Key(0xE8, false), Native.Key(0xE8, true));
            _watchdog.Start();
        }

        void Finish()
        {
            if (_state != State.Holding && _state != State.Locked) return;
            _watchdog.Stop();
            _hook.SwallowEscape = false;
            short[] pcm = _rec.Stop();
            float peak = _rec.PeakRms;
            _tray.Icon = AppIcon.Tray(false, _paused);
            double secs = pcm.Length / (double)Recorder.SampleRate;

            if (secs < 0.35) { _state = State.Idle; _overlay.Hide(); return; }
            if (peak < 0.0035) { _state = State.Idle; _overlay.ShowMessage("Didn’t hear anything · check your mic", 1800); return; }

            _state = State.Working;
            _overlay.ShowWorking();
            int epoch = _epoch;
            var engine = _engine;
            float[] samples = Recorder.ToFloat(pcm);
            var sw = Stopwatch.StartNew();
            Task.Run(() => engine.Transcribe(samples)).ContinueWith(t => _ui.BeginInvoke(new Action(() =>
            {
                if (epoch != _epoch || _state != State.Working) return;
                _state = State.Idle;
                if (t.IsFaulted)
                {
                    Log.Write("transcribe: " + t.Exception.GetBaseException());
                    _overlay.ShowMessage("Couldn’t transcribe that", 1600);
                    return;
                }
                string text = t.Result;
                Log.Write(string.Format("dictation {0:0.0}s -> {1} chars in {2} ms", secs, text.Length, sw.ElapsedMilliseconds));
                if (IsPhantom(text, peak)) text = "";
                if (text.Length == 0) { _overlay.ShowMessage("Didn’t catch that", 1300); return; }
                _overlay.Hide();
                Paster.Paste(_s.TrailingSpace ? text + " " : text);
                _recent.Insert(0, text);
                if (_recent.Count > 10) _recent.RemoveAt(_recent.Count - 1);
                if (_main.Win.IsVisible && _main.Page == "HomePage") _main.SetRecent(_recent);
            })));
        }

        void Cancel()
        {
            if (_state == State.Idle || _state == State.Working) return;
            _watchdog.Stop();
            _hook.SwallowEscape = false;
            _rec.Stop();
            _state = State.Idle;
            _epoch++;
            _tray.Icon = AppIcon.Tray(false, _paused);
            _overlay.Hide();
        }

        /// <summary>Whisper's well-known outputs for near-silence. Only dropped when the audio was quiet.</summary>
        static readonly HashSet<string> Phantoms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "you", "thank you", "thanks", "thanks for watching", "thank you for watching", "bye", "okay", "so", "uh", "um", ""
        };

        static bool IsPhantom(string text, float peak)
        {
            string t = text.Trim().TrimEnd('.', '!', '?', ',').Trim();
            if (t.Length == 0 || t.Trim('.', ' ', '-').Length == 0) return true;
            return peak < 0.02 && Phantoms.Contains(t);
        }

        void Watchdog(object sender, EventArgs e)
        {
            if (_state == State.Holding && Keys.IsModifier(_s.HotkeyVk))
            {
                // If the key-up got lost (lock screen, UAC prompt...), don't record forever.
                bool down = (Native.GetAsyncKeyState(_s.HotkeyVk) & 0x8000) != 0;
                _looseChecks = down ? 0 : _looseChecks + 1;
                if (_looseChecks >= 3) { _hook.ForceRelease(); Finish(); return; }
            }
            if ((_state == State.Holding || _state == State.Locked) && (DateTime.UtcNow - _pressAt).TotalSeconds > 600) Finish();
        }

        // ======================================================================== live coach

        /// <summary>Right Shift: open the live coach (hears the call, suggests what to say) or close it and forget the call.</summary>
        void ToggleCoach()
        {
            if (_capturing) return;
            if (_coachWin == null)
            {
                _coachWin = new CoachWindow();
                _coachWin.Closed += StopCoach;
                _coachWin.KeySaved += key =>
                {
                    _s.CoachKey = key;
                    _s.Save();
                    StartCoach();
                };
            }
            if (_coachWin.IsOpen) { StopCoach(); return; }
            bool needsKey = string.IsNullOrWhiteSpace(_s.CoachKey);
            _coachWin.Show(needsKey);
            if (!needsKey) StartCoach();
        }

        void StartCoach()
        {
            if (_coach == null)
            {
                _coach = new CoachSession(() => _engine, _s);
                _coach.Heard += t => _ui.BeginInvoke(new Action(() => { if (_coachWin != null) _coachWin.SetHeard(t); }));
                _coach.Suggestion += (say, tip) => _ui.BeginInvoke(new Action(() => { if (_coachWin != null) _coachWin.SetSuggestion(say, tip); }));
                _coach.Status += st => _ui.BeginInvoke(new Action(() => { if (_coachWin != null) _coachWin.SetStatus(st); }));
            }
            string err;
            if (!_coach.Start(out err)) { _coachWin.SetStatus(err ?? "Can't listen to the call"); return; }
            if (_engine == null) _coachWin.SetStatus("Speech model is still getting ready");
            Log.Write("coach on");
        }

        void StopCoach()
        {
            if (_coach != null) _coach.Stop();
            if (_coachWin != null) _coachWin.Hide();
            Log.Write("coach off");
        }

        // ======================================================================== model

        void PrepareModel()
        {
            var m = ModelCatalog.Find(_s.Model) ?? ModelCatalog.Find("base.en");
            if (_engine != null && _engineModel == m) { CancelDownload(); UpdateStatus(); return; }
            if (_pending == m && (_dlCts != null || _loading)) return;
            CancelDownload();
            _pending = m;
            _modelError = null;
            if (m.Installed) LoadEngine(m);
            else Download(m);
            UpdateStatus();
        }

        void CancelDownload()
        {
            if (_dlCts != null) { _dlCts.Cancel(); _dlCts = null; }
        }

        void Download(ModelInfo m)
        {
            var cts = new CancellationTokenSource();
            _dlCts = cts;
            _dlFraction = 0;
            Task.Run(() => ModelCatalog.Download(m, (have, total) =>
            {
                _ui.BeginInvoke(new Action(() =>
                {
                    if (_dlCts != cts) return;
                    _dlFraction = (double)have / total;
                    UpdateStatus();
                }));
            }, cts.Token)).ContinueWith(t => _ui.BeginInvoke(new Action(() =>
            {
                if (_dlCts != cts) return;
                _dlCts = null;
                if (t.IsCanceled || (t.IsFaulted && t.Exception.GetBaseException() is OperationCanceledException)) return;
                if (t.IsFaulted)
                {
                    _modelError = t.Exception.GetBaseException().Message;
                    Log.Write("download failed: " + _modelError);
                    UpdateStatus();
                    _retry.Start();
                    return;
                }
                LoadEngine(m);
            })));
        }

        void LoadEngine(ModelInfo m)
        {
            _loading = true;
            UpdateStatus();
            WhisperEngine.UseGpuOverride = _s.UseGpu ? (bool?)null : false;
            Task.Run(() =>
            {
                WhisperEngine e;
                try { e = new WhisperEngine(m.Path, m.Multilingual); }
                catch (Exception ex) when (WhisperEngine.GpuName != null && WhisperEngine.UseGpuOverride != false)
                {
                    // Not enough graphics memory, most likely. The pack's DLLs run on the processor too.
                    Log.Write("gpu load failed, using the processor: " + ex.Message);
                    WhisperEngine.UseGpuOverride = false;
                    e = new WhisperEngine(m.Path, m.Multilingual);
                }
                e.Transcribe(new float[Recorder.SampleRate]); // warm up so the first dictation is quick
                return e;
            }).ContinueWith(t => _ui.BeginInvoke(new Action(() =>
            {
                _loading = false;
                if (t.IsFaulted)
                {
                    _modelError = "The speech model couldn’t be loaded.";
                    Log.Write("load failed: " + t.Exception.GetBaseException());
                    try { File.Delete(m.Path); } catch { } // likely corrupt; fetch it again next time
                    UpdateStatus();
                    _retry.Start();
                    return;
                }
                var old = _engine;
                _engine = t.Result;
                _engineModel = m;
                _pending = null;
                _modelError = null;
                if (old != null) Task.Run(() => old.Dispose());
                UpdateStatus();
                _main.RefreshModels(_s.Model);
                // If the user switched models while this one loaded, follow them.
                if (ModelCatalog.Find(_s.Model) != m) PrepareModel();
                else FetchGpuPackIfUseful();
            })));
        }

        // ======================================================================== graphics card

        /// <summary>
        /// Decides, before anything loads whisper, whether to use the graphics card pack. Returns false when
        /// the pack failed halfway through loading and the app must start again on the processor.
        /// </summary>
        bool ChooseNatives()
        {
            if (!_s.UseGpu || _s.GpuFailed || Nvidia.Name == null || !GpuPack.Installed) return true;
            WhisperEngine.NativeDir = GpuPack.Dir;
            try
            {
                WhisperEngine.LoadBackends();
                if (WhisperEngine.GpuName != null) return true;
                // Old driver or unsupported card. The pack's processor code still works for this session.
                Log.Write("gpu pack loaded but no CUDA device came up; staying on the processor");
                _s.GpuFailed = true;
                _s.Save();
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("gpu pack failed to load: " + ex.Message);
                _s.GpuFailed = true;
                _s.Save();
                return false;
            }
        }

        static bool IsBig(ModelInfo m) { return m != null && (m.Id == "large-v3-turbo" || m.Id == "small.en"); }

        /// <summary>Fetches the pack once Accurate or Best is in use on a PC with an NVIDIA card.</summary>
        void FetchGpuPackIfUseful()
        {
            if (_gpuCts != null || !_s.UseGpu || _s.GpuFailed || Nvidia.Name == null || !IsBig(ModelCatalog.Find(_s.Model))) return;
            if (GpuPack.Installed) { RestartWhenIdle(); return; }
            var cts = new CancellationTokenSource();
            _gpuCts = cts;
            _gpuFraction = 0;
            _gpuError = null;
            Log.Write("gpu pack: downloading for " + Nvidia.Name);
            Task.Run(() => GpuPack.Install((have, total) => _ui.BeginInvoke(new Action(() =>
            {
                if (_gpuCts != cts) return;
                _gpuFraction = (double)have / total;
                UpdateGpu();
            })), cts.Token)).ContinueWith(t => _ui.BeginInvoke(new Action(() =>
            {
                if (_gpuCts != cts) return;
                _gpuCts = null;
                if (t.IsCanceled || (t.IsFaulted && t.Exception.GetBaseException() is OperationCanceledException)) { UpdateGpu(); return; }
                if (t.IsFaulted)
                {
                    _gpuError = t.Exception.GetBaseException().Message;
                    Log.Write("gpu pack: " + _gpuError);
                    UpdateGpu();
                    return;
                }
                UpdateGpu();
                RestartWhenIdle();
            })));
            UpdateGpu();
        }

        void OnGpuChanged(bool on)
        {
            _s.UseGpu = on;
            if (on) _s.GpuFailed = false; // turning it back on means "try again"
            _s.Save();
            if (!on && _gpuCts != null) { _gpuCts.Cancel(); _gpuCts = null; }
            if (WhisperEngine.NativeDir != null)
            {
                // The pack is loaded: switching is just reloading the model on the card or the processor.
                var m = _engineModel;
                if (m != null && m.Installed && !_loading) LoadEngine(m);
            }
            else if (on) FetchGpuPackIfUseful();
            UpdateGpu();
        }

        /// <summary>The pack's DLLs can't replace ones already loaded, so the app restarts itself between dictations.</summary>
        void RestartWhenIdle()
        {
            if (WhisperEngine.NativeDir != null || !_s.UseGpu || !GpuPack.Installed) return;
            if (_restartTimer == null)
            {
                _restartTimer = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(1) };
                _restartTimer.Tick += (s, e) =>
                {
                    if (_state != State.Idle || _loading || _dlCts != null || _capturing) return;
                    _restartTimer.Stop();
                    Log.Write("restarting to use the graphics card");
                    StartAgain(!_main.Win.IsVisible);
                    Quit();
                };
            }
            _restartTimer.Start();
            UpdateGpu();
        }

        static void StartAgain(bool background)
        {
            string self = Process.GetCurrentProcess().MainModule.FileName;
            var args = new List<string> { "--relaunch" };
            if (background) args.Add("--background");
            if (Array.Exists(Environment.GetCommandLineArgs(), x => x.Equals("--portable", StringComparison.OrdinalIgnoreCase))) args.Add("--portable");
            Process.Start(new ProcessStartInfo(self, string.Join(" ", args)) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(self) });
        }

        void UpdateGpu()
        {
            string card = Nvidia.Name;
            if (card == null || _main == null) { if (_main != null) _main.SetGpu(false, false, null, false); return; }
            string line;
            bool error = false;
            if (!_s.UseGpu) line = "Off. Speech runs on your processor";
            else if (_engine != null && _engine.OnGpu) line = "Running on your " + WhisperEngine.GpuName;
            else if (_s.GpuFailed) line = "Your " + card + " couldn’t be used, so speech runs on your processor";
            else if (_gpuCts != null) line = "Downloading graphics card support · " + Math.Round(_gpuFraction * GpuPack.Size / 1e6) + " of " + GpuPack.SizeLabel;
            else if (_gpuError != null) { line = _gpuError; error = true; }
            else if (GpuPack.Installed && WhisperEngine.NativeDir == null) line = "Switching to your " + card + "…";
            else if (GpuPack.Installed) line = "Loading onto your " + card + "…";
            else
            {
                var m = ModelCatalog.Find(_s.Model);
                line = IsBig(m)
                    ? "Makes " + m.Name + " near-instant on your " + card + ". Downloads " + GpuPack.SizeLabel + " once"
                    : "Makes Accurate and Best near-instant on your " + card + ". Downloads " + GpuPack.SizeLabel + " once, when you pick one";
            }
            _main.SetGpu(true, _s.UseGpu, line, error);
        }

        void UpdateStatus()
        {
            string key = Keys.Name(_s.HotkeyVk);
            var target = ModelCatalog.Find(_s.Model);
            bool downloading = _dlCts != null && _pending != null;
            if (_modelError != null && _engine == null)
            {
                _main.SetModelStatus(_modelError, 0, false, true);
                _main.SetStatus("Speech model unavailable", _modelError + " Retrying shortly.", "error");
            }
            else if (downloading)
            {
                string mb = Math.Round(_dlFraction * _pending.Size / 1e6) + " of " + _pending.SizeLabel;
                _main.SetModelStatus("Downloading speech model · " + mb, _dlFraction, true, false);
                if (_engine != null) _main.SetStatus("Ready", "Downloading " + _pending.Name + " (" + mb + "). Using " + _engineModel.Name + " until it’s done.", "ready");
                else _main.SetStatus("Getting ready", "Downloading the speech model (" + mb + "). This happens once.", "busy");
            }
            else if (_loading || (_engine == null))
            {
                _main.SetModelStatus("Loading speech model…", 1, true, false);
                _main.SetStatus("Getting ready", "Loading the speech model…", "busy");
            }
            else
            {
                _main.SetModelStatus("Speech model ready · works offline", 1, false, false);
                if (_paused) _main.SetStatus("Paused", "Dictation is off. Resume it from the tray icon.", "paused");
                else _main.SetStatus("Ready", "Hold " + key + " in any app to dictate.", "ready");
            }
            UpdateGpu();
            if (_tray != null)
            {
                string tip = _paused ? "Utter · paused" : _engine == null ? "Utter · getting ready" : "Utter · hold " + key + " to dictate";
                _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
        }

        // ======================================================================== window + tray

        void WireWindow()
        {
            _main.KeyChosen += SetHotkey;
            _main.CaptureRequested += () => { _capturing = true; _hook.BeginCapture(); };
            _main.StartClicked += () => _main.ShowPage("TryPage");
            _main.DoneClicked += () =>
            {
                _s.SetupDone = true;
                _s.Save();
                _main.Hide();
            };
            _main.Hidden += () =>
            {
                if (_capturing) { _capturing = false; _hook.CancelCapture(); _main.CaptureCancelled(); }
                if (!_s.SetupDone) { _s.SetupDone = true; _s.Save(); }
                if (_main.Page != "HomePage") _main.ShowPage("HomePage");
                if (!_s.TrayHintShown)
                {
                    _s.TrayHintShown = true;
                    _s.Save();
                    _tray.ShowBalloonTip(4000, "Utter is running", "Hold " + Keys.Name(_s.HotkeyVk) + " in any app to dictate. Settings live in this tray icon.", Forms.ToolTipIcon.None);
                }
            };
            _main.QuitClicked += Quit;
            _main.ModelChosen += id => { _s.Model = id; _s.Save(); _main.RefreshModels(id); PrepareModel(); };
            _main.MicChosen += i => { _s.Microphone = i; _s.Save(); };
            _main.StartupChanged += on => { _s.StartWithWindows = on; _s.Save(); Installer.SetStartup(on); };
            _main.SpaceChanged += on => { _s.TrailingSpace = on; _s.Save(); };
            _main.GpuChanged += OnGpuChanged;
        }

        void OnCaptured(int vk)
        {
            _capturing = false;
            if (vk == Keys.Escape) { _main.SetHotkey(_s.HotkeyVk); return; }
            if (!Keys.IsAllowedHotkey(vk)) { _main.CaptureRejected(vk); return; }
            SetHotkey(vk);
        }

        void SetHotkey(int vk)
        {
            if (_state != State.Idle) Cancel();
            _s.HotkeyVk = vk;
            _hook.Hotkey = vk;
            _s.Save();
            _main.SetHotkey(vk);
            UpdateStatus();
        }

        void ShowHome()
        {
            _main.SetSettings(_s, _mics);
            FindMics();
            _main.SetRecent(_recent);
            if (_main.Page == null || _s.SetupDone) _main.ShowPage(_s.SetupDone ? "HomePage" : "SetupPage");
            UpdateStatus();
            _main.Show();
        }

        List<string> _mics = new List<string>();

        /// <summary>Windows' audio service can be slow to answer. Asked on the UI thread, it freezes the window until it does.</summary>
        void FindMics()
        {
            Task.Run(() => SafeMics()).ContinueWith(t => _ui.BeginInvoke(new Action(() =>
            {
                if (_mics.SequenceEqual(t.Result)) return;
                _mics = t.Result;
                _main.SetMics(_s, _mics);
            })));
        }

        /// <summary>For the first two minutes, notes in the log whenever the window stops answering, and for how long.</summary>
        void WatchWindow()
        {
            new Thread(() =>
            {
                var up = Stopwatch.StartNew();
                while (up.Elapsed.TotalSeconds < 120)
                {
                    var sent = Stopwatch.StartNew();
                    var back = new ManualResetEventSlim();
                    _ui.BeginInvoke(DispatcherPriority.Input, new Action(back.Set));
                    if (!back.Wait(1500))
                    {
                        Log.Write("frozen");
                        back.Wait();
                        Log.Write("answering again after " + sent.Elapsed.TotalSeconds.ToString("0.0") + " s");
                    }
                    Thread.Sleep(1000);
                }
            }) { IsBackground = true, Name = "Utter watch" }.Start();
        }

        static List<string> SafeMics()
        {
            try { return Recorder.ListDevices(); } catch { return new List<string>(); }
        }

        void BuildTray()
        {
            var menu = new Forms.ContextMenuStrip { ShowImageMargin = false, Font = new System.Drawing.Font("Segoe UI", 9f) };
            menu.Items.Add("Open Utter", null, (s, e) => ShowHome());
            _pauseItem = new Forms.ToolStripMenuItem("Pause dictation", null, (s, e) => TogglePause());
            menu.Items.Add(_pauseItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Quit Utter", null, (s, e) => Quit());
            _tray = new Forms.NotifyIcon { Icon = AppIcon.Tray(false, false), Text = "Utter", ContextMenuStrip = menu, Visible = true };
            _tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) ShowHome(); };
            _tray.BalloonTipClicked += (s, e) => ShowHome();
        }

        void TogglePause()
        {
            _paused = !_paused;
            if (_paused) Cancel();
            _pauseItem.Text = _paused ? "Resume dictation" : "Pause dictation";
            _tray.Icon = AppIcon.Tray(false, _paused);
            UpdateStatus();
        }

        void ListenForSignals()
        {
            var show = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.ShowEventName);
            var quit = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitEventName);
            new Thread(() =>
            {
                while (true)
                {
                    int i = WaitHandle.WaitAny(new WaitHandle[] { show, quit });
                    if (i == 0) _ui.BeginInvoke(new Action(ShowHome));
                    else { _ui.BeginInvoke(new Action(Quit)); break; }
                }
            }) { IsBackground = true, Name = "Utter signals" }.Start();
        }

        void Quit()
        {
            Log.Write("quit");
            try { Cancel(); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            try { _hook.Dispose(); } catch { }
            try { _computer.Dispose(); } catch { }
            CancelDownload();
            if (_gpuCts != null) { _gpuCts.Cancel(); _gpuCts = null; }
            if (_restartTimer != null) _restartTimer.Stop();
            try { if (_coach != null) _coach.Stop(); } catch { }
            try { if (_engine != null) _engine.Dispose(); } catch { }
            _app.Shutdown();
        }
    }
}
