using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Porthole.Rfb;

public sealed class FtpException(int code, string message) : RemoteFileException(message)
{
    public int Code => code;
    // FTP has one code for "not found" and "not allowed"; only the wording differs.
    public override bool Denied => code == 550 && Regex.IsMatch(Message, "denied|permission|not allowed|forbidden", RegexOptions.IgnoreCase);
    public override bool NotFound => code == 550 && !Denied;
}

/// <summary>The FTP server didn't accept the login.</summary>
public sealed class FtpAuthException(string message) : Exception(message);

/// <summary>
/// An FTP client that encrypts with TLS whenever the server can. FTP does one thing at a time per
/// connection, so connections are kept in a small pool and each operation borrows one.
/// </summary>
public sealed class Ftp : IRemoteFiles
{
    private readonly string _host;
    private readonly int _port;
    private readonly Credentials _login;
    private readonly Func<string?, bool> _trust;
    private readonly ConcurrentBag<Channel> _idle = [];
    private readonly ConcurrentDictionary<Channel, bool> _all = [];
    private volatile bool _disposed;
    private string? _trusted;
    private bool _plainAllowed;

    public string Home { get; }
    public bool Encrypted { get; private set; }

    /// <param name="trust">Asks whether to go on, given a certificate Windows can't vouch for (its SHA-256
    /// fingerprint), or null if the server has no encryption and the password would be sent in the clear.</param>
    public Ftp(string host, int port, Credentials login, Func<string?, bool> trust)
    {
        (_host, _port, _login, _trust) = (host, port, login, trust);
        try
        {
            var first = Connect();
            Home = first.CurrentFolder();
            _idle.Add(first);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var c in _all.Keys) c.Dispose();
    }

    private Channel Connect()
    {
        var c = new Channel(this);
        _all[c] = true;
        if (_disposed) { c.Dispose(); throw new ObjectDisposedException(nameof(Ftp)); }
        try { c.Open(); }
        catch { Drop(c); throw; }
        return c;
    }

    private void Drop(Channel c)
    {
        _all.TryRemove(c, out _);
        c.Dispose();
    }

    /// <summary>Borrows a connection, replacing one the server has closed for being idle.</summary>
    private T With<T>(Func<Channel, T> action)
    {
        if (!_idle.TryTake(out var c) || !c.Alive()) { if (c != null) Drop(c); c = Connect(); }
        try
        {
            T result = action(c);
            _idle.Add(c);
            return result;
        }
        catch (FtpException) { _idle.Add(c); throw; } // a refusal; the connection itself is fine
        catch { Drop(c); throw; }
    }

    public string RealPath(string path) => With(c => { c.Go(path); return c.CurrentFolder(); });
    public List<RemoteFile> List(string folder) => With(c => c.List(folder));
    public bool Exists(string path) => With(c => c.Exists(path));
    public void MakeFolder(string path) => With(c => c.Do("MKD " + path));
    public void DeleteFile(string path) => With(c => c.Do("DELE " + path));
    public void DeleteFolder(string path) => With(c => c.Do("RMD " + path));
    public void Rename(string from, string to) => With(c =>
    {
        if (c.Exists(to)) throw new RemoteFileException("Something with that name is already there.");
        c.Do("RNFR " + from);
        return c.Do("RNTO " + to);
    });

    public void Upload(Stream from, string path, Action<long> sent, CancellationToken cancel)
    {
        bool started = false;
        try
        {
            With(c =>
            {
                if (c.Exists(path)) throw new RemoteFileException("Something with that name is already there.");
                using (var data = c.Transfer("STOR " + path))
                {
                    started = true;
                    var buffer = new byte[65536];
                    for (int n; (n = from.Read(buffer)) > 0;)
                    {
                        cancel.ThrowIfCancellationRequested();
                        data.Write(buffer, 0, n);
                        sent(n);
                    }
                    cancel.ThrowIfCancellationRequested();
                    c.EndUpload(data);
                }
                return c.Finish();
            });
        }
        catch when (started)
        {
            try { DeleteFile(path); } catch (Exception e) when (e is IOException or RfbException or ObjectDisposedException or SocketException) { }
            throw;
        }
    }

