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

        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_context_default_params_by_ref();
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_free_context_params(IntPtr p);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_init_from_file_with_params(byte[] pathUtf8, IntPtr cparams);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_full_default_params_by_ref(int strategy);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_free_params(IntPtr p);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int whisper_full(IntPtr ctx, IntPtr fparams, float[] samples, int n);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int whisper_full_n_segments(IntPtr ctx);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_full_get_segment_text(IntPtr ctx, int i);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_free(IntPtr ctx);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr whisper_print_system_info();
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void whisper_log_set(LogCallback cb, IntPtr user);

        // ggml picks the best CPU backend (AVX2, AVX-512...) from the ggml-cpu-*.dll files next to the exe,
        // plus ggml-cuda.dll when the graphics card pack is in use.
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport("ggml.dll", CallingConvention = CallingConvention.Cdecl)] static extern void ggml_backend_load_all();
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport("ggml.dll", CallingConvention = CallingConvention.Cdecl)] static extern void ggml_backend_load_all_from_path(byte[] dirUtf8);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport("ggml.dll", CallingConvention = CallingConvention.Cdecl)] static extern UIntPtr ggml_backend_dev_count();
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport("ggml.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr ggml_backend_dev_get(UIntPtr i);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport("ggml-base.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr ggml_backend_dev_name(IntPtr dev);
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories), DllImport("ggml-base.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr ggml_backend_dev_description(IntPtr dev);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetDllDirectory(string path);
        const uint LoadWithAlteredSearchPath = 0x8;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void LogCallback(int level, IntPtr text, IntPtr user);

        static bool _backendsLoaded;

        /// <summary>
        /// Folder to load whisper from instead of the exe's folder (the graphics card pack). Set before the
        /// first engine is created; DLLs can't be swapped once loaded, so changing it needs a restart.
        /// </summary>
        public static string NativeDir;

        /// <summary>The CUDA device ggml found (e.g. "NVIDIA GeForce RTX 4060"), or null when running on the CPU only.</summary>
        public static string GpuName { get; private set; }

        public static void LoadBackends()
        {
            if (_backendsLoaded) return;
            _backendsLoaded = true;
            if (NativeDir == null) { ggml_backend_load_all(); return; }

            // ggml-cuda.dll imports cudart/cublas by name: let Windows find them in the pack.
            SetDllDirectory(NativeDir);
            // Load the pack's whisper.dll (and with it the pack's ggml.dll and ggml-base.dll) by full path,
            // so the DllImports above, which bind by file name, use these rather than the copies next to the exe.
            foreach (string f in new[] { "ggml-base.dll", "ggml.dll", "whisper.dll" })
                if (LoadLibraryEx(System.IO.Path.Combine(NativeDir, f), IntPtr.Zero, LoadWithAlteredSearchPath) == IntPtr.Zero)
                    throw new Exception("Couldn't load " + f + " from the graphics card pack (error " + Marshal.GetLastWin32Error() + ").");
            ggml_backend_load_all_from_path(Utf8z(NativeDir));

            ulong n = ggml_backend_dev_count().ToUInt64();
            for (ulong i = 0; i < n; i++)
            {
                IntPtr dev = ggml_backend_dev_get(new UIntPtr(i));
                string name = Utf8(ggml_backend_dev_name(dev));
                if (name.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase)) { GpuName = Utf8(ggml_backend_dev_description(dev)).Trim(); break; }
            }
            Log.Write("backends from gpu pack: " + n + " devices, cuda=" + (GpuName ?? "none") + "; loaded " + LoadedModules());
        }

        /// <summary>Paths of the whisper/ggml DLLs this process has loaded (diagnostics).</summary>
        public static string LoadedModules()
        {
            var sb = new StringBuilder();
            foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
            {
                string f = m.ModuleName.ToLowerInvariant();
                if (f == "whisper.dll" || f.StartsWith("ggml")) sb.Append(m.FileName).Append("; ");
            }
            return sb.ToString();
        }

        // Offsets into struct whisper_full_params (whisper.cpp v1.9.x, x64). Verified at runtime below.
        const int OffThreads = 4, OffNoContext = 21, OffNoTimestamps = 22, OffPrintProgress = 25,
                  OffPrintRealtime = 26, OffPrintTimestamps = 27, OffAudioCtx = 56, OffInitialPrompt = 72, OffLanguage = 104,
                  OffSuppressNst = 114, OffEntropyThold = 132, OffLogprobThold = 136, OffBeamSize = 148;
        const int StrategyGreedy = 0, StrategyBeam = 1;
        // struct whisper_context_params
        const int OffUseGpu = 0, OffFlashAttn = 1;
        const int FullWindow = 1500; // encoder frames in whisper's fixed 30 s window (50 per second)

        /// <summary>Test override for flash attention; null keeps whisper.cpp's default.</summary>
        public static bool? FlashAttnOverride;
        /// <summary>Test override for GPU use; null keeps whisper.cpp's default (use a GPU backend if one loaded).</summary>
        public static bool? UseGpuOverride;

        /// <summary>
        /// Whisper continues the style of the text it is given as "what came before". A short, fully
        /// punctuated passage makes it write sentences with capitals, commas, periods and question marks
        /// instead of a run-on lowercase stream. It only shapes style; the words still come from the audio.
        /// </summary>
        public const string DefaultPrompt = "Hi, thanks for getting back to me. I'll take a look today. Does that work for you?";

        static LogCallback _log; // keep the delegate alive for the lifetime of the process
        readonly object _sync = new object();
        IntPtr _ctx;
        readonly IntPtr _langAuto, _langEn;
        readonly int _threads;
        bool _layoutOk;
        IntPtr _prompt;
        string _promptText;

        public string ModelPath { get; private set; }
        public bool Multilingual { get; private set; }

        /// <summary>Beam width. 1 = greedy (fastest). Beam 5 measured no better on our test set and 25% slower.</summary>
        public int BeamSize { get; set; }

        /// <summary>CPU threads for whisper.</summary>
        public int Threads { get; set; }

        /// <summary>
        /// Whisper's encoder always works on a 30 s window, so a 3 s sentence costs as much as 30 s of audio.
        /// When true, the window is cut to the recording's length (plus a margin), which is most of the speed-up on CPU.
        /// </summary>
        public bool FitWindow { get; set; }

        /// <summary>Style prompt (see <see cref="DefaultPrompt"/>). Null or empty for none.</summary>
        public string Prompt
        {
            get { return _promptText; }
            set
            {
                lock (_sync)
                {
                    if (_prompt != IntPtr.Zero) { Marshal.FreeHGlobal(_prompt); _prompt = IntPtr.Zero; }
                    _promptText = string.IsNullOrEmpty(value) ? null : value;
                    if (_promptText != null)
                    {
                        byte[] b = Utf8z(_promptText);
                        _prompt = Marshal.AllocHGlobal(b.Length);
                        Marshal.Copy(b, 0, _prompt, b.Length);
                    }
                }
            }
        }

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
            Threads = _threads;
            _langEn = Marshal.StringToHGlobalAnsi("en");
            _langAuto = Marshal.StringToHGlobalAnsi("auto");

            IntPtr cp = whisper_context_default_params_by_ref();
            try
            {
                if (UseGpuOverride.HasValue) Marshal.WriteByte(cp, OffUseGpu, (byte)(UseGpuOverride.Value ? 1 : 0));
                if (FlashAttnOverride.HasValue) Marshal.WriteByte(cp, OffFlashAttn, (byte)(FlashAttnOverride.Value ? 1 : 0));
                UsesGpuSetting = Marshal.ReadByte(cp, OffUseGpu) != 0;
                FlashAttn = Marshal.ReadByte(cp, OffFlashAttn) != 0;
                _ctx = whisper_init_from_file_with_params(Utf8z(modelPath), cp);
            }
            finally { whisper_free_context_params(cp); }
            if (_ctx == IntPtr.Zero) throw new Exception("Could not load the speech model.");

            // Sanity-check the struct layout against known defaults before we poke at it.
            IntPtr p = whisper_full_default_params_by_ref(StrategyBeam);
            try
            {
                int threads = Marshal.ReadInt32(p, OffThreads);
                IntPtr lang = Marshal.ReadIntPtr(p, OffLanguage);
                float entropy = ReadFloat(p, OffEntropyThold), logprob = ReadFloat(p, OffLogprobThold);
                int beam = Marshal.ReadInt32(p, OffBeamSize);
                _layoutOk = threads > 0 && threads <= 64 && lang != IntPtr.Zero && Marshal.PtrToStringAnsi(lang) == "en"
                    && Math.Abs(entropy - 2.4f) < 1e-4 && Math.Abs(logprob + 1f) < 1e-4
                    && beam >= 1 && beam <= 16 && Marshal.ReadIntPtr(p, OffInitialPrompt) == IntPtr.Zero
                    && Marshal.ReadInt32(p, OffAudioCtx) == 0;
            }
            catch { _layoutOk = false; }
            finally { whisper_free_params(p); }

            BeamSize = 1;
            // Off: on large-v3-turbo a shortened window made the model repeat sentences (measured 26-65% WER).
            FitWindow = false;
            // The punctuation prompt is English; leave the multilingual model's language detection alone.
            Prompt = multilingual ? null : DefaultPrompt;
            Log.Write("engine ready: threads=" + _threads + " layoutOk=" + _layoutOk + " gpu=" + (OnGpu ? GpuName : "no") + " flash=" + FlashAttn + " " + SystemInfo());
        }

        /// <summary>True when this engine runs on the graphics card.</summary>
        public bool OnGpu { get { return UsesGpuSetting && GpuName != null; } }

        public bool UsesGpuSetting { get; private set; }
        public bool FlashAttn { get; private set; }

        /// <summary>Encoder window for a recording: its length plus a margin, rounded up, never more than 30 s.</summary>
        static int WindowFor(int samples)
        {
            int frames = (samples + 319) / 320;        // 50 frames per second at 16 kHz
            int ctx = ((frames + 32 + 63) / 64) * 64;  // ~0.6 s of margin, rounded to a multiple of 64
            return Math.Min(FullWindow, ctx);
        }

        static float ReadFloat(IntPtr p, int offset)
        {
            return BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(p, offset)), 0);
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
                bool beam = _layoutOk && BeamSize > 1;
                IntPtr p = whisper_full_default_params_by_ref(beam ? StrategyBeam : StrategyGreedy);
                try
                {
                    if (_layoutOk)
                    {
                        if (beam) Marshal.WriteInt32(p, OffBeamSize, BeamSize);
                        Marshal.WriteIntPtr(p, OffInitialPrompt, _prompt);
                        Marshal.WriteInt32(p, OffThreads, Threads > 0 ? Threads : _threads);
                        // Recordings over 30 s are processed in 30 s windows anyway, so only shorter ones shrink.
                        if (FitWindow && pcm.Length < FullWindow * 320) Marshal.WriteInt32(p, OffAudioCtx, WindowFor(pcm.Length));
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
                if (_prompt != IntPtr.Zero) { Marshal.FreeHGlobal(_prompt); _prompt = IntPtr.Zero; }
            }
        }
    }
}
