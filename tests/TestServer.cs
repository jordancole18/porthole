using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Porthole.Rfb;

namespace Porthole.Tests;

/// <summary>A scripted VNC server with its own encoders, for tests and for trying the app by hand.</summary>
public sealed class TestServer : IDisposable
{
    public string Version = "003.008";
    public byte[] Security = [1];
    public uint[] VeNCryptTypes = [];
    public string Username = "mac";
    public string Password = "secret";
    public int Width = 200, Height = 150;
    /// <summary>Sends one framebuffer update per request, until it returns false.</summary>
    public Func<Session, int, bool> OnRequest = (_, _) => false;
    /// <summary>Called when the client arms Apple's push mode, or sets Apple's screen scale.</summary>
    public Action<Session>? OnArm;
    public Action<Session, double>? OnScale;
    /// <summary>Called when the client asks for a Mac's clipboard.</summary>
    public Action<Session>? OnFetch;
    public readonly List<byte[]> Input = [];
    public Exception? Error;

    private static readonly X509Certificate2 Cert = MakeCert();
    private readonly TcpListener _listener;
    public int Port { get; }

    public TestServer(IPAddress? address = null, int port = 0)
    {
        _listener = new TcpListener(address ?? IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(() =>
        {
            while (true)
            {
                TcpClient c;
                try { c = _listener.AcceptTcpClient(); } catch { return; }
                new Thread(() => Serve(c)) { IsBackground = true }.Start();
            }
        }) { IsBackground = true }.Start();
    }

    private static X509Certificate2 MakeCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx));
    }

    private void Serve(TcpClient tcp)
    {
        using (tcp)
            try { Talk(tcp); }
            catch (IOException) { } // the client hung up
            catch (Exception e) { Error = e; }
    }

    private void Talk(TcpClient tcp)
    {
        tcp.NoDelay = true;
        Stream s = tcp.GetStream();
        s.Write(Encoding.ASCII.GetBytes($"RFB {Version}\n"));
        var r = new WireReader(s);
        string reply = Encoding.ASCII.GetString(r.Bytes(12));
        int minor = reply[10] - '0';
        int type;
        if (minor == 3)
        {
            type = Security[0];
            s.Write([0, 0, 0, (byte)type]);
        }
        else
        {
            s.WriteByte((byte)Security.Length);
            s.Write(Security);
            type = r.U8();
        }

        bool ok = true;
        if (type == 19)
        {
            s.Write([0, 2]);
            r.Bytes(2);
            s.Write([0, (byte)VeNCryptTypes.Length]);
            foreach (uint t in VeNCryptTypes) s.Write(U32(t));
            uint sub = r.U32();
            s.WriteByte(1);
            var ssl = new SslStream(s);
            ssl.AuthenticateAsServer(Cert);
            s = ssl;
            r = new WireReader(s);
            if (sub == 261) ok = CheckVnc(s, r);
            if (sub == 262)
            {
                int ul = r.S32(), pl = r.S32();
                ok = Encoding.UTF8.GetString(r.Bytes(ul)) == Username & Encoding.UTF8.GetString(r.Bytes(pl)) == Password;
            }
        }
        if (type == 2) ok = CheckVnc(s, r);
        if (type == 30) ok = CheckApple(s, r);
        if (minor == 8 || type != 1)
        {
            s.Write(U32(ok ? 0u : 1u));
            if (!ok && minor == 8) { s.Write(U32(5)); s.Write("wrong"u8); }
        }
        if (!ok) return;

        r.U8();
        s.Write(U16(Width)); s.Write(U16(Height));
        s.Write(new byte[16]);
        s.Write(U32(9)); s.Write("Test desk"u8);

        var session = new Session(s, new Framebuffer(Width, Height)) { InputWaiting = () => tcp.Available > 0 };
        int step = 0;
        bool more = true;
        while (true)
        {
            byte type2 = r.U8();
            switch (type2)
            {
                case 0:
                    var format = r.Bytes(19);
                    session.Reduced = format[3] == 16;
                    Record(type2, format);
                    break;
                case 2: r.U8(); int n = r.U16(); Record(type2, r.Bytes(n * 4)); break;
                case 3:
                    r.Bytes(9);
                    if (more) more = OnRequest(session, step++);
                    break;
                case 4: Record(type2, r.Bytes(7)); break;
                case 5: Record(type2, r.Bytes(5)); break;
                case 8:
                    var scale = r.Bytes(9);
                    Record(type2, scale);
                    OnScale?.Invoke(session, BinaryPrimitives.ReadDoubleBigEndian(scale.AsSpan(1)));
                    break;
                case 0x21: Record(type2, r.Bytes(65)); break;
                case 0x15: Record(type2, r.Bytes(7)); break;
                case 0x0b: Record(type2, r.Bytes(7)); OnFetch?.Invoke(session); break;
                case 0x1f:
                    var clip = r.Bytes(15);
                    Record(type2, [.. clip, .. r.Bytes(BinaryPrimitives.ReadInt32BigEndian(clip.AsSpan(11)))]);
                    break;
                case 9: Record(type2, r.Bytes(15)); OnArm?.Invoke(session); break;
                case 6: r.Bytes(3); Record(type2, r.Bytes(r.S32())); break;
                default: throw new Exception($"bad client message {type2}");
            }
        }
    }

    private void Record(byte type, byte[] body)
    {
        lock (Input) Input.Add([type, .. body]);
    }

    private bool CheckVnc(Stream s, WireReader r)
    {
        var challenge = RandomNumberGenerator.GetBytes(16);
        s.Write(challenge);
        var key = new byte[8];
        Encoding.ASCII.GetBytes(Password).AsSpan(0, Math.Min(8, Password.Length)).CopyTo(key);
        return r.Bytes(16).SequenceEqual(Auth.VncDes(key, challenge));
    }

    private bool CheckApple(Stream s, WireReader r)
    {
        // RFC 2409 group 2 prime, 1024 bits.
        var p = BigInteger.Parse("0FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381FFFFFFFFFFFFFFFF",
            System.Globalization.NumberStyles.HexNumber);
        var secret = new BigInteger(RandomNumberGenerator.GetBytes(128), true, true);
        s.Write(U16(2)); s.Write(U16(128));
        s.Write(Pad(p)); s.Write(Pad(BigInteger.ModPow(2, secret, p)));
        var cipher = r.Bytes(128);
        var peer = new BigInteger(r.Bytes(128), true, true);
        using var aes = Aes.Create();
        aes.Key = MD5.HashData(Pad(BigInteger.ModPow(peer, secret, p)));
        var plain = aes.DecryptEcb(cipher, PaddingMode.None);
        string Read(int o) => Encoding.UTF8.GetString(plain, o, Array.IndexOf(plain, (byte)0, o) - o);
        return Read(0) == Username && Read(64) == Password;

        static byte[] Pad(BigInteger v)
        {
            var raw = v.ToByteArray(true, true);
            return [.. new byte[128 - raw.Length], .. raw];
        }
    }

    public static byte[] U16(int v) => [(byte)(v >> 8), (byte)v];
    public static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    public void Dispose() => _listener.Stop();
}

