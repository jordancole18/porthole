using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Porthole.Tests;

/// <summary>
/// Just enough of an SSH server for Windows' ssh.exe to sign in with a password and forward one
/// connection: ecdh-sha2-nistp256, ecdsa-sha2-nistp256, aes128-gcm@openssh.com.
/// </summary>
public sealed class TestSshServer : IDisposable
{
    public string Username = "mac", Password = "secret";
    public bool AllowForwarding = true;
    /// <summary>The home folder for file transfers, served by the sftp-server that comes with Git; null refuses them.</summary>
    public string? Folder;
    /// <summary>Answers each line sent to a command, given the command and the line.</summary>
    public Func<string, string, string>? OnCommand;
    public int Commands;
    /// <summary>Answers what's typed in a terminal; called with "" when it opens. Null ends the session.</summary>
    public Func<string, string?>? OnShell;
    public string Size = "";
    public static readonly string SftpServer = OperatingSystem.IsWindows() ? @"C:\Program Files\Git\usr\lib\ssh\sftp-server.exe" : "/usr/libexec/sftp-server";
    public int Logins, Attempts;
    public Exception? Error;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public int Port { get; }

    public TestSshServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(() =>
        {
            while (true)
            {
                TcpClient c;
                try { c = _listener.AcceptTcpClient(); } catch { return; }
                new Thread(() =>
                {
                    using (c)
                        try { new Talk(this, c).Run(); }
                        catch (IOException) { }
                        catch (Exception e) { Error = e; }
                }) { IsBackground = true }.Start();
            }
        }) { IsBackground = true }.Start();
    }

    public void NewKey() => _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public void Dispose() => _listener.Stop();

    private const int Chunk = 4096; // as real servers send; ssh allows up to 16 KB
    private sealed class Msg
    {
        private readonly MemoryStream _m = new();
        public Msg(int type = -1) { if (type >= 0) Byte(type); }
        public Msg Byte(int v) { _m.WriteByte((byte)v); return this; }
        public Msg U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return Raw(b); }
        public Msg Raw(ReadOnlySpan<byte> b) { _m.Write(b); return this; }
        public Msg Str(ReadOnlySpan<byte> b) => U32((uint)b.Length).Raw(b);
        public Msg Str(string s) => Str(Encoding.UTF8.GetBytes(s));
        public Msg Int(ReadOnlySpan<byte> unsigned) => Str(new BigInteger(unsigned, true, true).ToByteArray(false, true));
        public byte[] Done => _m.ToArray();
    }

    private ref struct Cut(byte[] data)
    {
        private ReadOnlySpan<byte> _d = data;
        public ReadOnlySpan<byte> Take(int n) { var r = _d[..n]; _d = _d[n..]; return r; }
        public int Byte() => Take(1)[0];
        public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public byte[] Str() => Take((int)U32()).ToArray();
        public string Text() => Encoding.UTF8.GetString(Str());
    }

    private sealed class Talk(TestSshServer server, TcpClient tcp)
    {
        private readonly Stream _s = tcp.GetStream();
        private AesGcm? _in, _out;
        private byte[] _inIv = [], _outIv = [];
        private readonly object _send = new();
        private long _window;

        public void Run()
        {
            tcp.NoDelay = true;
            const string mine = "SSH-2.0-PortholeTest";
            _s.Write(Encoding.ASCII.GetBytes(mine + "\r\n"));
            var line = new StringBuilder();
            for (int b; (b = _s.ReadByte()) != '\n';) line.Append(b < 0 ? throw new EndOfStreamException() : (char)b);
            string theirs = line.ToString().TrimEnd('\r');

            var init = new Msg(20).Raw(new byte[16]).Str("ecdh-sha2-nistp256").Str("ecdsa-sha2-nistp256");
            foreach (string s in new[] { "aes128-gcm@openssh.com", "aes128-gcm@openssh.com", "hmac-sha2-256", "hmac-sha2-256", "none", "none", "", "" }) init.Str(s);
            byte[] myInit = init.Byte(0).U32(0).Done;
            Send(myInit);
            byte[] theirInit = Receive();
            var kex = new Cut(Receive());
            kex.Byte();
            byte[] q = kex.Str();
            using var mineEc = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var theirEc = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = q[1..33], Y = q[33..] } });
            byte[] secret = new Msg().Int(mineEc.DeriveRawSecretAgreement(theirEc.PublicKey)).Done;
            byte[] myQ = Point(mineEc.ExportParameters(false).Q);
            var key = server._key;
            byte[] hostKey = new Msg().Str("ecdsa-sha2-nistp256").Str("nistp256").Str(Point(key.ExportParameters(false).Q)).Done;
            byte[] hash = SHA256.HashData(new Msg().Str(theirs).Str(mine).Str(theirInit).Str(myInit).Str(hostKey).Str(q).Str(myQ).Raw(secret).Done);
            byte[] sig = key.SignData(hash, HashAlgorithmName.SHA256);
            Send(new Msg(31).Str(hostKey).Str(myQ).Str(new Msg().Str("ecdsa-sha2-nistp256").Str(new Msg().Int(sig.AsSpan(0, 32)).Int(sig.AsSpan(32)).Done).Done).Done);
            Send([21]);
            byte[] Derive(char c, int n) => SHA256.HashData(new Msg().Raw(secret).Raw(hash).Byte(c).Raw(hash).Done)[..n];
            _outIv = Derive('B', 12);
            _out = new AesGcm(Derive('D', 16), 16);
            if (Receive()[0] != 21) throw new Exception("expected NEWKEYS");
            _inIv = Derive('A', 12);
            _in = new AesGcm(Derive('C', 16), 16);

            Stream? target = null;
            uint channel = 0;
            uint used = 0;
            string? command = null;
            bool shell = false;
            while (true)
            {
                byte[] m = Receive();
                var r = new Cut(m);
                switch (r.Byte())
                {
                    case 1: return;
                    case 5: Send(new Msg(6).Str(r.Text()).Done); break;
                    case 50:
                        string user = r.Text();
                        r.Text();
                        if (r.Text() != "password") { Send(new Msg(51).Str("password").Byte(0).Done); break; }
                        r.Byte();
                        server.Attempts++;
                        if (user == server.Username && r.Text() == server.Password) { server.Logins++; Send([52]); }
                        else Send(new Msg(51).Str("password").Byte(0).Done);
                        break;
                    case 90:
                        bool files = r.Text() == "session";
                        channel = r.U32();
                        _window = r.U32();
                        r.U32();
                        if (files) { Send(new Msg(91).U32(channel).U32(0).U32(1 << 30).U32(32768).Done); break; }
                        string host = r.Text();
                        int port = (int)r.U32();
                        if (!server.AllowForwarding) { Send(new Msg(92).U32(channel).U32(1).Str("no").Str("").Done); break; }
                        try { target = new TcpClient(host, port) { NoDelay = true }.GetStream(); }
                        catch (SocketException) { Send(new Msg(92).U32(channel).U32(2).Str("Connection refused").Str("").Done); break; }
                        Send(new Msg(91).U32(channel).U32(0).U32(1 << 30).U32(32768).Done);
                        new Thread(() => Pump(target, channel)) { IsBackground = true }.Start();
                        break;
                    case 98:
                        r.U32();
                        string what = r.Text();
                        bool reply = r.Byte() == 1;
                        if (what is "pty-req" or "window-change")
                        {
                            if (what == "pty-req") r.Text();
                            server.Size = $"{r.U32()}x{r.U32()}";
                            if (reply) Send(new Msg(99).U32(channel).Done);
                            break;
                        }
                        if (what == "shell" && server.OnShell != null)
                        {
                            shell = true;
                            if (reply) Send(new Msg(99).U32(channel).Done);
                            Send(new Msg(94).U32(channel).Str(server.OnShell("") ?? "").Done);
                            break;
                        }
                        if (what == "exec" && server.OnCommand != null)
                        {
                            command = r.Text();
                            Interlocked.Increment(ref server.Commands);
                            if (reply) Send(new Msg(99).U32(channel).Done);
                            break;
                        }
                        bool yes = what == "subsystem" && server.Folder != null;
                        if (reply) Send(new Msg(yes ? 99 : 100).U32(channel).Done);
                        if (!yes) break;
                        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SftpServer)
                        {
                            ArgumentList = { "-d", server.Folder!.Replace('\\', '/') },
                            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                        })!;
                        target = process.StandardInput.BaseStream;
                        new Thread(() => Pump(process.StandardOutput.BaseStream, channel)) { IsBackground = true }.Start();
                        break;
                    case 93:
                        r.U32();
                        uint more = r.U32();
                        lock (this) { _window += more; Monitor.PulseAll(this); }
                        break;
                    case 94:
                        r.U32();
                        byte[] data = r.Str();
                        if (shell)
                        {
                            if (server.OnShell!(Encoding.UTF8.GetString(data)) is { } shown) 
                            {
                                byte[] all = Encoding.UTF8.GetBytes(shown);
                                for (int at = 0; at < all.Length; at += Chunk) Send(new Msg(94).U32(channel).Str(all.AsSpan(at, Math.Min(Chunk, all.Length - at))).Done);
                                break;
                            }
                            Send(new Msg(98).U32(channel).Str("exit-status").Byte(0).U32(0).Done);
                            Send(new Msg(97).U32(channel).Done);
                            break;
                        }
                        if (command != null)
                        {
                            Send(new Msg(94).U32(channel).Str(server.OnCommand!(command, Encoding.UTF8.GetString(data).Trim())).Done);
                            break;
                        }
                        target!.Write(data);
                        target.Flush();
                        used += (uint)data.Length;
                        if (used > 1 << 20) { Send(new Msg(93).U32(channel).U32(used).Done); used = 0; }
                        break;
                    case 96 or 97:
                        target?.Dispose();
                        return;
                }
            }
        }

        private void Pump(Stream target, uint channel)
        {
            var buffer = new byte[32768];
            try
            {
                for (int n; (n = target.Read(buffer)) > 0;)
                {
                    lock (this)
                    {
                        while (_window < n) Monitor.Wait(this);
                        _window -= n;
                    }
                    Send(new Msg(94).U32(channel).Str(buffer.AsSpan(0, n)).Done);
                }
                Send(new Msg(97).U32(channel).Done);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static byte[] Point(ECPoint p) => [4, .. p.X!, .. p.Y!];

        private void Send(byte[] payload)
        {
            lock (_send)
            {
                int pad = 16 - (payload.Length + 1 + (_out == null ? 4 : 0)) % 16;
                if (pad < 4) pad += 16;
                var body = new byte[1 + payload.Length + pad];
                body[0] = (byte)pad;
                payload.CopyTo(body, 1);
                var length = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
                if (_out == null) { _s.Write([.. length, .. body]); return; }
                var sealedBody = new byte[body.Length];
                var tag = new byte[16];
                _out.Encrypt(_outIv, body, sealedBody, tag, length);
                Next(_outIv);
                _s.Write([.. length, .. sealedBody, .. tag]);
            }
        }

        private byte[] Receive()
        {
            while (true)
            {
                var length = new byte[4];
                _s.ReadExactly(length);
                var body = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
                _s.ReadExactly(body);
                if (_in != null)
                {
                    var tag = new byte[16];
                    _s.ReadExactly(tag);
                    var plain = new byte[body.Length];
                    _in.Decrypt(_inIv, body, tag, plain, length);
                    Next(_inIv);
                    body = plain;
                }
                byte[] payload = body[1..^body[0]];
                if (payload[0] is not (2 or 3 or 4)) return payload;
            }
        }

        private static void Next(byte[] iv)
        {
            for (int i = 11; i >= 4 && ++iv[i] == 0; i--) { }
        }
    }
}
