using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>The remote computer's files, to drag out to Windows or drop into. Used in its own window and beside a terminal.</summary>
public partial class FilesPanel : UserControl
{
    public sealed record Row(RemoteFile File, bool Compact = false)
    {
        public string? Tip => Compact ? $"{File.Name}\n{All}".TrimEnd() : null;
        public string Icon => File.IsFolder ? "\uE8B7" : "\uE8A5";
        public string Details => !Compact ? All : File.IsFolder ? "" : TransferBar.Size(File.Size);
        private string All => (File.IsFolder ? "" : TransferBar.Size(File.Size) + "  ·  ") +
            (File.Modified == DateTime.MinValue ? "" : File.Modified.ToString("g"));
    }

    private Func<IRemoteFiles> _connect = null!;
    private IRemoteFiles? _sftp;
    private string _folder = "";
    private bool _closed;
    private int _loads;
    private Point? _pressed;
    private object? _selectOnUp;

    /// <summary>The user declined to sign in.</summary>
    public event Action? Cancelled;

    private Window Window => Window.GetWindow(this)!;

    public FilesPanel() => InitializeComponent();

    /// <summary>For a narrow panel: less detail on each row.</summary>
    public bool Compact { get; private set; }

    /// <param name="connect">Opens a file connection; called from other threads.</param>
    public void Start(Func<IRemoteFiles> connect, bool compact = false)
    {
        _connect = connect;
        Compact = compact;
        if (compact)
        {
            Body.Margin = new Thickness(8, 8, 8, 8);
            Tip.Visibility = Visibility.Collapsed;
            Save.HorizontalAlignment = HorizontalAlignment.Right;
            FolderBox.Margin = new Thickness(4, 0, 4, 0);
        }
        _ = Open(_folder);
    }

    /// <summary>Ends the connection. For when the window closes.</summary>
    public void Stop()
    {
        _closed = true;
        _sftp?.Dispose();
    }

    /// <summary>Drops the connection, to start again later in the same folder.</summary>
    public void Disconnect()
    {
        _loads++;
        _sftp?.Dispose();
        _sftp = null;
    }

