using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Porthole.Rfb;

/// <summary>
/// Runs a program in a terminal of its own, passing what it shows to us. The Mac's counterpart of the
/// Windows version in src/Rfb. Uses posix_spawn, since a .NET program can't safely fork.
/// </summary>
public sealed unsafe class PseudoConsole : IDisposable
{
    private readonly object _lock = new(), _output = new();
    private readonly List<byte[]> _early = [];
    private readonly ManualResetEventSlim _change = new();
    private readonly Thread _reader;
    private readonly int _pid;
    private Action<byte[]>? _receive;
    private Action<int>? _exited;
    private int _terminal;
    private bool _shownText, _ended, _reaped;
    private int _exitCode;

    public PseudoConsole(string program, IEnumerable<string> args, IReadOnlyDictionary<string, string> extraEnvironment, int columns, int rows)
    {
        var size = new Size(columns, rows);
        if (openpty(out _terminal, out int inside, 0, 0, ref size) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        ioctl(_terminal, 0x20006601 /* FIOCLEX: not for other programs we start */);

        var all = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) all[(string)e.Key] = (string?)e.Value ?? "";
        foreach (var (k, v) in extraEnvironment) all[k] = v;

        IntPtr actions = 0, attributes = 0;
        posix_spawn_file_actions_init(ref actions);
        posix_spawnattr_init(ref attributes);
        IntPtr[] argv = Strings([program, .. args]), envp = Strings(all.Select(e => $"{e.Key}={e.Value}"));
        int result;
        try
        {
            for (int fd = 0; fd < 3; fd++) posix_spawn_file_actions_adddup2(ref actions, inside, fd);
            uint every = uint.MaxValue, none = 0;
            posix_spawnattr_setsigdefault(ref attributes, ref every);
            posix_spawnattr_setsigmask(ref attributes, ref none);
            // Its own session, normal signals, and none of our other open files.
            posix_spawnattr_setflags(ref attributes, 0x0400 | 0x0004 | 0x0008 | 0x4000);
            result = posix_spawn(out _pid, program, ref actions, ref attributes, argv, envp);
        }
        finally
        {
            posix_spawn_file_actions_destroy(ref actions);
            posix_spawnattr_destroy(ref attributes);
            close(inside);
            foreach (IntPtr s in argv.Concat(envp)) Marshal.FreeCoTaskMem(s);
        }
        if (result != 0) { close(_terminal); throw new Win32Exception(result); }

        _reader = new Thread(ReadLoop) { IsBackground = true };
        _reader.Start();
        new Thread(WaitLoop) { IsBackground = true }.Start();
    }

    /// <summary>A list of C strings with the null at the end that C expects.</summary>
    private static IntPtr[] Strings(IEnumerable<string> all) => [.. all.Select(Marshal.StringToCoTaskMemUTF8), 0];

    /// <summary>Starts passing on output, beginning with what has already arrived. Both are called on other threads.</summary>
    public void Attach(Action<byte[]> receive, Action<int> exited)
    {
        bool ended;
        lock (_output)
        {
            foreach (byte[] b in _early) receive(b);
            _early.Clear();
            _receive = receive;
            _exited = exited;
            ended = _ended;
        }
        if (ended) exited(_exitCode);
    }

    /// <summary>Waits a little for something visible or the end. Returns whether either has happened.</summary>
    public bool WaitForText(int milliseconds)
    {
        _change.Wait(milliseconds);
        return _shownText || _ended;
    }

    public bool Ended => _ended;
    public bool ShownText => _shownText;

    public void Write(byte[] data)
    {
        fixed (byte* p = data)
            for (int done = 0; done < data.Length;)
            {
                nint n = write(_terminal, p + done, data.Length - done);
                if (n > 0) done += (int)n;
                else if (Marshal.GetLastPInvokeError() != 4 /* interrupted */) return; // it has ended, which is reported separately
            }
    }

