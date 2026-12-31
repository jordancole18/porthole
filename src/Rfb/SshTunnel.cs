using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;

namespace Porthole.Rfb;

/// <summary>The SSH server didn't accept the login.</summary>
public sealed class SshAuthException(string message) : Exception(message);

/// <summary>
/// Carries the VNC connection, or file transfers (SFTP) when there is no VNC port, inside SSH,
/// using the OpenSSH client that comes with Windows and macOS.
/// "ssh -W" joins its own input and output to the VNC port as seen from the remote computer, so no
/// port is opened on this PC. When ssh has a question (password, unknown computer) it runs this
/// program again, see <see cref="AnswerIfAsked"/>, which passes the question back here over a pipe.
/// </summary>
public sealed class SshTunnel(string host, int sshPort, int? vncPort, string knownHosts) : IDisposable
{
    private const string PipeVariable = "PORTHOLE_ASKPASS";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _pipe = "porthole-" + Guid.NewGuid().ToString("N")[..20]; // macOS allows only short names
    private readonly CancellationTokenSource _stop = new();
    private readonly StringBuilder _errors = new();
    private readonly object _lock = new();
    private Process? _process;
    private Timer? _watchdog;
    private bool _disposed, _timedOut, _cancelled, _passwordSent;
    private string? _trusted;
    private string _user = "";

    /// <summary>Gives the login; the argument says whether a password is needed. Null cancels.</summary>
    public required Func<bool, Credentials?> GetLogin { get; init; }
    /// <summary>Asks whether to trust a key fingerprint; the second argument is true if it changed.</summary>
    public required Func<string, bool, bool> TrustHost { get; init; }
    /// <summary>A command to run on the other computer, in place of a VNC port or file transfer.</summary>
    public string? Command { get; init; }

    /// <summary>A private key file to sign in with, besides the usual ones.</summary>
    public string KeyFile { get; init; } = "";
    /// <summary>Asks the user anything else, such as a code or a key's passphrase. Null means no answer.</summary>
    public Func<string, string?>? AskOther { get; init; }

    private long _lastQuestion;
    private volatile bool _asking;

    private string HostKeyName => (sshPort == 22 ? host : $"[{host}]:{sshPort}").ToLowerInvariant();

    /// <param name="hello">Sent first, for protocols where the client starts.</param>
    public Stream Open(byte[]? hello = null)
    {
        string ssh = Prepare();
        for (bool retried = false; ; retried = true)
        {
            Start(ssh);
            if (hello != null)
            {
                try
                {
                    _process!.StandardInput.BaseStream.Write(hello);
                    _process.StandardInput.BaseStream.Flush();
                }
                catch (IOException) { } // ssh gave up already; its message says why
            }
            var output = _process!.StandardOutput.BaseStream;
            // The first byte is the VNC server's greeting or the reply to ours, so the tunnel is up once it arrives.
            var first = new byte[1];
            int got = output.Read(first);
            _watchdog!.Dispose();
            if (got == 1 && !_disposed) return new Pipe(this, first[0], output, _process.StandardInput.BaseStream);

            if (_disposed) throw new OperationCanceledException();
            _process.WaitForExit();
            string errors;
            lock (_errors) errors = _errors.ToString();
            if (_cancelled) throw new OperationCanceledException();
            if (!retried && KeyChangeAccepted(errors)) continue;
            throw Explain(errors);
        }
    }

    private string Prepare()
    {
        bool windows = OperatingSystem.IsWindows();
        string ssh = windows ? Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe") : "/usr/bin/ssh";
        if (!File.Exists(ssh))
            throw new RfbException(windows ? "Windows' SSH client isn't installed. Add \"OpenSSH Client\" in Settings > System > Optional features."
                : "This computer's SSH client (/usr/bin/ssh) is missing.");
        if (host.StartsWith('-')) throw new RfbException($"{host} isn't a valid address.");
        _user = (GetLogin(false) ?? throw new OperationCanceledException()).Username;
        Directory.CreateDirectory(Path.GetDirectoryName(knownHosts)!);
        _ = AnswerQuestions();
        return ssh;
    }

    /// <summary>If the computer's key has changed, asks about it and, if that's fine, forgets the old one.</summary>
    private bool KeyChangeAccepted(string errors)
    {
        if (!errors.Contains("IDENTIFICATION HAS CHANGED")) return false;
        string fingerprint = Regex.Match(errors, @"SHA256:[A-Za-z0-9+/]+").Value;
        if (!TrustHost(fingerprint, true)) throw new OperationCanceledException();
        _trusted = fingerprint;
        Forget();
        return true;
    }

