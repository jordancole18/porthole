using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Porthole.Data;
using Porthole.Rfb;
using Rect = Porthole.Rfb.Rect;

namespace Porthole.UI;

/// <summary>One remote desktop.</summary>
public partial class SessionWindow : Window, IConnectionWindow
{
    private readonly ConnectionStore _store;
    private readonly Connection _connection;
    private readonly Keyboard _keyboard;
    private readonly object _dirtyLock = new();

    private RfbClient? _client;
    private bool _live;
    private bool _sized;
    private bool _closed;
    private WriteableBitmap? _bitmap;
    private Rect? _dirty;
    private string _password;
    private string _username;
    private string? _clipboard;
    private string _about = "";
    private bool _appleFeatures = true;
    private bool _saveLogin;
    private string _sshUsername;
    private string _sshPassword;
    private bool _saveSshLogin;
    private string? _signInProblem;
    private int _popupClosed;
    private int _keysPressed;
    private long _connectedAt;
    private int _buttons;
    private int _wheel;
    private bool _fullScreen;
    private WindowState _stateBefore;

    public Connection Connection => _connection;

    public SessionWindow(ConnectionStore store, Connection connection)
    {
        InitializeComponent();
        App.Style(this);
        _store = store;
        _connection = connection;
        _password = ConnectionStore.Unprotect(connection.EncryptedPassword);
        _username = connection.Username;
        _sshUsername = connection.SshUsername;
        _sshPassword = ConnectionStore.Unprotect(connection.EncryptedSshPassword);
        _keyboard = new Keyboard((keysym, down) => _client?.SendKey(keysym, down));

        Title = connection.DisplayName;
        Fit.IsChecked = connection.FitToWindow;
        ClipboardToggle.IsChecked = connection.ShareClipboard;
        Faster.IsChecked = connection.ReducedColor;
        Encrypt.IsChecked = connection.Ssh;
        SendKeys.IsEnabled = !connection.ViewOnly;
        ViewPanel.Closed += (_, _) => _popupClosed = Environment.TickCount;
        SecurityPanel.Closed += (_, _) => _popupClosed = Environment.TickCount;
        ApplyFit();
        UpdateSaveButton();

        var stats = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        stats.Tick += (_, _) => ShowStats();
        stats.Start();

        Loaded += (_, _) => Connect();
        Activated += (_, _) => PushClipboard();
        Deactivated += (_, _) => _keyboard.ReleaseAll();
        Closing += (_, e) => e.Cancel = !Bar.OkToClose(this) || !OwnedWindows.OfType<FilesWindow>().All(w => w.Panel.Bar.OkToClose(this));
        Closed += (_, _) =>
        {
            _closed = true;
            stats.Stop();
            _client?.Dispose();
        };
    }

    // ---- Connection ------------------------------------------------------------------------

    private void Connect()
    {
        ShowOverlay($"Connecting to {_connection.DisplayName}", _connection.Ssh ? "Setting up an encrypted connection…" : "", failed: false);
        var client = new RfbClient(_connection.Host, _connection.Port)
        {
            Faster = _connection.ReducedColor,
            PictureScale = PictureScale(),
            ShareClipboard = _connection.ShareClipboard,
            AppleFeatures = _appleFeatures,
            HasUsername = _username.Length > 0,
            GetCredentials = needUsername => Dispatcher.Invoke(() => GetCredentials(needUsername)),
            TrustServer = fingerprint => Dispatcher.Invoke(() => TrustServer(fingerprint)),
            Tunnel = _connection.Ssh ? () => MakeTunnel(_connection.Port) : null,
        };
        _client = client;
        client.Connected += () => Post(client, OnConnected);
        client.Updated += rect => OnUpdated(client, rect);
        client.CursorChanged += shape => Post(client, () => SetCursor(shape));
        client.ClipboardReceived += text => Post(client, () => PullClipboard(text));

        new Thread(() =>
        {
            Exception? error = null;
            try { client.Run(); }
            catch (Exception e) { error = e; } // anything at all: report it in the window rather than crash
            client.Dispose();
            Post(client, () => OnEnded(error));
        }) { IsBackground = true, Name = "VNC " + _connection.Address }.Start();
    }

