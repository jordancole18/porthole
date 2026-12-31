using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Porthole.Rfb;

public sealed record Credentials(string Username, string Password);

/// <summary>A remote mouse pointer image, as BGRA pixels.</summary>
public sealed record CursorShape(int HotX, int HotY, int Width, int Height, int[] Pixels);

/// <summary>
/// A VNC (RFB 3.3 / 3.7 / 3.8) client. <see cref="Run"/> blocks for the life of the session,
/// so give it its own thread. Events and callbacks are raised on that thread.
/// </summary>
public sealed class RfbClient(string host, int port) : IDisposable
{
    private const int SecNone = 1, SecVnc = 2, SecVeNCrypt = 19, SecApple = 30;
    private const int X509None = 260, X509Vnc = 261, X509Plain = 262;
    private const int MaxClipboard = 1024 * 1024;

    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();
    private IDisposable? _transport;
    private Stream _stream = Stream.Null;
    private volatile bool _disposed;

    // Apple Screen Sharing only. Each of its updates holds one strip of what changed, so asking for
    // them one at a time makes a dragged window stutter. Armed, it sends them as they come. Whether
    // it really does is worked out in ReadUpdate; if not, we go back to asking.
    private enum Push { Unknown, Working, Unavailable }
    private const int PushPatience = 300;
    private Push _push;
    private int _lateAnswers;
    private volatile bool _requestPending;
    private volatile Timer? _pushWatchdog;
    private double _scale = 1;

    // A Mac streams noticeably faster once its scaling has been changed and changed back. Nobody has
    // documented why, so soon after connecting we do just that, keeping the last picture on show.
    private enum Warm { No, Shrinking, Small, Restoring, Restored }
    private volatile Warm _warm;
    private volatile Timer? _warmTimer;
    private const int WarmTimeout = 3000;
    private int _nativeWidth, _nativeHeight;

    // Pointer moves are limited to one per MoveInterval; the newest held-back one is in _heldMove.
    private const int MoveInterval = 12;
    private readonly object _pointerLock = new();
    private byte[]? _heldMove;
    private int _lastButtons;
    private long _lastMove;
    private bool _flushScheduled;

    private long _requestedAt;
    private int _frames;
    private long _bytes, _waited;

    /// <summary>Supplies credentials. The argument says whether a username is needed. Null cancels.</summary>
    public required Func<bool, Credentials?> GetCredentials { get; init; }
    /// <summary>Makes the SSH tunnel to connect through, or null to connect directly.</summary>
    public Func<SshTunnel>? Tunnel { get; init; }

    /// <summary>Asks whether to trust a certificate, given its SHA-256 fingerprint (null: not encrypted).</summary>
    public required Func<string?, bool> TrustServer { get; init; }

    /// <summary>True when a username is on hand, which selects Apple account login over a VNC password.</summary>
    public bool HasUsername { get; init; }

    public Framebuffer? Screen { get; private set; }
    public string DesktopName { get; private set; } = "";
    public bool Encrypted { get; private set; }

    /// <summary>True for Apple's Screen Sharing server.</summary>
    public bool IsApple { get; private set; }

    /// <summary>Use Apple's own messages (push and scaling) with a Mac.</summary>
    public bool AppleFeatures { get; init; } = true;

    /// <summary>Milliseconds after connecting to change a Mac's scaling and back. Macs ignore some messages in their first 2 seconds.</summary>
    public int WarmDelay { get; init; } = 2500;

    /// <summary>The server is sending changes without being asked for each one.</summary>
    public bool Pushing => _push == Push.Working;

    private bool UseApple => IsApple && AppleFeatures;

    /// <summary>
    /// Trades picture quality for less data, with 16-bit colour. Takes effect after the next screen
    /// update, except on a Mac: there it needs a new connection, because a picture the Mac is already
    /// streaming would be read in the wrong format.
    /// </summary>
    public bool Faster { get => _faster; set => _faster = value; }
    private volatile bool _faster;
    private volatile bool _running;

    /// <summary>
    /// How much a Mac should shrink its screen before sending it, given the screen's real height.
    /// Between 0 and 1; other servers ignore this.
    /// </summary>
    public Func<int, double> PictureScale
    {
        get => _pictureScale;
        set
        {
            _pictureScale = value;
            if (!_running || !UseApple) return;
            _warm = Warm.No;
            _warmTimer?.Dispose(); // this change does the same job
            SendScale(value(_nativeHeight));
        }
    }
    private volatile Func<int, double> _pictureScale = _ => 1;