/// <summary>One client's connection: a framebuffer plus the means to send parts of it.</summary>
public sealed class Session
{
    public Framebuffer Fb;
    /// <summary>Encode pixels as 16-bit 5-6-5.</summary>
    public bool Reduced;
    /// <summary>Whether the client has sent something we haven't read yet.</summary>
    public required Func<bool> InputWaiting;
    private readonly Stream _out;
    private readonly MemoryStream _zbuf = new();
    private readonly ZLibStream _z;

    public Session(Stream output, Framebuffer fb)
    {
        _out = output;
        Fb = fb;
        _z = new ZLibStream(_zbuf, CompressionLevel.Fastest, true);
    }

    public void Send(params byte[][] rects) =>
        Send(rects.Length, rects);

    public void Send(int count, params byte[][] rects) =>
        Raw([0, 0, .. TestServer.U16(count), .. rects.SelectMany(x => x)]);

    public void Raw(byte[] bytes) { _out.Write(bytes); _out.Flush(); }

    public static byte[] Header(int x, int y, int w, int h, int enc) =>
        [.. TestServer.U16(x), .. TestServer.U16(y), .. TestServer.U16(w), .. TestServer.U16(h), .. TestServer.U32((uint)enc)];

    private static byte[] Px565(int c)
    {
        int v = (c >> 16 & 255) / 8 * 2048 + (c >> 8 & 255) / 4 * 32 + (c & 255) / 8;
        return [(byte)(v % 256), (byte)(v / 256)];
    }
    private byte[] Px(int c) => Reduced ? Px565(c) : [(byte)c, (byte)(c >> 8), (byte)(c >> 16), 0];
    private byte[] Cpx(int c) => Reduced ? Px565(c) : [(byte)c, (byte)(c >> 8), (byte)(c >> 16)];
    private int At(int x, int y) => Fb.Pixels[y * Fb.Width + x];

    public byte[] RawRect(int x, int y, int w, int h)
    {
        var m = new List<byte>(Header(x, y, w, h, 0));
        for (int j = y; j < y + h; j++) for (int i = x; i < x + w; i++) m.AddRange(Px(At(i, j)));
        return [.. m];
    }

