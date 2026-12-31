using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.Tests;

public static class Program
{
    private static int _failed;

    public static int Main(string[] args)
    {
        if (SshTunnel.AnswerIfAsked(args, out int code)) return code;
        if (args is ["ssh", ..]) return SshTests.Run();
#if WINDOWS
        if (args is ["ways", ..]) return WaysTest.Run();
#endif
        if (args is ["terminal", ..]) return TerminalTests.Run();
        if (args is ["ftp", ..]) return FtpTests.Run();
#if WINDOWS
        if (args is ["files", ..]) return FileTests.Run();
        if (args is ["tour", var folder]) return Tour.Run(folder);
        if (args is ["serve", ..]) return Demo.Serve();
        if (args is ["window", ..]) return WindowTest.Run();
#endif
        if (args is ["bench", ..]) return Bench.Run();

        Test("VNC DES matches the published vncpasswd vector", () =>
            Equal("DBD83CFD727A1458", Convert.ToHexString(Auth.VncDes([23, 82, 107, 6, 35, 78, 88, 7], "password"u8.ToArray()))));

        Test("Raw", () => Pixels((s, _) => s.Send(s.RawRect(0, 0, 200, 150))));
        Test("Hextile", () => Pixels((s, _) => s.Send(s.HextileRect(0, 0, 200, 150))));
        Test("ZRLE, all tile types, one zlib stream across updates", () =>
        {
            var modes = new HashSet<int>();
            Pixels((s, step) =>
            {
                s.Send(s.ZrleRect(0, 0, 200, 150, rle: step % 2 == 1), s.ZrleRect(7, 9, 101, 77, rle: step % 2 == 0));
                modes.UnionWith(s.ZrleModes);
            }, steps: 12);
            foreach (int m in new[] { 0, 1, 2, 128 }) True(modes.Contains(m), $"mode {m} exercised");
            True(modes.Any(m => m is 3 or 4), "2-bit palette");
            True(modes.Any(m => m is > 4 and <= 16), "4-bit palette");
            True(modes.Any(m => m > 129), "palette RLE");
        });
        Test("CopyRect, overlapping both ways", () => Pixels((s, _) =>
            s.Send(s.RawRect(0, 0, 200, 150), s.CopyRect(0, 0, 5, 9, 150, 100), s.CopyRect(20, 30, 11, 2, 150, 100),
                s.CopyRect(3, 0, 0, 0, 100, 50), s.CopyRect(0, 0, 3, 0, 100, 50))));
        Test("Resize and LastRect", () =>
        {
            using var server = new TestServer
            {
                OnRequest = (s, step) =>
                {
                    if (step == 0) { s.Send(s.RawRect(0, 0, 200, 150)); return true; }
                    s.Fb = Pattern(new Framebuffer(320, 90), 3);
                    s.Send(65535, Session.Header(0, 0, 320, 90, -223), s.RawRect(0, 0, 320, 90), Session.Header(0, 0, 0, 0, -224));
                    return false;
                }
            };
            using var c = new Client(server.Port);
            c.Wait(() => c.Updates == 2);
            Equal(320, c.Rfb.Screen!.Width);
            Same(Pattern(new Framebuffer(320, 90), 3), c.Rfb.Screen);
        });

        Test("16-bit colour, switched on mid-session, every encoding", () =>
        {
            Session? session = null;
            Client? client = null;
            using var server = new TestServer();
            server.OnRequest = (s, step) =>
            {
                session = s;
                if (step == 12) return false;
                if (step == 2) client!.Rfb.Faster = true;
                Pattern(s.Fb, step);
                s.Send((step % 4) switch
                {
                    0 => s.RawRect(0, 0, 200, 150),
                    1 => s.HextileRect(0, 0, 200, 150),
                    var k => s.ZrleRect(0, 0, 200, 150, k == 2),
                });
                return true;
            };
            using var c = client = new Client(server.Port);
            c.Wait(() => c.Updates == 12);
            if (server.Error != null) throw server.Error;
            True(session!.Reduced, "server was switched to 16-bit");
            for (int i = 0; i < session.Fb.Pixels.Length; i++)
                for (int shift = 0; shift < 24; shift += 8)
                    True(Math.Abs((session.Fb.Pixels[i] >> shift & 255) - (c.Rfb.Screen!.Pixels[i] >> shift & 255)) <= 7, $"pixel {i} is close");
        });
        AppleTests.Run(Test);
        foreach (bool mac in new[] { true, false })
            Test(mac ? "Mac: next frame is requested only after this one ends" : "Others: next frame is requested early", () =>
            {
                bool? early = null;
                using var server = new TestServer
                {
                    Version = mac ? "003.889" : "003.008",
                    OnRequest = (s, step) =>
                    {
                        if (step < 2) { s.Send(s.RawRect(0, 0, 200, 150)); return true; }
                        byte[] update = [0, 0, 0, 1, .. s.RawRect(0, 0, 200, 150)];
                        Thread.Sleep(100); // let anything sent for the previous frame arrive
                        bool before = s.InputWaiting();
                        s.Raw(update[..5000]);
                        Thread.Sleep(200);
                        early = !before && s.InputWaiting();
                        s.Raw(update[5000..]);
                        return false;
                    }
                };
                using var c = new Client(server.Port);
                c.Wait(() => c.Updates == 3);
                Equal(!mac, early);
            });
        Test("Fast mouse moves are thinned out, ending at the right place", () =>
        {
            using var server = new TestServer();
            using var c = new Client(server.Port);
            c.Wait(() => c.IsConnected);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int sent = 0;
            while (clock.ElapsedMilliseconds < 300) { c.Rfb.SendPointer(0, ++sent % 1000, 7); Thread.SpinWait(20000); }
            c.Rfb.SendPointer(0, 123, 45);
            bool Arrived() { lock (server.Input) return server.Input.Any(m => Convert.ToHexString(m) == "0500007B002D"); }
            c.Wait(Arrived);
            int moves;
            lock (server.Input) moves = server.Input.Count(m => m[0] == 5);
            True(moves is >= 5 and <= 30, $"{moves} of {sent} moves sent");
            c.Rfb.SendPointer(0, 200, 45);
            c.Rfb.SendPointer(1, 201, 45);
            c.Rfb.SendPointer(0, 201, 45);
            c.Wait(() => { lock (server.Input) return Convert.ToHexString(server.Input[^1]) == "050000C9002D" && server.Input[^2][1] == 1; });
        });

        foreach (var version in new[] { "003.003", "003.007", "003.008", "003.889", "005.000" })
            foreach (byte type in new byte[] { 1, 2 })
                Test($"Login: version {version}, type {type}", () => Login(new TestServer { Version = version, Security = [type] }));
        Test("Login: Apple account", () => Login(new TestServer { Security = [30, 35] }));
        Test("Login: VeNCrypt X509Vnc", () => Login(new TestServer { Security = [19], VeNCryptTypes = [258, 261] }, encrypted: true));
        Test("Login: VeNCrypt X509Plain", () => Login(new TestServer { Security = [19], VeNCryptTypes = [262] }, encrypted: true));
        Test("Login: falls back when only anonymous TLS is offered", () =>
            Login(new TestServer { Security = [19, 2], VeNCryptTypes = [258] }));
        Test("Wrong password", () =>
        {
            using var server = new TestServer { Security = [2] };
            using var c = new Client(server.Port, password: "nope");
            c.Wait(() => c.Ended);
            True(c.Error is RfbAuthException && c.Error.Message.Contains("wrong"), $"{c.Error}");
        });
        Test("Unsupported login type is explained", () =>
        {
            using var server = new TestServer { Security = [5, 6] };
            using var c = new Client(server.Port);
            c.Wait(() => c.Ended);
            True(c.Error is RfbException && c.Error.Message.Contains("VNC password"), $"{c.Error}");
        });
        Test("Declined certificate sends no credentials", () =>
        {
            using var server = new TestServer { Security = [19], VeNCryptTypes = [261] };
            using var c = new Client(server.Port, trust: false);
            c.Wait(() => c.Ended);
            True(c.Error is OperationCanceledException && !c.Asked, $"{c.Error}");
        });

        Test("Keyboard, mouse and clipboard messages", () =>
        {
            using var server = new TestServer();
            using var c = new Client(server.Port);
            c.Wait(() => c.IsConnected);
            c.Rfb.SendKey(0xFF0D, true);
            c.Rfb.SendPointer(5, 300, 2);
            c.Rfb.SendClipboard("a\r\nb");
            c.Wait(() => { lock (server.Input) return server.Input.Count >= 5; });
            Equal("0000000020180001" + "00FF00FF00FF100800000000"[..24], Convert.ToHexString(server.Input[0]));
            Equal("04010000" + "0000FF0D", Convert.ToHexString(server.Input[2]));
            Equal("0505012C0002", Convert.ToHexString(server.Input[3]));
            Equal("06610A62", Convert.ToHexString(server.Input[4]));
        });
        Test("Server clipboard and cursor", () =>
        {
            using var server = new TestServer
            {
                OnRequest = (s, _) =>
                {
                    s.Raw([3, 0, 0, 0, .. TestServer.U32(3), .. "caf"u8]);
                    s.Send([.. Session.Header(1, 0, 2, 1, -239), 1, 2, 3, 0, 4, 5, 6, 0, 0x80]);
                    return false;
                }
            };
            using var c = new Client(server.Port);
            c.Wait(() => c.Cursor != null && c.Clip != null);
            Equal("caf", c.Clip);
            Equal(unchecked((int)0xFF030201), c.Cursor!.Pixels[0]);
            Equal(0, c.Cursor.Pixels[1]);
            Equal(1, c.Cursor.HotX);
        });

        Hostile("Update outside the screen", s => s.Send(Session.Header(190, 0, 20, 5, 0)));
        Hostile("Copy from outside the screen", s => s.Send([.. Session.Header(0, 0, 100, 5, 1), 0, 150, 0, 0]));
        Hostile("Huge resize", s => s.Send(Session.Header(0, 0, 65535, 65535, -223)));
        Hostile("Garbage ZRLE", s => s.Send([.. Session.Header(0, 0, 64, 64, 16), 0, 0, 0, 4, 9, 9, 9, 9]));
        Hostile("Unknown encoding", s => s.Send(Session.Header(0, 0, 1, 1, 777)));

        Test("Address parsing", () =>
        {
            void Ok(string text, string host, int port)
            {
                True(Connection.TryParseAddress(text, out var h, out int p) && h == host && p == port, text);
                True(Connection.TryParseAddress(Connection.FormatAddress(h, p), out var h2, out int p2) && h2 == h && p2 == p, "round trip " + text);
            }
            Ok("pc", "pc", 5900); Ok(" 10.0.0.1 ", "10.0.0.1", 5900); Ok("pc:1", "pc", 5901); Ok("pc:5902", "pc", 5902);
            Ok("pc::5903", "pc", 5903); Ok("fe80::1", "fe80::1", 5900); Ok("[fe80::1]:5901", "fe80::1", 5901);
            foreach (var bad in new[] { "", "a b", ":5900", "pc:x", "pc:70000", "[pc]", "pc:" })
                True(!Connection.TryParseAddress(bad, out _, out _), "rejects " + bad);
        });
        Test("Scan range parsing", () =>
        {
            Equal(254, NetworkScanner.ParseRanges("192.168.1.0/24").Count);
            Equal(254, NetworkScanner.ParseRanges("192.168.1.77/24, 192.168.1.5").Count);
            Equal("10.0.0.5,10.0.0.6,10.0.0.7", string.Join(",", NetworkScanner.ParseRanges("10.0.0.5-7")));
            Equal(1, NetworkScanner.ParseRanges("10.0.0.5/32").Count);
            foreach (var bad in new[] { "", "10.0.0.0/8", "0.0.0.0/0", "hello", "10.0.0.9-3", "10.0.0/24", "1.2.3.4/33" })
                Throws<FormatException>(() => NetworkScanner.ParseRanges(bad), bad);
        });
        Test("Scan finds VNC servers and ignores others", () =>
        {
            using var vnc = new TestServer(IPAddress.Parse("127.0.0.77"), 5901);
            using var mac = new TestServer(IPAddress.Parse("127.0.0.78"), 5900) { Version = "003.889" };
            var web = new TcpListener(IPAddress.Parse("127.0.0.79"), 5900);
            web.Start(); // accepts, never speaks
            var found = new Sink<ScanResult>();
            var progress = new Sink<double>();
            NetworkScanner.ScanAsync(NetworkScanner.ParseRanges("127.0.0.70-90"), found, progress, default).Wait();
            web.Stop();
            Equal("127.0.0.77:5901 VNC,127.0.0.78:5900 macOS Screen Sharing",
                string.Join(",", found.Items.Where(f => f.Type == ConnectionType.Vnc) /* this PC may run SSH itself */.OrderBy(f => f.Address).Select(f => $"{f.Address}:{f.Port} {f.Protocol}")));
            Equal(1.0, progress.Items.Max());
        });
        Test("Scan can be stopped", () =>
        {
            using var stop = new CancellationTokenSource(300);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // 192.0.2.0/24 is reserved for documentation, so nothing answers.
            try { NetworkScanner.ScanAsync(NetworkScanner.ParseRanges("192.0.2.0/24"), new Sink<ScanResult>(), new Sink<double>(), stop.Token).Wait(); }
            catch (AggregateException e) when (e.InnerException is OperationCanceledException) { }
            True(clock.ElapsedMilliseconds < 2000, $"took {clock.ElapsedMilliseconds} ms");
        });
        Test("Saved connections survive, passwords encrypted", () =>
        {
            var dir = Directory.CreateTempSubdirectory("porthole-test").FullName;
            try
            {
                var c = new Connection { Name = "Büro", Host = "pc", Port = 5901, EncryptedPassword = ConnectionStore.Protect("hunter2é") };
                new ConnectionStore(dir).Upsert(c);
                string file = Path.Combine(dir, "connections.json");
                True(!File.ReadAllText(file).Contains("hunter2"), "password not in the file");
                var back = new ConnectionStore(dir).Items.Single();
                Equal(c.Id, back.Id);
                Equal("Büro", back.Name);
                Equal("hunter2é", ConnectionStore.Unprotect(back.EncryptedPassword));
                Equal("", ConnectionStore.Unprotect("AAAA"));

                File.WriteAllText(file, "{ broken");
                var damaged = new ConnectionStore(dir);
                True(damaged.LoadWarning != null && damaged.Items.Count == 0, "warns");
                Equal(1, Directory.GetFiles(dir, "*.damaged-*").Length);
            }
            finally { Directory.Delete(dir, true); }
        });

        Console.WriteLine(_failed == 0 ? "\nAll tests passed." : $"\n{_failed} test(s) FAILED.");
        return _failed == 0 ? 0 : 1;
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private static void Pixels(Action<Session, int> send, int steps = 3)
    {
        Session? session = null;
        using var server = new TestServer();
        using var ready = new SemaphoreSlim(0);
        server.OnRequest = (s, step) =>
        {
            session = s;
            if (step == steps) return false;
            Pattern(s.Fb, step);
            send(s, step);
            return true;
        };
        using var c = new Client(server.Port);
        c.Wait(() => c.Updates == steps);
        if (server.Error != null) throw server.Error;
        Same(session!.Fb, c.Rfb.Screen!);
    }

    /// <summary>Areas of noise, flat colour, few colours and gradients, shifting with the step.</summary>
    public static Framebuffer Pattern(Framebuffer fb, int step)
    {
        var random = new Random(step);
        var colors = Enumerable.Range(0, 60).Select(_ => random.Next(0x1000000)).ToArray();
        for (int y = 0; y < fb.Height; y++) for (int x = 0; x < fb.Width; x++)
            fb.Pixels[y * fb.Width + x] = ((x / 64 + y / 64 * 4 + step) % 7) switch
            {
                0 => random.Next(0x1000000),
                1 => colors[0],
                2 => colors[(x / 5 + y) % 2],
                3 => colors[(x + y / 3) % 4],
                4 => colors[(x / 3 + y) % 13],
                5 => colors[(x / 9 + y / 40) % 60],
                _ => (x * 4 & 255) << 16 | (y & 255) << 8 | step,
            };
        return fb;
    }

    private static void Login(TestServer server, bool encrypted = false)
    {
        using (server)
        {
            using var c = new Client(server.Port);
            c.Wait(() => c.IsConnected);
            Equal("Test desk", c.Rfb.DesktopName);
            Equal(encrypted, c.Rfb.Encrypted);
            Equal(encrypted, c.Fingerprint != null);
        }
    }

    private static void Hostile(string name, Action<Session> send) => Test("Hostile server: " + name, () =>
    {
        using var server = new TestServer { OnRequest = (s, _) => { send(s); return false; } };
        using var c = new Client(server.Port);
        c.Wait(() => c.Ended);
        True(c.Error is RfbException or InvalidDataException, $"{c.Error}");
    });

    internal sealed class Client : IDisposable
    {
        public readonly RfbClient Rfb;
        public volatile bool IsConnected, Ended, Asked;
        public volatile int Updates;
        public string? Clip, Fingerprint;
        public CursorShape? Cursor;
        public Exception? Error;

        public Client(int port, string password = "secret", bool trust = true, bool half = false, bool faster = false, int warm = 60_000)
        {
            Rfb = new RfbClient("127.0.0.1", port)
            {
                PictureScale = half ? _ => 0.5 : _ => 1,
                WarmDelay = warm,
                Faster = faster,
                GetCredentials = _ => { Asked = true; return new Credentials("mac", password); },
                TrustServer = f => { Fingerprint = f; return trust; },
            };
            Rfb.Connected += () => IsConnected = true;
            Rfb.Updated += _ => Updates++;
            Rfb.CursorChanged += c => Cursor = c;
            Rfb.ClipboardReceived += t => Clip = t;
            new Thread(() =>
            {
                try { Rfb.Run(); } catch (Exception e) { Error = e; }
                Ended = true;
            }) { IsBackground = true }.Start();
        }

        public void Wait(Func<bool> condition)
        {
            for (int i = 0; i < 500; i++)
            {
                if (condition()) return;
                Thread.Sleep(10);
            }
            throw new Exception($"Timed out. Client error: {Error}");
        }

        public void Dispose() => Rfb.Dispose();
    }

    private sealed class Sink<T> : IProgress<T>
    {
        public readonly List<T> Items = [];
        public void Report(T value) { lock (Items) Items.Add(value); }
    }

    private static void Test(string name, Action body)
    {
        try { body(); Console.WriteLine("ok    " + name); }
        catch (Exception e) { _failed++; Console.WriteLine($"FAIL  {name}\n      {e}"); }
    }

    internal static void True(bool ok, string what) { if (!ok) throw new Exception("Expected: " + what); }
    internal static void Equal<T>(T want, T got) { if (!Equals(want, got)) throw new Exception($"Expected {want}, got {got}"); }
    private static void Same(Framebuffer a, Framebuffer b)
    {
        for (int i = 0; i < a.Pixels.Length; i++)
            if ((a.Pixels[i] & 0xFFFFFF) != (b.Pixels[i] & 0xFFFFFF))
                throw new Exception($"Pixel {i % a.Width},{i / a.Width}: expected {a.Pixels[i]:X}, got {b.Pixels[i]:X}");
    }
    private static void Throws<T>(Action body, string what) where T : Exception
    {
        try { body(); } catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name} for \"{what}\"");
    }
}
