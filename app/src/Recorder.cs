using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Utter
{
    /// <summary>Microphone capture at 16 kHz mono 16-bit via winmm (the wave mapper resamples for us).</summary>
    internal sealed class Recorder
    {
        public const int SampleRate = 16000;
        const int BufferSamples = 512;   // 32 ms per buffer, ~31 level updates a second
        const int BufferCount = 8;
        const int MaxSeconds = 600;      // hard cap: 10 minutes

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct WAVEFORMATEX
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength, dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags, dwLoops;
            public IntPtr lpNext, reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WAVEINCAPS
        {
            public ushort wMid, wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwFormats;
            public ushort wChannels, wReserved1;
        }

        const uint WAVE_MAPPER = 0xFFFFFFFF, CALLBACK_EVENT = 0x50000, WHDR_DONE = 1;

        [DllImport("winmm.dll")] static extern int waveInGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int waveInGetDevCaps(UIntPtr id, ref WAVEINCAPS caps, int size);
        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, uint device, ref WAVEFORMATEX fmt, IntPtr callback, IntPtr instance, uint flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInStop(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);

        /// <summary>Raised on the capture thread with a 0..1 loudness value for the visualizer.</summary>
        public event Action<float> Level;

        /// <summary>Raised on the capture thread with each raw chunk (used by the live coach).</summary>
        public event Action<short[], int> Samples;

        readonly List<short> _samples = new List<short>(SampleRate * 30);
        Thread _thread;
        volatile bool _stop;
        ManualResetEvent _started;
        string _error;
        float _peak;

        public bool IsRunning { get { return _thread != null; } }

        /// <summary>Loudest buffer seen (RMS, 0..1 of full scale). Used to skip silent recordings.</summary>
        public float PeakRms { get { return _peak; } }

        public static List<string> ListDevices()
        {
            var list = new List<string>();
            int n = waveInGetNumDevs();
            for (int i = 0; i < n; i++)
            {
                var caps = new WAVEINCAPS();
                if (waveInGetDevCaps(new UIntPtr((uint)i), ref caps, Marshal.SizeOf(typeof(WAVEINCAPS))) == 0)
                    list.Add(caps.szPname);
            }
            return list;
        }

        // Dev/test only: play a 16 kHz mono WAV instead of the microphone.
        static readonly string FakeAudio = Environment.GetEnvironmentVariable("UTTER_FAKE_AUDIO");

        /// <summary>Starts capture. deviceIndex &lt; 0 means the Windows default microphone.</summary>
        public bool Start(int deviceIndex, out string error)
        {
            if (_thread != null) { error = null; return true; }
            lock (_samples) _samples.Clear();
            _peak = 0;
            _stop = false;
            _error = null;
            _started = new ManualResetEvent(false);
            int dev = deviceIndex;
            ThreadStart body = FakeAudio != null ? (ThreadStart)RunFake : () => Run(dev);
            _thread = new Thread(body) { IsBackground = true, Name = "Utter capture", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            _started.WaitOne(3000);
            error = _error;
            if (error != null) { _thread.Join(500); _thread = null; return false; }
            return true;
        }

        /// <summary>Stops capture and returns everything recorded.</summary>
        public short[] Stop()
        {
            var t = _thread;
            if (t == null) return new short[0];
            _stop = true;
            t.Join(3000);
            _thread = null;
            lock (_samples) return _samples.ToArray();
        }

        void Run(int deviceIndex)
        {
            IntPtr h = IntPtr.Zero;
            var evt = new AutoResetEvent(false);
            int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
            var headers = new IntPtr[BufferCount];
            int bytes = BufferSamples * 2;
            try
            {
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 1, nChannels = 1, nSamplesPerSec = SampleRate, wBitsPerSample = 16,
                    nBlockAlign = 2, nAvgBytesPerSec = SampleRate * 2, cbSize = 0
                };
                uint device = deviceIndex < 0 ? WAVE_MAPPER : (uint)deviceIndex;
                int rc = waveInOpen(out h, device, ref fmt, evt.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
                if (rc != 0 && deviceIndex >= 0)
                    rc = waveInOpen(out h, WAVE_MAPPER, ref fmt, evt.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
                if (rc != 0)
                {
                    _error = rc == 2 || rc == 6 ? "No microphone found" : "Microphone unavailable";
                    return;
                }

                for (int i = 0; i < BufferCount; i++)
                {
                    var hdr = new WAVEHDR { lpData = Marshal.AllocHGlobal(bytes), dwBufferLength = (uint)bytes };
                    headers[i] = Marshal.AllocHGlobal(hdrSize);
                    Marshal.StructureToPtr(hdr, headers[i], false);
                    waveInPrepareHeader(h, headers[i], hdrSize);
                    waveInAddBuffer(h, headers[i], hdrSize);
                }
                if (waveInStart(h) != 0) { _error = "Microphone unavailable"; return; }
                _started.Set();

                int next = 0;
                var chunk = new short[BufferSamples];
                while (true)
                {
                    evt.WaitOne(100);
                    bool stopping = _stop;
                    if (stopping) waveInStop(h); // marks the in-flight buffer done with what it has

                    // Buffers come back in the order they were queued; drain every finished one.
                    for (int k = 0; k < BufferCount; k++)
                    {
                        var hdr = (WAVEHDR)Marshal.PtrToStructure(headers[next], typeof(WAVEHDR));
                        if ((hdr.dwFlags & WHDR_DONE) == 0) break;
                        int n = (int)hdr.dwBytesRecorded / 2;
                        if (n > 0)
                        {
                            Marshal.Copy(hdr.lpData, chunk, 0, n);
                            Consume(chunk, n);
                        }
                        if (stopping)
                        {
                            hdr.dwFlags &= ~WHDR_DONE;
                            Marshal.StructureToPtr(hdr, headers[next], false);
                        }
                        else waveInAddBuffer(h, headers[next], hdrSize);
                        next = (next + 1) % BufferCount;
                    }
                    if (stopping) break;
                }
            }
            catch (Exception ex)
            {
                _error = _error ?? "Microphone error";
                Log.Write("capture: " + ex);
            }
            finally
            {
                if (h != IntPtr.Zero)
                {
                    waveInReset(h);
                    foreach (var p in headers)
                    {
                        if (p == IntPtr.Zero) continue;
                        waveInUnprepareHeader(h, p, hdrSize);
                        var hdr = (WAVEHDR)Marshal.PtrToStructure(p, typeof(WAVEHDR));
                        if (hdr.lpData != IntPtr.Zero) Marshal.FreeHGlobal(hdr.lpData);
                        Marshal.FreeHGlobal(p);
                    }
                    waveInClose(h);
                }
                evt.Dispose();
                _started.Set();
            }
        }

        void RunFake()
        {
            try
            {
                var b = System.IO.File.ReadAllBytes(FakeAudio);
                int pos = 12, off = 0, len = 0;
                while (pos + 8 <= b.Length)
                {
                    string id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
                    int l = BitConverter.ToInt32(b, pos + 4);
                    if (id == "data") { off = pos + 8; len = l; break; }
                    pos += 8 + l + (l & 1);
                }
                var all = new short[len / 2];
                Buffer.BlockCopy(b, off, all, 0, len);
                _started.Set();
                var chunk = new short[BufferSamples];
                int at = 0;
                while (!_stop)
                {
                    Thread.Sleep(BufferSamples * 1000 / SampleRate);
                    int n = Math.Min(BufferSamples, all.Length - at);
                    if (n <= 0) { Array.Clear(chunk, 0, chunk.Length); n = BufferSamples; }
                    else { Array.Copy(all, at, chunk, 0, n); at += n; }
                    Consume(chunk, n);
                }
            }
            catch (Exception ex) { _error = "Fake audio: " + ex.Message; _started.Set(); }
        }

        void Consume(short[] chunk, int n)
        {
            double sum = 0;
            for (int i = 0; i < n; i++) { double v = chunk[i]; sum += v * v; }
            float rms = (float)(Math.Sqrt(sum / n) / 32768.0);
            if (rms > _peak) _peak = rms;

            lock (_samples)
            {
                if (_samples.Count < SampleRate * MaxSeconds)
                    for (int i = 0; i < n; i++) _samples.Add(chunk[i]);
            }

            // Map roughly -55 dBFS..-10 dBFS onto 0..1 so normal speech fills the meter.
            double db = 20 * Math.Log10(Math.Max(rms, 1e-6));
            float level = (float)Math.Max(0, Math.Min(1, (db + 55) / 45));
            var h = Level;
            if (h != null) h(level);
            var sh = Samples;
            if (sh != null) sh(chunk, n);
        }

        /// <summary>Converts to float, trims nothing, and pads so whisper always sees at least ~1.2 s.</summary>
        public static float[] ToFloat(short[] pcm)
        {
            int minLen = (int)(SampleRate * 1.2);
            int tail = SampleRate / 4; // a little silence after the last word helps the decoder finish it
            int len = Math.Max(pcm.Length + tail, minLen);
            var f = new float[len];
            for (int i = 0; i < pcm.Length; i++) f[i] = pcm[i] / 32768f;
            return f;
        }
    }
}
