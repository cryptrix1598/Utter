using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Utter
{
    /// <summary>
    /// Plays spoken questions into the live coach in real time and times the answer. The Mac's is mac/test/coach.
    /// Args: model.bin, then file.wav=lastword for each question. Needs mac/test/coach/server.py running.
    /// </summary>
    static class CoachTest
    {
        static int Main(string[] args)
        {
            var engine = new WhisperEngine(args[0], false);
            engine.Transcribe(new float[32000]);
            var s = new Settings { CoachKey = "coach_test1234567890", CoachUrl = "http://127.0.0.1:8899" };
            var coach = new CoachSession(() => engine, s);
            var gate = new object();
            string heard = "", said = "", want = "";
            DateTime spokeUntil = DateTime.MaxValue;
            double first = -1;
            bool done = false;
            coach.Heard += t => { lock (gate) heard = t; };
            coach.Status += t => { lock (gate) { if (t == "Listening") { if (first >= 0) done = true; } else if (t != "Thinking") Console.WriteLine("STATUS " + t); } };
            coach.Suggestion += (say, tip) =>
            {
                lock (gate)
                {
                    said = say + (tip.Length > 0 ? " [tip: " + tip + "]" : "");
                    // An answer to half the question doesn't count.
                    if (first < 0 && heard.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0) first = (DateTime.UtcNow - spokeUntil).TotalMilliseconds;
                }
            };
            string err;
            if (!coach.Start(out err, false)) { Console.WriteLine("STATUS " + err); return 1; }
            Thread.Sleep(1000);
            int failed = 0;
            foreach (var a in args.Skip(1))
            {
                var parts = a.Split('=');
                var pcm = Wav(parts[0]);
                int end = Array.FindLastIndex(pcm, v => Math.Abs(v) > 0.02f) + 1;
                var began = DateTime.UtcNow;
                lock (gate) { want = parts[1]; heard = said = ""; first = -1; done = false; spokeUntil = began.AddSeconds(end / 16000.0); }
                // The question, then silence until it's answered.
                for (int i = 0; i < end + 16000 * 20; i += 320)
                {
                    var wait = began.AddSeconds(i / 16000.0) - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                    var chunk = new float[320];
                    if (i < end) Array.Copy(pcm, i, chunk, 0, Math.Min(320, end - i));
                    coach.Hear(chunk);
                    lock (gate) if (done && i > end + 16000) break;
                }
                lock (gate)
                {
                    if (!done) failed++;
                    Console.WriteLine((done ? "FIRST WORDS " + (int)first + " ms after they stopped" : "NO ANSWER") + "\nHEARD  " + heard + "\nSAY    " + said + "\n");
                }
            }
            coach.Stop();
            return failed;
        }

        static float[] Wav(string path)
        {
            var b = File.ReadAllBytes(path);
            int pos = 12;
            while (System.Text.Encoding.ASCII.GetString(b, pos, 4) != "data") pos += 8 + BitConverter.ToInt32(b, pos + 4);
            var f = new float[Math.Min(BitConverter.ToInt32(b, pos + 4), b.Length - pos - 8) / 2];
            for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, pos + 8 + i * 2) / 32768f;
            return f;
        }
    }
}