    /// <summary>The Mac's screen size before any shrinking.</summary>
    public (int Width, int Height) NativeSize => (_nativeWidth, _nativeHeight);

    /// <summary>Exchange clipboard text. A Mac has to be asked to; other servers just send it.</summary>
    public bool ShareClipboard
    {
        get => _shareClipboard;
        set
        {
            _shareClipboard = value;
            StartClipboard();
        }
    }
    private volatile bool _shareClipboard;
    private int _clipboardStarted;

    /// <summary>Frames, bytes and milliseconds spent waiting for the server, since the last call.</summary>
    public (int Frames, long Bytes, long Waited) TakeStats() =>
        (Interlocked.Exchange(ref _frames, 0), Interlocked.Exchange(ref _bytes, 0), Interlocked.Exchange(ref _waited, 0));

    public event Action? Connected;
    /// <summary>Pixels changed. After a resize, <see cref="Screen"/> is a new object of the new size.</summary>
    public event Action<Rect>? Updated;
    public event Action<CursorShape>? CursorChanged;
    public event Action<string>? ClipboardReceived;

    public void Run()
    {
        // Some servers offer VeNCrypt with only anonymous TLS, which Windows can't do.
        // That is only known after choosing it, so reconnect and use another method.
        if (!Handshake(allowVeNCrypt: true)) Handshake(allowVeNCrypt: false);

        var writer = Task.Run(WriteLoop);
        try
        {
            ReadLoop();
        }
        finally
        {
            _outgoing.Writer.TryComplete();
            _transport?.Dispose();
            try { writer.Wait(1000); } catch (AggregateException) { }
        }
    }

    // ---- Handshake -------------------------------------------------------------------------

    private bool Handshake(bool allowVeNCrypt)
    {
        _transport?.Dispose();
        _stream = Tunnel == null ? OpenDirect() : OpenTunnel(Tunnel());
        _stream.ReadTimeout = 15000;
        var r = new WireReader(_stream);

        var banner = Encoding.ASCII.GetString(r.Bytes(12));
        if (!banner.StartsWith("RFB ") || !int.TryParse(banner.AsSpan(4, 3), out int major)
            || !int.TryParse(banner.AsSpan(8, 3), out int minor))
            throw new RfbException($"{host}:{port} is not a VNC server.");

        IsApple = minor == 889;

        // Apple and RealVNC announce made-up versions above 3.8; the spec says to answer 3.8.
        int version = major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
        _stream.Write(Encoding.ASCII.GetBytes($"RFB 003.00{version}\n"));

        int security;
        if (version == 3)
        {
            security = (int)r.U32();
            if (security == 0) throw Refused(r);
        }
        else
        {
            int count = r.U8();
            if (count == 0) throw Refused(r);
            var offered = r.Bytes(count);
            security = Choose(offered, allowVeNCrypt);
            _stream.WriteByte((byte)security);
        }

        switch (security)
        {
            case SecVeNCrypt:
                if (!VeNCrypt(ref r)) return false;
                break;
            case SecNone or SecVnc or SecApple:
                ConfirmTrust(null);
                if (security == SecVnc) VncAuth(r);
                if (security == SecApple)
                {
                    var c = Ask(needUsername: true);
                    Auth.Apple(r, _stream, c.Username, c.Password);
                }
                break;
            default:
                throw Unsupported([(byte)security]);
        }

        if (version == 8 || security != SecNone) CheckResult(r, version);

        _stream.WriteByte(1); // shared session: don't kick out other viewers
        int width = r.U16(), height = r.U16();
        r.Skip(16); // server's pixel format; we set our own below
        uint nameLength = r.U32();
        if (nameLength > 65536) throw new RfbException("Bad desktop name from the server.");
        DesktopName = Encoding.UTF8.GetString(r.Bytes((int)nameLength));
        Screen = new Framebuffer(width, height);

        // An idle desktop legitimately sends nothing, so no read timeout from here on.
        _stream.ReadTimeout = Timeout.Infinite;
        return true;
    }

    private Stream OpenDirect()
    {
        var tcp = new TcpClient { NoDelay = true };
        _transport = tcp;
        if (_disposed) throw new OperationCanceledException();
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try { tcp.ConnectAsync(host, port, timeout.Token).AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { throw new RfbException($"No answer from {host}:{port}."); }
        }
        tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        return tcp.GetStream();
    }

