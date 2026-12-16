using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using Microsoft.Win32;

namespace Utter
{
    /// <summary>
    /// Per-user install with no admin prompt: the downloaded Utter.exe copies itself to
    /// %LOCALAPPDATA%\Programs\Utter, adds a Start menu entry and an "Installed apps" entry, then relaunches.
    /// </summary>
    internal static class Installer
    {
        public const string NativesVersion = "whisper-b5907-1";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Utter";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string QuitEventName = @"Local\Utter.Quit";
        public const string ShowEventName = @"Local\Utter.Show";
        public const string MutexName = @"Local\Utter.Instance";

        static string StartMenuLink
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Utter.lnk"); }
        }

        public static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        public static void Install(string self)
        {
            Directory.CreateDirectory(Paths.InstallDir);
            for (int i = 0; ; i++)
            {
                try { File.Copy(self, Paths.InstalledExe, true); break; }
                catch (IOException) when (i < 20) { Thread.Sleep(250); }
            }
            EnsureNatives(Paths.InstallDir);
            try { CreateShortcut(StartMenuLink, Paths.InstalledExe); } catch (Exception ex) { Log.Write("shortcut: " + ex.Message); }
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    k.SetValue("DisplayName", "Utter");
                    k.SetValue("DisplayVersion", App.Version);
                    k.SetValue("Publisher", "Utter");
                    k.SetValue("DisplayIcon", Paths.InstalledExe + ",0");
                    k.SetValue("InstallLocation", Paths.InstallDir);
                    k.SetValue("UninstallString", "\"" + Paths.InstalledExe + "\" --uninstall");
                    k.SetValue("QuietUninstallString", "\"" + Paths.InstalledExe + "\" --uninstall --quiet");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", 75 * 1024, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex) { Log.Write("uninstall entry: " + ex.Message); }
            Log.Write("installed " + App.Version + " from " + self);
        }

        /// <summary>Unpacks whisper.cpp and the VC++ runtime next to the exe (once per version).</summary>
        public static void EnsureNatives(string dir)
        {
            string marker = Path.Combine(dir, "natives.version");
            try
            {
                if (File.Exists(marker) && File.ReadAllText(marker).Trim() == NativesVersion && File.Exists(Path.Combine(dir, "whisper.dll"))) return;
            }
            catch { }
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Utter.natives.zip"))
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    string dest = Path.Combine(dir, entry.Name);
                    for (int i = 0; ; i++)
                    {
                        try
                        {
                            using (var src = entry.Open())
                            using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write)) src.CopyTo(dst);
                            break;
                        }
                        catch (IOException) when (i < 12) { Thread.Sleep(250); }
                    }
                }
            }
            File.WriteAllText(marker, NativesVersion);
        }

        public static void SetStartup(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue("Utter", "\"" + Process.GetCurrentProcess().MainModule.FileName + "\" --background");
                    else if (k.GetValue("Utter") != null) k.DeleteValue("Utter");
                }
            }
            catch (Exception ex) { Log.Write("startup: " + ex.Message); }
        }

        /// <summary>Asks a running copy to exit and waits for it, so files can be replaced.</summary>
        public static void QuitRunningInstance()
        {
            try
            {
                EventWaitHandle ev;
                if (!EventWaitHandle.TryOpenExisting(QuitEventName, out ev)) return;
                ev.Set();
                ev.Dispose();
                using (var m = new Mutex(false, MutexName))
                {
                    try { if (m.WaitOne(6000)) m.ReleaseMutex(); }
                    catch (AbandonedMutexException) { m.ReleaseMutex(); }
                }
                Thread.Sleep(200);
            }
            catch (Exception ex) { Log.Write("quit running: " + ex.Message); }
        }

        public static void Uninstall(bool quiet)
        {
            if (!quiet)
            {
                var r = System.Windows.MessageBox.Show("Remove Utter and its downloaded speech models from this PC?", "Uninstall Utter",
                    System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question);
                if (r != System.Windows.MessageBoxResult.OK) return;
            }
            QuitRunningInstance();
            try { using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) if (k.GetValue("Utter") != null) k.DeleteValue("Utter"); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            try { if (File.Exists(StartMenuLink)) File.Delete(StartMenuLink); } catch { }
            try { if (Directory.Exists(Paths.Local)) Directory.Delete(Paths.Local, true); } catch { }
            // The exe can't delete its own folder while running; let cmd finish the job a moment later.
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 >nul & rmdir /s /q \"" + Paths.InstallDir + "\"")
                {
                    CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
                });
            }
            catch { }
            if (!quiet) System.Windows.MessageBox.Show("Utter has been removed.", "Utter", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }

        static void CreateShortcut(string link, string target)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            try
            {
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
                Type st = sc.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(target) });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "Free, local dictation" });
                st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc);
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
    }
}
