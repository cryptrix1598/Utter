using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Utter
{
    /// <summary>The Utter mark (a rounded tile with four voice bars), drawn in code at any size.</summary>
    internal static class AppIcon
    {
        // Bars on a 22-unit grid: x, height. Centred vertically.
        static readonly double[,] Bars = { { 5, 4 }, { 8.5, 9 }, { 12, 12 }, { 15.5, 6 } };

        public static BitmapSource Render(int px, Color tile, Color bar)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                double u = px / 22.0;
                dc.DrawRoundedRectangle(new SolidColorBrush(tile), null, new Rect(0, 0, px, px), 6 * u, 6 * u);
                var b = new SolidColorBrush(bar);
                double w = Math.Max(1.6, 2 * u);
                for (int i = 0; i < 4; i++)
                {
                    double x = Bars[i, 0] * u, h = Math.Max(w, Bars[i, 1] * u);
                    dc.DrawRoundedRectangle(b, null, new Rect(x, (px - h) / 2, w, h), w / 2, w / 2);
                }
            }
            var bmp = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(dv);
            bmp.Freeze();
            return bmp;
        }

        public static ImageSource ImageSource()
        {
            return Render(64, Color.FromRgb(0x17, 0x17, 0x17), Colors.White);
        }

        static byte[] Png(BitmapSource src)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
        }

        /// <summary>Multi-size .ico with PNG frames (Vista+).</summary>
        public static byte[] Ico(IList<int> sizes, Color tile, Color bar)
        {
            var frames = new List<byte[]>();
            foreach (int s in sizes) frames.Add(Png(Render(s, tile, bar)));
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)frames.Count);
                int offset = 6 + 16 * frames.Count;
                for (int i = 0; i < frames.Count; i++)
                {
                    int s = sizes[i];
                    w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)0); w.Write((byte)0);
                    w.Write((ushort)1); w.Write((ushort)32);
                    w.Write(frames[i].Length); w.Write(offset);
                    offset += frames[i].Length;
                }
                foreach (var f in frames) w.Write(f);
                return ms.ToArray();
            }
        }

        /// <summary>Tray icon that reads on light and dark taskbars; red while listening.</summary>
        static readonly Dictionary<string, System.Drawing.Icon> TrayCache = new Dictionary<string, System.Drawing.Icon>();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        public static System.Drawing.Icon Tray(bool listening, bool paused)
        {
            bool darkBar = Theme.TaskbarDark;
            string key = listening + "|" + paused + "|" + darkBar;
            System.Drawing.Icon cached;
            if (TrayCache.TryGetValue(key, out cached)) return cached;

            int px = Math.Max(16, System.Windows.Forms.SystemInformation.SmallIconSize.Width);
            Color tile, bar;
            if (listening) { tile = Color.FromRgb(0xEF, 0x44, 0x44); bar = Colors.White; }
            else if (darkBar) { tile = paused ? Color.FromRgb(0x8F, 0x8F, 0x8F) : Colors.White; bar = Color.FromRgb(0x17, 0x17, 0x17); }
            else { tile = paused ? Color.FromRgb(0x8F, 0x8F, 0x8F) : Color.FromRgb(0x17, 0x17, 0x17); bar = Colors.White; }

            using (var ms = new MemoryStream(Png(Render(px, tile, bar))))
            using (var bmp = new System.Drawing.Bitmap(ms))
            {
                IntPtr h = bmp.GetHicon();
                var icon = (System.Drawing.Icon)System.Drawing.Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                TrayCache[key] = icon;
                return icon;
            }
        }
    }
}
