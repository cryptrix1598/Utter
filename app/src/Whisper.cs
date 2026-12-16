using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Utter
{
    /// <summary>
    /// Thin binding to whisper.cpp (whisper.dll). On Windows x64, structs larger than 8 bytes
    /// passed "by value" are passed as a pointer to a caller-owned copy, so the *_by_ref
    /// helpers give us exactly what whisper_full / whisper_init expect.
    /// </summary>
    internal sealed class WhisperEngine : IDisposable
    {
        const string Dll = "whisper.dll";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_context_default_params_by_ref();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_free_context_params(IntPtr p);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_init_from_file_with_params(byte[] pathUtf8, IntPtr cparams);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_full_default_params_by_ref(int strategy);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_free_params(IntPtr p);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int whisper_full(IntPtr ctx, IntPtr fparams, float[] samples, int n);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int whisper_full_n_segments(IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_full_get_segment_text(IntPtr ctx, int i);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_free(IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_print_system_info();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_log_set(LogCallback cb, IntPtr user);

        // ggml picks the best CPU backend (AVX2, AVX-512...) from the ggml-cpu-*.dll files next to the exe.
        [DllImport("ggml.dll", CallingConvention = CallingConvention.Cdecl)] static extern void ggml_backend_load_all();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void LogCallback(int level, IntPtr text, IntPtr user);

        static bool _backendsLoaded;

        public static void LoadBackends()
        {
            if (_backendsLoaded) return;
            _backendsLoaded = true;
            ggml_backend_load_all();
        }

        // Offsets into struct whisper_full_params (whisper.cpp v1.9.x, x64). Verified at runtime below.
        const int OffThreads = 4, OffNoContext = 21, OffNoTimestamps = 22, OffPrintProgress = 25,
                  OffPrintRealtime = 26, OffPrintTimestamps = 27, OffLanguage = 104, OffSuppressNst = 114;

        static LogCallback _log; // keep the delegate alive for the lifetime of the process
        readonly object _sync = new object();
        IntPtr _ctx;
        readonly IntPtr _langAuto, _langEn;
        readonly int _threads;
        bool _layoutOk;

        public string ModelPath { get; private set; }
        public bool Multilingual { get; private set; }

        public WhisperEngine(string modelPath, bool multilingual)
        {
            ModelPath = modelPath;
            Multilingual = multilingual;
            LoadBackends();
            if (_log == null)
            {
                _log = (level, text, user) =>
                {
                    // ggml levels: 2 = info, 3 = warn, 4 = error. Keep the log file short.
                    if (level >= 3) Log.Write("whisper: " + Utf8(text).TrimEnd());
                };
                whisper_log_set(_log, IntPtr.Zero);
            }

            _threads = Math.Max(2, Math.Min(8, Environment.ProcessorCount / 2));
            _langEn = Marshal.StringToHGlobalAnsi("en");
            _langAuto = Marshal.StringToHGlobalAnsi("auto");

            IntPtr cp = whisper_context_default_params_by_ref();
            try
            {
                _ctx = whisper_init_from_file_with_params(Utf8z(modelPath), cp);
            }
            finally { whisper_free_context_params(cp); }
            if (_ctx == IntPtr.Zero) throw new Exception("Could not load the speech model.");

            // Sanity-check the struct layout against known defaults before we poke at it.
            IntPtr p = whisper_full_default_params_by_ref(0);
            try
            {
                int threads = Marshal.ReadInt32(p, OffThreads);
                IntPtr lang = Marshal.ReadIntPtr(p, OffLanguage);
                _layoutOk = threads > 0 && threads <= 64 && lang != IntPtr.Zero && Marshal.PtrToStringAnsi(lang) == "en";
            }
            catch { _layoutOk = false; }
            finally { whisper_free_params(p); }
            Log.Write("engine ready: threads=" + _threads + " layoutOk=" + _layoutOk + " " + SystemInfo());
        }

        public static string SystemInfo()
        {
            try { LoadBackends(); return Utf8(whisper_print_system_info()).Trim(); } catch { return ""; }
        }

        /// <summary>Transcribes 16 kHz mono float samples. Blocking; call off the UI thread.</summary>
        public string Transcribe(float[] pcm)
        {
            lock (_sync)
            {
                if (_ctx == IntPtr.Zero) throw new ObjectDisposedException("engine");
                IntPtr p = whisper_full_default_params_by_ref(0); // greedy
                try
                {
                    if (_layoutOk)
                    {
                        Marshal.WriteInt32(p, OffThreads, _threads);
                        Marshal.WriteByte(p, OffNoContext, 1);
                        Marshal.WriteByte(p, OffNoTimestamps, 1);
                        Marshal.WriteByte(p, OffPrintProgress, 0);
                        Marshal.WriteByte(p, OffPrintRealtime, 0);
                        Marshal.WriteByte(p, OffPrintTimestamps, 0);
                        Marshal.WriteByte(p, OffSuppressNst, 1);
                        Marshal.WriteIntPtr(p, OffLanguage, Multilingual ? _langAuto : _langEn);
                    }
                    int rc = whisper_full(_ctx, p, pcm, pcm.Length);
                    if (rc != 0) throw new Exception("Transcription failed (" + rc + ").");

                    var sb = new StringBuilder();
                    int n = whisper_full_n_segments(_ctx);
                    for (int i = 0; i < n; i++) sb.Append(Utf8(whisper_full_get_segment_text(_ctx, i)));
                    return Clean(sb.ToString());
                }
                finally { whisper_free_params(p); }
            }
        }

        static readonly Regex Bracketed = new Regex(@"\[[^\]]*\]|\*[^*]*\*", RegexOptions.Compiled);
        static readonly Regex NonSpeech = new Regex(@"\((?:[^)]*\b(?:music|silence|applause|laugh\w*|noise|inaudible|blank|static|sigh\w*|cough\w*|breath\w*|clears throat)\b[^)]*)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.Compiled);

        /// <summary>Removes whisper's non-speech annotations and tidies whitespace. No rewriting.</summary>
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Bracketed.Replace(s, " ");
            s = NonSpeech.Replace(s, " ");
            s = Spaces.Replace(s, " ").Trim();
            s = Regex.Replace(s, @"\s+([,.!?;:])", "$1");
            return s;
        }

        static byte[] Utf8z(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            Array.Resize(ref b, b.Length + 1);
            return b;
        }

        static string Utf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(p, len) != 0) len++;
            var buf = new byte[len];
            Marshal.Copy(p, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_ctx != IntPtr.Zero) { whisper_free(_ctx); _ctx = IntPtr.Zero; }
            }
        }
    }
}