    /// <summary>Runs on the UI thread, unless the window has closed or moved on to a newer connection.</summary>
    private void Post(RfbClient client, Action action) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (!_closed && _client == client) action();
    });

    private void OnConnected()
    {
        _live = true;
        _connectedAt = Environment.TickCount64;
        ResolutionPanel.Visibility = _client!.IsApple && _appleFeatures ? Visibility.Visible : Visibility.Collapsed;
        _clipboard = null;
        SaveLogins();
        _signInProblem = null;
        Remember(c => c.LastUsed = DateTime.Now);
        TypePassword.Visibility = _username.Length > 0 && _password.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Collapsed;
        if (_connection.Name.Length == 0 && _client!.DesktopName.Length > 0)
            Title = $"{_client.DesktopName} ({_connection.Address})";
        Surface.Focus();
        PushClipboard();
        UnlockMac(_client);
    }

    /// <summary>Saves logins the user asked to keep, once they've worked.</summary>
    private void SaveLogins()
    {
        if (_saveLogin && _live || _saveSshLogin)
        {
            if (_saveLogin && _live)
            {
                _connection.EncryptedPassword = ConnectionStore.Protect(_password);
                _connection.Username = _username;
            }
            if (_saveSshLogin)
            {
                _connection.EncryptedSshPassword = ConnectionStore.Protect(_sshPassword);
                _connection.SshUsername = _sshUsername;
            }
            _saveLogin &= !_live;
            _saveSshLogin = false;
            _store.Upsert(_connection);
            UpdateSaveButton();
        }
    }

    private SshTunnel MakeTunnel(int? vncPort) => new(_connection.Host, _connection.SshPort, vncPort, _store.KnownHosts)
    {
        GetLogin = needPassword => Dispatcher.Invoke(() => GetSshLogin(needPassword)),
        TrustHost = (fingerprint, changed) => Dispatcher.Invoke(() => TrustSshHost(fingerprint, changed)),
    };

    // ---- Files -----------------------------------------------------------------------------

    /// <summary>Opens a file connection. Called from other threads.</summary>
    private IRemoteFiles OpenSftp()
    {
        try
        {
            var sftp = new Sftp(MakeTunnel(null));
            Dispatcher.Invoke(SaveLogins);
            return sftp;
        }
        catch (SshAuthException)
        {
            Dispatcher.Invoke(ForgetSshPassword);
            throw;
        }
    }

    private void ForgetSshPassword()
    {
        _sshPassword = ""; // ask again next time
        _saveSshLogin = false;
    }

    private void Files_Click(object sender, RoutedEventArgs e)
    {
        if (OwnedWindows.OfType<FilesWindow>().FirstOrDefault() is { } open) { open.Activate(); return; }
        new FilesWindow(_connection.DisplayName, OpenSftp) { Owner = this }.Show();
    }

    private void Screen_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanControl && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.Visibility = e.Effects == DragDropEffects.Copy ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void Screen_DragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private void Screen_Drop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (CanControl && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            _ = FilesPanel.Send(Bar, OpenSftp, paths, FileCopy.DropFolder);
    }

    private void OnEnded(Exception? error)
    {
        bool wasLive = _live;
        bool wasApple = _client!.IsApple;
        _live = false;
        _client = null;
        _keyboard.ReleaseAll();
        _buttons = 0;
        Picture.ReleaseMouseCapture();
        Status.Text = "";
        Security.Visibility = Visibility.Hidden;

        if (error is OperationCanceledException)
        {
            Close(); // cancelled the sign-in or declined the certificate
            return;
        }
        // An older macOS might not know Apple's extra messages and hang up. Carry on without them.
        if (wasLive && wasApple && _appleFeatures && Environment.TickCount64 - _connectedAt < 5000
            && (error is IOException or RfbException))
        {
            _appleFeatures = false;
            Connect();
            return;
        }
        // A login that wasn't accepted: say so and ask again, rather than leave an error to click past.
        if (error is RfbAuthException or SshAuthException)
        {
            if (error is SshAuthException) ForgetSshPassword();
            else
            {
                _password = "";
                _saveLogin = false;
            }
            _signInProblem = error.Message;
            Connect();
            return;
        }
        if (_fullScreen) SetFullScreen(false);
        var (title, detail) = error switch
        {
            RfbException e => ("Couldn't connect", e.Message),
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } =>
                ($"Can't find {_connection.Host}", "Check the name, or try the computer's IP address."),
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                ("Screen sharing is off", $"{_connection.Host} is on, but isn't accepting VNC connections on port {_connection.Port}."),
            SocketException => ($"Can't reach {_connection.DisplayName}", "Check that it's awake and on the same network."),
            AuthenticationException e => ("Couldn't set up encryption", e.Message),
            IOException when wasLive => ("The connection was lost", "The other computer may have gone to sleep or left the network."),
            IOException => ("The computer stopped responding", "It hung up while Porthole was connecting."),
            _ => ("The connection failed", error?.Message ?? ""),
        };
        ShowOverlay(title, detail, failed: true);
    }

    private void Reconnect_Click(object sender, RoutedEventArgs e) => Connect();

    private void CloseSession_Click(object sender, RoutedEventArgs e) => Close();

    private void EditDetails_Click(object sender, RoutedEventArgs e)
    {
        if (new EditWindow(_store, _connection) { Owner = this }.ShowDialog() != true) return;
        _username = _connection.Username;
        _password = ConnectionStore.Unprotect(_connection.EncryptedPassword);
        _sshUsername = _connection.SshUsername;
        _sshPassword = ConnectionStore.Unprotect(_connection.EncryptedSshPassword);
        Encrypt.IsChecked = _connection.Ssh;
        ClipboardToggle.IsChecked = _connection.ShareClipboard;
        SendKeys.IsEnabled = !_connection.ViewOnly;
        Title = _connection.DisplayName;
        UpdateSaveButton();
        Connect();
    }

    private void ShowOverlay(string title, string text, bool failed)
    {
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        Reconnect.Visibility = EditDetails.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        Spinner.Visibility = failed ? Visibility.Collapsed : Visibility.Visible;
        CloseSession.Content = failed ? "Close" : "Cancel";
        Overlay.Visibility = Visibility.Visible;
        Spin.BeginAnimation(RotateTransform.AngleProperty, failed || !SystemParameters.ClientAreaAnimation ? null
            : new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        Security.Visibility = failed ? Visibility.Visible : Visibility.Hidden;
        ShowSecurity();
    }

    /// <summary>Whether what's on screen could be read by someone on the network, and the switch to change it.</summary>
    private void ShowSecurity()
    {
        bool ssh = _connection.Ssh, encrypted = ssh || _client?.Encrypted == true;
        SecurityIcon.Text = encrypted ? "\uE72E" : "\uE785";
        SecurityText.Text = !_live ? "Encryption" : ssh ? "Encrypted (SSH)" : encrypted ? "Encrypted" : "Not encrypted";
        string color = _live && encrypted ? "Good" : _live ? "AccentText" : "Text";
        SecurityText.SetResourceReference(TextBlock.ForegroundProperty, color);
        SecurityIcon.SetResourceReference(TextBlock.ForegroundProperty, color);
        SecurityTitle.Text = !_live ? "Encryption" : encrypted ? "This session is encrypted" : "This session isn't encrypted";
        SecurityDetail.Text = !_live ? "Choose how the next connection is made."
            : ssh ? "Everything goes through SSH, so others on the network can't read it."
            : encrypted ? "The VNC server encrypts it with its own certificate."
            : "Your screen and anything you type or paste could be read by others on the network.";
    }

    private Credentials? GetCredentials(bool needUsername)
    {
        if (_closed) return null;
        if (needUsername && _username.Length == 0 && _connection.Ssh && _sshPassword.Length > 0)
        {
            // A Mac uses the same account for both, so don't ask twice.
            _username = _sshUsername;
            _password = _sshPassword;
            _saveLogin = _saveSshLogin;
        }
        if (_password.Length == 0 || needUsername && _username.Length == 0)
        {
            var dialog = new SignInWindow(_connection.DisplayName, needUsername, _username, problem: _signInProblem) { Owner = this };
            if (dialog.ShowDialog() != true) return null;
            _password = dialog.Password;
            if (needUsername) _username = dialog.Username;
            _saveLogin = dialog.Remember; // once we know it works
        }
        return new Credentials(_username, _password);
    }

    private Credentials? GetSshLogin(bool needPassword)
    {
        if (_closed) return null;
        if (_sshUsername.Length == 0 && _username.Length > 0)
        {
            _sshUsername = _username;
            if (_sshPassword.Length == 0) _sshPassword = _password;
        }
        while (_sshUsername.Length == 0 || needPassword && _sshPassword.Length == 0)
        {
            var dialog = new SignInWindow(_connection.DisplayName, true, _sshUsername,
                "Use your account on that computer. On a Mac, it's the one you unlock the Mac with.", _signInProblem) { Owner = this };
            if (dialog.ShowDialog() != true) return null;
            _sshPassword = dialog.Password;
            _sshUsername = dialog.Username;
            _saveSshLogin = dialog.Remember;
        }
        return new Credentials(_sshUsername, _sshPassword);
    }

    private bool TrustSshHost(string fingerprint, bool changed)
    {
        if (_closed) return false;
        return changed
            ? Ask.Confirm(this, "This computer's key has changed",
                "It may have been reinstalled, or someone could be intercepting the connection. Only continue if you know why it changed.",
                "Trust the new key", danger: true, fingerprint)
            : Ask.Confirm(this, "First encrypted connection",
                "Porthole hasn't used SSH with this computer before. If you want to be sure it's the right one, compare this fingerprint with the one it shows.",
                "Trust and connect", code: fingerprint);
    }

    private bool TrustServer(string? fingerprint)
    {
        if (_closed) return false;
        string known = _connection.Fingerprint;
        if ((fingerprint ?? "") == known) return true;

        string? code = fingerprint == null ? null : string.Join(" ", fingerprint.Chunk(4).Select(c => new string(c)));
        bool trusted = fingerprint == null
            ? Ask.Confirm(this, "Encryption has disappeared",
                "This connection was encrypted before, but the server isn't offering it now. Someone could be intercepting it.",
                "Connect without encryption", danger: true)
            : known.Length > 0
            ? Ask.Confirm(this, "This computer's certificate has changed",
                "It may have been reinstalled, or someone could be intercepting the connection. Only continue if you know why it changed.",
                "Trust the new certificate", danger: true, code)
            : Ask.Confirm(this, "First encrypted connection",
                "Porthole hasn't seen this computer before. If you want to be sure it's the right one, compare its certificate fingerprint with this.",
                "Trust and connect", code: code);
        if (!trusted) return false;
        Remember(c => c.Fingerprint = fingerprint ?? "");
        return true;
    }

    /// <summary>Applies a change to this connection, and to disk if it's a saved one.</summary>
    private void Remember(Action<Connection> change)
    {
        change(_connection);
        if (_store.Contains(_connection)) _store.Upsert(_connection);
    }

    // ---- Picture ---------------------------------------------------------------------------

    private void OnUpdated(RfbClient client, Rect rect)
    {
        lock (_dirtyLock)
        {
            bool scheduled = _dirty != null;
            _dirty = _dirty?.Union(rect) ?? rect;
            if (scheduled) return;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            Rect dirty;
            lock (_dirtyLock)
            {
                dirty = _dirty!.Value;
                _dirty = null;
            }
            if (!_closed && _client == client && client.Screen is { Width: > 0, Height: > 0 } screen) Draw(screen, dirty);
        });
    }

    private void Draw(Framebuffer screen, Rect dirty)
    {
        if (_bitmap == null || _bitmap.PixelWidth != screen.Width || _bitmap.PixelHeight != screen.Height)
        {
            // Matching the monitor's DPI makes "actual size" one remote pixel per local pixel.
            var dpi = VisualTreeHelper.GetDpi(this);
            _bitmap = new WriteableBitmap(screen.Width, screen.Height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Bgr32, null);
            Picture.Source = _bitmap;
            dirty = new Rect(0, 0, screen.Width, screen.Height);
            _about = $"{screen.Width} × {screen.Height}" + (_connection.ViewOnly ? "  ·  View only" : "");
            Security.Visibility = Visibility.Visible;
            ShowSecurity();
            Status.Text = _about;
            if (!_sized) SizeToScreen();
        }
        _bitmap.WritePixels(new Int32Rect(dirty.X, dirty.Y, dirty.W, dirty.H), screen.Pixels, screen.Width * 4, dirty.X, dirty.Y);
    }

    /// <summary>First connection only: make the window fit the remote screen, within reason.</summary>
    private void SizeToScreen()
    {
        _sized = true;
        if (WindowState != WindowState.Normal) return;
        var area = SystemParameters.WorkArea;
        double scale = Math.Min(1, Math.Min((area.Width * 0.9 - 20) / _bitmap!.Width, (area.Height * 0.9 - 115) / _bitmap.Height));
        Width = Math.Max(760, _bitmap.Width * scale + (ActualWidth - Surface.ActualWidth));
        Height = Math.Max(MinHeight, _bitmap.Height * scale + (ActualHeight - Surface.ActualHeight));
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _bitmap = null;
        if (_client?.Screen is { Width: > 0, Height: > 0 } screen && _live) Draw(screen, default);
    }

    private void SetCursor(CursorShape shape)
    {
        var old = Picture.Cursor;
        Picture.Cursor = _connection.ViewOnly ? null : RemoteCursor.Create(shape);
        old?.Dispose();
    }

    /// <summary>Speed over the last second, while the screen is changing.</summary>
    private void ShowStats()
    {
        if (!_live || _client == null || _bitmap == null) return;
        var (frames, bytes, waited) = _client.TakeStats();
        Status.Text = frames == 0 ? _about :
            $"{frames} fps  ·  {bytes * 8 / 1e6:0.0} Mbit/s  ·  {(_client.Pushing ? "live" : $"{waited / frames} ms wait")}  ·  {_about}";
    }

    private void Faster_Click(object sender, RoutedEventArgs e)
    {
        Remember(c => c.ReducedColor = Faster.IsChecked == true);
        if (_client == null) return;
        if (!_client.IsApple)
        {
            _client.Faster = _connection.ReducedColor;
            return;
        }
        Restart(); // a Mac can't change colours part-way through
    }

    private void Encrypt_Click(object sender, RoutedEventArgs e)
    {
        Remember(c => c.Ssh = Encrypt.IsChecked == true);
        SecurityPanel.IsOpen = false;
        Restart();
    }

    /// <summary>Connects again with the current settings. The login is remembered.</summary>
    private void Restart()
    {
        _live = false;
        _bitmap = null; // so the size and encryption shown are worked out again
        _keyboard.ReleaseAll();
        _client?.Dispose();
        Connect();
    }

    private Func<int, double> PictureScale()
    {
        int chosen = _connection.PictureHeight;
        return native => Resolution.Scale(chosen, native);
    }

    /// <summary>Lists the sizes for this Mac's screen, which can change while connected.</summary>
    private void ShowResolutions()
    {
        Resolutions.Children.Clear();
        if (_client is not { IsApple: true, NativeSize: { Height: > 0 } native }) return;
        var sizes = Resolution.For(native.Width, native.Height);
        double now = Resolution.Scale(_connection.PictureHeight, native.Height);
        var current = sizes.MinBy(s => Math.Abs(Resolution.Scale(s.Height, native.Height) - now));
        foreach (var size in sizes)
        {
            string share = $"{size.Share:0%} of the pixels";
            var row = new DockPanel();
            var note = new TextBlock
            {
                Text = size.Height == 0 ? "Full size, sharpest" : size == sizes[^1] ? share + ", smoothest" : share,
                Style = (Style)FindResource("Hint"), VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(note, Dock.Right);
            row.Children.Add(note);
            row.Children.Add(new TextBlock { Text = $"{size.Width} × {size.PixelHeight}" });
            var choice = new RadioButton { Content = row, Focusable = false, IsChecked = size == current, Tag = size.Height };
            choice.Click += Resolution_Click;
            Resolutions.Children.Add(choice);
        }
    }

    private void Resolution_Click(object sender, RoutedEventArgs e)
    {
        Remember(c => c.PictureHeight = (int)((FrameworkElement)sender).Tag);
        if (_client != null) _client.PictureScale = PictureScale();
    }

    private void Fit_Click(object sender, RoutedEventArgs e)
    {
        Remember(c => c.FitToWindow = Fit.IsChecked == true);
        ApplyFit();
    }

    private void ApplyFit()
    {
        bool fit = Fit.IsChecked == true;
        Picture.Stretch = fit ? Stretch.Uniform : Stretch.None;
        Surface.HorizontalScrollBarVisibility = Surface.VerticalScrollBarVisibility =
            fit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => SetFullScreen(!_fullScreen);

    private async void SetFullScreen(bool on)
    {
        if (on == _fullScreen) return;
        _fullScreen = on;
        if (on) _stateBefore = WindowState;
        Toolbar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        // In full screen the toolbar floats over the picture, so showing it doesn't move anything.
        Grid.SetRow(Screen, on ? 0 : 1);
        Grid.SetRowSpan(Screen, on ? 2 : 1);
        FullScreenIcon.Text = on ? "\uE73F" : "\uE740";
        FullScreen.ToolTip = on ? "Leave full screen (F11)" : "Full screen (F11)";
        // Going through Normal makes Windows recalculate the size, so it covers the taskbar.
        WindowState = WindowState.Normal;
        WindowStyle = on ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = on ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowState = on ? WindowState.Maximized : _stateBefore;
        FullScreenHint.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Surface.Focus();
        if (!on) return;
        await Task.Delay(3000);
        FullScreenHint.Visibility = Visibility.Collapsed;
    }

    /// <summary>In full screen, the toolbar drops down when the mouse reaches the top edge.</summary>
    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_fullScreen || _buttons != 0) return;
        double y = e.GetPosition(this).Y;
        bool shown = Toolbar.Visibility == Visibility.Visible;
        if (!shown && y <= 1) Toolbar.Visibility = Visibility.Visible;
        else if (shown && y > Toolbar.ActualHeight + 30 && !ViewPanel.IsOpen && !SecurityPanel.IsOpen && !SendKeys.ContextMenu.IsOpen)
            Toolbar.Visibility = Visibility.Collapsed;
    }

    /// <summary>Narrow windows show only the icons.</summary>
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var captions = ActualWidth < 700 ? Visibility.Collapsed : Visibility.Visible;
        ClipboardCaption.Visibility = FilesCaption.Visibility = KeysCaption.Visibility = ViewCaption.Visibility = captions;
    }

    private void View_Click(object sender, RoutedEventArgs e)
    {
        ShowResolutions();
        Toggle(ViewPanel);
    }

    private void Security_Click(object sender, RoutedEventArgs e) => Toggle(SecurityPanel);

    private void Toggle(Popup panel)
    {
        // Pressing the button again has already closed the panel by the time the click arrives.
        if (Environment.TickCount - _popupClosed > 250) panel.IsOpen = true;
    }

    // ---- Input -----------------------------------------------------------------------------

    private bool CanControl => _live && !_connection.ViewOnly;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            if (!e.IsRepeat) SetFullScreen(!_fullScreen);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void Surface_KeyDown(object sender, KeyEventArgs e)
    {
        if (!CanControl) return;
        _keysPressed++;
        _keyboard.Down(Keyboard.RealKey(e));
        e.Handled = true;
    }

    private void Surface_KeyUp(object sender, KeyEventArgs e)
    {
        if (!CanControl) return;
        var key = Keyboard.RealKey(e);
        // Windows only reports Print Screen when it's released.
        if (key == Key.PrintScreen) _keyboard.Down(key);
        _keyboard.Up(key);
        e.Handled = true;
    }

    private void Surface_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => _keyboard.ReleaseAll();

    private void Picture_MouseMove(object sender, MouseEventArgs e) => SendPointer(e);

    private void Picture_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Surface.Focus();
        if (!CanControl || Bit(e.ChangedButton) is not (> 0 and var bit)) return;
        _buttons |= bit;
        Picture.CaptureMouse(); // keep following a drag that leaves the window
        SendPointer(e);
        e.Handled = true;
    }

    private void Picture_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!CanControl) return;
        _buttons &= ~Bit(e.ChangedButton);
        SendPointer(e);
        if (_buttons == 0) Picture.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Surface_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!CanControl) return;
        e.Handled = true;
        _wheel += e.Delta; // touchpads send fractions of a notch
        for (; Math.Abs(_wheel) >= 120; _wheel -= Math.Sign(_wheel) * 120)
        {
            SendPointer(e, _wheel > 0 ? 8 : 16);
            SendPointer(e);
        }
    }

    private static int Bit(MouseButton button) => button switch
    {
        MouseButton.Left => 1,
        MouseButton.Middle => 2,
        MouseButton.Right => 4,
        _ => 0,
    };

    private void SendPointer(MouseEventArgs e, int extra = 0)
    {
        if (!CanControl || _bitmap == null || Picture.ActualWidth <= 0 || Picture.ActualHeight <= 0) return;
        var p = e.GetPosition(Picture);
        int x = Math.Clamp((int)(p.X * _bitmap.PixelWidth / Picture.ActualWidth), 0, _bitmap.PixelWidth - 1);
        int y = Math.Clamp((int)(p.Y * _bitmap.PixelHeight / Picture.ActualHeight), 0, _bitmap.PixelHeight - 1);
        _client?.SendPointer(_buttons | extra, x, y);
    }

    private void SendKeys_Click(object sender, RoutedEventArgs e)
    {
        SendKeys.ContextMenu.PlacementTarget = SendKeys;
        SendKeys.ContextMenu.Placement = PlacementMode.Bottom;
        SendKeys.ContextMenu.IsOpen = true;
    }

    private void Combo_Click(object sender, RoutedEventArgs e)
    {
        if (!CanControl) return;
        uint[] keys = ((MenuItem)sender).Tag switch
        {
            "CAD" => [Keyboard.Control, Keyboard.Alt, Keyboard.Delete],
            "Win" => [Keyboard.Windows],
            "AltTab" => [Keyboard.Alt, Keyboard.Tab],
            _ => [Keyboard.Control, Keyboard.Escape],
        };
        foreach (uint k in keys) _client?.SendKey(k, true);
        foreach (uint k in keys.Reverse()) _client?.SendKey(k, false);
        Surface.Focus();
    }

    /// <summary>For the remote lock screen, which still wants the password after VNC has signed in.</summary>
    private void TypePassword_Click(object sender, RoutedEventArgs e)
    {
        if (!CanControl || _client == null) return;
        _keysPressed++;
        foreach (uint key in PasswordKeys()) Press(_client, key);
        Press(_client, Return);
        Surface.Focus();
    }

    private const uint Return = 0xFF0D, Shift = 0xFFE1;

    private List<uint> PasswordKeys() => _password.EnumerateRunes()
        .Select(r => r.Value < 0x100 ? (uint)r.Value : 0x01000000u + (uint)r.Value).ToList();

    private static void Press(RfbClient client, uint key)
    {
        client.SendKey(key, true);
        client.SendKey(key, false);
    }

    /// <summary>
    /// If the Mac says its screen is locked, types the saved password, once per connection. The Mac
    /// is asked again just before typing and before Return, since a watch or fingerprint could
    /// unlock it meanwhile and the password would land in some other window.
    /// </summary>
    private async void UnlockMac(RfbClient client)
    {
        if (!client.IsApple || !CanControl || !_connection.AutoUnlock || _username.Length == 0 || _password.Length == 0) return;
        // Only for the account this password belongs to.
        if (_sshUsername.Length > 0 && !_sshUsername.Equals(_username, StringComparison.OrdinalIgnoreCase)) return;
        int typed = _keysPressed;
        bool Mine() => !_closed && _client == client && CanControl && _keysPressed == typed;
        bool unknown = false;
        try
        {
            // Nobody asked for this connection by hand, so it mustn't bring up questions.
            var login = new Credentials(_username, _sshPassword.Length > 0 ? _sshPassword : _password);
            using var mac = await Task.Run(() => new MacLock(new SshTunnel(_connection.Host, _connection.SshPort, null, _store.KnownHosts)
            {
                Command = MacLock.Command,
                GetLogin = _ => login,
                TrustHost = (_, _) => { unknown = true; return false; },
            }));
            if (!mac.LockedAtStart || !Mine()) return;
            Press(client, Shift); // wakes the screen and brings up the password box
            await Task.Delay(1500);
            if (!Mine() || !await Task.Run(mac.IsLocked)) return;
            foreach (uint key in PasswordKeys())
            {
                if (!Mine()) return;
                Press(client, key);
                await Task.Delay(30);
            }
            if (!await Task.Run(mac.IsLocked) || !Mine()) return;
            Press(client, Return);
            await Task.Delay(4000);
            if (Mine() && await Task.Run(mac.IsLocked))
                Bar.Show("The Mac is still locked. Click its password box and type the password, or use Keys > Type my password.");
        }
        catch (OperationCanceledException) { if (unknown) HintUnlock(client); }
        catch (Exception e) when (e is RfbException or SshAuthException or IOException or ObjectDisposedException) { HintUnlock(client); }
    }

    /// <summary>Says once, for each computer, what automatic unlocking needs.</summary>
    private void HintUnlock(RfbClient client)
    {
        if (_closed || _client != client || _connection.UnlockHintShown) return;
        Remember(c => c.UnlockHintShown = true);
        Bar.Show("To have Porthole unlock this Mac when it's locked, turn on Remote Login on the Mac, then turn on Encrypt with SSH using the padlock above.");
    }

    // ---- Clipboard -------------------------------------------------------------------------

    private void Clipboard_Click(object sender, RoutedEventArgs e)
    {
        Remember(c => c.ShareClipboard = ClipboardToggle.IsChecked == true);
        if (_client != null) _client.ShareClipboard = _connection.ShareClipboard;
        PushClipboard();
    }

    private void PushClipboard()
    {
        if (!CanControl || !_connection.ShareClipboard) return;
        try
        {
            if (!Clipboard.ContainsText()) return;
            string text = Clipboard.GetText();
            if (text == _clipboard) return;
            _clipboard = text;
            _client?.SendClipboard(text);
        }
        catch (COMException) { } // another program has the clipboard open; the next switch retries
    }

    private void PullClipboard(string text)
    {
        if (!_connection.ShareClipboard) return;
        text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        // A Mac reports our own text back. Setting it again would lose any formatting it has here.
        if (text == _clipboard?.Replace("\r\n", "\n").Replace("\n", "\r\n")) return;
        try
        {
            Clipboard.SetText(text);
            _clipboard = text;
        }
        catch (COMException) { }
    }

    // ---- Saving ----------------------------------------------------------------------------

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        new EditWindow(_store, _connection) { Owner = this }.ShowDialog();
        UpdateSaveButton();
    }

    private void UpdateSaveButton() =>
        SaveConnection.Visibility = _store.Contains(_connection) ? Visibility.Collapsed : Visibility.Visible;
}
