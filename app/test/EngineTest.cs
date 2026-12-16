using System;
using System.Diagnostics;
using System.IO;

namespace Utter
{
    static class App { public const string Version = "test"; }

    static class EngineTest
    {
        static int Main(string[] args)
        {
            string model = args[0], wav = args[1];
            Console.WriteLine("system: " + WhisperEngine.SystemInfo());
            var sw = Stopwatch.StartNew();
            var eng = new WhisperEngine(model, false);
            Console.WriteLine("load ms: " + sw.ElapsedMilliseconds);
            short[] pcm = ReadWav(wav);
            Console.WriteLine("audio s: " + pcm.Length / 16000.0);
            for (int i = 0; i < 2; i++)
            {
                sw.Restart();
                string text = eng.Transcribe(Recorder.ToFloat(pcm));
                Console.WriteLine("transcribe ms: " + sw.ElapsedMilliseconds);
                Console.WriteLine("text: [" + text + "]");
            }
            sw.Restart();
            Console.WriteLine("silence: [" + eng.Transcribe(new float[16000 * 2]) + "] ms " + sw.ElapsedMilliseconds);
            eng.Dispose();
            return 0;
        }

        static short[] ReadWav(string path)
        {
            var b = File.ReadAllBytes(path);
            int pos = 12;
            while (pos + 8 <= b.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
                int len = BitConverter.ToInt32(b, pos + 4);
                if (id == "data")
                {
                    var s = new short[len / 2];
                    Buffer.BlockCopy(b, pos + 8, s, 0, len);
                    return s;
                }
                pos += 8 + len + (len & 1);
            }
            throw new Exception("no data chunk");
        }
    }
}