    public void Resize(int columns, int rows)
    {
        var size = new Size(columns, rows);
        lock (_lock)
        {
            if (_reaped) return;
            const nuint set = 0x80087467; // TIOCSWINSZ
            // ioctl takes a variable number of arguments, which Apple's own chips pass differently: on the stack.
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64) ioctl(_terminal, set, 0, 0, 0, 0, 0, 0, ref size);
            else ioctl(_terminal, set, ref size);
            kill(_pid, 28 /* SIGWINCH */); // it has no controlling terminal to tell it
        }
    }

    private void ReadLoop()
    {
        var buffer = new byte[32768];
        while (true)
        {
            nint n;
            fixed (byte* p = buffer) n = read(_terminal, p, buffer.Length);
            if (n < 0 && Marshal.GetLastPInvokeError() == 4) continue;
            if (n <= 0) return;
            byte[] data = buffer[..(int)n];
            if (!_shownText && data.Any(b => b > ' '))
            {
                _shownText = true;
                _change.Set();
            }
            Action<byte[]>? receive;
            lock (_output)
            {
                receive = _receive;
                if (receive == null) _early.Add(data);
            }
            receive?.Invoke(data);
        }
    }

    private void WaitLoop()
    {
        int status;
        byte* about = stackalloc byte[256];
        while (waitid(1 /* P_PID */, _pid, about, 0x24 /* exited, but leave it there */) < 0 && Marshal.GetLastPInvokeError() == 4) { }
        lock (_lock)
        {
            while (waitpid(_pid, out status, 0) < 0 && Marshal.GetLastPInvokeError() == 4) { }
            _reaped = true; // from here on its number could belong to another program
        }
        _exitCode = (status & 0x7f) == 0 ? status >> 8 & 0xff : 255;
        _reader.Join(5000);
        Action<int>? exited;
        lock (_output)
        {
            _ended = true;
            exited = _exited;
        }
        _change.Set();
        if (!_reader.IsAlive) close(Interlocked.Exchange(ref _terminal, -1));
        exited?.Invoke(_exitCode);
    }

    public void Dispose()
    {
        lock (_lock) if (!_reaped) kill(_pid, 9);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size(int columns, int rows) { public ushort Rows = (ushort)rows, Columns = (ushort)columns, X, Y; }

    private const string C = "libSystem";
    [DllImport(C, SetLastError = true)] private static extern int openpty(out int master, out int slave, IntPtr name, IntPtr settings, ref Size size);
    [DllImport(C, SetLastError = true)] private static extern int ioctl(int fd, nuint request);
    [DllImport(C, SetLastError = true)] private static extern int ioctl(int fd, nuint request, ref Size size);
    [DllImport(C, SetLastError = true)] private static extern int ioctl(int fd, nuint request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, ref Size size);
    [DllImport(C, SetLastError = true)] private static extern nint read(int fd, byte* buffer, nint count);
    [DllImport(C, SetLastError = true)] private static extern nint write(int fd, byte* buffer, nint count);
    [DllImport(C)] private static extern int close(int fd);
    [DllImport(C)] private static extern int kill(int pid, int signal);
    [DllImport(C, SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);
    [DllImport(C, SetLastError = true)] private static extern int waitid(int type, int id, byte* info, int options);
    [DllImport(C)] private static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref IntPtr actions, ref IntPtr attributes, IntPtr[] argv, IntPtr[] envp);
    [DllImport(C)] private static extern int posix_spawn_file_actions_init(ref IntPtr actions);
    [DllImport(C)] private static extern int posix_spawn_file_actions_destroy(ref IntPtr actions);
    [DllImport(C)] private static extern int posix_spawn_file_actions_adddup2(ref IntPtr actions, int from, int to);
    [DllImport(C)] private static extern int posix_spawnattr_init(ref IntPtr attributes);
    [DllImport(C)] private static extern int posix_spawnattr_destroy(ref IntPtr attributes);
    [DllImport(C)] private static extern int posix_spawnattr_setflags(ref IntPtr attributes, short flags);
    [DllImport(C)] private static extern int posix_spawnattr_setsigdefault(ref IntPtr attributes, ref uint signals);
    [DllImport(C)] private static extern int posix_spawnattr_setsigmask(ref IntPtr attributes, ref uint signals);
}
