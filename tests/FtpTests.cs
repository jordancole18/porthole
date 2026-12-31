using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.Tests;

/// <summary>A small FTP server for a folder, with or without encryption, in either listing style.</summary>
public sealed class TestFtpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _root;
    public bool Tls, Mlsd = true, Epsv = true;
    public int Logins, PlainPasswords;
    public X509Certificate2 Certificate = NewCertificate();
    public int Port { get; }

    public TestFtpServer(string root)
    {
        _root = root;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(() =>
        {
            while (true)
            {
                TcpClient c;
                try { c = _listener.AcceptTcpClient(); } catch { return; }
                new Thread(() => { using (c) try { Talk(c); } catch (Exception e) when (e is IOException or SocketException or System.Security.Authentication.AuthenticationException) { } }) { IsBackground = true }.Start();
            }
        }) { IsBackground = true }.Start();
    }

    public void Dispose() => _listener.Stop();

    public static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(9));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx));
    }

    private void Talk(TcpClient tcp)
    {
        Stream s = tcp.GetStream();
        bool secure = false;
        string cwd = "/", rename = "";
        TcpListener? data = null;
        string Full(string p) => Path.Combine(_root, (p.StartsWith('/') ? p : cwd.TrimEnd('/') + "/" + p).TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
        void Say(string t) => s.Write(Encoding.UTF8.GetBytes(t + "\r\n"));
        void Send(Action<Stream> body)
        {
            Say("150 here it comes");
            using (var c = data!.AcceptTcpClient())
            {
                Stream d = c.GetStream();
                if (secure) { var t = new SslStream(d); t.AuthenticateAsServer(Certificate); d = t; }
                using (d) body(d);
            }
            data.Stop();
            Say("226 done");
        }
        Say("220-Welcome\r\n220 ready");
        while (true)
        {
            var line = new List<byte>();
            for (int b; (b = s.ReadByte()) != '\n';) { if (b < 0) return; line.Add((byte)b); }
            string text = Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
            string verb = text.Split(' ')[0], arg = text.Length > verb.Length ? text[(verb.Length + 1)..] : "";
            try
            {
                switch (verb)
                {
                    case "AUTH" when Tls:
                        Say("234 go");
                        var tls = new SslStream(s);
                        tls.AuthenticateAsServer(Certificate);
                        s = tls;
                        secure = true;
                        break;
                    case "USER": Say("331 password?"); break;
                    case "PASS":
                        if (!secure) PlainPasswords++;
                        if (arg == "secret") { Logins++; Say("230 hello"); } else Say("530 no");
                        break;
                    case "FEAT": Say("211-Features\r\n UTF8\r\n" + (Mlsd ? " MLST type*;size*;\r\n" : "") + "211 End"); break;
                    case "PBSZ" or "PROT" or "TYPE" or "OPTS" or "NOOP": Say("200 ok"); break;
                    case "PWD": Say($"257 \"{cwd.Replace("\"", "\"\"")}\" is here"); break;
                    case "CWD":
                        if (!Directory.Exists(Full(arg))) { Say("550 No such directory"); break; }
                        cwd = arg.StartsWith('/') ? arg : cwd.TrimEnd('/') + "/" + arg;
                        Say("250 ok");
                        break;
                    case "EPSV" or "PASV":
                        if (verb == "EPSV" && !Epsv) { Say("500 what?"); break; }
                        data = new TcpListener(IPAddress.Loopback, 0);
                        data.Start();
                        int port = ((IPEndPoint)data.LocalEndpoint).Port;
                        Say(verb == "EPSV" ? $"229 ok (|||{port}|)" : $"227 ok (10,9,8,7,{port / 256},{port % 256})"); // a wrong address, as behind a router
                        break;
                    case "MLSD" or "LIST":
                        var list = new DirectoryInfo(Full(cwd)).GetFileSystemInfos().Select(f => verb == "MLSD"
                            ? $"type={(f is DirectoryInfo ? "dir" : "file")};size={(f as FileInfo)?.Length ?? 0};modify={f.LastWriteTimeUtc:yyyyMMddHHmmss}; {f.Name}"
                            : $"{(f is DirectoryInfo ? 'd' : '-')}rw-r--r--   1 me staff {(f as FileInfo)?.Length ?? 0,10} {f.LastWriteTime.ToString("MMM dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} {f.Name}");
                        Send(d => d.Write(Encoding.UTF8.GetBytes(string.Concat((verb == "MLSD" ? new[] { "type=cdir; ." } : ["total 9"]).Concat(list).Select(l => l + "\r\n")))));
                        break;
                    case "RETR":
                        if (!File.Exists(Full(arg))) { Say("550 No such file"); break; }
                        Send(d => { using var f = File.OpenRead(Full(arg)); f.CopyTo(d); });
                        break;
                    case "STOR": Send(d => { Thread.Sleep(150); using var f = File.Create(Full(arg)); d.CopyTo(f); }); break;
                    case "MKD": if (Directory.Exists(Full(arg))) Say("550 exists"); else { Directory.CreateDirectory(Full(arg)); Say("257 made"); } break;
                    case "DELE": File.Delete(Full(arg)); Say("250 gone"); break;
                    case "RMD": Directory.Delete(Full(arg)); Say("250 gone"); break;
                    case "RNFR": rename = Full(arg); Say("350 to?"); break;
                    case "RNTO": Directory.Move(rename, Full(arg)); Say("250 ok"); break;
                    default: Say("502 not here"); break;
                }
            }
            catch (IOException e) when (verb is "DELE" or "RMD" or "RNTO") { Say("550 " + e.Message.Split('\n')[0]); }
        }
    }
}

