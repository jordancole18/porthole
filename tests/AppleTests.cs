using System.Buffers.Binary;
using System.Diagnostics;
using Porthole.Rfb;
using static Porthole.Tests.Program;

namespace Porthole.Tests;

public static class AppleTests
{
    public static void Run(Action<string, Action> test)
    {
        test("Mac: a dragged window's strips arrive by push, not one per request", () =>
        {
            long pushed = Drag(push: true, out bool pushing);
            True(pushing, "noticed the push");
            long polled = Drag(push: false, out pushing);
            True(!pushing, "noticed there is no push");
            Console.WriteLine($"      60 strips with 30 ms of network delay: pushed {pushed} ms, one per request {polled} ms");
            True(pushed * 3 < polled, "push is much faster");
        });

        test("Mac: half size maps the mouse back to full size", () =>
        {
            using var server = new TestServer { Version = "003.889", Width = 201, Height = 150 };
            server.OnRequest = (s, _) => { s.Send(s.RawRect(0, 0, s.Fb.Width, s.Fb.Height)); return false; };
            server.OnScale = (s, scale) =>
            {
                int w = (int)Math.Ceiling(201 * scale), h = (int)Math.Ceiling(150 * scale);
                s.Fb = new Framebuffer(w, h);
                s.Send(Session.Header(0, 0, w, h, -223));
            };
            using var c = new Client(server.Port, half: true);
            c.Wait(() => c.Rfb.Screen?.Width == 101 && c.Rfb.Screen.Height == 75);
            List<byte[]> Sent(int type) { lock (server.Input) return server.Input.Where(m => m[0] == type).ToList(); }
            c.Wait(() => Sent(9).Count == 2);
            Equal("08003FE0000000000000", Convert.ToHexString(Sent(8)[0]));
            Equal("0900000100000000" + "0000000000C90096", Convert.ToHexString(Sent(9)[0]));
            Equal("0900000100000000" + "000000000065004B", Convert.ToHexString(Sent(9)[1]));
            Thread.Sleep(50);
            c.Rfb.SendPointer(1, 50, 20);
            c.Wait(() => Sent(5).Count == 1);
            Equal("050100650029", Convert.ToHexString(Sent(5)[0]));
            c.Rfb.PictureScale = _ => 1;
            c.Wait(() => c.Rfb.Screen!.Width == 201);
            Thread.Sleep(50);
            c.Rfb.SendPointer(0, 50, 20);
            c.Wait(() => Sent(5).Count == 2);
            Equal("050000320014", Convert.ToHexString(Sent(5)[1]));
        });

        test("Mac: resolution choices", () =>
        {
            string List(int w, int h) => string.Join(" ", Porthole.Data.Resolution.For(w, h).Select(r => $"{r.Width}x{r.PixelHeight}"));
            Equal("1920x1080 1600x900 1280x720 960x540", List(1920, 1080));
            Equal("2880x1800 2304x1440 1728x1080 1440x900 1152x720 864x540", List(2880, 1800));
            Equal("5120x2880 2560x1440 1920x1080 1600x900", List(5120, 2880));
            Equal(1.0, Porthole.Data.Resolution.Scale(1440, 1080));

            // Clicking through them quickly: answers arrive after newer requests, and the mouse still lands right.
            using var server = new TestServer { Version = "003.889", Width = 1920, Height = 1080 };
            Session? session = null;
            server.OnRequest = (s, _) => { session = s; s.Send(s.RawRect(0, 0, 8, 8)); return false; };
            server.OnScale = (s, scale) =>
            {
                Thread.Sleep(40);
                s.Fb = new Framebuffer((int)Math.Round(1920 * scale), (int)Math.Round(1080 * scale));
                s.Send(Session.Header(0, 0, s.Fb.Width, s.Fb.Height, -223));
            };
            using var c = new Client(server.Port);
            c.Wait(() => c.Updates > 0);
            foreach (int height in new[] { 900, 720, 540, 0, 720 }) c.Rfb.PictureScale = n => Porthole.Data.Resolution.Scale(height, n);
            c.Wait(() => { lock (server.Input) return server.Input.Count(m => m[0] == 8) == 5; });
            c.Wait(() => c.Rfb.Screen!.Width == 1280);
            Thread.Sleep(150);
            Equal((1920, 1080), c.Rfb.NativeSize);
            c.Rfb.SendPointer(1, 640, 360);
            c.Wait(() => { lock (server.Input) return server.Input.Any(m => m[0] == 5); });
            byte[] at;
            lock (server.Input) at = server.Input.First(m => m[0] == 5);
            Equal("960 540", $"{at[2] << 8 | at[3]} {at[4] << 8 | at[5]}");
        });

        foreach (bool answers in new[] { true, false })
            test(answers ? "Mac: scaling is changed and back once, out of sight" : "Mac: carries on if it ignores the scaling", () =>
            {
                using var server = new TestServer { Version = "003.889", Width = 200, Height = 150 };
                server.OnRequest = (s, _) => { s.Send(s.RawRect(0, 0, s.Fb.Width, s.Fb.Height)); return false; };
                if (answers) server.OnScale = (s, scale) =>
                {
                    s.Fb = new Framebuffer((int)(200 * scale), (int)(150 * scale));
                    s.Send(Session.Header(0, 0, s.Fb.Width, s.Fb.Height, -223));
                };
                using var c = new Client(server.Port, warm: 100);
                var shown = new List<Rect>();
                c.Rfb.Updated += r => { lock (shown) shown.Add(r); };
                List<double> Scales()
                {
                    lock (server.Input)
                        return server.Input.Where(m => m[0] == 8).Select(m => BinaryPrimitives.ReadDoubleBigEndian(m.AsSpan(2))).ToList();
                }
                c.Wait(() => Scales().Count == 2);
                Equal("0.5 1", string.Join(" ", Scales()));
                int seen = c.Updates;
                c.Wait(() => c.Updates > (answers ? 1 : seen - 1) && c.Rfb.Screen!.Width == 200);
                Thread.Sleep(200);
                lock (shown) True(shown.All(r => r.W == 200 && r.H == 150), "only full-size pictures are shown");
                c.Rfb.SendPointer(1, 50, 20);
                c.Wait(() => { lock (server.Input) return server.Input.Any(m => m[0] == 5); });
                lock (server.Input) Equal("050100320014", Convert.ToHexString(server.Input.First(m => m[0] == 5)));
                Equal(2, Scales().Count);
            });

        test("Mac: clipboard goes both ways, only when shared", () =>
        {
            using var server = new TestServer { Version = "003.889", Width = 16, Height = 8 };
            Session? session = null;
            server.OnRequest = (s, _) => { session = s; s.Send(s.RawRect(0, 0, 16, 8)); return false; };
            // As a Mac sends it: a picture first, with tags, then a promise, then the text in a second item.
            byte[] Str(string t) => [.. TestServer.U32((uint)System.Text.Encoding.UTF8.GetByteCount(t)), .. System.Text.Encoding.UTF8.GetBytes(t)];
            byte[] archive =
            [
                .. TestServer.U32(2),
                .. Str("public.tiff"), .. TestServer.U32(0), .. TestServer.U32(1), .. Str("key"), .. Str("value"), .. Str(new string('x', 200_000)),
                .. Str("public.utf8-plain-text"), .. TestServer.U32(0), .. TestServer.U32(0), .. TestServer.U32(0),
                .. TestServer.U32(1), .. Str("public.utf8-plain-text"), .. TestServer.U32(0), .. TestServer.U32(0), .. Str("héllo 日本\n2"),
            ];
            byte[] Contents(byte[] plain)
            {
                using var packed = new System.IO.MemoryStream();
                using var z = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal);
                z.Write(plain);
                z.Flush();
                return [0x1f, 0, 0, 0, 0, 0, 0, 0, .. TestServer.U32((uint)plain.Length), .. TestServer.U32((uint)packed.Length), .. packed.ToArray()];
            }
            byte[] Status(byte command) => [0x14, 0, 0, 4, 0, 1, 0, command];
            var reply = Contents(archive);
            server.OnFetch = s => s.Raw(reply);
            using var c = new Client(server.Port);
            c.Wait(() => c.Updates == 1);
            List<byte[]> Sent(int type) { lock (server.Input) return server.Input.Where(m => m[0] == type).ToList(); }

            session!.Raw([.. Status(4), .. Status(2)]);
            Thread.Sleep(100);
            Equal(0, Sent(0x21).Count + Sent(0x15).Count + Sent(0x0b).Count);

            c.Rfb.ShareClipboard = true;
            c.Rfb.ShareClipboard = true;
            c.Wait(() => Sent(0x15).Count == 1);
            Equal("2100003E0001000000020000000600000001000000000000001A00000006000000020000080100" , Convert.ToHexString(Sent(0x21)[0])[..78]);
            Equal("1500000100000000", Convert.ToHexString(Sent(0x15)[0]));
            session.Raw([.. Status(4), .. Status(2)]);
            c.Wait(() => c.Clip == "héllo 日本\n2");

            // Damaged or empty contents are ignored, and the session carries on.
            reply = [0x1f, .. new byte[11], .. TestServer.U32(3), 1, 2, 3];
            session.Raw(Status(2));
            c.Wait(() => Sent(0x0b).Count == 2);
            reply = Contents([]);
            session.Raw(Status(2));
            c.Wait(() => Sent(0x0b).Count == 3);

            c.Rfb.SendClipboard("naïve ✓\r\nline 2");
            c.Wait(() => Sent(0x1f).Count == 1);
            Equal(0, Sent(6).Count);
            var message = Sent(0x1f)[0];
            Equal("naïve ✓\nline 2", AppleClipboard.Text(message[16..]));
            using var unpacked = new System.IO.MemoryStream();
            using (var z = new System.IO.Compression.ZLibStream(new System.IO.MemoryStream(message[16..]), System.IO.Compression.CompressionMode.Decompress))
                z.CopyTo(unpacked);
            Equal((int)unpacked.Length, BinaryPrimitives.ReadInt32BigEndian(message.AsSpan(8)));
            session.Send(session.RawRect(0, 0, 16, 8));
            c.Wait(() => c.Updates == 2);
        });