    /// <summary>
    /// Opens a terminal on the other computer. Returns once it shows something, and throws if the
    /// connection ends before that. Whoever calls it owns the result; this only needs to outlive it.
    /// </summary>
    public PseudoConsole OpenTerminal(int columns, int rows)
    {
        string ssh = Prepare(), log = Path.GetTempFileName();
        _logFile = log;
        var environment = new Dictionary<string, string>
        {
            ["SSH_ASKPASS"] = Environment.ProcessPath!, ["SSH_ASKPASS_REQUIRE"] = "force", [PipeVariable] = _pipe, ["TERM"] = "xterm-256color",
        };
        for (bool retried = false; ; retried = true)
        {
            _passwordSent = false;
            _lastQuestion = Environment.TickCount64;
            PseudoConsole console;
            lock (_lock)
            {
                if (_disposed) throw new OperationCanceledException();
                // ssh's own messages go to a file, or they'd be mixed in with the terminal's text.
                console = _console = new PseudoConsole(ssh, ["-E", log, .. Arguments(terminal: true)], environment, columns, rows);
            }
            // A few computers show nothing at first, so don't hold back a working connection forever.
            while (!console.WaitForText(200) && (_asking || Environment.TickCount64 - _lastQuestion < Patience.TotalMilliseconds)) { }
            if (!console.Ended) return console;
            if (_disposed || _cancelled) throw new OperationCanceledException();
            string errors = ReadLog();
            if (!retried && KeyChangeAccepted(errors)) { File.WriteAllText(log, ""); continue; }
            if (console.ShownText && errors.Length == 0) return console; // a command that finished straight away
            throw Explain(errors);
        }
    }

    private PseudoConsole? _console;
    private string? _logFile;