    /// <summary>Shows a folder; "" is the home folder.</summary>
    private async Task Open(string folder)
    {
        int load = ++_loads;
        Note.Text = _sftp == null ? "Connecting…" : "Loading…";
        Files.ItemsSource = null;
        try
        {
            var (sftp, path, files) = await Task.Run(() =>
            {
                var current = _sftp;
                for (bool fresh = false; ; fresh = true)
                {
                    if (current == null) { current = _connect(); fresh = true; }
                    try
                    {
                        string full = folder.Length == 0 ? current.Home : current.RealPath(folder);
                        return (current, full, current.List(full));
                    }
                    catch (RemoteFileException) { _sftp = current; throw; }
                    catch (Exception e) when (!fresh && e is IOException or ObjectDisposedException)
                    {
                        current.Dispose(); // the connection was lost since last time
                        current = null;
                    }
                    catch
                    {
                        current.Dispose();
                        _sftp = null;
                        throw;
                    }
                }
            });
            if (_closed) { sftp.Dispose(); return; }
            _sftp = sftp;
            if (load != _loads) return;
            _folder = FolderBox.Text = path;
            Up.IsEnabled = path != "/";
            Files.ItemsSource = files.Where(f => !f.Name.StartsWith('.'))
                .OrderBy(f => !f.IsFolder).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).Select(f => new Row(f, Compact)).ToList();
            Note.Text = Files.Items.Count == 0 ? "This folder is empty." : "";
        }
        catch (OperationCanceledException) { if (!_closed && load == _loads) { Note.Text = "Not connected."; Cancelled?.Invoke(); } }
        catch (Exception e) when (e is IOException or RfbException or SshAuthException or FtpAuthException or System.Net.Sockets.SocketException
            or System.Security.Authentication.AuthenticationException or ObjectDisposedException)
        {
            if (_closed || load != _loads) return;
            if (folder.Length > 0) { _folder = FolderBox.Text = folder; Up.IsEnabled = folder != "/"; }
            Note.Text = e is RemoteFileException { Denied: true }
                ? "The other computer won't let SSH open this folder.\n\nOn a Mac, go to System Settings > General > Sharing, " +
                  "click the ⓘ next to Remote Login, and turn on \"Allow full disk access for remote users\"."
                : e is System.Net.Sockets.SocketException s ? Reason(s) : e.Message;
        }
    }

    private static string Reason(System.Net.Sockets.SocketException e) => e.SocketErrorCode switch
    {
        System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData => "Can't find that computer. Check the name, or try its IP address.",
        System.Net.Sockets.SocketError.ConnectionRefused => "That computer is on, but isn't accepting file connections on this port.",
        _ => "Can't reach that computer. Check that it's on and on the same network.",
    };

    private List<RemoteFile> Selected => Files.SelectedItems.Cast<Row>().Select(r => r.File).ToList();

    private void Up_Click(object sender, RoutedEventArgs e) => _ = Open(RemotePath.Parent(_folder));

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = Open(_folder);

    private void FolderBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = Open(FolderBox.Text.Trim());
    }

    private void Files_SelectionChanged(object sender, SelectionChangedEventArgs e) => Save.IsEnabled = Files.SelectedItems.Count > 0;

    private void Files_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e.OriginalSource) != null) OpenSelected();
    }

    private void Files_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OpenSelected();
        if (e.Key == Key.Back && Up.IsEnabled) Up_Click(sender, e);
        if (e.Key == Key.F2) Rename();
        if (e.Key == Key.Delete) Delete();
        if (e.Key == Key.F5) Refresh_Click(sender, e);
    }

    private void OpenSelected()
    {
        if (Selected is [{ IsFolder: true } folder]) _ = Open(folder.Path);
    }

    // ---- Changing things -------------------------------------------------------------------

    private void Files_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e.OriginalSource) is not { } row) return;
        if (!row.IsSelected) Files.SelectedItem = row.DataContext;
        var files = Selected;
        var menu = new ContextMenu { PlacementTarget = Files };
        void Item(string text, Action act)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        if (files is [{ IsFolder: true }]) Item("Open", OpenSelected);
        Item("Save to Downloads", () => Save_Click(this, e));
        if (files.Count == 1) Item("Rename", Rename);
        Item("Delete", Delete);
        menu.IsOpen = true;
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_sftp == null || Ask.Text(Window, "New folder", "Create") is not { } name) return;
        Change(r => r.MakeFolder(RemotePath.Join(_folder, name)), name);
    }

    private void Rename()
    {
        if (Selected is not [var file]) return;
        int dot = file.IsFolder ? -1 : file.Name.LastIndexOf('.');
        if (Ask.Text(Window, $"Rename {file.Name}", "Rename", file.Name, dot > 0 ? dot : -1) is not { } name || name == file.Name) return;
        Change(r => r.Rename(file.Path, RemotePath.Join(RemotePath.Parent(file.Path), name)), name);
    }

    private void Delete()
    {
        if (Selected is not { Count: > 0 } files) return;
        string what = files.Count == 1 ? files[0].Name : $"{files.Count} items";
        string more = files.Any(f => f.IsFolder && !f.IsLink) ? "Everything inside folders goes too. " : "";
        if (!Ask.Confirm(Window, $"Delete {what}?", more + "It's deleted from the other computer straight away, without going to a trash folder first.", "Delete", danger: true)) return;
        string folder = _folder;
        _ = Finish();
        async Task Finish()
        {
            await Bar.Run("Connecting…", job =>
            {
                using var r = _connect();
                FileCopy.Delete(r, files, (_, _) => { }, job.Cancel);
                return $"Deleted {what}.";
            }, "Deleting didn't finish. ");
            if (!_closed && _folder == folder) await Open(folder);
        }
    }

    private async void Change(Action<IRemoteFiles> act, string name)
    {
        if (name.Contains('/') || name is "." or "..") { Ask.Tell(Window, "That name won't work", "A name can't contain a slash."); return; }
        string folder = _folder;
        var connection = _sftp!;
        try { await Task.Run(() => act(connection)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or RfbException)
        {
            if (!_closed) Ask.Tell(Window, "That didn't work", e is RemoteFileException { Denied: true } ? "This login isn't allowed to change that."
                : e is SftpException ? "There may already be something with that name." : e.Message);
            return;
        }
        if (_closed || _folder != folder) return;
        await Open(folder);
        Files.SelectedItem = Files.Items.Cast<Row>().FirstOrDefault(r => r.File.Name == name);
    }

    // ---- Out -------------------------------------------------------------------------------

    private static ListBoxItem? RowAt(object source)
    {
        for (var d = source as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is ListBoxItem row) return row;
        return null;
    }

    private void Files_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _pressed = null;
        _selectOnUp = null;
        if (RowAt(e.OriginalSource) is not { } row) return;
        _pressed = e.GetPosition(this);
        // Pressing on one of several selected rows may start a drag of them all, so don't reselect yet.
        if (row.IsSelected && e.ClickCount == 1 && System.Windows.Input.Keyboard.Modifiers == ModifierKeys.None)
        {
            _selectOnUp = row.DataContext;
            row.Focus();
            e.Handled = true;
        }
    }

    private void Files_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_selectOnUp != null) Files.SelectedItem = _selectOnUp;
        _pressed = null;
        _selectOnUp = null;
    }

    private void Files_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pressed is not { } from || e.LeftButton != MouseButtonState.Pressed || _sftp == null) return;
        var moved = e.GetPosition(this) - from;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressed = null;
        _selectOnUp = null;
        if (Selected is not { Count: > 0 } files) return;
        e.Handled = true;
        Files.ReleaseMouseCapture();
        new VirtualFiles(_sftp, files, message => Dispatcher.BeginInvoke(() => Bar.Show(message))).Drag();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var files = Selected;
        _ = Bar.Run("Connecting…", job =>
        {
            using var sftp = _connect();
            var all = FileCopy.Expand(sftp, files);
            job.Expect(all.Where(f => !f.File.IsFolder).Sum(f => f.File.Size));
            var saved = FileCopy.Save(sftp, all, Downloads, job.Progress, job.Cancel);
            return saved is [var one] ? $"Saved {Path.GetFileName(one)} to your Downloads folder." : $"Saved {saved.Count} items to your Downloads folder.";
        });
    }

    // ---- In --------------------------------------------------------------------------------

    private void OnDragOverFiles(object sender, DragEventArgs e)
    {
        e.Effects = _folder.Length > 0 && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDropFiles(object sender, DragEventArgs e)
    {
        if (_folder.Length == 0 || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        string folder = _folder;
        await Send(Bar, _connect, paths, _ => folder);
        if (!_closed && _folder == folder && Files.SelectedItems.Count == 0) await Open(folder);
    }

    /// <summary>Sends dropped files, showing progress in a bar.</summary>
    public static Task Send(TransferBar bar, Func<IRemoteFiles> connect, string[] paths, Func<IRemoteFiles, string> chooseFolder) =>
        bar.Run("Connecting…", job =>
        {
            using var sftp = connect();
            string folder = chooseFolder(sftp);
            job.Expect(FileCopy.Measure(paths));
            FileCopy.Upload(sftp, paths, folder, job.Progress, job.Cancel);
            string what = paths.Length == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : $"{paths.Length} items";
            string where = folder == RemotePath.Join(sftp.Home, "Desktop") ? "the remote desktop" : folder;
            return $"Copied {what} to {where}." + (folder == RemotePath.Join(sftp.Home, FileCopy.Fallback)
                ? " To use a Mac's desktop instead, allow full disk access for remote users in its Remote Login settings." : "");
        });

    private static string Downloads
    {
        get
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out IntPtr p) == 0)
                try { return Marshal.PtrToStringUni(p)!; }
                finally { Marshal.FreeCoTaskMem(p); }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);
}