    private Stream OpenTunnel(SshTunnel tunnel)
    {
        _transport = tunnel;
        if (_disposed) throw new OperationCanceledException();
        return tunnel.Open();
    }

    private int Choose(byte[] offered, bool allowVeNCrypt)
    {
        if (allowVeNCrypt && offered.Contains((byte)SecVeNCrypt)) return SecVeNCrypt;
        if (HasUsername && offered.Contains((byte)SecApple)) return SecApple;
        foreach (int type in new[] { SecVnc, SecApple, SecNone })
            if (offered.Contains((byte)type)) return type;
        throw Unsupported(offered);
    }

    private static RfbException Unsupported(byte[] offered) => new(
        $"The server only offers login methods this viewer doesn't support (types {string.Join(", ", offered)}). " +
        "In the server's security settings, turn on \"VNC password\" authentication.");

    private bool VeNCrypt(ref WireReader r)
    {
        int major = r.U8(), minor = r.U8();
        if (major != 0 || minor < 2) return false;
        _stream.Write([0, 2]);
        if (r.U8() != 0) return false;

        var offered = new uint[r.U8()];
        for (int i = 0; i < offered.Length; i++) offered[i] = r.U32();
        uint chosen = new uint[] { X509Vnc, X509Plain, X509None }.FirstOrDefault(offered.Contains);
        if (chosen == 0) return false;

        WriteU32(chosen);
        if (r.U8() != 1) throw new RfbException("The server refused to start encryption.");

        // VNC servers almost always use self-signed certificates, so rather than a certificate
        // authority we pin the fingerprint: ask once, then complain if it ever changes.
        string fingerprint = "";
        var ssl = new SslStream(_stream, false, (_, cert, _, _) =>
        {
            if (cert == null) return false;
            fingerprint = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
            return true;
        });
        ssl.AuthenticateAsClient(host);
        _stream = ssl;
        r = new WireReader(ssl);
        ConfirmTrust(fingerprint);
        Encrypted = true;

        if (chosen == X509Vnc) VncAuth(r);
        if (chosen == X509Plain)
        {
            var c = Ask(needUsername: true);
            byte[] user = Encoding.UTF8.GetBytes(c.Username), pass = Encoding.UTF8.GetBytes(c.Password);
            WriteU32((uint)user.Length);
            WriteU32((uint)pass.Length);
            _stream.Write(user);
            _stream.Write(pass);
        }
        return true;
    }

    private void VncAuth(WireReader r)
    {
        var challenge = r.Bytes(16);
        var password = Ask(needUsername: false).Password;
        if (password.Length == 0) throw new RfbAuthException("This server needs a password.");
        _stream.Write(Auth.VncResponse(password, challenge));
    }

    private Credentials Ask(bool needUsername) =>
        GetCredentials(needUsername) ?? throw new OperationCanceledException();

    private void ConfirmTrust(string? fingerprint)
    {
        if (!TrustServer(fingerprint)) throw new OperationCanceledException();
    }

    private static void CheckResult(WireReader r, int version)
    {
        uint result;
        try { result = r.U32(); }
        catch (EndOfStreamException) { throw new RfbAuthException("The server closed the connection during login."); }
        if (result == 0) return;
        string reason = version == 8 ? Reason(r) : "";
        throw new RfbAuthException(reason.Length > 0 ? $"Login failed: {reason}" : "Login failed. Check the password.");
    }

    private static RfbException Refused(WireReader r) => new($"The server refused the connection: {Reason(r)}");

    private static string Reason(WireReader r)
    {
        try { return Encoding.UTF8.GetString(r.Bytes((int)Math.Min(r.U32(), 4096))).Trim(); }
        catch (IOException) { return ""; }
    }

    private void WriteU32(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        _stream.Write(b);
    }

    // ---- Receiving -------------------------------------------------------------------------