        test("Mac: Faster streams 16-bit colour, and never switches part-way", () =>
        {
            using var server = new TestServer { Version = "003.889", Width = 16, Height = 8 };
            byte[] Red(int bytes) => [.. Session.Header(0, 0, 16, 8, 0), .. Enumerable.Range(0, 128).SelectMany(_ => bytes == 2 ? new byte[] { 0, 0xF8 } : [0, 0, 255, 0])];
            using var go = new ManualResetEventSlim();
            server.OnRequest = (s, _) =>
            {
                s.Send(Red(2));
                go.Wait(2000);
                for (int i = 0; i < 20; i++) s.Send(Red(2));
                return false;
            };
            using var c = new Client(server.Port, faster: true);
            c.Wait(() => c.Updates == 1);
            c.Rfb.Faster = false; // must be ignored until the next connection
            go.Set();
            c.Wait(() => c.Updates == 21);
            Equal(0xFF0000, c.Rfb.Screen!.Pixels[50] & 0xFFFFFF);
            lock (server.Input)
            {
                Equal(1, server.Input.Count(m => m[0] == 0));
                Equal(16, BinaryPrimitives.ReadInt32BigEndian(server.Input.First(m => m[0] == 2).AsSpan(1)));
            }
        });
    }

    /// <summary>Milliseconds to receive 60 strips from a server that is 30 ms away.</summary>
    private static long Drag(bool push, out bool pushing)
    {
        const int strips = 60;
        using var server = new TestServer { Version = "003.889" };
        bool armed = false;
        server.OnArm = _ => armed = push;
        server.OnRequest = (s, step) =>
        {
            if (step == 0)
            {
                s.Send(s.RawRect(0, 0, 200, 150));
                if (!armed) return true;
                Thread.Sleep(30);
                for (int i = 0; i < strips; i++) s.Send(s.RawRect(0, i * 2, 200, 2));
                return false;
            }
            Thread.Sleep(30);
            s.Send(s.RawRect(0, step * 2, 200, 2));
            return step < strips;
        };
        var clock = Stopwatch.StartNew();
        using var c = new Client(server.Port);
        c.Wait(() => c.Updates == strips + 1);
        pushing = c.Rfb.Pushing;
        return clock.ElapsedMilliseconds;
    }
}
