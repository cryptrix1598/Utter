using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Utter
{
    /// <summary>First-run setup (pick a key, try it) and the settings screen, in one small window.</summary>
    internal sealed class MainWindow
    {
        static readonly KeySpline EaseOut = new KeySpline(0.23, 1, 0.32, 1);

        public readonly Window Win;
        readonly FrameworkElement _root;
        readonly Dictionary<string, object> _el = new Dictionary<string, object>();
        readonly List<RadioButton> _modelButtons = new List<RadioButton>();
        bool _quiet; // suppress events while we set controls from code
        public string Page { get; private set; }

        public event Action<int> KeyChosen;
        public event Action CaptureRequested, StartClicked, DoneClicked, QuitClicked, Hidden;
        public event Action<string> ModelChosen;
        public event Action<int> MicChosen;
        public event Action<bool> StartupChanged, SpaceChanged, GpuChanged;

        public MainWindow(bool dark)
        {
            _root = Theme.Parse<FrameworkElement>(ReadResource("Utter.Main.xaml"), dark);
            Win = new Window
            {
                Title = "Utter",
                Content = _root,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = (Brush)Application.Current.Resources["Bg"],
                ShowInTaskbar = true,
                // Never taller than the screen; the page scrolls instead.
                MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 48),
            };
            WindowChrome.SetWindowChrome(Win, new WindowChrome
            {
                CaptionHeight = 0,
                GlassFrameThickness = new Thickness(0, 0, 0, 1),
                ResizeBorderThickness = new Thickness(0),
                UseAeroCaptionButtons = false,
            });
            try { Win.Icon = AppIcon.ImageSource(); } catch { }
            Win.SourceInitialized += (s, e) =>
            {
                var hwnd = new WindowInteropHelper(Win).Handle;
                int round = 2, darkOn = dark ? 1 : 0;
                Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
                Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkOn, 4);
            };
            Win.Closing += (s, e) => { e.Cancel = true; Hide(); };

            E<FrameworkElement>("TitleBar").MouseLeftButtonDown += (s, e) => { try { Win.DragMove(); } catch { } };
            E<Button>("CloseBtn").Click += (s, e) => Hide();
            E<Button>("StartBtn").Click += (s, e) => Raise(StartClicked);
            E<Button>("DoneBtn").Click += (s, e) => Raise(DoneClicked);
            E<Button>("QuitBtn").Click += (s, e) => Raise(QuitClicked);
            E<Button>("ChangeKeyBtn").Click += (s, e) =>
            {
                E<Button>("ChangeKeyBtn").Content = "Press a key…";
                Raise(CaptureRequested);
            };

            Choice("KeyRCtrl", Keys.RightCtrl);
            Choice("KeyRAlt", Keys.RightAlt);
            Choice("KeyCaps", Keys.CapsLock);
            E<RadioButton>("KeyOther").Click += (s, e) =>
            {
                E<RadioButton>("KeyOther").Content = "Press any key…";
                Raise(CaptureRequested);
            };

            foreach (var m in ModelCatalog.All)
            {
                var info = m;
                var rb = new RadioButton
                {
                    Style = (Style)Application.Current.Resources["Choice"],
                    GroupName = "model",
                    Margin = new Thickness(0, 0, _modelButtons.Count % 2 == 0 ? 6 : 0, 6),
                    DataContext = info,
                };
                rb.Checked += (s, e) => { if (!_quiet) { var h = ModelChosen; if (h != null) h(info.Id); } };
                _modelButtons.Add(rb);
                E<UniformGrid>("ModelGrid").Children.Add(rb);
            }

            E<ComboBox>("MicBox").SelectionChanged += (s, e) =>
            {
                if (_quiet) return;
                var h = MicChosen;
                if (h != null) h(E<ComboBox>("MicBox").SelectedIndex - 1);
            };
            E<CheckBox>("StartupBox").Click += (s, e) => { var h = StartupChanged; if (h != null) h(E<CheckBox>("StartupBox").IsChecked == true); };
            E<CheckBox>("SpaceBox").Click += (s, e) => { var h = SpaceChanged; if (h != null) h(E<CheckBox>("SpaceBox").IsChecked == true); };
            E<CheckBox>("GpuBox").Click += (s, e) => { var h = GpuChanged; if (h != null) h(E<CheckBox>("GpuBox").IsChecked == true); };
            E<TextBlock>("VersionText").Text = "Utter " + App.Version;
        }

        static void Raise(Action a) { if (a != null) a(); }

        T E<T>(string name) where T : class
        {
            object o;
            if (!_el.TryGetValue(name, out o)) { o = _root.FindName(name); _el[name] = o; }
            return (T)o;
        }

        void Choice(string name, int vk)
        {
            E<RadioButton>(name).Checked += (s, e) => { if (!_quiet) { var h = KeyChosen; if (h != null) h(vk); } };
        }

        public static string ReadResource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var r = new StreamReader(s)) return r.ReadToEnd();
        }

        // ------------------------------------------------------------------ pages

        public void ShowPage(string page)
        {
            Page = page;
            foreach (var p in new[] { "SetupPage", "TryPage", "HomePage" })
            {
                var el = E<FrameworkElement>(p);
                bool on = p == page;
                el.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on && Win.IsVisible) Enter(el);
            }
            E<ScrollViewer>("Scroller").ScrollToTop();
            if (page == "TryPage") Win.Dispatcher.BeginInvoke(new Action(() => E<TextBox>("TryBox").Focus()), DispatcherPriority.Input);
        }

        /// <summary>Page entrance: fade up a few pixels with a strong ease-out.</summary>
        static void Enter(FrameworkElement el)
        {
            var tt = new TranslateTransform(0, 8);
            el.RenderTransform = tt;
            el.Opacity = 0;
            var y = new DoubleAnimationUsingKeyFrames();
            y.KeyFrames.Add(new SplineDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), EaseOut));
            var o = new DoubleAnimationUsingKeyFrames();
            o.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), EaseOut));
            tt.BeginAnimation(TranslateTransform.YProperty, y);
            el.BeginAnimation(UIElement.OpacityProperty, o);
        }

        public void Show()
        {
            if (!Win.IsVisible) Win.Show();
            if (Win.WindowState == WindowState.Minimized) Win.WindowState = WindowState.Normal;
            Win.Activate();
            Win.Topmost = true; Win.Topmost = false; // reliably bring to front
            Win.Focus();
        }

        public void Hide()
        {
            if (!Win.IsVisible) return;
            Win.Hide();
            Raise(Hidden);
        }

        // ------------------------------------------------------------------ setup page

        public void SetHotkey(int vk)
        {
            string name = Keys.Name(vk);
            _quiet = true;
            E<RadioButton>("KeyRCtrl").IsChecked = vk == Keys.RightCtrl;
            E<RadioButton>("KeyRAlt").IsChecked = vk == Keys.RightAlt;
            E<RadioButton>("KeyCaps").IsChecked = vk == Keys.CapsLock;
            bool other = vk != Keys.RightCtrl && vk != Keys.RightAlt && vk != Keys.CapsLock;
            E<RadioButton>("KeyOther").IsChecked = other;
            E<RadioButton>("KeyOther").Content = other ? name : "Another key…";
            _quiet = false;

            E<TextBlock>("KeyName").Text = name;
            E<TextBlock>("KeyHint").Text = "Press it now to try it out";
            E<TextBlock>("TryLine").Text = "Click the box, hold " + name + ", and say something.";
            E<TextBlock>("Tip1Key").Text = name;
            E<TextBlock>("Tip2Key").Text = name;
            E<TextBlock>("HomeKey").Text = name;
            E<Button>("ChangeKeyBtn").Content = "Change";
        }

        public void CaptureCancelled()
        {
            E<Button>("ChangeKeyBtn").Content = "Change";
        }

        public void CaptureRejected(int vk)
        {
            E<TextBlock>("KeyHint").Text = Keys.Name(vk) + " is needed for typing. Pick another key.";
            E<RadioButton>("KeyOther").Content = "Another key…";
            E<Button>("ChangeKeyBtn").Content = "Change";
        }

        /// <summary>The big keycap physically sinks while the real key is held.</summary>
        public void KeyVisual(bool down)
        {
            var a = new DoubleAnimationUsingKeyFrames();
            a.KeyFrames.Add(new SplineDoubleKeyFrame(down ? 4 : 0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(down ? 70 : 160)), EaseOut));
            ((TranslateTransform)_root.FindName("KeyShift")).BeginAnimation(TranslateTransform.YProperty, a);
            if (down) E<TextBlock>("KeyHint").Text = "That’s the one. Release it whenever you’re ready.";
            else E<TextBlock>("KeyHint").Text = "Works in every app. Click Start dictating when you’re ready.";
        }

        /// <summary>Model download/load status for both the setup page and the home page.</summary>
        public void SetModelStatus(string line, double fraction, bool busy, bool error)
        {
            E<TextBlock>("ModelLine").Text = line;
            E<TextBlock>("ModelPct").Text = busy && fraction > 0 ? Math.Floor(fraction * 100) + "%" : "";
            E<TextBlock>("ModelLine").Foreground = (Brush)Application.Current.Resources[error ? "Danger" : "Faint"];
            SetBar("ModelBarWrap", "ModelBar", fraction, busy || fraction >= 1);
            SetBar("HomeBarWrap", "HomeBar", fraction, busy);
        }

        void SetBar(string wrapName, string barName, double fraction, bool visible)
        {
            var wrap = E<FrameworkElement>(wrapName);
            wrap.Visibility = visible ? Visibility.Visible : (wrapName == "ModelBarWrap" ? Visibility.Hidden : Visibility.Collapsed);
            double w = (wrap.ActualWidth > 0 ? wrap.ActualWidth : 392) * Math.Max(0, Math.Min(1, fraction));
            var a = new DoubleAnimationUsingKeyFrames();
            a.KeyFrames.Add(new SplineDoubleKeyFrame(w, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240)), EaseOut));
            E<FrameworkElement>(barName).BeginAnimation(FrameworkElement.WidthProperty, a);
        }

        public void SetTryText(string text)
        {
            E<TextBox>("TryBox").Text = text;
        }

        // ------------------------------------------------------------------ home page

        public void SetStatus(string title, string line, string state)
        {
            E<TextBlock>("StatusTitle").Text = title;
            E<TextBlock>("StatusLine").Text = line;
            var c = (Color)ColorConverter.ConvertFromString(state == "ready" ? "#22C55E" : state == "error" ? "#EF4444" : state == "paused" ? "#A1A1A1" : "#F59E0B");
            E<System.Windows.Shapes.Ellipse>("StatusDot").Fill = new SolidColorBrush(c);
            E<System.Windows.Shapes.Ellipse>("StatusHalo").Fill = new SolidColorBrush(c);
        }

        public void SetMics(Settings s, List<string> mics)
        {
            bool q = _quiet;
            _quiet = true;
            var box = E<ComboBox>("MicBox");
            box.Items.Clear();
            box.Items.Add("Windows default");
            foreach (var m in mics) box.Items.Add(m);
            box.SelectedIndex = s.Microphone >= 0 && s.Microphone < mics.Count ? s.Microphone + 1 : 0;
            _quiet = q;
        }

        public void SetSettings(Settings s, List<string> mics)
        {
            SetMics(s, mics);
            _quiet = true;
            E<CheckBox>("StartupBox").IsChecked = s.StartWithWindows;
            E<CheckBox>("SpaceBox").IsChecked = s.TrailingSpace;
            RefreshModels(s.Model);
            _quiet = false;
            SetHotkey(s.HotkeyVk);
        }

        /// <summary>The graphics card switch under the model picker. Hidden on PCs without an NVIDIA card.</summary>
        public void SetGpu(bool show, bool on, string line, bool error)
        {
            var box = E<CheckBox>("GpuBox");
            box.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            box.IsChecked = on;
            E<TextBlock>("GpuLine").Text = line ?? "";
            E<TextBlock>("GpuLine").Foreground = (Brush)Application.Current.Resources[error ? "Danger" : "Faint"];
        }

        public void RefreshModels(string selected)
        {
            bool q = _quiet;
            _quiet = true;
            foreach (var rb in _modelButtons)
            {
                var m = (ModelInfo)rb.DataContext;
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock { Text = m.Name, Style = (Style)Application.Current.Resources["Label"] });
                sp.Children.Add(new TextBlock { Text = m.SizeLabel + (m.Installed ? " · on this PC" : ""), Style = (Style)Application.Current.Resources["Small"], Margin = new Thickness(0, 1, 0, 0) });
                rb.Content = sp;
                rb.ToolTip = m.Blurb;
                rb.IsChecked = m.Id == selected;
            }
            var sel = ModelCatalog.Find(selected);
            if (sel != null) E<TextBlock>("ModelHint").Text = sel.Name + ": " + sel.Blurb;
            _quiet = q;
        }

        public void SetRecent(IList<string> items)
        {
            var list = E<StackPanel>("RecentList");
            list.Children.Clear();
            E<TextBlock>("RecentEmpty").Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            for (int i = 0; i < items.Count && i < 3; i++)
            {
                string text = items[i];
                var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var tb = new TextBlock
                {
                    Text = text, Style = (Style)Application.Current.Resources["Body"], FontSize = 13, Foreground = (Brush)Application.Current.Resources["Ink"],
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 40, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
                };
                var copy = new Button { Content = "Copy", Style = (Style)Application.Current.Resources["Ghost"], Height = 28, VerticalAlignment = VerticalAlignment.Center };
                copy.Click += (s, e) =>
                {
                    if (Paster.TrySet(text))
                    {
                        copy.Content = "Copied";
                        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
                        t.Tick += (s2, e2) => { t.Stop(); copy.Content = "Copy"; };
                        t.Start();
                    }
                };
                Grid.SetColumn(copy, 1);
                row.Children.Add(tb);
                row.Children.Add(copy);
                var card = new Border
                {
                    CornerRadius = new CornerRadius(10), Background = (Brush)Application.Current.Resources["Surface"],
                    BorderBrush = (Brush)Application.Current.Resources["Line"], BorderThickness = new Thickness(1),
                    Padding = new Thickness(12, 8, 8, 8), Margin = new Thickness(0, 0, 0, 6), Child = row,
                };
                row.Margin = new Thickness(0);
                list.Children.Add(card);
            }
        }
    }
}
