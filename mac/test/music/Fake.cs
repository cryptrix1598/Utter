using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

// A pretend Spotify for test.py on Windows: opens spotify: links, shows the song in its title, answers the media keys
// and plays a low note. With "wait" beside it, it shows the song but only starts when its play button is pressed.
class Fake : Form
{
    [StructLayout(LayoutKind.Sequential)] struct Copy { public IntPtr Kind; public int Size; public IntPtr Data; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, ref Copy l);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    readonly SoundPlayer _tone = new SoundPlayer(Tone());
    readonly Button _play = new Button { Text = "Play", Dock = DockStyle.Bottom }, _song = new Button { Text = "Play", Dock = DockStyle.Top };
    string _name = "";

    static MemoryStream Tone()
    {
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + 88200); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(44100); w.Write(88200); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(88200);
        for (int i = 0; i < 44100; i++) w.Write((short)(18000 * Math.Sin(2 * Math.PI * 100 * i / 44100)));
        m.Position = 0;
        return m;
    }

    Fake() { Text = "Spotify Premium"; Controls.Add(_play); Controls.Add(_song); _song.Click += (s, e) => On(true); _play.Click += (s, e) => { _name = "The wrong song"; On(true); }; }

    void On(bool on)
    {
        Text = on ? "Test Artist - " + _name : "Spotify Premium";
        try { if (on) _tone.PlayLooping(); else _tone.Stop(); } catch { }
    }

    void Open(string link)
    {
        _name = "Song " + link.Substring(link.Length - 4);
        _song.Text = "Play " + _name;
        WindowState = FormWindowState.Normal;
        Activate();
        SetForegroundWindow(Handle);
        if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wait"))) On(true);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x4A) { var c = (Copy)Marshal.PtrToStructure(m.LParam, typeof(Copy)); var t = Marshal.PtrToStringUni(c.Data); BeginInvoke(new Action(() => Open(t))); }
        if (m.Msg == 0x319 && (((long)m.LParam >> 16) & 0xFFF) == 14) { On(!Text.Contains(" - ")); m.Result = new IntPtr(1); return; }
        base.WndProc(ref m);
    }

    [STAThread]
    static void Main(string[] a)
    {
        var other = Process.GetProcessesByName("Spotify").FirstOrDefault(p => p.Id != Process.GetCurrentProcess().Id && p.MainWindowHandle != IntPtr.Zero);
        if (other != null && a.Length > 0)
        {
            var text = Marshal.StringToHGlobalUni(a[0]);
            var c = new Copy { Size = (a[0].Length + 1) * 2, Data = text };
            SendMessage(other.MainWindowHandle, 0x4A, IntPtr.Zero, ref c);
            return;
        }
        var f = new Fake();
        if (a.Length > 0) f.Shown += (s, e) => f.Open(a[0]);
        Application.Run(f);
    }
}
