using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Utter
{
    /// <summary>
    /// Captures what the PC is playing (the other side of a Zoom or Meet call) with WASAPI loopback
    /// on the default output device, and hands it out as 16 kHz mono samples, the format whisper wants.
    /// Nothing is stored: each chunk goes straight to the listener.
    /// </summary>
    internal sealed class Loopback
    {
        /// <summary>Raised on the capture thread with 16 kHz mono samples (-1..1).</summary>
        public event Action<float[]> Samples;

        Thread _thread;
        volatile bool _stop;
        string _error;
        ManualResetEvent _started;

        public bool IsRunning { get { return _thread != null; } }

        public bool Start(out string error)
        {
            if (_thread != null) { error = null; return true; }
            _stop = false;
            _error = null;
            _started = new ManualResetEvent(false);
            _thread = new Thread(Run) { IsBackground = true, Name = "Utter loopback", Priority = ThreadPriority.AboveNormal };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
            _started.WaitOne(3000);
            error = _error;
            if (error != null) { _thread.Join(500); _thread = null; return false; }
            return true;
        }

        public void Stop()
        {
            var t = _thread;
            if (t == null) return;
            _stop = true;
            t.Join(2000);
            _thread = null;
        }

        void Run()
        {
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IMMDevice device = null;
            IntPtr mix = IntPtr.Zero;
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                Check(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out device), "No speakers or headphones found");
                Guid iid = typeof(IAudioClient).GUID;
                object o;
                Check(device.Activate(ref iid, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out o), "Can't open the speakers");
                client = (IAudioClient)o;
                Check(client.GetMixFormat(out mix), "Can't read the speaker format");

                var fmt = (WaveFormatEx)Marshal.PtrToStructure(mix, typeof(WaveFormatEx));
                int channels = fmt.nChannels, rate = (int)fmt.nSamplesPerSec, bits = fmt.wBitsPerSample;
                bool isFloat = fmt.wFormatTag == 3;
                if (fmt.wFormatTag == 0xFFFE && fmt.cbSize >= 22)
                {
                    // WAVE_FORMAT_EXTENSIBLE: the sub-format GUID sits 24 bytes in.
                    var sub = (Guid)Marshal.PtrToStructure(new IntPtr(mix.ToInt64() + 24), typeof(Guid));
                    isFloat = sub == FloatSubtype;
                }
                if (!(isFloat && bits == 32) && !(!isFloat && bits == 16))
                    throw new CoachAudioException("Unsupported speaker format (" + bits + "-bit)");

                // Shared-mode loopback, 200 ms buffer.
                Check(client.Initialize(0 /* SHARED */, 0x00020000 /* LOOPBACK */, 2000000, 0, mix, IntPtr.Zero), "Can't listen to the speakers");
                Guid ciid = typeof(IAudioCaptureClient).GUID;
                object co;
                Check(client.GetService(ref ciid, out co), "Can't listen to the speakers");
                capture = (IAudioCaptureClient)co;
                Check(client.Start(), "Can't listen to the speakers");
                _started.Set();

                var resampler = new Downsampler(rate, Recorder.SampleRate);
                int frameBytes = channels * bits / 8;
                var lastData = DateTime.UtcNow;
                while (!_stop)
                {
                    Thread.Sleep(20);
                    uint packet;
                    if (capture.GetNextPacketSize(out packet) != 0) break;
                    bool any = false;
                    while (packet > 0)
                    {
                        IntPtr data; uint frames; uint flags; ulong pos, qpc;
                        if (capture.GetBuffer(out data, out frames, out flags, out pos, out qpc) != 0) break;
                        var mono = new float[frames];
                        bool silent = (flags & 0x2) != 0; // AUDCLNT_BUFFERFLAGS_SILENT
                        if (!silent && frames > 0)
                        {
                            var raw = new byte[frames * frameBytes];
                            Marshal.Copy(data, raw, 0, raw.Length);
                            for (int f = 0; f < frames; f++)
                            {
                                double sum = 0;
                                for (int c = 0; c < channels; c++)
                                {
                                    int at = f * frameBytes + c * bits / 8;
                                    sum += isFloat ? BitConverter.ToSingle(raw, at) : BitConverter.ToInt16(raw, at) / 32768.0;
                                }
                                mono[f] = (float)(sum / channels);
                            }
                        }
                        capture.ReleaseBuffer(frames);
                        Emit(resampler.Process(mono));
                        any = true;
                        if (capture.GetNextPacketSize(out packet) != 0) packet = 0;
                    }
                    // Windows sends nothing while nothing plays; feed silence so pauses still end a sentence.
                    var now = DateTime.UtcNow;
                    if (any) lastData = now;
                    else if ((now - lastData).TotalMilliseconds >= 100)
                    {
                        int n = (int)((now - lastData).TotalMilliseconds * Recorder.SampleRate / 1000);
                        Emit(new float[n]);
                        lastData = now;
                    }
                }
            }
            catch (CoachAudioException ex) { _error = ex.Message; }
            catch (Exception ex)
            {
                _error = _error ?? "Can't listen to the speakers";
                Log.Write("loopback: " + ex);
            }
            finally
            {
                try { if (client != null) client.Stop(); } catch { }
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (device != null) Marshal.ReleaseComObject(device);
                _started.Set();
            }
        }

        void Emit(float[] s)
        {
            if (s.Length == 0) return;
            var h = Samples;
            if (h != null) h(s);
        }

        static void Check(int hr, string message)
        {
            if (hr != 0) { Log.Write("loopback hr=0x" + hr.ToString("X8") + " " + message); throw new CoachAudioException(message); }
        }

        static readonly Guid FloatSubtype = new Guid("00000003-0000-0010-8000-00aa00389b71");

        /// <summary>Box-filter downsampler (e.g. 48 kHz to 16 kHz). Plenty for speech recognition.</summary>
        sealed class Downsampler
        {
            readonly double _step;
            double _pos, _acc;
            int _count;

            public Downsampler(int from, int to) { _step = (double)from / to; }

            public float[] Process(float[] input)
            {
                var output = new System.Collections.Generic.List<float>(input.Length / 2 + 1);
                foreach (var v in input)
                {
                    _acc += v; _count++; _pos += 1;
                    if (_pos >= _step)
                    {
                        output.Add((float)(_acc / _count));
                        _acc = 0; _count = 0; _pos -= _step;
                    }
                }
                return output.ToArray();
            }
        }

        // ------------------------------------------------------------------ COM

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct WaveFormatEx
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        internal class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint frames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }
    }

    internal sealed class CoachAudioException : Exception
    {
        public CoachAudioException(string message) : base(message) { }
    }
}