    private void ReadLoop()
    {
        bool reduced = _faster;
        SendPixelFormat(reduced);
        SendEncodings();
        (_nativeWidth, _nativeHeight) = (Screen!.Width, Screen.Height);
        _running = true;
        if (UseApple)
        {
            _pushWatchdog = new Timer(_ => AskIfQuiet());
            if (_pictureScale(_nativeHeight) is < 1 and var scale) SendScale(scale);
            else _warmTimer = new Timer(_ => WarmStep(), null, WarmDelay, WarmTimeout);
            ArmPush();
        }
        RequestUpdate(incremental: false);
        StartClipboard();
        Connected?.Invoke();

        var r = new WireReader(new BufferedStream(_stream, 65536)) { ReducedColor = reduced };
        using var decoders = new Decoders { ReducedColor = reduced };
        while (true)
        {
            int type = r.U8();
            switch (type)
            {
                case 0:
                    ReadUpdate(r, decoders);
                    break;
                case 1: // colour map; irrelevant in true colour
                    r.Skip(3);
                    r.Skip(r.U16() * 6);
                    break;
                case 2: // bell
                    break;
                case 3:
                    r.Skip(3);
                    uint length = r.U32();
                    if (length > MaxClipboard) r.Skip(length);
                    else ClipboardReceived?.Invoke(Encoding.Latin1.GetString(r.Bytes((int)length)));
                    break;
                case 0x14 when UseApple: // status; command 2 says the clipboard changed
                    r.Skip(5);
                    if (r.U16() == 2 && _shareClipboard) Send(AppleClipboard.Fetch());
                    break;
                case 0x1f when UseApple:
                    r.Skip(11);
                    uint packed = r.U32();
                    if (packed > AppleClipboard.MaxPacked) throw new RfbException("Bad clipboard data from the Mac.");
                    if (AppleClipboard.Text(r.Bytes((int)packed)) is { } copied) ClipboardReceived?.Invoke(copied);
                    break;
                default:
                    throw new RfbException($"Unexpected message from the server (type {type}).");
            }
        }
    }

    private void ReadUpdate(WireReader r, Decoders decoders)
    {
        long waited = Environment.TickCount64 - _requestedAt;
        Interlocked.Add(ref _waited, waited);
        if (UseApple) NotePush(waited);
        long bytesBefore = r.BytesRead;
        r.U8();
        int count = r.U16();
        bool resized = false;

        // Asking for the next frame now lets the server prepare it while we decode this one.
        // Not on a Mac: its server stalls, for up to 2 seconds, if asked while it is still sending.
        // Not when changing colour format either, as that needs a moment with no request pending.
        bool switchColor = !UseApple && _faster != r.ReducedColor;
        bool early = !IsApple && !switchColor;
        if (early) RequestUpdate(incremental: true);
        Rect? dirty = null;

        for (int i = 0; i < count; i++)
        {
            var a = new Rect(r.U16(), r.U16(), r.U16(), r.U16());
            int encoding = r.S32();
            if (encoding == -224) break;
            if (encoding == -239)
            {
                ReadCursor(r, a);
                continue;
            }
            if (encoding == -223)
            {
                Screen = new Framebuffer(a.W, a.H);
                resized = true;
                dirty = new Rect(0, 0, a.W, a.H);
                NoteSize(a.W, a.H);
                continue;
            }

            var fb = Screen!;
            if (a.X + a.W > fb.Width || a.Y + a.H > fb.Height)
                throw new RfbException("The server sent an update outside the screen.");
            switch (encoding)
            {
                case 0: Decoders.Raw(r, fb, a); break;
                case 1:
                    int sx = r.U16(), sy = r.U16();
                    if (sx + a.W > fb.Width || sy + a.H > fb.Height)
                        throw new RfbException("The server sent a copy from outside the screen.");
                    fb.Copy(sx, sy, a.X, a.Y, a.W, a.H);
                    break;
                case 5: Decoders.Hextile(r, fb, a); break;
                case 16: decoders.Zrle(r, fb, a); break;
                default: throw new RfbException($"The server used an unknown encoding ({encoding}).");
            }
            if (a.W > 0 && a.H > 0) dirty = dirty?.Union(a) ?? a;
        }

        if (_warm != Warm.No)
        {
            _warm = (_warm, resized) switch
            {
                (Warm.Shrinking, true) => Warm.Small,
                (Warm.Small, false) => Warm.Restoring,
                (Warm.Restoring, true) => Warm.Restored,
                (Warm.Restored, false) => Warm.No,
                (var same, _) => same,
            };
            if (_warm == Warm.Restoring && !resized && _scale != 1) SendScale(1);
            // Shrinking still shows the real screen. After that, wait for the full-size picture.
            if (_warm == Warm.No) dirty = new Rect(0, 0, Screen!.Width, Screen.Height);
            else if (_warm != Warm.Shrinking) dirty = null;
        }
        if (dirty is { } d) Updated?.Invoke(d);
        Interlocked.Increment(ref _frames);
        Interlocked.Add(ref _bytes, r.BytesRead - bytesBefore);
        if (switchColor)
        {
            r.ReducedColor = decoders.ReducedColor = !r.ReducedColor;
            SendPixelFormat(r.ReducedColor);
            RequestUpdate(incremental: false);
        }
        else if (resized)
        {
            if (UseApple) ArmPush();
            RequestUpdate(incremental: false); // an early request had the old size
        }
        else if (UseApple && _push != Push.Unavailable) Watch(PushPatience);
        else if (!early) RequestUpdate(incremental: true);
    }

