using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Utter
{
    /// <summary>
    /// What you see while A.T.L.A.S. uses the computer: a glow around the screen, a ring that rides on the mouse with a
    /// few words on what he's doing, a box around what he's about to press, and a card when he needs your yes.
    ///
    /// It's drawn over everything, takes no clicks (except the card) and never takes the keyboard, so whatever he's
    /// working in stays in front. Every call can come from any thread. Same looks as mac/Sources/Stage.swift.
    /// </summary>
    internal sealed class Stage
    {
        static readonly Color Blue = Color.FromRgb(64, 115, 255), Ink = Color.FromArgb(242, 5, 8, 18);
        const double MouseW = 900, MouseH = 150;   // the window that rides on the mouse, with the ring in its middle

        [DllImport("user32.dll")] static extern IntPtr GetMessageExtraInfo();

        readonly Dispatcher _ui;
        Sheet _edge, _mouse, _box, _bar, _card;
        Ellipse _ring, _wave;
        Path _arc;
        Border _tag;
        TextBlock _words, _line;
        readonly RotateTransform _spin = new RotateTransform();
        readonly ScaleTransform _grow = new ScaleTransform(1, 1);
        Action<bool?> _answer;
        DateTime _alive;
        Native.RECT _area;
        double _scale = 1;
        bool _on, _busy;
        int _frames;

        public Stage(Dispatcher ui) { _ui = ui; }

        void Main(Action f) { if (_ui != null) _ui.BeginInvoke(f); }

        // ====================================================================== from the driver

        public void Begin(string task)
        {
            Main(() =>
            {
                Build();
                _alive = DateTime.UtcNow;
                task = (task ?? "").Trim();
                _line.Text = (task == "" ? "A.T.L.A.S. is driving" : "A.T.L.A.S.   " + (task.Length > 90 ? task.Substring(0, 90) + "…" : task)) + "   ·   Esc stops";
                _tag.Opacity = 0;
                if (!_on) CompositionTarget.Rendering += Frame;
                _on = true;
                _area = new Native.RECT();
                _frames = 0;
                foreach (var s in new[] { _edge, _bar, _mouse }) s.Show();
                Place();
            });
        }

        public void End()
        {
            Main(() =>
            {
                if (!_on) return;
                _on = false;
                CompositionTarget.Rendering -= Frame;
                Settle(null);
                foreach (var s in new[] { _edge, _bar, _mouse, _box }) s.Hide();
            });
        }

        /// <summary>Still being talked to. Without this for a while, the page is gone and so is the glow.</summary>
        public void Touch() { Main(() => _alive = DateTime.UtcNow); }

        /// <summary>The words next to the mouse. `busy` turns the ring, for when he's looking or thinking.</summary>
        public void Tell(string text, bool busy = false)
        {
            Main(() =>
            {
                if (!_on) return;
                _busy = busy;
                _words.Text = text;
                _tag.Opacity = text == "" ? 0 : 1;
                if (busy) _box.Hide();
            });
        }

        /// <summary>A box around what he's going for, in screen pixels.</summary>
        public void Aim(Rect r, string text)
        {
            Tell(text);
            Main(() =>
            {
                if (!_on || r.IsEmpty) return;
                // Not around a whole page.
                if (r.Width > (_area.Right - _area.Left) * 0.9 && r.Height > (_area.Bottom - _area.Top) * 0.7) { _box.Hide(); return; }
                double pad = 16 * _scale;
                _box.Show();
                _box.Move(r.X - pad, r.Y - pad, r.Width + pad * 2, r.Height + pad * 2);
            });
        }

        /// <summary>The press itself: a ring that runs outward from the mouse.</summary>
        public void Press()
        {
            Main(() =>
            {
                if (!_on) return;
                _box.Hide();
                var t = TimeSpan.FromMilliseconds(480);
                var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
                var size = new DoubleAnimation(0.4, 2.4, t) { EasingFunction = ease };
                _grow.BeginAnimation(ScaleTransform.ScaleXProperty, size);
                _grow.BeginAnimation(ScaleTransform.ScaleYProperty, size);
                _wave.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.95, 0, t) { EasingFunction = ease });
            });
        }

        /// <summary>Asks for a yes, right on the screen. `done` hears true, false, or null when it was closed another way.</summary>
        public void Ask(string text, Action<bool?> done)
        {
            Main(() =>
            {
                if (!_on) { done(null); return; }
                Settle(null);
                _answer = done;
                Tell("Waiting for your yes");
                var words = new TextBlock { Text = text, FontSize = 15.5, FontWeight = FontWeights.Medium, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, MaxHeight = 64, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 8, 0, 0) };
                var row = new Grid { VerticalAlignment = VerticalAlignment.Bottom };
                row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) }); row.ColumnDefinitions.Add(new ColumnDefinition());
                var yes = Choice("Yes, do it", new SolidColorBrush(Blue), true);
                var no = Choice("No", new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)), false);
                Grid.SetColumn(no, 2);
                row.Children.Add(yes); row.Children.Add(no);
                var all = new Grid();
                all.Children.Add(new StackPanel { Children = { new TextBlock { Text = "BEFORE I DO THIS", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(140, 173, 255)) }, words } });
                all.Children.Add(row);
                _card = new Sheet(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(251, 5, 8, 18)), BorderBrush = new SolidColorBrush(Color.FromArgb(204, 64, 115, 255)), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(18), Padding = new Thickness(18), Margin = new Thickness(12), Child = all,
                    Effect = new DropShadowEffect { Color = Blue, BlurRadius = 20, ShadowDepth = 0, Opacity = 0.5 },
                }, false);
                _card.Show();
                double w = 404 * _scale, h = 190 * _scale;
                _card.Move(_area.Left + (_area.Right - _area.Left - w) / 2, _area.Top + (_area.Bottom - _area.Top - h) * 0.4, w, h);
            });
        }

        /// <summary>Answered somewhere else, or not needed any more.</summary>
        public void Unask() { Main(() => Settle(null)); }

        void Settle(bool? yes)
        {
            if (_card != null) { _card.Close(); _card = null; }
            var a = _answer;
            _answer = null;
            if (a != null) a(yes);
        }

        // ====================================================================== drawing

        Border Choice(string text, Brush back, bool yes)
        {
            var b = new Border { Background = back, CornerRadius = new CornerRadius(10), Height = 38, Cursor = Cursors.Hand, Child = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            // A press he made himself. A.T.L.A.S.'s own clicks carry a mark.
            b.MouseLeftButtonUp += (s, e) => { if (GetMessageExtraInfo() != Native.InjectedTag) Settle(yes); };
            b.MouseEnter += (s, e) => b.Opacity = 0.86;
            b.MouseLeave += (s, e) => b.Opacity = 1;
            return b;
        }

        static Border Pill(TextBlock text)
        {
            text.FontSize = 13; text.FontWeight = FontWeights.Medium; text.Foreground = new SolidColorBrush(Color.FromRgb(245, 245, 245)); text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            return new Border { Background = new SolidColorBrush(Ink), BorderBrush = new SolidColorBrush(Color.FromArgb(166, 64, 115, 255)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(15), Height = 30, Padding = new Thickness(13, 5, 13, 0), Child = text };
        }

        void Build()
        {
            if (_edge != null) return;
            Func<Point, Point, Brush> fade = (a, b) => new LinearGradientBrush(new GradientStopCollection { new GradientStop(Color.FromArgb(120, 64, 115, 255), 0), new GradientStop(Color.FromArgb(28, 64, 115, 255), 0.35), new GradientStop(Color.FromArgb(0, 64, 115, 255), 1) }, a, b);
            var g = new Grid();
            g.Children.Add(new Rectangle { Width = 70, HorizontalAlignment = HorizontalAlignment.Left, Fill = fade(new Point(0, 0), new Point(1, 0)) });
            g.Children.Add(new Rectangle { Width = 70, HorizontalAlignment = HorizontalAlignment.Right, Fill = fade(new Point(1, 0), new Point(0, 0)) });
            g.Children.Add(new Rectangle { Height = 70, VerticalAlignment = VerticalAlignment.Top, Fill = fade(new Point(0, 0), new Point(0, 1)) });
            g.Children.Add(new Rectangle { Height = 70, VerticalAlignment = VerticalAlignment.Bottom, Fill = fade(new Point(0, 1), new Point(0, 0)) });
            _edge = new Sheet(g, true);

            _line = new TextBlock();
            var bar = Pill(_line);
            bar.HorizontalAlignment = HorizontalAlignment.Center; bar.VerticalAlignment = VerticalAlignment.Center;
            _bar = new Sheet(bar, true);

            _box = new Sheet(new Border
            {
                Margin = new Thickness(11), CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(2), BorderBrush = new SolidColorBrush(Blue), Background = new SolidColorBrush(Color.FromArgb(28, 64, 115, 255)),
                Effect = new DropShadowEffect { Color = Blue, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.9 },
            }, true);

            var m = new Grid();
            _wave = new Ellipse { Width = 40, Height = 40, Stroke = Brushes.White, StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(56, 64, 115, 255)), Opacity = 0, RenderTransform = _grow, RenderTransformOrigin = new Point(0.5, 0.5) };
            _ring = new Ellipse { Width = 46, Height = 46, Stroke = new SolidColorBrush(Blue), StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(26, 64, 115, 255)), Effect = new DropShadowEffect { Color = Blue, BlurRadius = 16, ShadowDepth = 0, Opacity = 1 } };
            var sweep = new PathGeometry();
            for (int k = 0; k < 3; k++)
            {
                double a = k * 2.094, z = a + 1.1;
                var f = new PathFigure { StartPoint = new Point(31 + 30 * Math.Cos(a), 31 + 30 * Math.Sin(a)) };
                f.Segments.Add(new ArcSegment(new Point(31 + 30 * Math.Cos(z), 31 + 30 * Math.Sin(z)), new Size(30, 30), 0, false, SweepDirection.Clockwise, true));
                sweep.Figures.Add(f);
            }
            _arc = new Path { Data = sweep, Width = 62, Height = 62, Stroke = new SolidColorBrush(Color.FromArgb(217, 255, 255, 255)), StrokeThickness = 1.5, RenderTransform = _spin, RenderTransformOrigin = new Point(0.5, 0.5) };
            _words = new TextBlock { MaxWidth = 360 };
            _tag = Pill(_words);
            _tag.VerticalAlignment = VerticalAlignment.Center;
            m.Children.Add(_wave); m.Children.Add(_ring); m.Children.Add(_arc); m.Children.Add(_tag);
            _mouse = new Sheet(m, true);
        }

        /// <summary>Fits the drawing to the screen the mouse is on.</summary>
        void Place()
        {
            Native.POINT p;
            Native.GetCursorPos(out p);
            var mon = Native.MonitorFromPoint(p, 2);
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (!Native.GetMonitorInfo(mon, ref mi)) return;
            var r = mi.rcMonitor;
            // Now and then even when nothing moved: Windows, or the window itself, may have put it elsewhere.
            if (_frames++ % 20 == 0 || r.Left != _area.Left || r.Top != _area.Top || r.Right != _area.Right || r.Bottom != _area.Bottom)
            {
                uint dx = 96, dy = 96;
                try { Native.GetDpiForMonitor(mon, 0, out dx, out dy); } catch { }
                _scale = dx / 96.0;
                _area = r;
                _edge.Move(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                _bar.Move(mi.rcWork.Left, mi.rcWork.Bottom - 60 * _scale, mi.rcWork.Right - mi.rcWork.Left, 50 * _scale);
            }
            // Beside the mouse, on whichever side has room.
            bool right = p.X + (60 + _tag.ActualWidth) * _scale < r.Right;
            bool up = p.Y - r.Top > 70 * _scale;
            _tag.HorizontalAlignment = right ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            _tag.Margin = right ? new Thickness(MouseW / 2 + 44, up ? 68 : 0, 0, up ? 0 : 68) : new Thickness(0, up ? 68 : 0, MouseW / 2 + 44, up ? 0 : 68);
            _mouse.Move(p.X - MouseW / 2 * _scale, p.Y - MouseH / 2 * _scale, MouseW * _scale, MouseH * _scale);
        }

        void Frame(object sender, EventArgs e)
        {
            if (!_on) return;
            if ((DateTime.UtcNow - _alive).TotalSeconds > 75) { End(); return; }
            _spin.Angle = (_spin.Angle + (_busy ? 7.5 : 1.2)) % 360;
            Place();
        }

        /// <summary>A see-through window that never takes the keyboard, moved in real screen pixels.</summary>
        sealed class Sheet
        {
            readonly Window _win;
            IntPtr _hwnd;

            public Sheet(UIElement content, bool through)
            {
                _win = new Window
                {
                    WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, Topmost = true, ShowActivated = false, Focusable = false,
                    ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, Width = 10, Height = 10, Content = content, Title = "Utter",
                };
                _win.SourceInitialized += (s, e) =>
                {
                    _hwnd = new WindowInteropHelper(_win).Handle;
                    long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64() | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | (through ? Native.WS_EX_TRANSPARENT : 0);
                    Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
                };
            }

            public void Show() { if (!_win.IsVisible) _win.Show(); }
            public void Hide() { if (_win.IsVisible) _win.Hide(); }
            public void Close() { _win.Close(); }
            public void Move(double x, double y, double w, double h)
            {
                if (_hwnd != IntPtr.Zero) Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, (int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(w), (int)Math.Round(h), Native.SWP_NOACTIVATE);
            }
        }
    }
}
