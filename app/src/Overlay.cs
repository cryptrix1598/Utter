using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Utter
{
    /// <summary>
    /// The small pill near the bottom of the screen. It never takes focus, so text lands in
    /// whatever the user was typing in. It appears instantly (it is triggered by a key the user
    /// presses many times a day) and only animates state changes and its exit.
    /// </summary>
    internal sealed class Overlay
    {
        enum Mode { Hidden, Listening, Locked, Working, Message }

        const double W = 280, H = 100, PillH = 38;
        const int BarCount = 11;
        static readonly KeySpline EaseOut = new KeySpline(0.23, 1, 0.32, 1);
        static readonly KeySpline EaseInOut = new KeySpline(0.77, 0, 0.175, 1);

        const string Xaml = @"
<Grid {NS} Width='280' Height='100'>
  <Grid.Resources>
    <Style x:Key='Round' TargetType='Button'>
      <Setter Property='Width' Value='26'/><Setter Property='Height' Value='26'/>
      <Setter Property='Cursor' Value='Hand'/><Setter Property='Focusable' Value='False'/>
      <Setter Property='RenderTransformOrigin' Value='0.5,0.5'/>
      <Setter Property='RenderTransform'><Setter.Value><ScaleTransform/></Setter.Value></Setter>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border x:Name='B' CornerRadius='13' Background='{TemplateBinding Background}'><ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Opacity' Value='0.86'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
      <Style.Triggers>
        <Trigger Property='IsPressed' Value='True'>
          <Trigger.EnterActions><BeginStoryboard><Storyboard>
            <DoubleAnimation Storyboard.TargetProperty='RenderTransform.ScaleX' To='0.9' Duration='0:0:0.1'/>
            <DoubleAnimation Storyboard.TargetProperty='RenderTransform.ScaleY' To='0.9' Duration='0:0:0.1'/>
          </Storyboard></BeginStoryboard></Trigger.EnterActions>
          <Trigger.ExitActions><BeginStoryboard><Storyboard>
            <DoubleAnimation Storyboard.TargetProperty='RenderTransform.ScaleX' To='1' Duration='0:0:0.16'/>
            <DoubleAnimation Storyboard.TargetProperty='RenderTransform.ScaleY' To='1' Duration='0:0:0.16'/>
          </Storyboard></BeginStoryboard></Trigger.ExitActions>
        </Trigger>
      </Style.Triggers>
    </Style>
  </Grid.Resources>
  <Border x:Name='Shadow' Height='38' Width='112' CornerRadius='19' VerticalAlignment='Bottom' HorizontalAlignment='Center' Margin='0,0,0,18' Background='#121212'>
    <Border.Effect><DropShadowEffect BlurRadius='22' ShadowDepth='6' Direction='270' Opacity='0.32' Color='#000000'/></Border.Effect>
  </Border>
  <Border x:Name='Pill' Height='38' Width='112' CornerRadius='19' VerticalAlignment='Bottom' HorizontalAlignment='Center' Margin='0,0,0,18'
          Background='#121212' BorderBrush='#2BFFFFFF' BorderThickness='1' ClipToBounds='True'>
    <Grid>
      <StackPanel x:Name='Bars' Orientation='Horizontal' HorizontalAlignment='Center' VerticalAlignment='Center' Height='22'/>
      <TextBlock x:Name='Msg' Foreground='#EDEDED' FontSize='12.5' FontFamily='Segoe UI Variable Text, Segoe UI' HorizontalAlignment='Center'
                 VerticalAlignment='Center' Opacity='0' TextOptions.TextFormattingMode='Display'/>
      <Button x:Name='CancelBtn' Style='{StaticResource Round}' Background='#2EFFFFFF' HorizontalAlignment='Left' Margin='5,0,0,0' Opacity='0' IsHitTestVisible='False' ToolTip='Cancel (Esc)'>
        <Path Data='M0,0 L8,8 M8,0 L0,8' Stroke='#EDEDED' StrokeThickness='1.6' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/>
      </Button>
      <Button x:Name='StopBtn' Style='{StaticResource Round}' Background='#EF4444' HorizontalAlignment='Right' Margin='0,0,5,0' Opacity='0' IsHitTestVisible='False' ToolTip='Finish'>
        <Rectangle Width='9' Height='9' RadiusX='2' RadiusY='2' Fill='White'/>
      </Button>
    </Grid>
  </Border>
</Grid>";

        readonly Window _win;
        readonly Border _pill, _shadow;
        readonly StackPanel _bars;
        readonly TextBlock _msg;
        readonly Button _cancel, _stop;
        readonly Rectangle[] _rects = new Rectangle[BarCount];
        readonly double[] _h = new double[BarCount];
        readonly double[] _profile = new double[BarCount];
        readonly DispatcherTimer _hideTimer;
        IntPtr _hwnd;
        Mode _mode = Mode.Hidden;
        bool _rendering;
        DateTime _t0 = DateTime.Now;
        volatile float _level;

        public event Action CancelClicked, StopClicked;

        public Overlay()
        {
            var root = Theme.Parse<Grid>(Xaml, true);
            _pill = (Border)root.FindName("Pill");
            _shadow = (Border)root.FindName("Shadow");
            _bars = (StackPanel)root.FindName("Bars");
            _msg = (TextBlock)root.FindName("Msg");
            _cancel = (Button)root.FindName("CancelBtn");
            _stop = (Button)root.FindName("StopBtn");
            _cancel.Click += (s, e) => { var h = CancelClicked; if (h != null) h(); };
            _stop.Click += (s, e) => { var h = StopClicked; if (h != null) h(); };

            for (int i = 0; i < BarCount; i++)
            {
                double c = (BarCount - 1) / 2.0, d = (i - c) / (BarCount * 0.3);
                _profile[i] = 0.4 + 0.6 * Math.Exp(-d * d);
                _rects[i] = new Rectangle { Width = 3, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Fill = Brushes.White, Margin = new Thickness(1.5, 0, 1.5, 0), VerticalAlignment = VerticalAlignment.Center };
                _h[i] = 3;
                _bars.Children.Add(_rects[i]);
            }

            _win = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ShowInTaskbar = false, Topmost = true, ShowActivated = false, ResizeMode = ResizeMode.NoResize,
                Width = W, Height = H, Content = root, Focusable = false, Title = "Utter",
                Left = -10000, Top = -10000,
            };
            _win.SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(_win).Handle;
                SetClickThrough(true);
            };
            _hideTimer = new DispatcherTimer();
            _hideTimer.Tick += (s, e) => { _hideTimer.Stop(); Hide(); };
        }

        public bool Visible { get { return _mode != Mode.Hidden; } }

        public FrameworkElement RootElement { get { return (FrameworkElement)_win.Content; } }

        /// <summary>Thread-safe: called from the capture thread ~30 times a second.</summary>
        public void SetLevel(float level) { _level = level; }

        public void ShowListening()
        {
            _hideTimer.Stop();
            bool wasHidden = _mode == Mode.Hidden;
            _mode = Mode.Listening;
            _level = 0;
            if (wasHidden)
            {
                for (int i = 0; i < BarCount; i++) { _h[i] = 3; _rects[i].Height = 3; }
                SetWidth(112, false);
            }
            else SetWidth(112, true);
            Fade(_bars, 1, 120); Fade(_msg, 0, 100);
            ShowButtons(false);
            Appear();
        }

        public void ShowLocked()
        {
            _mode = Mode.Locked;
            SetWidth(176, true);
            ShowButtons(true);
        }

        public void ShowWorking()
        {
            _mode = Mode.Working;
            ShowButtons(false);
            SetWidth(84, true);
        }

        public void ShowMessage(string text, int ms)
        {
            _mode = Mode.Message;
            ShowButtons(false);
            _msg.Text = text;
            _msg.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            SetWidth(Math.Ceiling(_msg.DesiredSize.Width) + 36, !(_win.IsVisible && _win.Opacity > 0.5) ? false : true);
            Fade(_bars, 0, 100);
            Fade(_msg, 1, 160);
            Appear();
            _hideTimer.Stop();
            _hideTimer.Interval = TimeSpan.FromMilliseconds(ms);
            _hideTimer.Start();
        }

        /// <summary>Exit is quicker than any entrance and eases out.</summary>
        public void Hide()
        {
            if (_mode == Mode.Hidden) return;
            _mode = Mode.Hidden;
            _hideTimer.Stop();
            ShowButtons(false);
            var a = new DoubleAnimationUsingKeyFrames();
            a.KeyFrames.Add(new SplineDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), EaseOut));
            a.Completed += (s, e) =>
            {
                if (_mode != Mode.Hidden) return;
                _win.BeginAnimation(UIElement.OpacityProperty, null);
                _win.Opacity = 0;
                _win.Hide();
                StopRendering();
            };
            _win.BeginAnimation(UIElement.OpacityProperty, a);
        }

        void Appear()
        {
            _win.BeginAnimation(UIElement.OpacityProperty, null);
            _win.Opacity = 1;
            if (!_win.IsVisible)
            {
                _win.Show();
                Position();
            }
            else Position();
            StartRendering();
        }

        void Position()
        {
            if (_hwnd == IntPtr.Zero) return;
            IntPtr fg = Native.GetForegroundWindow();
            IntPtr mon;
            if (fg != IntPtr.Zero) mon = Native.MonitorFromWindow(fg, 2);
            else { Native.POINT p; Native.GetCursorPos(out p); mon = Native.MonitorFromPoint(p, 2); }
            var mi = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (!Native.GetMonitorInfo(mon, ref mi)) return;
            uint dx = 96, dy = 96;
            try { Native.GetDpiForMonitor(mon, 0, out dx, out dy); } catch { }
            double scale = dx / 96.0;
            int w = (int)Math.Round(W * scale), h = (int)Math.Round(H * scale);
            int x = mi.rcWork.Left + (mi.rcWork.Right - mi.rcWork.Left - w) / 2;
            int y = mi.rcWork.Bottom - h - (int)Math.Round(10 * scale);
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        void SetClickThrough(bool on)
        {
            if (_hwnd == IntPtr.Zero) return;
            long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            ex |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW;
            if (on) ex |= Native.WS_EX_TRANSPARENT; else ex &= ~Native.WS_EX_TRANSPARENT;
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        }

        void ShowButtons(bool on)
        {
            SetClickThrough(!on);
            foreach (var b in new[] { _cancel, _stop })
            {
                b.IsHitTestVisible = on;
                Fade(b, on ? 1 : 0, on ? 180 : 100);
            }
        }

        void SetWidth(double w, bool animate)
        {
            foreach (var b in new[] { _pill, _shadow })
            {
                if (!animate)
                {
                    b.BeginAnimation(FrameworkElement.WidthProperty, null);
                    b.Width = w;
                    continue;
                }
                var a = new DoubleAnimationUsingKeyFrames();
                a.KeyFrames.Add(new SplineDoubleKeyFrame(w, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)), EaseInOut));
                b.BeginAnimation(FrameworkElement.WidthProperty, a);
            }
        }

        static void Fade(UIElement e, double to, int ms)
        {
            var a = new DoubleAnimationUsingKeyFrames();
            a.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), EaseOut));
            e.BeginAnimation(UIElement.OpacityProperty, a);
        }

        void StartRendering()
        {
            if (_rendering) return;
            _rendering = true;
            CompositionTarget.Rendering += OnFrame;
        }

        void StopRendering()
        {
            if (!_rendering) return;
            _rendering = false;
            CompositionTarget.Rendering -= OnFrame;
        }

        void OnFrame(object sender, EventArgs e)
        {
            double t = (DateTime.Now - _t0).TotalSeconds;
            for (int i = 0; i < BarCount; i++)
            {
                double target;
                if (_mode == Mode.Listening || _mode == Mode.Locked)
                {
                    // Voice drives the height; a little per-bar wobble keeps it organic.
                    double wobble = 0.72 + 0.28 * Math.Sin(t * 9.0 + i * 1.7) * Math.Sin(t * 5.3 + i * 0.6);
                    target = 3 + 19 * _level * _profile[i] * wobble;
                    double k = target > _h[i] ? 0.45 : 0.14; // fast attack, slow release
                    _h[i] += (target - _h[i]) * k;
                }
                else if (_mode == Mode.Working)
                {
                    // A gentle travelling wave while whisper thinks.
                    double phase = t * 7.0 - i * 0.55;
                    target = 3 + 5 * Math.Max(0, Math.Sin(phase));
                    _h[i] += (target - _h[i]) * 0.25;
                }
                else
                {
                    _h[i] += (3 - _h[i]) * 0.2;
                }
                _rects[i].Height = Math.Max(3, _h[i]);
                // Working state narrows the pill; hide the outer bars instead of squeezing them.
                double edge = Math.Abs(i - (BarCount - 1) / 2.0);
                _rects[i].Opacity = _mode == Mode.Working ? (edge > 3.5 ? 0 : 0.85) : 1;
            }
        }
    }
}
