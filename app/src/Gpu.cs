using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using Microsoft.Win32;

namespace Utter
{
    /// <summary>
    /// Optional NVIDIA acceleration. The official CUDA 12.4 build of the same whisper.cpp release
    /// (b5907) is downloaded once, checked against its SHA-256, and unpacked to %LOCALAPPDATA%\Utter\gpu.
    /// On an RTX 4060 it took the Best model from ~17 s to ~0.25 s per dictation.
    /// </summary>
    internal static class GpuPack
    {
        const string Url = "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-win-cuda-12.4.0-x64.zip";
        public const long Size = 735571214;
        const string Sha256 = "34f872ce724ca1ff0a4afca481853e5ee74250f8cb22153e499f953562846039";
        const string Version = "b5907-cuda12.4";

        public static string Dir { get { return Path.Combine(Paths.Local, "gpu"); } }
        static string Marker { get { return Path.Combine(Dir, "pack.version"); } }
        static string Zip { get { return Path.Combine(Paths.Local, "gpu-pack.zip"); } }

        public static string SizeLabel { get { return Math.Round(Size / 1e6) + " MB"; } }

        public static bool Installed
        {
            get
            {
                try
                {
                    return File.Exists(Marker) && File.ReadAllText(Marker).Trim() == Version
                        && File.Exists(Path.Combine(Dir, "whisper.dll")) && File.Exists(Path.Combine(Dir, "ggml-cuda.dll"));
                }
                catch { return false; }
            }
        }

        // Everything whisper needs from the release, minus the llama/parakeet/SDL extras and nvrtc, which ggml-cuda doesn't import.
        static bool Needed(string name)
        {
            string n = name.ToLowerInvariant();
            return n == "whisper.dll" || n == "ggml.dll" || n == "ggml-base.dll" || n == "ggml-cuda.dll"
                || n == "cudart64_12.dll" || n == "cublas64_12.dll" || n == "cublaslt64_12.dll"
                || (n.StartsWith("ggml-cpu-") && n.EndsWith(".dll"));
        }

        /// <summary>Downloads (resuming), verifies and unpacks the pack. Blocking.</summary>
        public static void Install(Action<long, long> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(Paths.Local);
            // The zip and the unpacked files need about 2 GB together.
            long free = new DriveInfo(Path.GetPathRoot(Paths.Local)).AvailableFreeSpace;
            long partHave = File.Exists(Zip + ".part") ? new FileInfo(Zip + ".part").Length : 0;
            if (free < 2200L * 1000 * 1000 - partHave)
                throw new Exception("Not enough disk space. Graphics card support needs about 2 GB free.");

            Downloader.Fetch(Url, Zip, Size, Sha256, "graphics card support", progress, ct);
            ct.ThrowIfCancellationRequested();
            Extract(Zip, Dir);
            try { File.Delete(Zip); } catch { }
        }

        /// <summary>Unpacks the needed DLLs into dir (replacing it) and writes the version marker last.</summary>
        public static void Extract(string zip, string dir)
        {
            string tmp = dir + ".new";
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            int n = 0;
            using (var z = ZipFile.OpenRead(zip))
                foreach (var e in z.Entries)
                    if (Needed(e.Name)) { e.ExtractToFile(Path.Combine(tmp, e.Name), true); n++; }
            if (!File.Exists(Path.Combine(tmp, "ggml-cuda.dll")) || !File.Exists(Path.Combine(tmp, "whisper.dll")))
                throw new Exception("The graphics card download was missing files.");
            // These DLLs load with the pack folder as their search root, which skips the exe's folder. Copy in the
            // Visual C++ runtime that Utter ships next to the exe, for PCs that don't have it installed in Windows.
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string rt in new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll", "vcomp140.dll" })
            {
                string src = Path.Combine(exeDir, rt);
                if (File.Exists(src) && !File.Exists(Path.Combine(tmp, rt))) File.Copy(src, Path.Combine(tmp, rt));
            }
            File.WriteAllText(Path.Combine(tmp, "pack.version"), Version);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(tmp, dir);
            Log.Write("gpu pack unpacked: " + n + " files");
        }
    }

    /// <summary>Finds an NVIDIA graphics card from the display-adapter registry, without loading any driver code.</summary>
    internal static class Nvidia
    {
        static bool _checked;
        static string _name;

        /// <summary>The card's name, or null when there is no usable NVIDIA card (none, or under 2 GB of memory).</summary>
        public static string Name
        {
            get
            {
                if (_checked) return _name;
                _checked = true;
                try { _name = Find(); } catch (Exception ex) { Log.Write("gpu detect: " + ex.Message); }
                if (_name != null && !File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"))) _name = null; // no CUDA driver
                return _name;
            }
        }

        static string Find()
        {
            const string Adapters = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using (var root = Registry.LocalMachine.OpenSubKey(Adapters))
            {
                if (root == null) return null;
                foreach (string sub in root.GetSubKeyNames())
                {
                    try
                    {
                        using (var k = root.OpenSubKey(sub))
                        {
                            if (k == null) continue;
                            string id = (k.GetValue("MatchingDeviceId") as string ?? "").ToLowerInvariant();
                            if (!id.Contains("ven_10de")) continue;
                            object mem = k.GetValue("HardwareInformation.qwMemorySize");
                            if (mem is long && (long)mem > 0 && (long)mem < 1900L * 1024 * 1024) continue;
                            return (k.GetValue("DriverDesc") as string ?? "NVIDIA graphics card").Trim();
                        }
                    }
                    catch { } // "Properties" and similar keys are not readable; skip them
                }
            }
            return null;
        }
    }
}
