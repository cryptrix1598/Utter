using System;
using System.IO;
using System.Windows.Media;

namespace Utter
{
    static class App { public const string Version = "tool"; }

    /// <summary>Build helper: writes the exe icon and PNG marks for the website.</summary>
    static class IconTool
    {
        [STAThread]
        static void Main(string[] args)
        {
            string outDir = args[0];
            Directory.CreateDirectory(outDir);
            var ink = Color.FromRgb(0x17, 0x17, 0x17);
            File.WriteAllBytes(Path.Combine(outDir, "utter.ico"), AppIcon.Ico(new[] { 16, 20, 24, 32, 40, 48, 64, 256 }, ink, Colors.White));
            foreach (int s in new[] { 32, 180, 512 })
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(AppIcon.Render(s, ink, Colors.White)));
                using (var fs = File.Create(Path.Combine(outDir, "mark-" + s + ".png"))) enc.Save(fs);
            }
            Console.WriteLine("icons written to " + outDir);
        }
    }
}
