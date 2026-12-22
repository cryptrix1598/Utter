using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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

        readonly int _pauseFrames, _draftFrames;
        readonly List<float> _seg = new List<float>(Rate * 10);
        readonly Queue<float> _pre = new Queue<float>(PreRoll);
        readonly float[] _frame = new float[Frame];
        int _fill, _silent, _voiced;
        bool _inSpeech, _drafted;
        double _floor = 0.004;

        /// <summary>Raised with a finished sentence: 16 kHz samples and its loudest frame (RMS).</summary>
        public event Action<float[], float> Sentence;
        /// <summary>A short pause: they may be done. Raised before Sentence, with the same speech.</summary>
        public event Action<float[], float> Draft;
        /// <summary>They weren't done: the last draft is out of date.</summary>
        public event Action Resumed;

        /// <summary>RMS of the latest frame, for telling echo from real speech.</summary>
        public volatile float Level;
        public bool Speaking { get { return _inSpeech; } }

        public Segmenter(int pauseMs, int draftMs = 0) { _pauseFrames = Math.Max(5, pauseMs / 30); _draftFrames = draftMs / 30; }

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
                _silent = 0; _voiced = 0; _peak = 0; _drafted = false;
            }
            _seg.AddRange(_frame);
            if (rms > _peak) _peak = rms;
            if (voiced)
            {
                _voiced += Frame; _silent = 0;
                if (_drafted) { _drafted = false; var h = Resumed; if (h != null) h(); }
            }
            else _silent++;
            if (_draftFrames > 0 && _silent == _draftFrames && _voiced >= MinSpeech)
            {
                _drafted = true;
                var h = Draft;
                if (h != null) h(_seg.ToArray(), _peak);
            }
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

        public void Reset() { _seg.Clear(); _pre.Clear(); _inSpeech = false; _drafted = false; _fill = 0; }
    }

    /// <summary>One line of the call, kept in memory only.</summary>
    internal sealed class CallLine
    {
        public string Who;   // "them" or "me"
        public string Text;
    }

    /// <summary>
    /// A live-coached call: hears both sides, keeps the whole call in memory (never on disk)
    /// and asks AIOS2 what to say every time the prospect pauses.
    ///
    /// Speed matters more than anything here, so nothing waits its turn: the first short pause
    /// already transcribes and asks, and the answer shows as it's written. If the prospect was
    /// only taking a breath, the next pause asks again with everything they said.
    /// The Mac app's Coach.swift works the same way; change them together.
    /// </summary>
    internal sealed class CoachSession
    {
        readonly Func<WhisperEngine> _engine;
        readonly Settings _s;
        readonly Loopback _them = new Loopback();
        readonly Recorder _me = new Recorder();
        readonly Segmenter _themSeg = new Segmenter(750, 270);
        readonly Segmenter _meSeg = new Segmenter(900);
        readonly BlockingCollection<Job> _jobs = new BlockingCollection<Job>();
        readonly object _sync = new object();   // guards everything below
        readonly List<CallLine> _lines = new List<CallLine>();
        Turn _turn;
        CoachRequest _asking;
        volatile bool _running;
        volatile int _epoch;   // one per call, so nothing from an old call lands in a new one
        long _themLoudUntil;   // ticks: the speakers were playing speech until then (echo guard)

        /// <summary>UI events, raised on worker threads.</summary>
        public event Action<string> Heard;                     // what the prospect just said
        public event Action<string, string> Suggestion;        // say, tip; grows as it's written
        public event Action<string> Status;                    // "Listening", "Thinking", errors

        /// <summary>Speech to transcribe. Done gets the text, or null when it wasn't speech.</summary>
        sealed class Job { public int Epoch; public float[] Pcm; public float Peak; public Action<string> Done; }

        /// <summary>What the prospect is saying right now.</summary>
        sealed class Turn { public string Text; public bool Current = true, Closed; public readonly Stopwatch Since = Stopwatch.StartNew(); }

        public CoachSession(Func<WhisperEngine> engine, Settings s)
        {
            _engine = engine;
            _s = s;
            _them.Samples += Hear;
            _me.Samples += (chunk, n) =>
            {
                var f = new float[n];
                for (int i = 0; i < n; i++) f[i] = chunk[i] / 32768f;
                _meSeg.Feed(f);
            };
            _themSeg.Draft += Paused;
            _themSeg.Resumed += () => { lock (_sync) { if (_turn != null) _turn.Current = false; _turn = null; } };
            _themSeg.Sentence += Finished;
            _meSeg.Sentence += (pcm, peak) =>
            {
                // With speakers instead of headphones the mic also hears the prospect: skip what overlaps them.
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _themLoudUntil) || _themSeg.Speaking) return;
                Transcribe(pcm, peak, text => { if (text != null) Add("me", text); });
            };
        }

        /// <summary>The prospect's side of the call, 16 kHz mono.</summary>
        internal void Hear(float[] pcm)
        {
            _themSeg.Feed(pcm);
            if (_themSeg.Level > 0.012) Interlocked.Exchange(ref _themLoudUntil, DateTime.UtcNow.AddMilliseconds(400).Ticks);
        }

        public bool Running { get { return _running; } }

        public bool Start(out string error, bool listen = true)
        {
            error = null;
            if (_running) return true;
            lock (_sync) { _lines.Clear(); _turn = null; }
            _themSeg.Reset(); _meSeg.Reset();
            int epoch = ++_epoch;
            _running = true;
            if (listen)
            {
                if (!_them.Start(out error)) { _running = false; return false; }
                string micErr;
                // Still useful without the mic: it hears the prospect, just not you.
                if (!_me.Start(_s.Microphone, out micErr)) Log.Write("coach mic: " + micErr);
            }
            new Thread(() => Work(epoch)) { IsBackground = true, Name = "Utter coach" }.Start();
            new Thread(() => KeepWarm(epoch)) { IsBackground = true, Name = "Utter coach warm" }.Start();
            Raise(Status, "Listening");
            return true;
        }

        /// <summary>Stops listening and forgets the call.</summary>
        public void Stop()
        {
            if (!_running) return;
            _running = false;
            _epoch++;
            _them.Stop();
            _me.Stop();
            Job dropped;
            while (_jobs.TryTake(out dropped)) { }
            lock (_sync)
            {
                if (_asking != null) _asking.Cancel();
                _asking = null; _turn = null; _lines.Clear();
            }
        }

        bool Live(int epoch) { return _running && epoch == _epoch; }

        /// <summary>Keeps connections open and AIOS2 awake, so the first question isn't the slow one.</summary>
        void KeepWarm(int epoch)
        {
            for (int i = 0; Live(epoch); i++)
            {
                if (i % 50 == 0) CoachClient.Warm(_s.CoachUrl, _s.CoachKey);   // every 25 s
                Thread.Sleep(500);
            }
        }

        void Paused(float[] pcm, float peak)
        {
            var t = new Turn();
            lock (_sync) _turn = t;
            Transcribe(pcm, peak, text =>
            {
                lock (_sync)
                {
                    // Moved on, unless the turn ended meanwhile: then it still belongs in the call.
                    if (!t.Current || text == null) { t.Current = false; return; }
                    t.Text = text;
                    var call = new List<CallLine>(_lines) { new CallLine { Who = "them", Text = text } };
                    if (t.Closed) Add("them", text);
                    Ask(call, text, t.Since);
                }
            });
        }

        void Finished(float[] pcm, float peak)
        {
            lock (_sync)
            {
                var t = _turn;
                if (t != null)   // the pause already did the work
                {
                    t.Closed = true; _turn = null;
                    if (t.Text != null) Add("them", t.Text);
                    return;
                }
            }
            var since = Stopwatch.StartNew();   // 20 s without a pause
            Transcribe(pcm, peak, text =>
            {
                if (text == null) return;
                lock (_sync) { Add("them", text); Ask(new List<CallLine>(_lines), text, since); }
            });
        }

        void Add(string who, string text)
        {
            if (!_running) return;
            lock (_sync) _lines.Add(new CallLine { Who = who, Text = text });
            Log.Write("coach line " + who + " " + text.Length + " chars");
        }

        void Transcribe(float[] pcm, float peak, Action<string> done)
        {
            if (_running) _jobs.Add(new Job { Epoch = _epoch, Pcm = pcm, Peak = peak, Done = done });
        }

        /// <summary>Transcribes one at a time, in order.</summary>
        void Work(int epoch)
        {
            while (Live(epoch))
            {
                Job job;
                if (!_jobs.TryTake(out job, 200) || job.Epoch != epoch) continue;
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
                if (Live(epoch)) job.Done(IsNoise(text, job.Peak) ? null : text);
            }
        }

        static bool IsNoise(string text, float peak)
        {
            string t = text.Trim().TrimEnd('.', '!', '?', ',').Trim().ToLowerInvariant();
            if (t.Length == 0 || t.Trim('.', ' ', '-').Length == 0) return true;
            if (peak < 0.03 && (t == "you" || t == "thank you" || t == "thanks for watching" || t == "bye" || t == "so" || t == "um" || t == "uh")) return true;
            return false;
        }

        /// <summary>The newest question wins: an older answer still on its way is dropped.</summary>
        void Ask(List<CallLine> call, string text, Stopwatch since)
        {
            int epoch = _epoch;
            long textMs = since.ElapsedMilliseconds;
            var req = new CoachRequest();
            lock (_sync)
            {
                if (_asking != null) _asking.Cancel();
                _asking = req;
                Raise(Heard, text);
                Raise(Status, "Thinking");
            }
            Task.Factory.StartNew(() =>
            {
                long first = -1;
                // Checked and shown under the lock, so an outdated answer can't land on top of a newer one.
                Func<Action, bool> show = act => { lock (_sync) { if (_asking != req || !Live(epoch)) return false; act(); return true; } };
                try
                {
                    req.Ask(_s.CoachUrl, _s.CoachKey, call, (say, tip) =>
                    {
                        if (first < 0) first = since.ElapsedMilliseconds;
                        show(() => Raise(Suggestion, say, tip));
                    });
                    if (show(() => Raise(Status, "Listening")))
                        Log.Write("coach timing: text " + textMs + " ms, first words " + (first - textMs) + " ms, whole answer " + (since.ElapsedMilliseconds - textMs) + " ms");
                }
                catch (Exception ex)
                {
                    if (show(() => Raise(Status, ex is CoachException ? ex.Message : "Couldn’t reach AIOS2"))) Log.Write("coach ask: " + ex.Message);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        static void Raise(Action<string> h, string a) { if (h != null) h(a); }
        static void Raise(Action<string, string> h, string a, string b) { if (h != null) h(a, b); }
    }

    internal sealed class CoachException : Exception
    {
        public CoachException(string message) : base(message) { }
    }

    /// <summary>One question to AIOS2, which can be dropped partway.</summary>
    internal sealed class CoachRequest
    {
        readonly object _sync = new object();
        HttpWebRequest _req;
        bool _cancelled;

        public void Cancel()
        {
            HttpWebRequest r;
            lock (_sync) { _cancelled = true; r = _req; }
            // Aborting can block briefly, and this is called from the thread that listens.
            if (r != null) ThreadPool.QueueUserWorkItem(_ => { try { r.Abort(); } catch { } });
        }

        /// <summary>Asks what to say. onText gets the answer so far each time AIOS2 writes more.</summary>
        public void Ask(string baseUrl, string key, List<CallLine> lines, Action<string, string> onText)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new CoachException("Add your AIOS2 coach key");
            var sb = new StringBuilder("{\"stream\":true,\"transcript\":[");
            int start = Math.Max(0, lines.Count - 600);
            for (int i = start; i < lines.Count; i++)
            {
                if (i > start) sb.Append(',');
                sb.Append("{\"who\":\"").Append(lines[i].Who).Append("\",\"text\":");
                Json.Str(sb, lines[i].Text.Length > 2000 ? lines[i].Text.Substring(0, 2000) : lines[i].Text);
                sb.Append('}');
            }
            sb.Append("]}");

            var req = CoachClient.Request(baseUrl, key);
            lock (_sync) { if (_cancelled) return; _req = req; }
            HttpWebResponse res;
            try { CoachClient.Send(req, sb.ToString()); res = (HttpWebResponse)req.GetResponse(); }
            catch (WebException ex) { res = ex.Response as HttpWebResponse; if (res == null) throw; }

            using (res)
            using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
            {
                int status = (int)res.StatusCode;
                bool said = false;
                string line;
                while ((line = r.ReadLine()) != null)   // one JSON object per line
                {
                    var o = Json.Parse(line) as Dictionary<string, object>;
                    if (o == null) continue;
                    object v;
                    if (o.TryGetValue("error", out v) && v is string)
                        throw new CoachException(status == 401 ? "Wrong coach key · copy it again from AIOS2" : (string)v);
                    var d = o.TryGetValue("data", out v) && v is Dictionary<string, object> ? (Dictionary<string, object>)v : o;
                    string say = d.TryGetValue("say", out v) ? v as string : null;
                    string tip = d.TryGetValue("tip", out v) ? v as string : null;
                    if (!string.IsNullOrWhiteSpace(say)) { said = true; onText(say, tip ?? ""); }
                }
                if (!said) throw new CoachException("AIOS2 error " + status);
            }
        }
    }

    /// <summary>Connects to AIOS2's /api/coach/live.</summary>
    internal static class CoachClient
    {
        public const string DefaultUrl = "https://aios2-cloud.vercel.app";

        public static HttpWebRequest Request(string baseUrl, string key)
        {
            var url = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultUrl : baseUrl.Trim().TrimEnd('/')) + "/api/coach/live";
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Headers["x-coach-key"] = key.Trim();
            req.Timeout = 25000;
            req.ReadWriteTimeout = 25000;
            // .NET's defaults cost time here: an extra round trip before each body, and only two connections.
            req.ServicePoint.Expect100Continue = false;
            req.ServicePoint.UseNagleAlgorithm = false;
            req.ServicePoint.ConnectionLimit = 8;
            return req;
        }

        public static void Send(HttpWebRequest req, string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            req.ContentLength = body.Length;
            using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
        }

        /// <summary>Two at once: dropping an outdated answer closes its connection, so the next question needs a spare.</summary>
        public static void Warm(string baseUrl, string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            for (int i = 0; i < 2; i++)
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        var req = Request(baseUrl, key);
                        Send(req, "{\"warm\":true}");
                        using (var res = req.GetResponse())
                        using (var r = new StreamReader(res.GetResponseStream())) r.ReadToEnd();
                    }
                    catch (Exception ex) { Log.Write("coach warm: " + ex.Message); }
                });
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
