using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Porthole.Rfb;

/// <summary>
/// Runs a console program with no window, passing what it shows to us as terminal codes. Programs
/// like ssh need a real console to offer a terminal; this is Windows' way (ConPTY) to provide one.
/// </summary>
public sealed class PseudoConsole : IDisposable
{
    private readonly object _lock = new(), _output = new();
    private readonly List<byte[]> _early = [];
    private readonly ManualResetEventSlim _change = new();
    private readonly FileStream _input;
    private readonly SafeProcessHandle _process;
    private readonly SafeFileHandle _reading;
    private readonly Thread _reader;
    private Action<byte[]>? _receive;
    private Action<int>? _exited;
    private IntPtr _console;
    private bool _shownText, _ended;
    private int _exitCode;

    public PseudoConsole(string program, IEnumerable<string> args, IReadOnlyDictionary<string, string> extraEnvironment, int columns, int rows)
    {
        Check(CreatePipe(out var childInput, out var writing, IntPtr.Zero, 0));
        Check(CreatePipe(out _reading, out var childOutput, IntPtr.Zero, 0));
        int result = CreatePseudoConsole(new Coord(columns, rows), childInput, childOutput, 0, out _console);
        childInput.Dispose();
        childOutput.Dispose();
        if (result != 0) throw new Win32Exception(result);
        _input = new FileStream(writing, FileAccess.Write, 0);

        IntPtr size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        IntPtr attributes = Marshal.AllocHGlobal(size);
        try
        {
            Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
            Check(UpdateProcThreadAttribute(attributes, 0, 0x20016 /* pseudo console */, _console, IntPtr.Size, 0, 0));
            var start = new StartupInfoEx { Attributes = attributes };
            start.Info.cb = Marshal.SizeOf<StartupInfoEx>();
            start.Info.dwFlags = 0x100; // use the (empty) handles here, or it would inherit any redirection of ours
            var command = new StringBuilder(Quote(program));
            foreach (string a in args) command.Append(' ').Append(Quote(a));
            var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) all[(string)e.Key] = (string?)e.Value ?? "";
            foreach (var (k, v) in extraEnvironment) all[k] = v;
            string block = string.Concat(all.Select(e => $"{e.Key}={e.Value}\0")) + "\0";
            if (!CreateProcess(program, command, 0, 0, false, 0x80000 | 0x400 /* extended, Unicode environment */, block, null, ref start, out var process))
            {
                int error = Marshal.GetLastWin32Error();
                ClosePseudoConsole(_console);
                throw new Win32Exception(error);
            }
            CloseHandle(process.hThread);
            _process = new SafeProcessHandle(process.hProcess, true);
        }
        finally { Marshal.FreeHGlobal(attributes); }

        _reader = new Thread(ReadLoop) { IsBackground = true };
        _reader.Start();
        new Thread(WaitLoop) { IsBackground = true }.Start();
    }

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
        try
        {
            _input.Write(data);
            _input.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { } // it has ended, which is reported separately
    }

    public void Resize(int columns, int rows)
    {
        lock (_lock)
            if (_console != 0) ResizePseudoConsole(_console, new Coord(columns, rows));
    }

    private void ReadLoop()
    {
        using var stream = new FileStream(_reading, FileAccess.Read, 0);
        var buffer = new byte[32768];
        var seen = new StringBuilder();
        try
        {
            for (int n; (n = stream.Read(buffer)) > 0;)
            {
                byte[] data = buffer[..n];
                if (!_shownText)
                {
                    seen.Append(Encoding.UTF8.GetString(data));
                    // Windows sends setup codes of its own at once, so those don't count.
                    string text = Regex.Replace(seen.ToString(), "\x1b\\[[0-?]*[ -/]*[@-~]|\x1b\\][^\x07\x1b]*(\x07|\x1b\\\\)", "");
                    int cut = text.IndexOf('\x1b');
                    if ((cut < 0 ? text : text[..cut]).Any(c => c > ' '))
                    {
                        _shownText = true;
                        _change.Set();
                    }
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
        catch (IOException) { }
    }

    private void WaitLoop()
    {
        WaitForSingleObject(_process, uint.MaxValue);
        GetExitCodeProcess(_process, out _exitCode);
        lock (_lock)
        {
            // Sends anything not shown yet, then ends the output.
            ClosePseudoConsole(_console);
            _console = 0;
        }
        _reader.Join(5000);
        Action<int>? exited;
        lock (_output)
        {
            _ended = true;
            exited = _exited;
        }
        _change.Set();
        _input.Dispose();
        exited?.Invoke(_exitCode);
    }

    public void Dispose()
    {
        lock (_output) if (_ended) return;
        TerminateProcess(_process, 1); // the rest follows in WaitLoop
    }

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0) return arg;
        // Backslashes only need doubling in front of a quote.
        return "\"" + Regex.Replace(Regex.Replace(arg, @"(\\*)""", @"$1$1\"""), @"(\\+)$", "$1$1") + "\"";
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private readonly struct Coord(int x, int y) { public readonly short X = (short)x, Y = (short)y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Info; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr security, int size);
    [DllImport("kernel32.dll")] private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);
    [DllImport("kernel32.dll")] private static extern int ResizePseudoConsole(IntPtr console, Coord size);
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
    private static extern bool CreateProcess(string program, StringBuilder command, IntPtr p, IntPtr t, bool inherit, uint flags, string environment, string? folder, ref StartupInfoEx start, out ProcessInfo process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out int code);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle handle, int code);
}
