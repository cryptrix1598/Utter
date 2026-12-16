using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Utter
{
    /// <summary>Dev aid: `Utter.exe --portable --snapshot DIR` renders every screen to PNG and exits.</summary>
    internal sealed partial class App
    {
        void Snapshot(string dir)
        {
            Directory.CreateDirectory(dir);
            _ui.BeginInvoke(new Action(() =>
            {
                try
                {
                    _main.SetSettings(_s, SafeMics());
                    UpdateGpu();
                    _recent.Add("Hi Sarah, I just wanted to follow up on yesterday's meeting. Can we move the review to Thursday afternoon?");
                    _recent.Add("Remember to pick up oat milk on the way home.");
                    _main.SetRecent(_recent);
                    foreach (var page in new[] { "SetupPage", "TryPage", "HomePage" })
                    {
                        _main.ShowPage(page);
                        if (page == "SetupPage") _main.SetModelStatus("Downloading speech model · 23 of 60 MB", 0.38, true, false);
                        if (page == "TryPage") _main.SetTryText("Testing one two three. This is going straight into the box.");
                        Pump(500);
                        Save((FrameworkElement)_main.Win.Content, Path.Combine(dir, page + ".png"));
                    }
                    var steps = new Action[]
                    {
                        () => { _overlay.ShowListening(); _overlay.SetLevel(0.8f); },
                        () => { _overlay.ShowLocked(); _overlay.SetLevel(0.55f); },
                        () => _overlay.ShowWorking(),
                        () => _overlay.ShowMessage("Didn’t catch that", 5000),
                    };
                    string[] names = { "pill-listening", "pill-locked", "pill-working", "pill-message" };
                    for (int i = 0; i < steps.Length; i++)
                    {
                        steps[i]();
                        Pump(450);
                        Save(_overlay.RootElement, Path.Combine(dir, names[i] + ".png"));
                    }
                }
                catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString()); }
                Quit();
            }));
        }

        static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += (s, e) => { t.Stop(); frame.Continue = false; };
            t.Start();
            Dispatcher.PushFrame(frame);
        }

        static void Save(FrameworkElement el, string path)
        {
            el.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            el.Arrange(new Rect(el.DesiredSize));
            el.UpdateLayout();
            double scale = 2;
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(el.ActualWidth * scale), (int)Math.Ceiling(el.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                dc.DrawRectangle(new VisualBrush(el) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                    null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            }
            bmp.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(path)) enc.Save(fs);
        }
    }
}