    public Stream OpenRead(RemoteFile file)
    {
        // A download can stay open for a while, so it gets a connection of its own until it ends.
        if (!_idle.TryTake(out var c) || !c.Alive()) { if (c != null) Drop(c); c = Connect(); }
        try { return new Download(this, c, c.Transfer("RETR " + file.Path), file.Size); }
        catch (FtpException) { _idle.Add(c); throw; }
        catch { Drop(c); throw; }
    }

    private sealed class Download(Ftp owner, Channel channel, Stream data, long size) : Stream
    {
        private bool _ended, _closed;
        private long _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_ended || count == 0) return 0;
            int n = data.Read(buffer, offset, count);
            _position += n;
            if (n > 0) return n;
            _ended = true;
            data.Dispose();
            channel.Finish(); // throws if the server says it was cut short
            _closed = true;
            owner._idle.Add(channel);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (_closed || !disposing) return;
            _closed = true;
            data.Dispose();
            owner.Drop(channel);
        }

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => size;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>One control connection.</summary>
    private sealed class Channel(Ftp owner) : IDisposable
    {
        private readonly TcpClient _tcp = new() { NoDelay = true };
        private Stream _stream = Stream.Null;
        private readonly byte[] _buffer = new byte[4096];
        private int _at, _end;
        private bool _tls, _mlsd;
        private string _certificate = "";
        private TcpClient? _data;

        public void Open()
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                try { _tcp.ConnectAsync(owner._host, owner._port, timeout.Token).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { throw new RfbException($"No answer from {owner._host}:{owner._port}."); }
            _stream = _tcp.GetStream();
            _stream.ReadTimeout = _stream.WriteTimeout = 30000;
            if (Reply() is not { Code: 220 } hello) throw new RfbException($"{owner._host}:{owner._port} isn't an FTP server, or isn't taking connections.");

            if (Send("AUTH TLS").Code == 234)
            {
                if (_at != _end) throw new RfbException("The server sent something it shouldn't have while turning on encryption.");
                _stream = Secure(_stream, null);
                _tls = true;
            }
            else if (!owner._plainAllowed)
            {
                if (!owner._trust(null)) throw new OperationCanceledException();
                owner._plainAllowed = true;
            }
            owner.Encrypted = _tls;

            var r = Send("USER " + owner._login.Username);
            if (r.Code == 331) r = Send("PASS " + owner._login.Password);
            if (r.Code is not (230 or 202 or 232)) throw new FtpAuthException("Login failed. Check the username and password.");
            if (_tls)
            {
                Do("PBSZ 0");
                Do("PROT P");
            }
            var features = Send("FEAT").Text.ToUpperInvariant();
            _mlsd = features.Contains("MLST") || features.Contains("MLSD");
            if (features.Contains("UTF8")) Send("OPTS UTF8 ON");
            Do("TYPE I");
        }

        /// <param name="expected">The control connection's certificate, for a data connection.</param>
        private Stream Secure(Stream inner, string? expected)
        {
            string fingerprint = "";
            bool vouched = false;
            var tls = new SslStream(inner, false, (_, cert, _, errors) =>
            {
                if (cert == null) return false;
                fingerprint = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                vouched = errors == SslPolicyErrors.None;
                return expected == null || fingerprint == expected;
            });
            tls.AuthenticateAsClient(owner._host);
            if (expected == null)
            {
                _certificate = fingerprint;
                if (!vouched && owner._trusted != fingerprint)
                {
                    if (!owner._trust(fingerprint)) throw new OperationCanceledException();
                    owner._trusted = fingerprint;
                }
            }
            tls.ReadTimeout = tls.WriteTimeout = 30000;
            return tls;
        }

        // ---- Commands ----------------------------------------------------------------------

        public (int Code, string Text) Send(string command)
        {
            // A line break in a file name would let it carry a second command.
            if (command.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0) throw new RemoteFileException("FTP can't handle that name.");
            _stream.Write(Encoding.UTF8.GetBytes(command + "\r\n"));
            return Reply();
        }

        /// <summary>Sends a command that has to succeed.</summary>
        public string Do(string command)
        {
            var r = Send(command);
            if (r.Code is < 200 or >= 400) throw Refused(r);
            return r.Text;
        }

        private static FtpException Refused((int Code, string Text) r) => new(r.Code, r.Text.Length > 4 ? r.Text[4..].Trim() : "The server refused.");

        private (int Code, string Text) Reply()
        {
            string line = Line();
            if (line.Length < 3 || !int.TryParse(line.AsSpan(0, 3), out int code)) throw new IOException("Unexpected answer from the FTP server.");
            if (line.Length == 3 || line[3] != '-') return (code, line);
            var text = new StringBuilder(line);
            for (string end = line[..3] + " "; !line.StartsWith(end, StringComparison.Ordinal);)
            {
                line = Line();
                if (text.Length > 1 << 18) throw new IOException("Unexpected answer from the FTP server.");
                text.Append('\n').Append(line);
            }
            return (code, text.ToString());
        }

        private string Line()
        {
            var bytes = new List<byte>();
            while (true)
            {
                if (_at == _end)
                {
                    _at = 0;
                    _end = _stream.Read(_buffer);
                    if (_end == 0) throw new IOException("The FTP server closed the connection.");
                }
                byte b = _buffer[_at++];
                if (b == '\n') break;
                if (bytes.Count > 8192) throw new IOException("Unexpected answer from the FTP server.");
                bytes.Add(b);
            }
            return Encoding.UTF8.GetString([.. bytes]).TrimEnd('\r');
        }

        public bool Alive()
        {
            try { return !(_tcp.Client.Poll(0, SelectMode.SelectRead) && _tcp.Client.Available == 0) && Send("NOOP").Code == 200; }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { return false; }
        }

        public string CurrentFolder()
        {
            string text = Do("PWD");
            int a = text.IndexOf('"'), b = text.LastIndexOf('"');
            if (a < 0 || b <= a) throw new IOException("Unexpected answer from the FTP server.");
            string path = text[(a + 1)..b].Replace("\"\"", "\"");
            return path.StartsWith('/') ? path : "/" + path.Replace('\\', '/');
        }

        public void Go(string folder) => Do("CWD " + folder);

        public bool Exists(string path)
        {
            // SIZE and MLST aren't everywhere, and a wrong "no" could replace a file, so look in the folder.
            string name = path[(path.LastIndexOf('/') + 1)..];
            return List(RemotePath.Parent(path)).Any(f => f.Name == name || f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        // ---- Data --------------------------------------------------------------------------

        /// <summary>Starts a command that uses a data connection. Call Finish once that's closed.</summary>
        public Stream Transfer(string command)
        {
            int port;
            var r = Send("EPSV");
            if (r.Code == 229 && Regex.Match(r.Text, @"\(\|\|\|(\d+)\|\)") is { Success: true } e) port = int.Parse(e.Groups[1].Value);
            else
            {
                r = Send("PASV");
                var m = Regex.Match(r.Text, @"(\d+),(\d+),(\d+),(\d+),(\d+),(\d+)");
                if (r.Code != 227 || !m.Success) throw Refused(r);
                // The address in the answer is ignored: behind a router it's often wrong, and it could point anywhere.
                port = int.Parse(m.Groups[5].Value) * 256 + int.Parse(m.Groups[6].Value);
            }
            if (port is < 1 or > 65535) throw new IOException("Unexpected answer from the FTP server.");
            var tcp = new TcpClient();
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                    try { tcp.ConnectAsync(((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address, port, timeout.Token).AsTask().GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { throw new IOException("The FTP server's data connection didn't answer. A firewall may be blocking it."); }
                r = Send(command);
                if (r.Code is not (125 or 150)) throw Refused(r);
                _data = tcp;
                Stream data = tcp.GetStream();
                data.ReadTimeout = data.WriteTimeout = 30000;
                return _tls ? Secure(data, _certificate) : data;
            }
            catch { tcp.Dispose(); throw; }
        }

        /// <summary>
        /// Says that the upload is complete and waits for the server to hang up. Just closing isn't enough
        /// with TLS: if anything the server sent is still unread, Windows resets the connection and the
        /// server loses whatever it hadn't read yet.
        /// </summary>
        public void EndUpload(Stream data)
        {
            if (data is not SslStream tls) return;
            tls.ShutdownAsync().GetAwaiter().GetResult();
            try
            {
                _data!.Client.Shutdown(SocketShutdown.Send);
                var rest = new byte[4096];
                while (tls.Read(rest) > 0) { }
            }
            catch (Exception e) when (e is IOException or SocketException) { } // the server's reply says how it went
        }

        public string Finish()
        {
            var r = Reply();
            if (r.Code is < 200 or >= 300) throw Refused(r);
            return r.Text;
        }

        public List<RemoteFile> List(string folder)
        {
            Go(folder); // then list "here", since names with spaces confuse some servers
            string text;
            using (var data = Transfer(_mlsd ? "MLSD" : "LIST"))
            using (var copy = new MemoryStream())
            {
                var buffer = new byte[16384];
                for (int n; (n = data.Read(buffer)) > 0;)
                {
                    copy.Write(buffer, 0, n);
                    if (copy.Length > 1 << 26) throw new IOException("That folder's list is too long.");
                }
                text = Encoding.UTF8.GetString(copy.ToArray());
            }
            Finish();
            var files = new List<RemoteFile>();
            foreach (string line in text.Split('\n'))
            {
                var f = _mlsd ? ParseMlsd(line.TrimEnd('\r')) : ParseList(line.TrimEnd('\r'));
                if (f == null || f.Name is "" or "." or ".." || f.Name.Contains('/')) continue;
                files.Add(f with { Path = RemotePath.Join(folder, f.Name) });
            }
            for (int i = 0; i < files.Count; i++)
                if (files[i].IsLink) files[i] = files[i] with { IsFolder = Send("CWD " + files[i].Path).Code == 250 };
            return files;
        }

        public void Dispose() => _tcp.Dispose();
    }

    public static RemoteFile? ParseMlsd(string line)
    {
        int space = line.IndexOf(' ');
        if (space < 0) return null;
        var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string fact in line[..space].Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (fact.IndexOf('=') is > 0 and var eq) facts[fact[..eq]] = fact[(eq + 1)..];
        string type = facts.GetValueOrDefault("type", "file").ToLowerInvariant();
        if (type is "cdir" or "pdir") return null;
        long.TryParse(facts.GetValueOrDefault("size"), out long size);
        DateTime.TryParseExact(facts.GetValueOrDefault("modify", "").Split('.')[0], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var modified);
        return new RemoteFile("", line[(space + 1)..], type == "dir", type.StartsWith("os.unix=s"), size, modified);
    }

    /// <summary>LIST has no standard format; these are the two that servers use, Unix's and Windows'.</summary>
    public static RemoteFile? ParseList(string line)
    {
        var u = Regex.Match(line, @"^([-dl])[-rwxsStT]{9}\S?\s+\d+\s+\S+\s+(?:\S+\s+)?(\d+)\s+(\w{3}\s+\d{1,2})\s+(\d{4}|\d{1,2}:\d{2})\s(.+)$");
        if (u.Success)
        {
            string name = u.Groups[5].Value, when = Regex.Replace(u.Groups[3].Value, @"\s+", " "), last = u.Groups[4].Value;
            bool link = u.Groups[1].Value == "l";
            if (link && name.IndexOf(" -> ", StringComparison.Ordinal) is > 0 and var arrow) name = name[..arrow];
            bool time = last.Contains(':');
            DateTime.TryParseExact(time ? $"{when} {DateTime.Now.Year} {last}" : $"{when} {last}", time ? "MMM d yyyy H:mm" : "MMM d yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var modified);
            if (time && modified > DateTime.Now.AddDays(1)) modified = modified.AddYears(-1);
            return new RemoteFile("", name, u.Groups[1].Value == "d", link, long.Parse(u.Groups[2].Value), modified);
        }
        var w = Regex.Match(line, @"^(\d{2}-\d{2}-\d{2,4}\s+\d{2}:\d{2}[AP]M)\s+(<DIR>|\d+)\s+(.+)$");
        if (!w.Success) return null;
        DateTime.TryParse(w.Groups[1].Value, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var date);
        bool folder = w.Groups[2].Value == "<DIR>";
        return new RemoteFile("", w.Groups[3].Value, folder, false, folder ? 0 : long.Parse(w.Groups[2].Value), date);
    }
}
