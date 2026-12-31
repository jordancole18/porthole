using System.Diagnostics;
using System.IO;
using Porthole.Rfb;

namespace Porthole.Tests;

/// <summary>"bench": decoder speed on full 1920x1080 frames.</summary>
public static class Bench
{
    public static int Run()
    {
        const int w = 1920, h = 1080, frames = 8;
        foreach (var (name, make) in new (string, Func<Session, byte[]>)[]
        {
            ("ZRLE packed", s => s.ZrleRect(0, 0, w, h, false)),
            ("ZRLE run-length", s => s.ZrleRect(0, 0, w, h, true)),
            ("Hextile", s => s.HextileRect(0, 0, w, h)),
        })
        {
            var session = new Session(Stream.Null, new Framebuffer(w, h)) { InputWaiting = () => false };
            var data = new List<byte[]>();
            for (int i = 0; i < frames; i++)
            {
                Program.Pattern(session.Fb, i);
                data.Add(make(session)[12..]);
            }
            var fb = new Framebuffer(w, h);
            using var decoders = new Decoders();
            var clock = new Stopwatch();
            for (int i = 0; i < frames; i++)
            {
                if (i == 2) clock.Start(); // the first two warm up the JIT
                var r = new WireReader(new BufferedStream(new MemoryStream(data[i]), 65536));
                if (name == "Hextile") Decoders.Hextile(r, fb, new Rect(0, 0, w, h));
                else decoders.Zrle(r, fb, new Rect(0, 0, w, h));
            }
            Console.WriteLine($"{name,-16} {clock.Elapsed.TotalMilliseconds / (frames - 2),7:N1} ms per frame, {data.Average(d => d.Length) / 1e6:N1} MB");
        }
        return 0;
    }
}
