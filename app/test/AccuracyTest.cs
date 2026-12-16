// Dictation accuracy benchmark. Usage:
//   AccuracyTest.exe <model.bin> <dir with refs.txt + clips> [config ...] [--show]
// Configs: greedy, greedy+prompt, beam5, beam5+prompt (default: all four).
// Every clip is scored clean, with room noise, and "rough" (quiet mic + more noise + key released early).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Utter
{
    static class App { public const string Version = "test"; }

    static class AccuracyTest
    {
        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string model = args[0], dir = args[1];
            bool show = args.Contains("--show");
            var configs = args.Skip(2).Where(a => !a.StartsWith("--")).ToList();
            if (configs.Count == 0) configs = new List<string> { "greedy", "greedy+prompt", "beam5", "beam5+prompt" };

            var clips = File.ReadAllLines(Path.Combine(dir, "refs.txt"), Encoding.UTF8)
                .Where(l => l.Contains('|'))
                .Select(l => { var p = l.Split(new[] { '|' }, 2); return new { File = p[0], Ref = p[1], Pcm = ReadWav(Path.Combine(dir, p[0])) }; })
                .ToList();
            // Options: --cond=clean,noisy,rough  --fit=on|off  --threads=N  --flash=on|off  --gpu=on|off  --multi
            Func<string, string> opt = name => args.Where(a => a.StartsWith("--" + name + "=")).Select(a => a.Substring(name.Length + 3)).FirstOrDefault();
            string[] conditions = (opt("cond") ?? "clean,noisy,rough").Split(',');
            if (opt("flash") != null) WhisperEngine.FlashAttnOverride = opt("flash") == "on";
            if (opt("gpu") != null) WhisperEngine.UseGpuOverride = opt("gpu") == "on";
            // --pack=<zip>,<dir>: unpack the graphics card pack with the app's code, then load whisper from it.
            if (opt("pack") != null)
            {
                string[] zd = opt("pack").Split(',');
                var t = Stopwatch.StartNew();
                GpuPack.Extract(zd[0], zd[1]);
                Console.WriteLine("unpacked in " + t.ElapsedMilliseconds + " ms: " + string.Join(", ", Directory.GetFiles(zd[1]).Select(Path.GetFileName)));
                WhisperEngine.NativeDir = zd[1];
            }
            if (opt("natives") != null) WhisperEngine.NativeDir = opt("natives");

            var eng = new WhisperEngine(model, args.Contains("--multi"));
            if (opt("fit") != null) eng.FitWindow = opt("fit") == "on";
            if (opt("threads") != null) eng.Threads = int.Parse(opt("threads"));
            eng.Transcribe(new float[16000]); // warm-up
            Console.WriteLine("model: " + Path.GetFileName(model) + "   clips: " + clips.Count + "   fit=" + eng.FitWindow + " threads=" + eng.Threads
                + " flash=" + eng.FlashAttn + " gpu=" + (eng.OnGpu ? WhisperEngine.GpuName : "no") + " multi=" + eng.Multilingual);
            Console.WriteLine("loaded: " + WhisperEngine.LoadedModules());
            Console.WriteLine();
            Console.WriteLine(string.Format("{0,-14}", "config") + string.Concat(conditions.Select(c => string.Format(" {0,9}", "WER " + c)))
                + string.Format("   {0,9} {1,9} {2,9}   {3,8}", "ends rec", "ends prec", "? rec", "avg ms"));

            foreach (var cfg in configs)
            {
                eng.BeamSize = cfg.StartsWith("beam") ? int.Parse(Regex.Match(cfg, @"beam(\d+)").Groups[1].Value) : 1;
                eng.Prompt = cfg.Contains("+prompt") ? WhisperEngine.DefaultPrompt : null;
                var wer = new Dictionary<string, List<double>>();
                int refEnds = 0, hypEnds = 0, hitEnds = 0, refQ = 0, hitQ = 0;
                long ms = 0; int runs = 0;
                var lines = new List<string>();
                foreach (var cond in conditions)
                {
                    wer[cond] = new List<double>();
                    foreach (var c in clips)
                    {
                        float[] audio = Degrade(c.Pcm, cond, c.File.GetHashCode());
                        var sw = Stopwatch.StartNew();
                        string hyp = eng.Transcribe(audio);
                        ms += sw.ElapsedMilliseconds; runs++;
                        var s = Score(c.Ref, hyp);
                        wer[cond].Add(s.Wer);
                        refEnds += s.RefEnds; hypEnds += s.HypEnds; hitEnds += s.HitEnds; refQ += s.RefQ; hitQ += s.HitQ;
                        if (show) lines.Add(string.Format("  [{0} {1}] {2:0}%  {3}", cond, c.File, s.Wer * 100, hyp));
                    }
                }
                Console.WriteLine(string.Format("{0,-14}", cfg) + string.Concat(conditions.Select(c => string.Format(" {0,8:0.0}%", wer[c].Average() * 100)))
                    + string.Format("   {0,8:0}% {1,8:0}% {2,8:0}%   {3,8:0}",
                    100.0 * hitEnds / Math.Max(1, refEnds), 100.0 * hitEnds / Math.Max(1, hypEnds), 100.0 * hitQ / Math.Max(1, refQ), (double)ms / runs));
                foreach (var l in lines) Console.WriteLine(l);
            }
            eng.Dispose();
            return 0;
        }

        // ------------------------------------------------------------ conditions
        static float[] Degrade(short[] pcm, string cond, int seed)
        {
            var x = pcm.Select(v => v / 32768f).ToArray();
            if (cond == "clean") return Recorder.ToFloat(pcm);
            var rnd = new Random(seed);
            double speechRms = Rms(x.Where(v => Math.Abs(v) > 0.01f).DefaultIfEmpty(0f).ToArray());
            double gain = cond == "rough" ? 0.125 : 1.0;          // rough: a quiet laptop mic (-18 dB)
            double snrDb = cond == "rough" ? 10 : 18;
            double noiseRms = speechRms * gain / Math.Pow(10, snrDb / 20);
            // Room-ish noise: white noise through a one-pole low-pass, rescaled to the target level.
            var n = new double[x.Length]; double lp = 0, acc = 0;
            for (int i = 0; i < n.Length; i++) { lp = 0.85 * lp + 0.15 * (rnd.NextDouble() * 2 - 1); n[i] = lp; acc += lp * lp; }
            double scale = noiseRms / Math.Sqrt(acc / Math.Max(1, n.Length));
            var y = new float[x.Length];
            for (int i = 0; i < y.Length; i++) y[i] = (float)(x[i] * gain + n[i] * scale);
            int len = y.Length;
            if (cond == "rough")
            {
                // The key comes up a moment before the last syllable ends.
                int last = Array.FindLastIndex(x, v => Math.Abs(v) > 0.02f);
                if (last > 0) len = Math.Max(1600, last - 16000 / 10); // 100 ms early
            }
            var shorts = new short[len];
            for (int i = 0; i < len; i++) shorts[i] = (short)Math.Max(-32768, Math.Min(32767, y[i] * 32768));
            return Recorder.ToFloat(shorts);
        }

        static double Rms(float[] v) { double s = 0; foreach (var f in v) s += f * f; return Math.Sqrt(s / Math.Max(1, v.Length)); }

        // ------------------------------------------------------------ scoring
        struct Tok { public string W; public bool End; public bool Q; }
        struct Result { public double Wer; public int RefEnds, HypEnds, HitEnds, RefQ, HitQ; }

        static List<Tok> Tokens(string s)
        {
            var list = new List<Tok>();
            foreach (var raw in s.Replace('’', '\'').Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string w = Regex.Replace(raw.ToLowerInvariant(), @"[^a-z0-9']", "");
                if (w.Length == 0) continue;
                list.Add(new Tok { W = w, End = Regex.IsMatch(raw, @"[.?!]$"), Q = raw.EndsWith("?") });
            }
            return list;
        }

        static Result Score(string reference, string hypothesis)
        {
            var r = Tokens(reference); var h = Tokens(hypothesis);
            int[,] d = new int[r.Count + 1, h.Count + 1];
            for (int i = 0; i <= r.Count; i++) d[i, 0] = i;
            for (int j = 0; j <= h.Count; j++) d[0, j] = j;
            for (int i = 1; i <= r.Count; i++)
                for (int j = 1; j <= h.Count; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (r[i - 1].W == h[j - 1].W ? 0 : 1));
            var res = new Result { Wer = (double)d[r.Count, h.Count] / Math.Max(1, r.Count) };
            res.RefEnds = r.Count(t => t.End); res.HypEnds = h.Count(t => t.End); res.RefQ = r.Count(t => t.Q);
            // Walk the alignment back; a sentence end counts as found when the aligned word also ends a sentence.
            int a = r.Count, b = h.Count;
            while (a > 0 && b > 0)
            {
                int sub = d[a - 1, b - 1] + (r[a - 1].W == h[b - 1].W ? 0 : 1);
                if (d[a, b] == sub)
                {
                    if (r[a - 1].End && h[b - 1].End) res.HitEnds++;
                    if (r[a - 1].Q && h[b - 1].Q) res.HitQ++;
                    a--; b--;
                }
                else if (d[a, b] == d[a - 1, b] + 1) a--;
                else b--;
            }
            return res;
        }

        static short[] ReadWav(string path)
        {
            var b = File.ReadAllBytes(path);
            int pos = 12;
            while (pos + 8 <= b.Length)
            {
                string id = Encoding.ASCII.GetString(b, pos, 4);
                int len = BitConverter.ToInt32(b, pos + 4);
                if (id == "data") { var s = new short[len / 2]; Buffer.BlockCopy(b, pos + 8, s, 0, len); return s; }
                pos += 8 + len + (len & 1);
            }
            throw new Exception("no data chunk");
        }
    }
}
