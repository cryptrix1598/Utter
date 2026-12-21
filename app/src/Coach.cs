using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Utter
{
    /// <summary>
    /// Splits a live audio stream into sentences: speech starts when it gets louder than the room,
    /// and a sentence ends after a pause (or at 20 s, so a monologue still gets answered).
    /// </summary>
    internal sealed class Segmenter
    {
        const int Rate = Recorder.SampleRate;
        const int Frame = Rate * 30 / 1000;          // 30 ms
        const int PreRoll = Rate * 300 / 1000;       // keep the word's start
        const int MaxSamples = Rate * 20;
        const int MinSpeech = Rate * 450 / 1000;

        readonly int _pauseFrames;
        readonly List<float> _seg = new List<float>(Rate * 10);
        readonly Queue<float> _pre = new Queue<float>(PreRoll);
        readonly float[] _frame = new float[Frame];
        int _fill, _silent, _voiced;
        bool _inSpeech;
        double _floor = 0.004;

        /// <summary>Raised with a finished sentence: 16 kHz samples and its loudest frame (RMS).</summary>
        public event Action<float[], float> Sentence;

        /// <summary>RMS of the latest frame, for telling echo from real speech.</summary>
        public volatile float Level;
        public bool Speaking { get { return _inSpeech; } }

        public Segmenter(int pauseMs) { _pauseFrames = Math.Max(5, pauseMs / 30); }

        float _peak;

        public void Feed(float[] samples)
        {
            foreach (var v in samples)
            {
                _frame[_fill++] = v;
                if (_fill == Frame) { OnFrame(); _fill = 0; }
            }
        }

        void OnFrame()
        {
            double sum = 0;
            for (int i = 0; i < Frame; i++) sum += _frame[i] * _frame[i];
            float rms = (float)Math.Sqrt(sum / Frame);
            Level = rms;
            double threshold = Math.Max(0.008, _floor * 3);
            bool voiced = rms > threshold;
            if (!_inSpeech)
            {
                // Track the room's noise floor while nobody talks.
                _floor = _floor * 0.97 + Math.Min(rms, 0.05) * 0.03;
                foreach (var v in _frame) { _pre.Enqueue(v); if (_pre.Count > PreRoll) _pre.Dequeue(); }
                if (!voiced) return;
                _inSpeech = true;
                _seg.Clear();
                _seg.AddRange(_pre);
                _pre.Clear();
                _silent = 0; _voiced = 0; _peak = 0;
            }
            _seg.AddRange(_frame);
            if (rms > _peak) _peak = rms;
            if (voiced) { _voiced += Frame; _silent = 0; }
            else _silent++;
            if (_silent >= _pauseFrames || _seg.Count >= MaxSamples) Close();
        }

        void Close()
        {
            _inSpeech = false;
            if (_voiced < MinSpeech) { _seg.Clear(); return; }
            var h = Sentence;
            var pcm = _seg.ToArray();
            _seg.Clear();
            if (h != null) h(pcm, _peak);
        }

        public void Reset() { _seg.Clear(); _pre.Clear(); _inSpeech = false; _fill = 0; }
    }

    /// <summary>One line of the call, kept in memory only.</summary>
    internal sealed class CallLine
    {
        public string Who;   // "them" or "me"
        public string Text;
    }

    /// <summary>
    /// A live-coached call: hears both sides, transcribes each sentence, keeps the whole call in
    /// memory (never on disk) and asks AIOS2 what to say after every sentence from the prospect.
    /// </summary>
    internal sealed class CoachSession
    {
        readonly Func<WhisperEngine> _engine;
        readonly Settings _s;
        readonly Loopback _them = new Loopback();
        readonly Recorder _me = new Recorder();
        readonly Segmenter _themSeg = new Segmenter(750);
        readonly Segmenter _meSeg = new Segmenter(900);
        readonly BlockingCollection<Job> _jobs = new BlockingCollection<Job>();
        readonly List<CallLine> _lines = new List<CallLine>();
        readonly object _sync = new object();
        Thread _worker;
        volatile bool _running;
        int _askEpoch, _askRunning;
        bool _askAgain;
        long _themLoudUntil;   // ticks: the speakers were playing speech until then (echo guard)

        /// <summary>UI events, raised on worker threads.</summary>
        public event Action<string> Heard;                     // a prospect sentence
        public event Action<string, string> Suggestion;        // say, tip
        public event Action<string> Status;                    // "Listening", "Thinking", errors

        sealed class Job { public string Who; public float[] Pcm; public float Peak; }

        public CoachSession(Func<WhisperEngine> engine, Settings s)
        {
            _engine = engine;
            _s = s;
            _them.Samples += pcm =>
            {
                _themSeg.Feed(pcm);
                if (_themSeg.Level > 0.012) Interlocked.Exchange(ref _themLoudUntil, DateTime.UtcNow.AddMilliseconds(400).Ticks);
            };
            _me.Samples += (chunk, n) =>
            {
                var f = new float[n];
                for (int i = 0; i < n; i++) f[i] = chunk[i] / 32768f;
                _meSeg.Feed(f);
            };
            _themSeg.Sentence += (pcm, peak) => Enqueue("them", pcm, peak);
            _meSeg.Sentence += (pcm, peak) =>
            {
                // With speakers instead of headphones the mic also hears the prospect: skip what overlaps them.
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _themLoudUntil) || _themSeg.Speaking) return;
                Enqueue("me", pcm, peak);
            };
        }

        public bool Running { get { return _running; } }

        public bool Start(out string error)
        {
            error = null;
            if (_running) return true;
            lock (_sync) _lines.Clear();
            _themSeg.Reset(); _meSeg.Reset();
            if (!_them.Start(out error)) return false;
            string micErr;
            if (!_me.Start(_s.Microphone, out micErr))
            {
                // Still useful without the mic: it hears the prospect, just not you.
                Log.Write("coach mic: " + micErr);
            }
            _running = true;
            _worker = new Thread(Work) { IsBackground = true, Name = "Utter coach" };
            _worker.Start();
            Raise(Status, "Listening");
            return true;
        }

        /// <summary>Stops listening and forgets the call.</summary>
        public void Stop()
        {
            if (!_running) return;
            _running = false;
            _askEpoch++;
            _them.Stop();
            _me.Stop();
            Job dropped;
            while (_jobs.TryTake(out dropped)) { }
            lock (_sync) _lines.Clear();
        }

        void Enqueue(string who, float[] pcm, float peak)
        {
            if (!_running) return;
            _jobs.Add(new Job { Who = who, Pcm = pcm, Peak = peak });
        }

        void Work()
        {
            while (_running)
            {
                Job job;
                if (!_jobs.TryTake(out job, 200)) continue;
                var engine = _engine();
                if (engine == null) { Raise(Status, "Speech model is still getting ready"); continue; }
                string text;
                try
                {
                    var pcm = new float[job.Pcm.Length + Recorder.SampleRate / 4];
                    Array.Copy(job.Pcm, pcm, job.Pcm.Length);
                    text = engine.Transcribe(pcm).Trim();
                }
                catch (Exception ex) { Log.Write("coach transcribe: " + ex.Message); continue; }
                if (!_running || IsNoise(text, job.Peak)) continue;
                lock (_sync) _lines.Add(new CallLine { Who = job.Who, Text = text });
                Log.Write("coach line " + job.Who + " " + text.Length + " chars");
                if (job.Who == "them")
                {
                    Raise(Heard, text);
                    Ask();
                }
            }
        }

        static bool IsNoise(string text, float peak)
        {
            string t = text.Trim().TrimEnd('.', '!', '?', ',').Trim().ToLowerInvariant();
            if (t.Length == 0 || t.Trim('.', ' ', '-').Length == 0) return true;
            if (peak < 0.03 && (t == "you" || t == "thank you" || t == "thanks for watching" || t == "bye" || t == "so" || t == "um" || t == "uh")) return true;
            return false;
        }

        /// <summary>Asks for a suggestion; if one is already on its way, asks once more when it lands.</summary>
        void Ask()
        {
            if (Interlocked.CompareExchange(ref _askRunning, 1, 0) != 0) { _askAgain = true; return; }
            int epoch = _askEpoch;
            List<CallLine> snapshot;
            lock (_sync) snapshot = new List<CallLine>(_lines);
            Raise(Status, "Thinking");
            Task.Run(() =>
            {
                try
                {
                    string say, tip;
                    CoachClient.Ask(_s.CoachUrl, _s.CoachKey, snapshot, out say, out tip);
                    if (_running && epoch == _askEpoch)
                    {
                        Raise(Suggestion, say, tip);
                        Raise(Status, "Listening");
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("coach ask: " + ex.Message);
                    if (_running && epoch == _askEpoch) Raise(Status, ex is CoachException ? ex.Message : "Couldn’t reach AIOS2");
                }
                finally
                {
                    Interlocked.Exchange(ref _askRunning, 0);
                    if (_askAgain && _running) { _askAgain = false; Ask(); }
                }
            });
        }

        static void Raise(Action<string> h, string a) { if (h != null) h(a); }
        static void Raise(Action<string, string> h, string a, string b) { if (h != null) h(a, b); }
    }

    internal sealed class CoachException : Exception
    {
        public CoachException(string message) : base(message) { }
    }

    /// <summary>Talks to AIOS2's /api/coach/live.</summary>
    internal static class CoachClient
    {
        public const string DefaultUrl = "https://aios2-cloud.vercel.app";

        public static void Ask(string baseUrl, string key, List<CallLine> lines, out string say, out string tip)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new CoachException("Add your AIOS2 coach key");
            var sb = new StringBuilder("{\"transcript\":[");
            int start = Math.Max(0, lines.Count - 600);
            for (int i = start; i < lines.Count; i++)
            {
                if (i > start) sb.Append(',');
                sb.Append("{\"who\":\"").Append(lines[i].Who).Append("\",\"text\":");
                Json.Str(sb, lines[i].Text.Length > 2000 ? lines[i].Text.Substring(0, 2000) : lines[i].Text);
                sb.Append('}');
            }
            sb.Append("]}");

            var url = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultUrl : baseUrl.Trim().TrimEnd('/')) + "/api/coach/live";
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Headers["x-coach-key"] = key.Trim();
            req.Timeout = 25000;
            req.ReadWriteTimeout = 25000;
            var body = Encoding.UTF8.GetBytes(sb.ToString());
            using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);

            string text;
            int status;
            try
            {
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) { text = r.ReadToEnd(); status = (int)res.StatusCode; }
            }
            catch (WebException ex)
            {
                var res = ex.Response as HttpWebResponse;
                if (res == null) throw;
                using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) text = r.ReadToEnd();
                status = (int)res.StatusCode;
            }

            var obj = Json.Parse(text) as Dictionary<string, object>;
            if (obj == null) throw new CoachException("AIOS2 sent something unexpected (" + status + ")");
            object okv;
            if (!obj.TryGetValue("ok", out okv) || !(okv is bool) || !(bool)okv)
            {
                object err;
                obj.TryGetValue("error", out err);
                throw new CoachException(status == 401 ? "Wrong coach key · copy it again from AIOS2" : (err as string) ?? "AIOS2 error " + status);
            }
            var data = obj["data"] as Dictionary<string, object>;
            object sv, tv;
            say = data != null && data.TryGetValue("say", out sv) ? sv as string : null;
            tip = data != null && data.TryGetValue("tip", out tv) ? (tv as string ?? "") : "";
            if (string.IsNullOrWhiteSpace(say)) throw new CoachException("The coach had nothing to say");
        }
    }

    /// <summary>Just enough JSON for the coach: write strings, read objects/arrays/strings/numbers/bools.</summary>
    internal static class Json
    {
        public static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        public static object Parse(string s)
        {
            int i = 0;
            try { return Value(s, ref i); } catch { return null; }
        }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static object Value(string s, ref int i)
        {
            Ws(s, ref i);
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++; Ws(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = (string)Value(s, ref i);
                    Ws(s, ref i); i++; // ':'
                    d[k] = Value(s, ref i);
                    Ws(s, ref i);
                    if (s[i++] == '}') return d;
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++; Ws(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i));
                    Ws(s, ref i);
                    if (s[i++] == ']') return l;
                }
            }
            if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (s[i] != '"')
                {
                    if (s[i] == '\\')
                    {
                        i++;
                        char e = s[i];
                        if (e == 'n') sb.Append('\n');
                        else if (e == 't') sb.Append('\t');
                        else if (e == 'r') sb.Append('\r');
                        else if (e == 'b') sb.Append('\b');
                        else if (e == 'f') sb.Append('\f');
                        else if (e == 'u') { sb.Append((char)int.Parse(s.Substring(i + 1, 4), NumberStyles.HexNumber)); i += 4; }
                        else sb.Append(e);
                        i++;
                    }
                    else sb.Append(s[i++]);
                }
                i++;
                return sb.ToString();
            }
            if (s.Substring(i).StartsWith("true")) { i += 4; return true; }
            if (s.Substring(i).StartsWith("false")) { i += 5; return false; }
            if (s.Substring(i).StartsWith("null")) { i += 4; return null; }
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            return double.Parse(s.Substring(st, i - st), CultureInfo.InvariantCulture);
        }
    }
}