/// <summary>"ftp": FTP with and without encryption, and the file operations on both kinds of connection.</summary>
public static class FtpTests
{
    public static int Run()
    {
        string root = Directory.CreateTempSubdirectory("porthole ftp ").FullName;
        try
        {
            Listings();
            foreach (var (tls, mlsd, epsv) in new[] { (true, true, true), (false, false, false) })
            {
                string home = Path.Combine(root, "home" + tls), mine = Path.Combine(root, "mine" + tls), back = Path.Combine(root, "back" + tls);
                foreach (string d in new[] { home, mine, back }) Directory.CreateDirectory(d);
                using var server = new TestFtpServer(home) { Tls = tls, Mlsd = mlsd, Epsv = epsv };
                var asked = new List<string?>();
                using var ftp = new Ftp("127.0.0.1", server.Port, new Credentials("me", "secret"), f => { asked.Add(f); return true; });
                Check(asked is [var one] && one == (tls ? Convert.ToHexString(SHA256.HashData(server.Certificate.RawData)) : null), "asked about the certificate, once");
                Check(ftp.Encrypted == tls && (server.PlainPasswords == 0) == tls && ftp.Home == "/", "encrypted if it can be");
                Operations(ftp, home, mine, back);
                Check(asked.Count == 1, "not asked again for more connections");
            }
            using (var server = new TestFtpServer(root))
            {
                Throws<OperationCanceledException>(() => new Ftp("127.0.0.1", server.Port, new Credentials("me", "secret"), _ => false));
                Check(server.PlainPasswords == 0, "no password sent when declined");
                Throws<FtpAuthException>(() => new Ftp("127.0.0.1", server.Port, new Credentials("me", "wrong"), _ => true));
            }
            if (File.Exists(TestSshServer.SftpServer))
            {
                string home = Path.Combine(root, "sftp"), mine = Path.Combine(root, "sftpmine"), back = Path.Combine(root, "sftpback");
                foreach (string d in new[] { home, mine, back }) Directory.CreateDirectory(d);
                using var ssh = new TestSshServer { Folder = home };
                using var sftp = new Sftp(new SshTunnel("127.0.0.1", ssh.Port, null, Path.Combine(root, "known"))
                    { GetLogin = _ => new Credentials("mac", "secret"), TrustHost = (_, _) => true });
                Operations(sftp, home, mine, back);
            }
            Console.WriteLine("ok    FTP, and changing files over FTP and SFTP");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("FAIL  FTP\n      " + e); return 1; }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static void Listings()
    {
        string Show(RemoteFile? f) => f == null ? "null" : $"{f.Name}|{f.IsFolder}|{f.IsLink}|{f.Size}|{f.Modified:yyyy-MM-dd HH:mm}";
        void Is(string line, string wanted) => Check(Show(Ftp.ParseList(line)) == wanted, $"{line} -> {Show(Ftp.ParseList(line))}");
        Is("-rw-r--r--   1 me staff    1234 Mar  5  2021 a file.txt", "a file.txt|False|False|1234|2021-03-05 00:00");
        Is("drwxr-xr-x+  2 me        4096 Dec 25  2020  two  spaces", " two  spaces|True|False|4096|2020-12-25 00:00");
        Is("lrwxrwxrwx 1 0 0 7 Jan  1  2020 bin -> usr/bin", "bin|False|True|7|2020-01-01 00:00");
        Is("02-13-24  09:15PM       <DIR>          My Folder", "My Folder|True|False|0|2024-02-13 21:15");
        Is("02-13-24  09:15AM                 5120 x.bin", "x.bin|False|False|5120|2024-02-13 09:15");
        Is("total 12", "null");
    }

    /// <summary>The same steps for any kind of connection.</summary>
    private static void Operations(IRemoteFiles r, string home, string mine, string back)
    {
        var big = RandomNumberGenerator.GetBytes(3_000_001);
        Directory.CreateDirectory(Path.Combine(mine, "folder", "inner"));
        File.WriteAllBytes(Path.Combine(mine, "big.bin"), big);
        File.WriteAllText(Path.Combine(mine, "folder", "é ünï [1].txt"), "hello");
        File.WriteAllText(Path.Combine(mine, "folder", "inner", "zero"), "");
        string[] paths = [Path.Combine(mine, "big.bin"), Path.Combine(mine, "folder")];
        FileCopy.Upload(r, paths, r.Home, (_, _) => { }, default);
        FileCopy.Upload(r, [paths[0]], r.Home, (_, _) => { }, default);
        string Names(string d) => string.Join(",", r.List(d).Select(f => f.Name).Order(StringComparer.Ordinal));
        Check(Names(r.Home) == "big 2.bin,big.bin,folder", "sent, without replacing: " + Names(r.Home));
        Check(File.ReadAllBytes(Path.Combine(home, "big.bin")).AsSpan().SequenceEqual(big), "contents");
        Check(File.ReadAllText(Path.Combine(home, "folder", "é ünï [1].txt")) == "hello", "names");

        var files = r.List(r.Home);
        Check(files.Single(f => f.Name == "big.bin") is { Size: 3_000_001, IsFolder: false } b && Math.Abs((b.Modified - DateTime.Now).TotalMinutes) < 3, "details");
        FileCopy.Save(r, FileCopy.Expand(r, files.Where(f => f.Name != "big 2.bin")), back, (_, _) => { }, default);
        Check(File.ReadAllBytes(Path.Combine(back, "big.bin")).AsSpan().SequenceEqual(big) && File.Exists(Path.Combine(back, "folder", "inner", "zero")), "came back");

        // Two at once, one left half read.
        using (var half = r.OpenRead(files.Single(f => f.Name == "big.bin")))
        {
            half.ReadExactly(new byte[1000]);
            Check(r.List(r.Home).Count == 3, "listing during a download");
        }
        r.MakeFolder(RemotePath.Join(r.Home, "new one"));
        r.Rename(RemotePath.Join(r.Home, "big 2.bin"), RemotePath.Join(r.Home, "new one/moved.bin"));
        Check(File.Exists(Path.Combine(home, "new one", "moved.bin")), "renamed");
        try { r.Rename(RemotePath.Join(r.Home, "folder"), RemotePath.Join(r.Home, "big.bin")); Check(false, "renamed over something"); } catch (RemoteFileException) { }
        try { r.MakeFolder(RemotePath.Join(r.Home, "bad\r\nDELE /big.bin")); } catch (IOException) { }
        Check(File.Exists(Path.Combine(home, "big.bin")), "a line break in a name isn't a command");
        FileCopy.Delete(r, r.List(r.Home).Where(f => f.Name is "folder" or "new one"), (_, _) => { }, default);
        Check(Names(r.Home).StartsWith("big.bin") && !Directory.Exists(Path.Combine(home, "folder")), "deleted");

        var stop = new CancellationTokenSource();
        try { FileCopy.Upload(r, [paths[0]], r.Home, (_, _) => stop.Cancel(), stop.Token); Check(false, "not cancelled"); } catch (OperationCanceledException) { }
        Check(!File.Exists(Path.Combine(home, "big 2.bin")), "a cancelled file is removed");
    }

    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }
    private static void Throws<T>(Action a) where T : Exception
    {
        try { a(); } catch (T) { return; }
        throw new Exception("expected " + typeof(T).Name);
    }
}