    /// <summary>What ssh had to say about a terminal, such as why it ended.</summary>
    public string ReadLog()
    {
        if (_logFile == null) return "";
        try
        {
            using var file = new FileStream(_logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
    }

    private void Start(string ssh)
    {
        lock (_errors) _errors.Clear();
        _passwordSent = false;
        var info = new ProcessStartInfo(ssh)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.Environment["SSH_ASKPASS"] = Environment.ProcessPath!;
        info.Environment["SSH_ASKPASS_REQUIRE"] = "force";
        info.Environment[PipeVariable] = _pipe;
        foreach (string a in Arguments(terminal: false)) info.ArgumentList.Add(a);

        var process = new Process { StartInfo = info };
        process.ErrorDataReceived += (_, e) =>
        {
            lock (_errors) if (e.Data != null && _errors.Length < 20000) _errors.AppendLine(e.Data);
        };
        lock (_lock)
        {
            if (_disposed) throw new OperationCanceledException();
            process.Start();
            _process = process;
            _watchdog = new Timer(_ => { _timedOut = true; Kill(); }, null, Patience, Timeout.InfiniteTimeSpan);
        }
        process.BeginErrorReadLine();
    }

    private List<string> Arguments(bool terminal)
    {
        string[] options =
        [
            "StrictHostKeyChecking=ask", $"HostKeyAlias={HostKeyName}", "HashKnownHosts=no", "UpdateHostKeys=no",
            $"UserKnownHostsFile=\"{knownHosts.Replace(Path.DirectorySeparatorChar, '/').Replace("%", "%%")}\"", "GlobalKnownHostsFile=none",
            "PreferredAuthentications=publickey,password,keyboard-interactive", "NumberOfPasswordPrompts=1",
            "ConnectTimeout=10", "ServerAliveInterval=15", "ServerAliveCountMax=3",
            "Ciphers=^aes128-gcm@openssh.com", // the fastest on nearly every PC and Mac
            "LogLevel=INFO",
        ];
        var args = new List<string> { "-F", "none", "-p", sshPort.ToString(), "-l", _user };
        if (!terminal) args.Add("-T");
        if (KeyFile.Length > 0) args.AddRange(["-i", KeyFile]);
        if (vncPort is { } vnc) args.AddRange(["-W", $"127.0.0.1:{vnc}"]);
        else if (!terminal && Command == null) args.Add("-s");
        foreach (string o in options) args.AddRange(["-o", o]);
        args.AddRange(["--", host]);
        if (vncPort == null && !terminal) args.Add(Command ?? "sftp");
        return args;
    }

    private Exception Explain(string errors)
    {
        bool Has(string s) => errors.Contains(s, StringComparison.OrdinalIgnoreCase);
        const string enable = "On a Mac, turn on Remote Login in System Settings > General > Sharing.";
        if (_timedOut) return new RfbException($"{host} stopped answering while setting up SSH.");
        if (Has("subsystem request failed")) return new RfbException($"{host} has file transfer (SFTP) turned off in its SSH settings.");
        if (vncPort != null && (Has("open failed") || Has("forwarding failed")))
            return new RfbException($"SSH works, but {host} didn't allow a connection to its VNC server on port {vncPort}. " +
                "Check that screen sharing is on there and that its SSH server allows forwarding.");
        if (Has("Permission denied") || Has("Too many authentication failures"))
            return new SshAuthException($"{host} didn't accept the SSH login for \"{_user}\". " +
                "On a Mac, check that this account is allowed under Remote Login.");
        if (Has("Could not resolve")) return new RfbException($"Can't find a computer called {host}.");
        if (Has("Connection refused")) return new RfbException($"{host} isn't accepting SSH connections on port {sshPort}. {enable}");
        if (Has("timed out") || Has("unreachable"))
            return new RfbException($"No answer from SSH on {host}, port {sshPort}. Check that the computer is on. {enable}");
        string last = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        return new RfbException($"Couldn't connect with SSH. {last}");
    }

    /// <summary>Drops this computer's old key, once the user has accepted a new one.</summary>
    private void Forget()
    {
        string name = HostKeyName + " ";
        File.WriteAllLines(knownHosts, File.ReadAllLines(knownHosts).Where(l => !l.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    // ---- Questions from ssh ----------------------------------------------------------------

    private async Task AnswerQuestions()
    {
        try
        {
            while (true)
            {
                using var pipe = new NamedPipeServerStream(_pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
                    using var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
                    string question = reader.ReadString();
                    _watchdog?.Change(Timeout.Infinite, Timeout.Infinite); // people can take their time
                    _asking = true;
                    string? answer = Answer(question);
                    _lastQuestion = Environment.TickCount64;
                    _asking = false;
                    try { _watchdog?.Change(Patience, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
                    writer.Write(answer != null);
                    writer.Write(answer ?? "");
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private string? Answer(string question)
    {
        if (question.Contains("(yes/no"))
        {
            string fingerprint = Regex.Match(question, @"SHA256:[A-Za-z0-9+/]+").Value;
            if (fingerprint.Length > 0 && (fingerprint == _trusted || TrustHost(fingerprint, false))) return "yes";
            Cancel();
            return null;
        }
        // Locked keys are skipped in favour of the password, unless this one was chosen.
        if (question.StartsWith("Enter passphrase for", StringComparison.Ordinal)) return KeyFile.Length > 0 ? AskOther?.Invoke(question) : null;
        if (AskOther != null && !question.Contains("password", StringComparison.OrdinalIgnoreCase)) return AskOther(question); // such as a one-time code
        if (_passwordSent) return null; // the same password won't work twice
        _passwordSent = true;
        if (GetLogin(true) is { } login) return login.Password;
        Cancel();
        return null;
    }

    private void Cancel()
    {
        _cancelled = true;
        Kill();
    }

    /// <summary>
    /// Call first thing in Main. If ssh started this process to ask something, passes the question to
    /// the Porthole that started ssh, prints the answer, and returns true.
    /// </summary>
    public static bool AnswerIfAsked(string[] args, out int exitCode)
    {
        exitCode = 1;
        if (Environment.GetEnvironmentVariable(PipeVariable) is not { Length: > 0 } name) return false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(5000);
            using var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
            using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
            writer.Write(string.Join(" ", args));
            bool answered = reader.ReadBoolean();
            string answer = reader.ReadString();
            if (!answered) return true;
            using var output = Console.OpenStandardOutput();
            output.Write(Encoding.UTF8.GetBytes(answer + "\n"));
            exitCode = 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { }
        return true;
    }

    // ---- Ending ----------------------------------------------------------------------------

    private void Kill()
    {
        lock (_lock)
        {
            _console?.Dispose();
            try { _process?.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        _watchdog?.Dispose();
        Kill();
        if (_logFile is { } log)
            _ = Task.Run(async () => // ssh may need a moment to let go of it
            {
                for (int i = 0; i < 10; i++)
                    try { await Task.Delay(300); File.Delete(log); return; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            });
    }

    /// <summary>ssh's output and input as one stream.</summary>
    private sealed class Pipe(SshTunnel tunnel, byte first, Stream output, Stream input) : Stream
    {
        private bool _firstTaken;

        public override int ReadTimeout { get; set; } = Timeout.Infinite;
        public override bool CanTimeout => true;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;

        public override int Read(Span<byte> buffer)
        {
            if (!_firstTaken && buffer.Length > 0)
            {
                _firstTaken = true;
                buffer[0] = first;
                return 1;
            }
            // Pipes have no timeout of their own; ending ssh ends the read.
            using var timer = ReadTimeout == Timeout.Infinite ? null
                : new Timer(_ => tunnel.Kill(), null, ReadTimeout, Timeout.Infinite);
            return output.Read(buffer);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            input.Write(buffer);
            input.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) tunnel.Dispose(); }
    }
}
