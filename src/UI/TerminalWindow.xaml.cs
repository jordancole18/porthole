using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>An SSH terminal, with the computer's files beside it.</summary>
public partial class TerminalWindow : Window, IConnectionWindow
{
    private const int MaxWaiting = 1 << 20;
    private readonly ConnectionStore _store;
    private readonly Login _login;
    private readonly object _lock = new();
    private readonly Queue<byte[]> _waiting = new();
    private int _waitingBytes, _session;
    private bool _scheduled, _closed, _filesStarted;
    private double _filesWidth = 290;
    private SshTunnel? _tunnel;
    private PseudoConsole? _console;
    private Task _sending = Task.CompletedTask;

    public Connection Connection { get; }

    public TerminalWindow(ConnectionStore store, Connection connection)
    {
        InitializeComponent();
        App.Style(this);
        _store = store;
        Connection = connection;
        _login = new Login(store, connection, this);
        Title = $"{connection.DisplayName} - Terminal";
        View.Typed += Send;
        View.SizeInCellsChanged += () => _console?.Resize(View.Screen.Columns, View.Screen.Rows);
        View.Scrolled += ShowScroll;
        Loaded += (_, _) => Connect();
        Closing += (_, e) => e.Cancel = !Files.Bar.OkToClose(this);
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
        EndedBar.Visibility = Visibility.Collapsed;
        Security.Visibility = Visibility.Hidden;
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
            console.Attach(data => Receive(session, data), code => Dispatcher.BeginInvoke(() => OnEnded(session, code)));
            Overlay.Visibility = Visibility.Collapsed;
            Security.Visibility = Visibility.Visible;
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
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Drain());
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
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Drain());
                    Monitor.PulseAll(_lock);
                    break;
                }
                data = _waiting.Dequeue();
                _waitingBytes -= data.Length;
            }
            View.Screen.Feed(data);
        }
        ShellTitle.Text = View.Screen.Title.EndsWith("ssh.exe", StringComparison.OrdinalIgnoreCase) ? "" : View.Screen.Title;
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
        EndedBar.Visibility = Visibility.Visible;
        Security.Visibility = Visibility.Hidden;
    }

    // ---- Window ----------------------------------------------------------------------------

    private void ShowOverlay(string title, string text, bool failed)
    {
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        Working.Visibility = failed ? Visibility.Collapsed : Visibility.Visible;
        Reconnect.Visibility = EditDetails.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        CloseSession.Content = failed ? "Close" : "Cancel";
        Overlay.Visibility = Visibility.Visible;
    }

    private void StartFiles()
    {
        if (_filesStarted) return;
        _filesStarted = true;
        Files.Start(_login.OpenFiles, compact: true);
    }

    private void FilesToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = FilesToggle.IsChecked == true;
        if (!show) _filesWidth = FilesColumn.ActualWidth;
        FilesColumn.MinWidth = show ? 200 : 0;
        FilesColumn.Width = new GridLength(show ? _filesWidth : 0);
        Files.Visibility = Splitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && _console != null) StartFiles();
        View.Focus();
    }

    private void ShowScroll()
    {
        Scroll.Maximum = View.ScrollMaximum;
        Scroll.ViewportSize = Scroll.LargeChange = View.Screen.Rows;
        Scroll.Value = View.ScrollPosition;
        Scroll.Visibility = View.ScrollMaximum > 0 && !View.Screen.Alternate ? Visibility.Visible : Visibility.Hidden;
    }

    private void Scroll_Scroll(object sender, ScrollEventArgs e) => View.ScrollPosition = (int)Math.Round(e.NewValue);
    private void View_ContextMenuOpening(object sender, ContextMenuEventArgs e) => CopyItem.IsEnabled = View.HasSelection;
    private void Copy_Click(object sender, RoutedEventArgs e) => View.Copy();
    private void Paste_Click(object sender, RoutedEventArgs e) => View.Paste();
    private void SelectAll_Click(object sender, RoutedEventArgs e) => View.SelectAll();
    private void Reconnect_Click(object sender, RoutedEventArgs e) => Connect();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void EditDetails_Click(object sender, RoutedEventArgs e)
    {
        if (new EditWindow(_store, Connection) { Owner = this }.ShowDialog() != true) return;
        _login.Reload();
        Files.Disconnect();
        _filesStarted = false;
        Connect();
    }
}