    public byte[] CopyRect(int sx, int sy, int x, int y, int w, int h)
    {
        var old = (int[])Fb.Pixels.Clone();
        for (int j = 0; j < h; j++) for (int i = 0; i < w; i++)
            Fb.Pixels[(y + j) * Fb.Width + x + i] = old[(sy + j) * Fb.Width + sx + i];
        return [.. Header(x, y, w, h, 1), .. TestServer.U16(sx), .. TestServer.U16(sy)];
    }

    /// <summary>Hextile: solid tiles as background, others as raw or as coloured 1-pixel-high subrects.</summary>
    public byte[] HextileRect(int x, int y, int w, int h)
    {
        var m = new List<byte>(Header(x, y, w, h, 5));
        int? lastBg = null;
        for (int ty = y; ty < y + h; ty += 16) for (int tx = x; tx < x + w; tx += 16)
        {
            int tw = Math.Min(16, x + w - tx), th = Math.Min(16, y + h - ty);
            int bg = At(tx, ty);
            var subs = new List<(int x, int y, int w, int c)>();
            for (int j = 0; j < th; j++) for (int i = 0; i < tw;)
            {
                int c = At(tx + i, ty + j), run = 1;
                while (i + run < tw && At(tx + i + run, ty + j) == c) run++;
                if (c != bg) subs.Add((i, j, run, c));
                i += run;
            }
            if (subs.Count > 100)
            {
                m.Add(1);
                for (int j = 0; j < th; j++) for (int i = 0; i < tw; i++) m.AddRange(Px(At(tx + i, ty + j)));
                lastBg = null;
                continue;
            }
            int flags = bg == lastBg ? 0 : 2;
            bool one = subs.Select(s => s.c).Distinct().Count() == 1;
            if (subs.Count > 0) flags |= 8 | (one ? 4 : 16);
            m.Add((byte)flags);
            if ((flags & 2) != 0) m.AddRange(Px(bg));
            if ((flags & 4) != 0) m.AddRange(Px(subs[0].c));
            lastBg = bg;
            if (subs.Count == 0) continue;
            m.Add((byte)subs.Count);
            foreach (var s in subs)
            {
                if (!one) m.AddRange(Px(s.c));
                m.Add((byte)(s.x << 4 | s.y));
                m.Add((byte)(s.w - 1 << 4));
            }
        }
        return [.. m];
    }

    public readonly HashSet<int> ZrleModes = [];

    /// <summary>ZRLE. With rle set, prefers the run-length tile types over the packed ones.</summary>
    public byte[] ZrleRect(int x, int y, int w, int h, bool rle)
    {
        var m = new List<byte>();
        for (int ty = y; ty < y + h; ty += 64) for (int tx = x; tx < x + w; tx += 64)
        {
            int tw = Math.Min(64, x + w - tx), th = Math.Min(64, y + h - ty);
            var px = new List<int>();
            for (int j = 0; j < th; j++) for (int i = 0; i < tw; i++) px.Add(At(tx + i, ty + j));
            var pal = px.Distinct().ToList();
            int mode = pal.Count == 1 ? 1 : rle ? (pal.Count <= 127 ? 128 + pal.Count : 128) : pal.Count <= 16 ? pal.Count : 0;
            ZrleModes.Add(mode);
            m.Add((byte)mode);
            if ((mode & 127) != 0) foreach (int c in pal) m.AddRange(Cpx(c));
            if (mode == 0) foreach (int c in px) m.AddRange(Cpx(c));
            else if (mode is > 1 and <= 16)
            {
                int bits = mode == 2 ? 1 : mode <= 4 ? 2 : 4;
                for (int j = 0; j < th; j++)
                {
                    int acc = 0, n = 0;
                    for (int i = 0; i < tw; i++)
                    {
                        acc = acc << bits | pal.IndexOf(px[j * tw + i]);
                        n += bits;
                        if (n == 8) { m.Add((byte)acc); acc = n = 0; }
                    }
                    if (n > 0) m.Add((byte)(acc << 8 - n));
                }
            }
            else if (mode >= 128)
            {
                for (int i = 0; i < px.Count;)
                {
                    int run = 1;
                    while (i + run < px.Count && px[i + run] == px[i]) run++;
                    int index = pal.IndexOf(px[i]);
                    if (mode == 128) m.AddRange(Cpx(px[i]));
                    else m.Add((byte)(run == 1 ? index : index | 128));
                    if (mode == 128 || run > 1)
                    {
                        int left = run - 1;
                        for (; left >= 255; left -= 255) m.Add(255);
                        m.Add((byte)left);
                    }
                    i += run;
                }
            }
        }
        _zbuf.SetLength(0);
        _z.Write([.. m]);
        _z.Flush();
        var data = _zbuf.ToArray();
        return [.. Header(x, y, w, h, 16), .. TestServer.U32((uint)data.Length), .. data];
    }
}
