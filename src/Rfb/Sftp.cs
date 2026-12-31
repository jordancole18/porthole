using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Porthole.Rfb;

public sealed class SftpException(int code, string message) : RemoteFileException(message)
{
    public override bool NotFound => code == 2;
    public override bool Denied => code == 3;
    public bool EndOfFile => code == 1;
}

/// <summary>A file transfer client (SFTP version 3). One operation runs at a time.</summary>
public sealed class Sftp : IRemoteFiles
{
    private const int Chunk = 32768, Ahead = 64;
    private readonly SshTunnel _tunnel;
    private readonly Stream _stream;
    private readonly WireReader _reader;
    private readonly object _lock = new();
    private uint _id;

    /// <summary>The folder a new SSH login starts in.</summary>
    public string Home { get; }

    public Sftp(SshTunnel tunnel)
    {
        _tunnel = tunnel;
        try
        {
            _stream = tunnel.Open([0, 0, 0, 5, 1, 0, 0, 0, 3]);
            _stream.ReadTimeout = 30000;
            _reader = new WireReader(_stream);
            if (Receive().Type != 2) throw new IOException("Unexpected answer from the file server.");
            Home = RealPath(".");
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
    }

    public void Dispose() => _tunnel.Dispose();

    public string RealPath(string path)
    {
        lock (_lock)
        {
            var r = Ask(16, w => w.Str(path), 104);
            r.U32();
            return r.Text();
        }
    }

    public List<RemoteFile> List(string folder)
    {
        lock (_lock)
        {
            byte[] handle = Ask(11, w => w.Str(folder), 102).Str();
            var files = new List<RemoteFile>();
            try
            {
                while (true)
                {
                    Parser r;
                    try { r = Ask(12, w => w.Str(handle), 104); }
                    catch (SftpException e) when (e.EndOfFile) { break; }
                    for (uint n = r.U32(); n > 0; n--)
                    {
                        string name = r.Text();
                        r.Str();
                        var a = r.Attributes();
                        // A name with a slash can only come from a broken or hostile server.
                        if (name is "." or ".." or "" || name.Contains('/')) continue;
                        files.Add(new RemoteFile(RemotePath.Join(folder, name), name, a.Folder, a.Link, a.Size, a.Modified));
                    }
                }
            }
            finally { Close(handle); }
            for (int i = 0; i < files.Count; i++)
            {
                if (!files[i].IsLink) continue;
                try
                {
                    var a = Ask(17, w => w.Str(files[i].Path), 105).Attributes();
                    files[i] = files[i] with { IsFolder = a.Folder, Size = a.Size };
                }
                catch (SftpException) { } // a link to nothing
            }
            return files;
        }
    }

    public bool Exists(string path)
    {
        lock (_lock)
        {
            try { Ask(7, w => w.Str(path), 105); return true; }
            catch (SftpException e) when (e.NotFound) { return false; }
        }
    }

    public void MakeFolder(string path) { lock (_lock) Ask(14, w => w.Str(path).U32(0), 101); }

    /// <summary>The server refuses if the new name is taken.</summary>
    public void Rename(string from, string to) { lock (_lock) Ask(18, w => w.Str(from).Str(to), 101); }
    public void DeleteFile(string path) { lock (_lock) Ask(13, w => w.Str(path), 101); }
    public void DeleteFolder(string path) { lock (_lock) Ask(15, w => w.Str(path), 101); }

    /// <summary>Sends a file. Fails rather than replace one, and removes a part-sent file.</summary>
    public void Upload(Stream from, string path, Action<long> sent, CancellationToken cancel)
    {
        lock (_lock)
        {
            byte[] handle = Ask(3, w => w.Str(path).U32(0x2 | 0x8 | 0x20 /* write, create, must be new */).U32(0), 102).Str();
            bool done = false;
            try
            {
                var buffer = new byte[Chunk];
                long offset = 0;
                int waiting = 0;
                SftpException? error = null;
                void Collect()
                {
                    var (type, r) = Receive();
                    waiting--;
                    try { Expect(type, r, 101); } catch (SftpException e) { error ??= e; }
                }
                while (error == null && !cancel.IsCancellationRequested)
                {
                    int n = from.ReadAtLeast(buffer, Chunk, false);
                    if (n == 0) break;
                    long at = offset;
                    Send(6, w => w.Str(handle).U64(at).Str(buffer.AsSpan(0, n)));
                    offset += n;
                    if (++waiting >= Ahead) Collect();
                    sent(n);
                }
                while (waiting > 0) Collect();
                if (error != null) throw error;
                cancel.ThrowIfCancellationRequested();
                Ask(4, w => w.Str(handle), 101);
                done = true;
            }
            finally
            {
                if (!done)
                {
                    Close(handle);
                    try { Ask(13, w => w.Str(path), 101); } catch (IOException) { }
                }
            }
        }
    }

    public Stream OpenRead(RemoteFile file)
    {
        lock (_lock) return new Download(this, Ask(3, w => w.Str(file.Path).U32(1).U32(0), 102).Str(), file.Size);
    }

    // ---- Messages --------------------------------------------------------------------------

    private void Close(byte[] handle)
    {
        try { Ask(4, w => w.Str(handle), 101); } catch (IOException) { }
    }

    private Parser Ask(byte type, Action<Writer> body, int expected)
    {
        Send(type, body);
        var (t, r) = Receive();
        return Expect(t, r, expected);
    }

    private uint Send(byte type, Action<Writer> body)
    {
        var w = new Writer(type, ++_id);
        body(w);
        _stream.Write(w.Done);
        return _id;
    }

    private (int Type, Parser Body) Receive()
    {
        uint length = _reader.U32();
        if (length is 0 or > 1 << 20) throw new IOException("Unexpected answer from the file server.");
        byte[] m = _reader.Bytes((int)length);
        // Everything but the first message (the version) starts with the request's number.
        return (m[0], new Parser(m, m[0] == 2 ? 1 : 5));
    }

    private static Parser Expect(int type, Parser r, int expected)
    {
        if (type == 101)
        {
            int code = (int)r.U32();
            string text = r.Left > 4 ? r.Text() : "";
            if (code != 0) throw new SftpException(code, code switch
            {
                1 => "End of file.",
                2 => "That file or folder isn't there any more.",
                3 => "Permission denied.",
                _ => text.Length > 0 && text != "Failure" ? text : "The other computer reported a problem. Check that it has free space.",
            });
        }
        if (type != expected) throw new IOException("Unexpected answer from the file server.");
        return r;
    }

    private sealed class Writer
    {
        private readonly MemoryStream _m = new();
        public Writer(byte type, uint id) { _m.Write([0, 0, 0, 0, type]); U32(id); }
        public Writer U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); _m.Write(b); return this; }
        public Writer U64(long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); _m.Write(b); return this; }
        public Writer Str(ReadOnlySpan<byte> b) { U32((uint)b.Length); _m.Write(b); return this; }
        public Writer Str(string s) => Str(Encoding.UTF8.GetBytes(s));
        public byte[] Done
        {
            get
            {
                byte[] b = _m.ToArray();
                BinaryPrimitives.WriteInt32BigEndian(b, b.Length - 4);
                return b;
            }
        }
    }

    private sealed class Parser(byte[] data, int at)
    {
        public int Left => data.Length - at;
        private ReadOnlySpan<byte> Take(long n)
        {
            if (n > Left) throw new IOException("Unexpected answer from the file server.");
            at += (int)n;
            return data.AsSpan(at - (int)n, (int)n);
        }
        public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public byte[] Str() => Take(U32()).ToArray();
        public string Text() => Encoding.UTF8.GetString(Str());
        public (bool Folder, bool Link, long Size, DateTime Modified) Attributes()
        {
            uint flags = U32(), mode = 0;
            long size = 0;
            var modified = DateTime.MinValue;
            if ((flags & 1) != 0) size = Math.Max(0, BinaryPrimitives.ReadInt64BigEndian(Take(8)));
            if ((flags & 2) != 0) Take(8);
            if ((flags & 4) != 0) mode = U32();
            if ((flags & 8) != 0) { U32(); modified = DateTimeOffset.FromUnixTimeSeconds(U32()).LocalDateTime; }
            if ((flags & 0x80000000) != 0) for (uint n = U32(); n > 0; n--) { Str(); Str(); }
            return ((mode & 0xF000) == 0x4000, (mode & 0xF000) == 0xA000, size, modified);
        }
    }

    /// <summary>Reads a remote file from start to end, asking for blocks ahead of time.</summary>
    private sealed class Download(Sftp owner, byte[] handle, long size) : Stream
    {
        private byte[] _block = [];
        private int _used;
        private long _asked, _position;
        private bool _closed;

        // Blocks are fetched a batch at a time, so other operations can run between batches.
        private readonly Queue<byte[]> _ready = new();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            if (_used == _block.Length)
            {
                if (_ready.Count == 0) Fetch();
                if (_ready.Count == 0) return 0;
                _block = _ready.Dequeue();
                _used = 0;
            }
            int n = Math.Min(count, _block.Length - _used);
            Array.Copy(_block, _used, buffer, offset, n);
            _used += n;
            _position += n;
            return n;
        }

        private void Fetch()
        {
            lock (owner._lock)
            {
                // At least one request, so a file whose size is unknown or has grown still ends properly.
                int count = (int)Math.Clamp((size - _asked + Chunk - 1) / Chunk, 1, Ahead);
                long start = _asked;
                for (int i = 0; i < count; i++)
                {
                    long at = start + (long)i * Chunk;
                    owner.Send(5, w => w.Str(handle).U64(at).U32(Chunk));
                }
                bool contiguous = true;
                SftpException? error = null;
                for (int i = 0; i < count; i++)
                {
                    var (type, r) = owner.Receive();
                    try
                    {
                        byte[] data = Expect(type, r, 103).Str();
                        if (!contiguous || error != null) continue; // after a short block, ask again from there
                        if (data.Length > 0) _ready.Enqueue(data);
                        _asked += data.Length;
                        contiguous = data.Length == Chunk;
                    }
                    catch (SftpException e) when (e.EndOfFile) { contiguous = false; }
                    catch (SftpException e) { error ??= e; }
                }
                if (error != null) throw error;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (_closed || !disposing) return;
            _closed = true;
            try { lock (owner._lock) owner.Close(handle); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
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
}
