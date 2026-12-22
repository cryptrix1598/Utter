using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Utter
{
    /// <summary>
    /// The live coach: a clear blue glass panel at the top of the screen. It never takes focus from
    /// the call, can be dragged anywhere, and is left out of screen shares and recordings.
    /// </summary>
    internal sealed class CoachWindow
    {
        static readonly Brush White = Brushes.White;
        static readonly Brush Soft = Frozen(Color.FromRgb(0xD6, 0xE4, 0xFF));
        static readonly Brush Faint = Frozen(Color.FromArgb(0xB3, 0xD6, 0xE4, 0xFF));
        static readonly FontFamily Font = new FontFamily("Segoe UI Variable Text, Segoe UI");

        readonly Window _win;
        readonly TextBlock _status, _say, _tip, _heard, _heardLabel;
        readonly Ellipse _dot;
        readonly StackPanel _setup, _live;
        readonly TextBox _keyBox;
        IntPtr _hwnd;

        public event Action Closed;
        public event Action<string> KeySaved;

        public CoachWindow()
        {
            _dot = new Ellipse { Width = 7, Height = 7, Fill = Frozen(Color.FromRgb(0x7D, 0xD3, 0xFC)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            _status = Text("Listening", 12, Soft, FontWeights.Medium);
            var hint = Text("Right Shift to close", 11, Faint, FontWeights.Normal);
            hint.Margin = new Thickness(0, 0, 10, 0);
            var close = new Button
            {
                Content = new Path { Data = Geometry.Parse("M0,0 L8,8 M8,0 L0,8"), Stroke = White, StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round },
                Width = 24, Height = 24, Cursor = Cursors.Hand, Focusable = false, ToolTip = "Close",
                Template = RoundTemplate(), Background = Frozen(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            };
            close.Click += (s, e) => { var h = Closed; if (h != null) h(); };

            var head = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 12) };
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(_dot); left.Children.Add(_status);
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(hint); right.Children.Add(close);
            DockPanel.SetDock(left, Dock.Left); DockPanel.SetDock(right, Dock.Right);
            head.Children.Add(left); head.Children.Add(right);

            _say = Text("Waiting for them to talk…", 20, White, FontWeights.SemiBold);
            _say.LineHeight = 27;
            _tip = Text("", 13, Soft, FontWeights.Normal);
            _tip.Margin = new Thickness(0, 8, 0, 0);
            _tip.Visibility = Visibility.Collapsed;
            _heardLabel = Text("THEY SAID", 10.5, Faint, FontWeights.SemiBold);
            _heardLabel.Margin = new Thickness(0, 14, 0, 3);
            _heardLabel.Visibility = Visibility.Collapsed;
            _heard = Text("", 13, Faint, FontWeights.Normal);
            _heard.Visibility = Visibility.Collapsed;

            _live = new StackPanel();
            _live.Children.Add(_say); _live.Children.Add(_tip); _live.Children.Add(_heardLabel); _live.Children.Add(_heard);

            _keyBox = new TextBox
            {
                FontFamily = Font, FontSize = 13, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 10, 0, 10),
                Background = Frozen(Color.FromArgb(0x33, 0x00, 0x00, 0x00)), Foreground = White, CaretBrush = White,
                BorderBrush = Frozen(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            };
            var save = new Button { Content = "Save key", Padding = new Thickness(14, 6, 14, 6), HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand };
            save.Click += (s, e) => SaveKey();
            _keyBox.KeyDown += (s, e) => { if (e.Key == Key.Enter) SaveKey(); };
            _setup = new StackPanel { Visibility = Visibility.Collapsed };
            _setup.Children.Add(Text("Paste your coach key", 17, White, FontWeights.SemiBold));
            var how = Text("In AIOS2, open Assumptions and copy the key under “Live coach (Utter)”. You only do this once.", 13, Soft, FontWeights.Normal);
            how.Margin = new Thickness(0, 6, 0, 0);
            _setup.Children.Add(how); _setup.Children.Add(_keyBox); _setup.Children.Add(save);

            var body = new StackPanel();
            body.Children.Add(head); body.Children.Add(_live); body.Children.Add(_setup);

            var glass = new Border
            {
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(20, 16, 20, 20),
                BorderThickness = new Thickness(1),
                BorderBrush = Frozen(Color.FromArgb(0x80, 0x93, 0xC5, 0xFD)),
                Background = new LinearGradientBrush(Color.FromArgb(0xB8, 0x1E, 0x3A, 0x8A), Color.FromArgb(0x99, 0x25, 0x63, 0xEB), 90),
                Child = body,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.28, Color = Colors.Black },
            };
            glass.MouseLeftButtonDown += (s, e) => { try { _win.DragMove(); } catch { } };

            _win = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ShowInTaskbar = false, Topmost = true, ShowActivated = false, ResizeMode = ResizeMode.NoResize,
                Width = 480, SizeToContent = SizeToContent.Height, Title = "Utter coach",
                Content = new Border { Padding = new Thickness(12), Child = glass },
            };
            var area = SystemParameters.WorkArea;
            _win.Left = area.Left + (area.Width - _win.Width) / 2;
            _win.Top = area.Top + 16;
            _win.SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(_win).Handle;
                SetNoActivate(true);
                // Left out of screen shares and recordings (Windows 10 2004+); older Windows shows it black instead.
                if (!SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE)) SetWindowDisplayAffinity(_hwnd, WDA_MONITOR);
            };
        }

        public bool IsOpen { get { return _win.IsVisible; } }

        public void Show(bool needsKey)
        {
            _say.Text = "Waiting for them to talk…";
            _tip.Visibility = Visibility.Collapsed;
            _heard.Visibility = _heardLabel.Visibility = Visibility.Collapsed;
            _live.Visibility = needsKey ? Visibility.Collapsed : Visibility.Visible;
            _setup.Visibility = needsKey ? Visibility.Visible : Visibility.Collapsed;
            SetStatus(needsKey ? "Setup" : "Listening");
            _win.Show();
            if (needsKey)
            {
                // Typing the key needs focus; the rest of the time the panel never takes it.
                SetNoActivate(false);
                _win.Activate();
                _keyBox.Focus();
            }
        }

        public void Hide() { _win.Hide(); }

        public void SetStatus(string text)
        {
            _status.Text = text;
            bool bad = text != "Listening" && text != "Thinking" && text != "Setup";
            _dot.Fill = bad ? Frozen(Color.FromRgb(0xFC, 0xA5, 0xA5)) : text == "Thinking" ? Frozen(Color.FromRgb(0xFD, 0xE6, 0x8A)) : Frozen(Color.FromRgb(0x7D, 0xD3, 0xFC));
        }

        public void SetHeard(string text)
        {
            _heard.Text = text;
            _heard.Visibility = _heardLabel.Visibility = Visibility.Visible;
        }

        public void SetSuggestion(string say, string tip)
        {
            _say.Text = say;
            _tip.Text = tip ?? "";
            _tip.Visibility = string.IsNullOrWhiteSpace(tip) ? Visibility.Collapsed : Visibility.Visible;
        }

        void SaveKey()
        {
            string k = (_keyBox.Text ?? "").Trim();
            if (!k.StartsWith("coach_", StringComparison.Ordinal) || k.Length < 10) { SetStatus("That doesn’t look like a key"); return; }
            _setup.Visibility = Visibility.Collapsed;
            _live.Visibility = Visibility.Visible;
            SetNoActivate(true);
            SetStatus("Listening");
            var h = KeySaved;
            if (h != null) h(k);
        }

        void SetNoActivate(bool on)
        {
            if (_hwnd == IntPtr.Zero) return;
            long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64() | Native.WS_EX_TOOLWINDOW;
            ex = on ? ex | Native.WS_EX_NOACTIVATE : ex & ~Native.WS_EX_NOACTIVATE;
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        }

        static TextBlock Text(string s, double size, Brush fg, FontWeight weight)
        {
            return new TextBlock { Text = s, FontSize = size, Foreground = fg, FontWeight = weight, FontFamily = Font, TextWrapping = TextWrapping.Wrap };
        }

        static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        static ControlTemplate RoundTemplate()
        {
            var t = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content);
            t.VisualTree = border;
            return t;
        }

        const uint WDA_MONITOR = 0x1, WDA_EXCLUDEFROMCAPTURE = 0x11;

        [DllImport("user32.dll")]
        static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    }
}
