using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Utter
{
    internal static class Paths
    {
        public static readonly string Local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Utter");
        public static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Utter");
        public static readonly string InstalledExe = Path.Combine(InstallDir, "Utter.exe");
        public static readonly string Models = Path.Combine(Local, "models");
        public static readonly string SettingsFile = Path.Combine(Local, "settings.ini");
        public static readonly string LogFile = Path.Combine(Local, "log.txt");
    }

    internal static class Log
    {
        static readonly object Sync = new object();

        public static void Write(string line)
        {
            try
            {
                lock (Sync)
                {
                    Directory.CreateDirectory(Paths.Local);
                    var fi = new FileInfo(Paths.LogFile);
                    if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                    File.AppendAllText(Paths.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ", CultureInfo.InvariantCulture) + line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    /// <summary>Plain key=value settings. Transcripts are never written to disk.</summary>
    internal sealed class Settings
    {
        public int HotkeyVk = Keys.RightCtrl;
        public string Model = "base.en";
        public int Microphone = -1;          // -1 = Windows default
        public bool StartWithWindows = true;
        public bool TrailingSpace = true;
        public bool SetupDone;
        public bool TrayHintShown;
        public bool UseGpu = true;           // use an NVIDIA card when there is one (see GpuPack)
        public bool GpuFailed;               // the card's pack loaded but no CUDA device came up: stay on the CPU
        public string CoachKey = "";          // AIOS2 > Assumptions > Live coach
        public string CoachUrl = CoachClient.DefaultUrl;
        public bool CoachEnabled = true;      // Right Shift opens the live coach

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(Paths.SettingsFile)) return s;
                foreach (var raw in File.ReadAllLines(Paths.SettingsFile, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim(), v = raw.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "hotkey": int.TryParse(v, out s.HotkeyVk); break;
                        case "model": if (ModelCatalog.Find(v) != null) s.Model = v; break;
                        case "microphone": int.TryParse(v, out s.Microphone); break;
                        case "startWithWindows": s.StartWithWindows = v == "1"; break;
                        case "trailingSpace": s.TrailingSpace = v == "1"; break;
                        case "setupDone": s.SetupDone = v == "1"; break;
                        case "trayHintShown": s.TrayHintShown = v == "1"; break;
                        case "useGpu": s.UseGpu = v == "1"; break;
                        case "gpuFailed": s.GpuFailed = v == "1"; break;
                        case "coachKey": s.CoachKey = v; break;
                        case "coachUrl": if (v.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s.CoachUrl = v; break;
                        case "coachEnabled": s.CoachEnabled = v == "1"; break;
                    }
                }
                if (s.HotkeyVk <= 0 || s.HotkeyVk > 254) s.HotkeyVk = Keys.RightCtrl;
            }
            catch (Exception ex) { Log.Write("settings load: " + ex.Message); }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Paths.Local);
                var lines = new List<string>
                {
                    "hotkey=" + HotkeyVk,
                    "model=" + Model,
                    "microphone=" + Microphone,
                    "startWithWindows=" + (StartWithWindows ? 1 : 0),
                    "trailingSpace=" + (TrailingSpace ? 1 : 0),
                    "setupDone=" + (SetupDone ? 1 : 0),
                    "trayHintShown=" + (TrayHintShown ? 1 : 0),
                    "useGpu=" + (UseGpu ? 1 : 0),
                    "gpuFailed=" + (GpuFailed ? 1 : 0),
                    "coachKey=" + CoachKey,
                    "coachUrl=" + CoachUrl,
                    "coachEnabled=" + (CoachEnabled ? 1 : 0),
                };
                File.WriteAllLines(Paths.SettingsFile, lines, Encoding.UTF8);
            }
            catch (Exception ex) { Log.Write("settings save: " + ex.Message); }
        }
    }
}
