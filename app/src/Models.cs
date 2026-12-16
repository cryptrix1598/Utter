using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;

namespace Utter
{
    internal sealed class ModelInfo
    {
        public string Id, Name, Blurb, File, Sha256;
        public long Size;
        public bool Multilingual;

        public string Path { get { return System.IO.Path.Combine(Paths.Models, File); } }
        public bool Installed
        {
            get
            {
                try { var fi = new FileInfo(Path); return fi.Exists && fi.Length == Size; }
                catch { return false; }
            }
        }
        public string SizeLabel { get { return Size >= 1000L * 1000 * 1000 ? (Size / 1e9).ToString("0.0") + " GB" : Math.Round(Size / 1e6) + " MB"; } }
    }

    internal static class ModelCatalog
    {
        // Official whisper.cpp conversions on Hugging Face, checked against their published SHA-256.
        public static readonly ModelInfo[] All =
        {
            new ModelInfo { Id = "tiny.en", Name = "Fast", Blurb = "Quickest. Good for short notes.", File = "ggml-tiny.en-q5_1.bin", Size = 32166155, Sha256 = "c77c5766f1cef09b6b7d47f21b546cbddd4157886b3b5d6d4f709e91e66c7c2b" },
            new ModelInfo { Id = "base.en", Name = "Balanced", Blurb = "Fast and accurate. Recommended.", File = "ggml-base.en-q5_1.bin", Size = 59721011, Sha256 = "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f" },
            new ModelInfo { Id = "small.en", Name = "Accurate", Blurb = "Better with names and long sentences.", File = "ggml-small.en-q5_1.bin", Size = 190098681, Sha256 = "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30" },
            new ModelInfo { Id = "large-v3-turbo", Name = "Best", Blurb = "Highest quality, any language. Quick on NVIDIA cards.", File = "ggml-large-v3-turbo-q5_0.bin", Size = 574041195, Sha256 = "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2", Multilingual = true },
        };

        public static ModelInfo Find(string id)
        {
            foreach (var m in All) if (m.Id == id) return m;
            return null;
        }

        public const string BaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";

        /// <summary>Downloads a model with resume support and verifies its checksum. Blocking.</summary>
        public static void Download(ModelInfo m, Action<long, long> progress, CancellationToken ct)
        {
            Downloader.Fetch(BaseUrl + m.File, m.Path, m.Size, m.Sha256, "speech model", progress, ct);
        }
    }

    internal static class Downloader
    {
        /// <summary>Downloads url to dest (via dest.part, resuming), then checks size and SHA-256. Blocking.</summary>
        public static void Fetch(string url, string dest, long size, string sha256, string what, Action<long, long> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            string part = dest + ".part";
            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (have > size) { File.Delete(part); have = 0; }

            for (int attempt = 0; attempt < 4 && have < size; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.UserAgent = "Utter/" + App.Version;
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 30000;
                    if (have > 0) req.AddRange(have);
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        // Server ignored the range: start over.
                        if (have > 0 && resp.StatusCode != HttpStatusCode.PartialContent) have = 0;
                        using (var src = resp.GetResponseStream())
                        using (var dst = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write))
                        {
                            var buf = new byte[1 << 16];
                            int n;
                            long lastReport = 0;
                            while ((n = src.Read(buf, 0, buf.Length)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                dst.Write(buf, 0, n);
                                have += n;
                                if (have - lastReport > 256 * 1024 || have == size)
                                {
                                    lastReport = have;
                                    progress(have, size);
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log.Write("download attempt " + attempt + ": " + ex.Message);
                    if (attempt == 3) throw new Exception("Couldn't download the " + what + ". Check your connection and try again.");
                    Thread.Sleep(1500 * (attempt + 1));
                    have = File.Exists(part) ? new FileInfo(part).Length : 0;
                }
            }

            progress(size, size);
            string hash;
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(part))
                hash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            if (hash != sha256)
            {
                File.Delete(part);
                throw new Exception("The " + what + " download was corrupted. Please try again.");
            }
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
        }
    }
}
