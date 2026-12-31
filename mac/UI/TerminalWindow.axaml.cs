using System.ComponentModel;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>An SSH terminal, with the computer's files beside it.</summary>
public partial class TerminalWindow : Window, IConnectionWindow
{
    private const int MaxWaiting = 1 << 20;
    private readonly ConnectionStore _store = null!;
    private readonly Login _login = null!;
    private readonly object _lock = new();
    private readonly Queue<byte[]> _waiting = new();
    private int _waitingBytes, _session;
    private bool _scheduled, _closed, _filesStarted;
    private double _filesWidth = 290;
    private SshTunnel? _tunnel;
    private PseudoConsole? _console;
    private Task _sending = Task.CompletedTask;

    public Connection Connection { get; } = null!;

    public TerminalWindow() => InitializeComponent();

    public TerminalWindow(ConnectionStore store, Connection connection) : this()
    {
        _store = store;
        Connection = connection;
        _login = new Login(store, connection, this);
        Title = $"{connection.DisplayName} - Terminal";
        View.Typed += Send;
        View.SizeInCellsChanged += () => _console?.Resize(View.Screen.Columns, View.Screen.Rows);
        View.Scrolled += ShowScroll;
        Opened += (_, _) => Connect();
        Ui.ConfirmClose(this, () => Files.Bar.Busy, () => Files.Bar.OkToClose(this));
        Closed += (_, _) =>
        {
            _closed = true;
            _login.Close();
            Files.Stop();
            End();
        };
    }

    private void End()
    {
        _session++;
        lock (_lock) { _waiting.Clear(); _waitingBytes = 0; Monitor.PulseAll(_lock); }
        _console?.Dispose();
        _tunnel?.Dispose();
        _console = null;
        _tunnel = null;
    }

    private async void Connect()
    {
        End();
        int session = _session;
        EndedBar.IsVisible = false;
        Security.Opacity = 0;
        ShellTitle.Text = "";
        ShowOverlay($"Connecting to {Connection.DisplayName}", "", failed: false);
        View.Restart();
        View.Screen.Reply += Send;
        UpdateLayout();
        int columns = View.Screen.Columns, rows = View.Screen.Rows;
        try
        {
            var (tunnel, console) = await Task.Run(() => _login.OpenTerminal(columns, rows));
            if (_closed || session != _session) { console.Dispose(); tunnel.Dispose(); return; }
            (_tunnel, _console) = (tunnel, console);
            if (View.Screen.Columns != columns || View.Screen.Rows != rows) console.Resize(View.Screen.Columns, View.Screen.Rows);
            console.Attach(data => Receive(session, data), code => Dispatcher.UIThread.Post(() => OnEnded(session, code)));
            Overlay.IsVisible = false;
            Security.Opacity = 1;
            Title = $"{Connection.DisplayName} - Terminal";
            View.Focus();
            if (FilesToggle.IsChecked == true) StartFiles();
        }
        catch (OperationCanceledException) { if (!_closed && session == _session) Close(); }
        catch (Exception e) when (e is RfbException or IOException or Win32Exception or UnauthorizedAccessException)
        {
            if (!_closed && session == _session) ShowOverlay("Couldn't connect", e.Message, failed: true);
        }
    }

    // ---- Output and input ------------------------------------------------------------------

    /// <summary>Hands output to the window in batches. Waits if it can't keep up, which slows the sender down too.</summary>
    private void Receive(int session, byte[] data)
    {
        lock (_lock)
        {
            while (_waitingBytes > MaxWaiting && session == _session && _scheduled) Monitor.Wait(_lock, 1000);
            if (session != _session) return;
            _waiting.Enqueue(data);
            _waitingBytes += data.Length;
            if (_scheduled) return;
            _scheduled = true;
        }
        Dispatcher.UIThread.Post(() => Drain(), DispatcherPriority.Background);
    }

    private void Drain(bool all = false)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            byte[] data;
            lock (_lock)
            {
                if (_waiting.Count == 0) { _scheduled = false; Monitor.PulseAll(_lock); break; }
                if (!all && clock.ElapsedMilliseconds > 12) // let the window draw and take keys, such as Ctrl+C
                {
                    Dispatcher.UIThread.Post(() => Drain(), DispatcherPriority.Background);
                    Monitor.PulseAll(_lock);
                    break;
                }
                data = _waiting.Dequeue();
                _waitingBytes -= data.Length;
            }
            View.Screen.Feed(data);
        }
        ShellTitle.Text = View.Screen.Title;
        View.Refresh();
    }

    private void Send(string text)
    {
        if (_console is not { } console) return;
        byte[] data = Encoding.UTF8.GetBytes(text);
        // In order, but not on this thread: a long paste can take a while to go through.
        _sending = _sending.ContinueWith(_ => console.Write(data), TaskScheduler.Default);
    }

    private void OnEnded(int session, int code)
    {
        if (_closed || session != _session) return;
        Drain(all: true);
        string log = _tunnel?.ReadLog() ?? "";
        End();
        string reason = log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        EndedText.Text = code != 255 ? "The session has ended." : "The connection was lost. " + reason;
        EndedBar.IsVisible = true;
        Security.Opacity = 0;
    }

    // ---- Window ----------------------------------------------------------------------------

    private void ShowOverlay(string title, string text, bool failed)
    {
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        Working.IsVisible = !failed;
        Reconnect.IsVisible = EditDetails.IsVisible = failed;
        CloseSession.Content = failed ? "Close" : "Cancel";
        Overlay.IsVisible = true;
    }

    private void StartFiles()
    {
        if (_filesStarted) return;
        _filesStarted = true;
        Files.Start(_login.OpenFiles, compact: true);
    }

    private void FilesToggle_Click(object? sender, RoutedEventArgs e)
    {
        bool show = FilesToggle.IsChecked == true;
        var column = Columns.ColumnDefinitions[0];
        if (!show) _filesWidth = column.ActualWidth;
        column.Width = new GridLength(show ? _filesWidth : 0);
        Files.IsVisible = Splitter.IsVisible = show;
        if (show && _console != null) StartFiles();
        View.Focus();
    }

    private void ShowScroll()
    {
        Scroll.Maximum = View.ScrollMaximum;
        Scroll.ViewportSize = Scroll.LargeChange = View.Screen.Rows;
        Scroll.Value = View.ScrollPosition;
        Scroll.Opacity = View.ScrollMaximum > 0 && !View.Screen.Alternate ? 1 : 0;
    }

    private void Scroll_Scroll(object? sender, ScrollEventArgs e) => View.ScrollPosition = (int)Math.Round(e.NewValue);
    private void View_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var items = new List<(string, Action?)>();
        if (View.HasSelection) items.Add(("Copy", () => _ = View.Copy()));
        items.Add(("Paste", () => _ = View.Paste()));
        items.Add(("Select all", View.SelectAll));
        Ui.Menu([.. items]).ShowAt(View, true);
    }
    private void Reconnect_Click(object? sender, RoutedEventArgs e) => Connect();
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    private async void EditDetails_Click(object? sender, RoutedEventArgs e)
    {
        if (!await new EditWindow(_store, Connection).ShowDialog<bool>(this)) return;
        _login.Reload();
        Files.Disconnect();
        _filesStarted = false;
        Connect();
    }
}
