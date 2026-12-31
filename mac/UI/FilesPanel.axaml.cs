using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>The remote computer's files, to save here or drop files into. Used in its own window and beside a terminal.</summary>
public partial class FilesPanel : UserControl
{
    public sealed record Row(RemoteFile File, bool Compact = false)
    {
        public string? Tip => Compact ? $"{File.Name}\n{All}".TrimEnd() : null;
        public Geometry? Icon => Ui.Icon(File.IsFolder ? "Folder" : "File");
        public string Details => !Compact ? All : File.IsFolder ? "" : TransferBar.Size(File.Size);
        private string All => (File.IsFolder ? "" : TransferBar.Size(File.Size) + "  ·  ") +
            (File.Modified == DateTime.MinValue ? "" : File.Modified.ToString("g"));
    }

    private Func<IRemoteFiles> _connect = null!;
    private IRemoteFiles? _sftp;
    private string _folder = "";
    private bool _closed;
    private int _loads;

    /// <summary>The user declined to sign in.</summary>
    public event Action? Cancelled;

    private Window Window => (Window)TopLevel.GetTopLevel(this)!;

    public FilesPanel()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOverFiles);
        AddHandler(DragDrop.DropEvent, OnDropFiles);
    }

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
            Tip.IsVisible = false;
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
            Note.Text = Files.ItemCount == 0 ? "This folder is empty." : "";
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

    private List<RemoteFile> Selected => Files.SelectedItems!.Cast<Row>().Select(r => r.File).ToList();

    private void Up_Click(object? sender, RoutedEventArgs e) => _ = Open(RemotePath.Parent(_folder));

    private void Refresh_Click(object? sender, RoutedEventArgs e) => _ = Open(_folder);

    private void FolderBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = Open(FolderBox.Text());
    }

    private void Files_SelectionChanged(object? sender, SelectionChangedEventArgs e) => Save.IsEnabled = Files.SelectedItems!.Count > 0;

    private void Files_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Ui.RowOf(e.Source) != null) OpenSelected();
    }

    private void Files_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OpenSelected();
        if (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.Meta && Up.IsEnabled) Up_Click(sender, e);
        if (e.Key == Key.F2) Rename();
        if (e.Key == Key.Delete || e.Key == Key.Back && e.KeyModifiers == KeyModifiers.Meta) Delete();
        if (e.Key == Key.F5) Refresh_Click(sender, e);
    }

    private void OpenSelected()
    {
        if (Selected is [{ IsFolder: true } folder]) _ = Open(folder.Path);
    }

    // ---- Changing things -------------------------------------------------------------------

    private void Files_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Ui.RowOf(e.Source) is not { } row) return;
        if (!row.IsSelected) Files.SelectedItem = row.DataContext;
        var files = Selected;
        var items = new List<(string, Action?)>();
        if (files is [{ IsFolder: true }]) items.Add(("Open", OpenSelected));
        items.Add(("Save to Downloads", () => Save_Click(this, e)));
        items.Add(("Save to…", SaveTo));
        if (files.Count == 1) items.Add(("Rename", Rename));
        items.Add(("Delete", Delete));
        Ui.Menu([.. items]).ShowAt(row, true);
    }

    private async void NewFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (_sftp == null || await Ask.For(Window, "New folder", "Create") is not { } name) return;
        Change(r => r.MakeFolder(RemotePath.Join(_folder, name)), name);
    }

    private async void Rename()
    {
        if (Selected is not [var file]) return;
        int dot = file.IsFolder ? -1 : file.Name.LastIndexOf('.');
        if (await Ask.For(Window, $"Rename {file.Name}", "Rename", file.Name, dot > 0 ? dot : -1) is not { } name || name == file.Name) return;
        Change(r => r.Rename(file.Path, RemotePath.Join(RemotePath.Parent(file.Path), name)), name);
    }

    private async void Delete()
    {
        if (Selected is not { Count: > 0 } files) return;
        string what = files.Count == 1 ? files[0].Name : $"{files.Count} items";
        string more = files.Any(f => f.IsFolder && !f.IsLink) ? "Everything inside folders goes too. " : "";
        if (!await Ask.Confirm(Window, $"Delete {what}?", more + "It's deleted from the other computer straight away, without going to a trash folder first.", "Delete", danger: true)) return;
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
        if (name.Contains('/') || name is "." or "..") { await Ask.Tell(Window, "That name won't work", "A name can't contain a slash."); return; }
        string folder = _folder;
        var connection = _sftp!;
        try { await Task.Run(() => act(connection)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or RfbException)
        {
            if (!_closed) await Ask.Tell(Window, "That didn't work", e is RemoteFileException { Denied: true } ? "This login isn't allowed to change that."
                : e is SftpException ? "There may already be something with that name." : e.Message);
            return;
        }
        if (_closed || _folder != folder) return;
        await Open(folder);
        Files.SelectedItem = Files.Items.OfType<Row>().FirstOrDefault(r => r.File.Name == name);
    }

    // ---- Out -------------------------------------------------------------------------------

    private void Save_Click(object? sender, RoutedEventArgs e) =>
        SaveIn(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), "your Downloads folder");

    private async void SaveTo()
    {
        var chosen = await Window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Save here" });
        if (chosen is [var folder] && folder.TryGetLocalPath() is { } path) SaveIn(path, folder.Name);
    }

    private void SaveIn(string folder, string name)
    {
        var files = Selected;
        if (files.Count == 0) return;
        _ = Bar.Run("Connecting…", job =>
        {
            using var sftp = _connect();
            var all = FileCopy.Expand(sftp, files);
            job.Expect(all.Where(f => !f.File.IsFolder).Sum(f => f.File.Size));
            var saved = FileCopy.Save(sftp, all, folder, job.Progress, job.Cancel);
            return saved is [var one] ? $"Saved {Path.GetFileName(one)} to {name}." : $"Saved {saved.Count} items to {name}.";
        });
    }

    // ---- In --------------------------------------------------------------------------------

    private void OnDragOverFiles(object? sender, DragEventArgs e)
    {
        e.DragEffects = _folder.Length > 0 && Dropped(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDropFiles(object? sender, DragEventArgs e)
    {
        if (_folder.Length == 0 || Dropped(e) is not { Length: > 0 } paths) return;
        string folder = _folder;
        await Send(Bar, _connect, paths, _ => folder);
        if (!_closed && _folder == folder && Files.SelectedItems!.Count == 0) await Open(folder);
    }

    /// <summary>The files or folders being dragged.</summary>
    public static string[] Dropped(DragEventArgs e) => e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray() ?? [];

    /// <summary>Sends dropped files, showing progress in a bar.</summary>
    public static Task Send(TransferBar bar, Func<IRemoteFiles> connect, string[] paths, Func<IRemoteFiles, string> chooseFolder) =>
        bar.Run("Connecting…", job =>
        {
            using var sftp = connect();
            string folder = chooseFolder(sftp);
            job.Expect(FileCopy.Measure(paths));
            FileCopy.Upload(sftp, paths, folder, job.Progress, job.Cancel);
            string what = paths.Length == 1 ? Path.GetFileName(paths[0].TrimEnd('/')) : $"{paths.Length} items";
            string where = folder == RemotePath.Join(sftp.Home, "Desktop") ? "the remote desktop" : folder;
            return $"Copied {what} to {where}." + (folder == RemotePath.Join(sftp.Home, FileCopy.Fallback)
                ? " To use a Mac's desktop instead, allow full disk access for remote users in its Remote Login settings." : "");
        });
}