    /// <summary>An update has begun: decide whether the Mac is pushing.</summary>
    private void NotePush(long waited)
    {
        Watch(Timeout.Infinite);
        bool asked = _requestPending;
        _requestPending = false;
        if (!asked)
        {
            _push = Push.Working;
            _lateAnswers = 0;
        }
        // An answer right after asking means the change was already there and hadn't been pushed.
        // Once or twice is chance; three in a row is a Mac that only answers.
        else if (_push == Push.Unknown && waited < PushPatience / 2 && ++_lateAnswers == 3) _push = Push.Unavailable;
    }

    private void Watch(int delay)
    {
        try { _pushWatchdog?.Change(delay, Timeout.Infinite); }
        catch (ObjectDisposedException) { } // the session is closing
    }

    /// <summary>Nothing has come for a while. Ask once, in case this Mac isn't pushing.</summary>
    private void AskIfQuiet()
    {
        if (!_requestPending) RequestUpdate(incremental: true);
    }

    /// <summary>AutoFrameBufferUpdate: send changes to the whole screen as they happen, with no minimum interval.</summary>
    private void ArmPush()
    {
        _push = Push.Unknown;
        _lateAnswers = 0;
        var m = new byte[16];
        m[0] = 9;
        m[3] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(12), (ushort)Screen!.Width);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(14), (ushort)Screen.Height);
        Send(m);
    }

    /// <summary>SetServerScaling. The Mac answers with a new screen size.</summary>
    private void SendScale(double scale)
    {
        lock (_askedScales) _askedScales.Add(scale);
        var m = new byte[10];
        m[0] = 8;
        BinaryPrimitives.WriteDoubleBigEndian(m.AsSpan(2), scale);
        Send(m);
    }

    /// <summary>Starts the change of scaling; called again later, clears up if the Mac never finished it.</summary>
    private void WarmStep()
    {
        if (_warm == Warm.No && _warmTimer != null && !_warmed)
        {
            _warmed = true;
            _warm = Warm.Shrinking;
            SendScale(0.5);
            return;
        }
        _warmTimer?.Dispose();
        if (_warm == Warm.No) return;
        _warm = Warm.No;
        SendScale(1);
        RequestUpdate(incremental: false);
    }
    private bool _warmed;
    private readonly List<double> _askedScales = [];

    /// <summary>Works out whether a new size is the scaling we asked for or a real change of resolution.</summary>
    private void NoteSize(int width, int height)
    {
        if (!UseApple) return;
        bool Matches(double scale) => Math.Abs(width - _nativeWidth * scale) <= 1 && Math.Abs(height - _nativeHeight * scale) <= 1;
        // The newest request first, but an answer to an earlier one can still be on its way.
        double[] asked;
        lock (_askedScales) asked = [.. _askedScales];
        foreach (double scale in asked.Reverse().Append(1).Distinct())
            if (Matches(scale)) { _scale = scale; return; }
        (_nativeWidth, _nativeHeight) = ((int)(width / _scale), (int)(height / _scale));
    }

    private void ReadCursor(WireReader r, Rect a)
    {
        if (a.W > 512 || a.H > 512) throw new RfbException("Bad cursor from the server.");
        var pixels = new int[a.W * a.H];
        r.Pixels(pixels);
        int stride = (a.W + 7) / 8;
        var mask = r.Bytes(stride * a.H);
        for (int y = 0; y < a.H; y++)
            for (int x = 0; x < a.W; x++)
            {
                bool visible = (mask[y * stride + x / 8] & 0x80 >> (x % 8)) != 0;
                int i = y * a.W + x;
                pixels[i] = visible ? pixels[i] | unchecked((int)0xFF000000) : 0;
            }
        CursorChanged?.Invoke(new CursorShape(a.X, a.Y, a.W, a.H, pixels));
    }

    // ---- Sending ---------------------------------------------------------------------------

    private async Task WriteLoop()
    {
        try
        {
            var batch = new MemoryStream();
            while (await _outgoing.Reader.WaitToReadAsync())
            {
                // Send everything waiting in one go. If mouse moves have piled up, only the latest matters.
                batch.SetLength(0);
                while (_outgoing.Reader.TryRead(out var message))
                {
                    bool superseded = message[0] == 5 && _outgoing.Reader.TryPeek(out var next)
                        && next[0] == 5 && next[1] == message[1];
                    if (!superseded) batch.Write(message);
                }
                await _stream.WriteAsync(batch.GetBuffer().AsMemory(0, (int)batch.Length));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            _transport?.Dispose(); // wakes the read loop, which reports the lost connection
        }
    }

    private void Send(byte[] message) => _outgoing.Writer.TryWrite(message);

    /// <summary>Little-endian true colour: 32-bit BGRX, or 16-bit 5-6-5.</summary>
    private void SendPixelFormat(bool reduced) => Send(reduced
        ? [0, 0, 0, 0, 16, 16, 0, 1, 0, 31, 0, 63, 0, 31, 11, 5, 0, 0, 0, 0]
        : [0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0]);

    private void SendEncodings()
    {
        // Best first: ZRLE, Hextile, CopyRect, Raw; then cursor, desktop resize, last-rect.
        int[] encodings = [16, 5, 1, 0, -239, -223, -224];
        var m = new byte[4 + encodings.Length * 4];
        m[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(2), (ushort)encodings.Length);
        for (int i = 0; i < encodings.Length; i++)
            BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(4 + i * 4), encodings[i]);
        Send(m);
    }

    private void RequestUpdate(bool incremental)
    {
        _requestedAt = Environment.TickCount64;
        _requestPending = true;
        var m = new byte[10];
        m[0] = 3;
        m[1] = (byte)(incremental ? 1 : 0);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(6), (ushort)Screen!.Width);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(8), (ushort)Screen.Height);
        Send(m);
    }

    public void SendKey(uint keysym, bool down)
    {
        var m = new byte[8];
        m[0] = 4;
        m[1] = (byte)(down ? 1 : 0);
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(4), keysym);
        FlushMove(); // the key must land where the pointer is now
        Send(m);
    }

    public void SendPointer(int buttons, int x, int y)
    {
        // A Mac takes positions in its unscaled pixels.
        double scale = _warm == Warm.No ? _scale : 1; // while warming up, the picture on show is full size
        if (scale != 1) (x, y) = ((int)((x + 0.5) / scale), (int)((y + 0.5) / scale));
        var m = new byte[6];
        m[0] = 5;
        m[1] = (byte)buttons;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(2), (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(4), (ushort)y);
        lock (_pointerLock)
        {
            // Stopwatch, because TickCount only advances every 16 ms.
            if (buttons == _lastButtons
                && (_flushScheduled || Stopwatch.GetElapsedTime(_lastMove).TotalMilliseconds < MoveInterval))
            {
                _heldMove = m;
                if (_flushScheduled) return;
                _flushScheduled = true;
                _ = Task.Delay(MoveInterval).ContinueWith(_ => FlushMove(timer: true), TaskScheduler.Default);
                return;
            }
            _heldMove = null; // this position is newer
            _lastButtons = buttons;
            _lastMove = Stopwatch.GetTimestamp();
            Send(m);
        }
    }

    private void FlushMove(bool timer = false)
    {
        lock (_pointerLock)
        {
            if (timer) _flushScheduled = false;
            if (_heldMove == null) return;
            Send(_heldMove);
            _heldMove = null;
            _lastMove = Stopwatch.GetTimestamp();
        }
    }

    private void StartClipboard()
    {
        if (_running && UseApple && _shareClipboard && Interlocked.Exchange(ref _clipboardStarted, 1) == 0)
            Send(AppleClipboard.Start());
    }

    public void SendClipboard(string text)
    {
        if (UseApple)
        {
            if (AppleClipboard.Set(text.Replace("\r\n", "\n")) is { } message) Send(message);
            return;
        }
        // Basic VNC clipboard is Latin-1 with bare newlines.
        var bytes = Encoding.Latin1.GetBytes(text.Replace("\r\n", "\n"));
        if (bytes.Length > MaxClipboard) return;
        var m = new byte[8 + bytes.Length];
        m[0] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(4), (uint)bytes.Length);
        bytes.CopyTo(m, 8);
        Send(m);
    }

    public void Dispose()
    {
        _disposed = true;
        _pushWatchdog?.Dispose();
        _warmTimer?.Dispose();
        _outgoing.Writer.TryComplete();
        _transport?.Dispose();
    }
}
