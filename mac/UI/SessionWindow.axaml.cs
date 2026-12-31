using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Porthole.Data;
using Porthole.Rfb;
using Rect = Porthole.Rfb.Rect;

namespace Porthole.UI;

/// <summary>One remote desktop.</summary>
public partial class SessionWindow : Window, IConnectionWindow
{
    private readonly ConnectionStore _store = null!;
    private readonly Connection _connection = null!;
    private readonly Keyboard _keyboard = null!;
    private readonly object _dirtyLock = new();

    private RfbClient? _client;
    private bool _live;
    private bool _sized;
    private bool _closed;
    private WriteableBitmap? _bitmap;
    private Rect? _dirty;
    private string _password = "";
    private string _username = "";
    private string? _clipboard;
    private string _about = "";
    private bool _appleFeatures = true;
    private bool _saveLogin;
    private string _sshUsername = "";
    private string _sshPassword = "";
    private bool _saveSshLogin;
    private string? _signInProblem;
    private int _keysPressed;
    private long _connectedAt;
    private int _buttons;
    private double _wheel, _wheelSide;
    private bool _fullScreen;

    public Connection Connection => _connection;

    public SessionWindow() => InitializeComponent();

    public SessionWindow(ConnectionStore store, Connection connection) : this()
    {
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
        ApplyFit();
        UpdateSaveButton();

        var stats = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        stats.Tick += (_, _) => ShowStats();
        stats.Start();

        Surface.AddHandler(KeyDownEvent, Surface_KeyDown, RoutingStrategies.Tunnel);
        Surface.AddHandler(KeyUpEvent, Surface_KeyUp, RoutingStrategies.Tunnel);
        Surface.AddHandler(PointerWheelChangedEvent, Surface_Wheel, RoutingStrategies.Tunnel);
        Surface.LostFocus += (_, _) => _keyboard.ReleaseAll();
        Picture.PointerMoved += (_, e) => SendPointer(e);
        Picture.PointerPressed += Picture_Pressed;
        Picture.PointerReleased += Picture_Released;
        Screen.AddHandler(DragDrop.DragOverEvent, Screen_DragOver);
        Screen.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropHint.IsVisible = false);
        Screen.AddHandler(DragDrop.DropEvent, Screen_Drop);
        AddHandler(PointerMovedEvent, Window_PointerMoved, RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => // narrow windows show only the icons
            ClipboardCaption.IsVisible = FilesCaption.IsVisible = KeysCaption.IsVisible = ViewCaption.IsVisible = Bounds.Width >= 700;
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) ShowFullScreen(WindowState == WindowState.FullScreen); };
        ScalingChanged += (_, _) => { _bitmap = null; if (_live && _client?.Screen is { Width: > 0, Height: > 0 } screen) Draw(screen, default); };

        Opened += (_, _) => Connect();
        Activated += (_, _) => PushClipboard();
        Deactivated += (_, _) => _keyboard.ReleaseAll();
        Ui.ConfirmClose(this, () => Bar.Busy || OwnedWindows.OfType<FilesWindow>().Any(w => w.Panel.Bar.Busy), async () =>
        {
            foreach (var bar in OwnedWindows.OfType<FilesWindow>().Select(w => w.Panel.Bar).Prepend(Bar))
                if (!await bar.OkToClose(this)) return false;
            return true;
        });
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
            GetCredentials = needUsername => Ui.Call(() => GetCredentials(needUsername)),
            TrustServer = fingerprint => Ui.Call(() => TrustServer(fingerprint)),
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
    private void Post(RfbClient client, Action action) => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed && _client == client) action();
    }, DispatcherPriority.Input);

    private void OnConnected()
    {
        _live = true;
        _keyboard.ToApple = _client!.IsApple;
        _connectedAt = Environment.TickCount64;
        ResolutionPanel.IsVisible = _client.IsApple && _appleFeatures;
        _clipboard = null;
        SaveLogins();
        _signInProblem = null;
        Remember(c => c.LastUsed = DateTime.Now);
        TypePassword.IsVisible = _username.Length > 0 && _password.Length > 0;
        Overlay.IsVisible = false;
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
            try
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
            }
            catch (IOException) { } // the Keychain said no, so it'll be asked for next time
            _saveLogin &= !_live;
            _saveSshLogin = false;
            _store.Upsert(_connection);
            UpdateSaveButton();
        }
    }

    private SshTunnel MakeTunnel(int? vncPort) => new(_connection.Host, _connection.SshPort, vncPort, _store.KnownHosts)
    {
        GetLogin = needPassword => Ui.Call(() => GetSshLogin(needPassword)),
        TrustHost = (fingerprint, changed) => Ui.Call(() => TrustSshHost(fingerprint, changed)),
    };

    // ---- Files -----------------------------------------------------------------------------

    /// <summary>Opens a file connection. Called from other threads.</summary>
    private IRemoteFiles OpenSftp()
    {
        try
        {
            var sftp = new Sftp(MakeTunnel(null));
            Dispatcher.UIThread.Invoke(SaveLogins);
            return sftp;
        }
        catch (SshAuthException)
        {
            Dispatcher.UIThread.Invoke(ForgetSshPassword);
            throw;
        }
    }

    private void ForgetSshPassword()
    {
        _sshPassword = ""; // ask again next time
        _saveSshLogin = false;
    }

    private void Files_Click(object? sender, RoutedEventArgs e)
    {
        if (OwnedWindows.OfType<FilesWindow>().FirstOrDefault() is { } open) { open.Activate(); return; }
        new FilesWindow(_connection.DisplayName, OpenSftp).Show(this);
    }

    private void Screen_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = CanControl && FilesPanel.Dropped(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.IsVisible = e.DragEffects == DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Screen_Drop(object? sender, DragEventArgs e)
    {
        DropHint.IsVisible = false;
        if (CanControl && FilesPanel.Dropped(e) is { Length: > 0 } paths) _ = FilesPanel.Send(Bar, OpenSftp, paths, FileCopy.DropFolder);
    }

    private void OnEnded(Exception? error)
    {
        bool wasLive = _live;
        bool wasApple = _client!.IsApple;
        _live = false;
        _client = null;
        _keyboard.ReleaseAll();
        _buttons = 0;
        Status.Text = "";
        Security.Opacity = 0;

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
        if (_fullScreen) WindowState = WindowState.Normal;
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

    private void Reconnect_Click(object? sender, RoutedEventArgs e) => Connect();

    private void CloseSession_Click(object? sender, RoutedEventArgs e) => Close();

    private async void EditDetails_Click(object? sender, RoutedEventArgs e)
    {
        if (!await new EditWindow(_store, _connection).ShowDialog<bool>(this)) return;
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
        Reconnect.IsVisible = EditDetails.IsVisible = failed;
        Working.IsVisible = !failed;
        CloseSession.Content = failed ? "Close" : "Cancel";
        Overlay.IsVisible = true;
        Security.Opacity = failed ? 1 : 0;
        ShowSecurity();
    }

    /// <summary>Whether what's on screen could be read by someone on the network, and the switch to change it.</summary>
    private void ShowSecurity()
    {
        bool ssh = _connection.Ssh, encrypted = ssh || _client?.Encrypted == true;
        SecurityIcon.Data = Ui.Icon(encrypted ? "Lock" : "Unlock");
        SecurityText.Text = !_live ? "Encryption" : ssh ? "Encrypted (SSH)" : encrypted ? "Encrypted" : "Not encrypted";
        string color = _live && encrypted ? "Good" : _live ? "AccentText" : "Text";
        SecurityText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(color));
        SecurityIcon.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, this.GetResourceObservable(color));
        SecurityTitle.Text = !_live ? "Encryption" : encrypted ? "This session is encrypted" : "This session isn't encrypted";
        SecurityDetail.Text = !_live ? "Choose how the next connection is made."
            : ssh ? "Everything goes through SSH, so others on the network can't read it."
            : encrypted ? "The VNC server encrypts it with its own certificate."
            : "Your screen and anything you type or paste could be read by others on the network.";
    }

    private async Task<Credentials?> GetCredentials(bool needUsername)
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
            var dialog = new SignInWindow(_connection.DisplayName, needUsername, _username, problem: _signInProblem);
            if (!await dialog.ShowDialog<bool>(this)) return null;
            _password = dialog.Password;
            if (needUsername) _username = dialog.Username;
            _saveLogin = dialog.Remember; // once we know it works
        }
        return new Credentials(_username, _password);
    }

    private async Task<Credentials?> GetSshLogin(bool needPassword)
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
                "Use your account on that computer. On a Mac, it's the one you unlock the Mac with.", _signInProblem);
            if (!await dialog.ShowDialog<bool>(this)) return null;
            _sshPassword = dialog.Password;
            _sshUsername = dialog.Username;
            _saveSshLogin = dialog.Remember;
        }
        return new Credentials(_sshUsername, _sshPassword);
    }

    private async Task<bool> TrustSshHost(string fingerprint, bool changed)
    {
        if (_closed) return false;
        return await Login.TrustSsh(this, fingerprint, changed);
    }

    private async Task<bool> TrustServer(string? fingerprint)
    {
        if (_closed) return false;
        string known = _connection.Fingerprint;
        if ((fingerprint ?? "") == known) return true;

        string? code = fingerprint == null ? null : string.Join(" ", fingerprint.Chunk(4).Select(c => new string(c)));
        bool trusted = fingerprint == null
            ? await Ask.Confirm(this, "Encryption has disappeared",
                "This connection was encrypted before, but the server isn't offering it now. Someone could be intercepting it.",
                "Connect without encryption", danger: true)
            : known.Length > 0
            ? await Ask.Confirm(this, "This computer's certificate has changed",
                "It may have been reinstalled, or someone could be intercepting the connection. Only continue if you know why it changed.",
                "Trust the new certificate", danger: true, code)
            : await Ask.Confirm(this, "First encrypted connection",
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
        Dispatcher.UIThread.Post(() =>
        {
            Rect dirty;
            lock (_dirtyLock)
            {
                dirty = _dirty!.Value;
                _dirty = null;
            }
            if (!_closed && _client == client && client.Screen is { Width: > 0, Height: > 0 } screen) Draw(screen, dirty);
        }, DispatcherPriority.Input);
    }

    private void Draw(Framebuffer screen, Rect dirty)
    {
        if (_bitmap == null || _bitmap.PixelSize.Width != screen.Width || _bitmap.PixelSize.Height != screen.Height)
        {
            // Matching the display's scale makes "actual size" one remote pixel per local pixel.
            double dpi = 96 * RenderScaling;
            _bitmap = new WriteableBitmap(new PixelSize(screen.Width, screen.Height), new Vector(dpi, dpi), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            Picture.Source = _bitmap;
            dirty = new Rect(0, 0, screen.Width, screen.Height);
            _about = $"{screen.Width} × {screen.Height}" + (_connection.ViewOnly ? "  ·  View only" : "");
            Security.Opacity = 1;
            ShowSecurity();
            Status.Text = _about;
            if (!_sized) SizeToScreen();
        }
        using (var target = _bitmap.Lock())
            for (int y = dirty.Y; y < dirty.Y + dirty.H; y++)
                Marshal.Copy(screen.Pixels, y * screen.Width + dirty.X, target.Address + y * target.RowBytes + dirty.X * 4, dirty.W);
        Picture.InvalidateVisual();
    }

    /// <summary>First connection only: make the window fit the remote screen, within reason.</summary>
    private void SizeToScreen()
    {
        _sized = true;
        if (WindowState != WindowState.Normal || Screens.ScreenFromWindow(this) is not { } monitor) return;
        var area = monitor.WorkingArea;
        double w = area.Width / monitor.Scaling, h = area.Height / monitor.Scaling;
        double scale = Math.Min(1, Math.Min((w * 0.9 - 20) / _bitmap!.Size.Width, (h * 0.9 - 115) / _bitmap.Size.Height));
        Width = Math.Max(760, _bitmap.Size.Width * scale);
        Height = Math.Max(MinHeight, _bitmap.Size.Height * scale + (ClientSize.Height - Surface.Bounds.Height));
        Position = new PixelPoint(area.X + (int)((w - Width) / 2 * monitor.Scaling), area.Y + (int)((h - Height) / 2 * monitor.Scaling));
    }

    private void SetCursor(CursorShape shape)
    {
        var old = Picture.Cursor;
        Picture.Cursor = _connection.ViewOnly ? null : MakeCursor(shape);
        old?.Dispose();
    }

    /// <summary>Null (the normal arrow) if the remote pointer is invisible or unusable.</summary>
    private static Cursor? MakeCursor(CursorShape shape)
    {
        if (shape.Width is 0 or > 256 || shape.Height is 0 or > 256 || shape.Pixels.All(p => p == 0)) return null;
        var picture = new WriteableBitmap(new PixelSize(shape.Width, shape.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var target = picture.Lock())
            for (int y = 0; y < shape.Height; y++) Marshal.Copy(shape.Pixels, y * shape.Width, target.Address + y * target.RowBytes, shape.Width);
        return new Cursor(picture, new PixelPoint(Math.Min(shape.HotX, shape.Width - 1), Math.Min(shape.HotY, shape.Height - 1)));
    }

    /// <summary>Speed over the last second, while the screen is changing.</summary>
    private void ShowStats()
    {
        if (!_live || _client == null || _bitmap == null) return;
        var (frames, bytes, waited) = _client.TakeStats();
        Status.Text = frames == 0 ? _about :
            $"{frames} fps  ·  {bytes * 8 / 1e6:0.0} Mbit/s  ·  {(_client.Pushing ? "live" : $"{waited / frames} ms wait")}  ·  {_about}";
    }

    private void Faster_Click(object? sender, RoutedEventArgs e)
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

    private void Encrypt_Click(object? sender, RoutedEventArgs e)
    {
        Remember(c => c.Ssh = Encrypt.IsChecked == true);
        Security.Flyout?.Hide();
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
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0),
            };
            note.Classes.Add("hint");
            DockPanel.SetDock(note, Dock.Right);
            row.Children.Add(note);
            row.Children.Add(new TextBlock { Text = $"{size.Width} × {size.PixelHeight}" });
            var choice = new RadioButton { GroupName = "Resolution", Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Focusable = false, IsChecked = size == current, Tag = size.Height };
            choice.Click += Resolution_Click;
            Resolutions.Children.Add(choice);
        }
    }

    private void Resolution_Click(object? sender, RoutedEventArgs e)
    {
        Remember(c => c.PictureHeight = (int)((Control)sender!).Tag!);
        if (_client != null) _client.PictureScale = PictureScale();
    }

    private void Fit_Click(object? sender, RoutedEventArgs e)
    {
        Remember(c => c.FitToWindow = Fit.IsChecked == true);
        ApplyFit();
    }

    private void ApplyFit()
    {
        bool fit = Fit.IsChecked == true;
        Picture.Stretch = fit ? Stretch.Uniform : Stretch.None;
        Scroller.HorizontalScrollBarVisibility = Scroller.VerticalScrollBarVisibility =
            fit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private void FullScreen_Click(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;

    /// <summary>In full screen the toolbar floats over the picture, so showing it doesn't move anything.</summary>
    private async void ShowFullScreen(bool on)
    {
        if (on == _fullScreen) return;
        _fullScreen = on;
        Toolbar.IsVisible = !on;
        Grid.SetRow(Screen, on ? 0 : 1);
        Grid.SetRowSpan(Screen, on ? 2 : 1);
        FullScreenHint.IsVisible = on;
        Surface.Focus();
        if (!on) return;
        await Task.Delay(3000);
        FullScreenHint.IsVisible = false;
    }

    /// <summary>In full screen, the toolbar drops down when the mouse reaches the top edge.</summary>
    private void Window_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_fullScreen || _buttons != 0) return;
        double y = e.GetPosition(this).Y;
        if (!Toolbar.IsVisible && y <= 2) Toolbar.IsVisible = true;
        else if (Toolbar.IsVisible && y > Toolbar.Bounds.Height + 30
            && ViewButton.Flyout?.IsOpen != true && Security.Flyout?.IsOpen != true && SendKeys.Flyout?.IsOpen != true) Toolbar.IsVisible = false;
    }

    private void View_Opening(object? sender, EventArgs e) => ShowResolutions();

    // ---- Input -----------------------------------------------------------------------------

    private bool CanControl => _live && !_connection.ViewOnly;

    private void Surface_KeyDown(object? sender, KeyEventArgs e)
    {
        if (!CanControl) return;
        _keysPressed++;
        _keyboard.Down(e.Key, e.KeySymbol, e.KeyModifiers);
        e.Handled = true;
    }

    private void Surface_KeyUp(object? sender, KeyEventArgs e)
    {
        if (!CanControl) return;
        _keyboard.Up(e.Key);
        e.Handled = true;
    }

    private void Picture_Pressed(object? sender, PointerPressedEventArgs e)
    {
        Surface.Focus();
        if (!CanControl) return;
        _keyboard.Match(e.KeyModifiers); // such as a Command-click
        SendPointer(e);
        e.Handled = true;
    }

    private void Picture_Released(object? sender, PointerReleasedEventArgs e)
    {
        if (!CanControl) return;
        SendPointer(e);
        e.Handled = true;
    }

    private void Surface_Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (!CanControl) return;
        e.Handled = true;
        // Trackpads send fractions of a notch.
        _wheel += e.Delta.Y;
        _wheelSide += e.Delta.X;
        for (; Math.Abs(_wheel) >= 1; _wheel -= Math.Sign(_wheel)) Notch(_wheel > 0 ? 8 : 16);
        for (; Math.Abs(_wheelSide) >= 1; _wheelSide -= Math.Sign(_wheelSide)) Notch(_wheelSide > 0 ? 32 : 64);

        void Notch(int button)
        {
            SendPointer(e, button);
            SendPointer(e);
        }
    }

    private void SendPointer(PointerEventArgs e, int extra = 0)
    {
        if (!CanControl || _bitmap == null || Picture.Bounds.Width <= 0 || Picture.Bounds.Height <= 0) return;
        var point = e.GetCurrentPoint(Picture);
        _buttons = (point.Properties.IsLeftButtonPressed ? 1 : 0) | (point.Properties.IsMiddleButtonPressed ? 2 : 0) | (point.Properties.IsRightButtonPressed ? 4 : 0);
        var (width, height) = (_bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
        int x = Math.Clamp((int)(point.Position.X * width / Picture.Bounds.Width), 0, width - 1);
        int y = Math.Clamp((int)(point.Position.Y * height / Picture.Bounds.Height), 0, height - 1);
        _client?.SendPointer(_buttons | extra, x, y);
    }

    private void Combo_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanControl) return;
        uint[] keys = ((MenuItem)sender!).Tag switch
        {
            "CAD" => [Keyboard.Control, Keyboard.Alt, Keyboard.Delete],
            "Win" => [Keyboard.Super],
            "AltTab" => [Keyboard.Alt, Keyboard.Tab],
            "CmdTab" => [_keyboard.Command, Keyboard.Tab],
            "CmdSpace" => [_keyboard.Command, ' '],
            _ => [_keyboard.Command, 'q'],
        };
        foreach (uint k in keys) _client?.SendKey(k, true);
        foreach (uint k in keys.Reverse()) _client?.SendKey(k, false);
        Surface.Focus();
    }

    /// <summary>For the remote lock screen, which still wants the password after VNC has signed in.</summary>
    private void TypePassword_Click(object? sender, RoutedEventArgs e)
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

    private void Clipboard_Click(object? sender, RoutedEventArgs e)
    {
        Remember(c => c.ShareClipboard = ClipboardToggle.IsChecked == true);
        if (_client != null) _client.ShareClipboard = _connection.ShareClipboard;
        PushClipboard();
    }

    private async void PushClipboard()
    {
        if (!CanControl || !_connection.ShareClipboard || Clipboard is not { } clipboard) return;
        if (await clipboard.TryGetTextAsync() is not { Length: > 0 } text || text == _clipboard) return;
        _clipboard = text;
        _client?.SendClipboard(text);
    }

    private async void PullClipboard(string text)
    {
        if (!_connection.ShareClipboard || Clipboard is not { } clipboard) return;
        text = text.Replace("\r\n", "\n");
        // A Mac reports our own text back. Setting it again would lose any formatting it has here.
        if (text == _clipboard?.Replace("\r\n", "\n")) return;
        _clipboard = text;
        await clipboard.SetTextAsync(text);
    }

    // ---- Saving ----------------------------------------------------------------------------

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        await new EditWindow(_store, _connection).ShowDialog<bool>(this);
        UpdateSaveButton();
    }

    private void UpdateSaveButton() =>
        SaveConnection.IsVisible = !_store.Contains(_connection);
}
