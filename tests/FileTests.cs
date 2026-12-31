using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Porthole.Data;
using Porthole.Rfb;
using Porthole.UI;

namespace Porthole.Tests;

/// <summary>"files": copying both ways through ssh.exe and the sftp-server that comes with Git.</summary>
public static class FileTests
{
    public static int Run()
    {
        if (!File.Exists(TestSshServer.SftpServer)) { Console.WriteLine("SKIP  File copying: needs Git for Windows"); return 0; }
        int result = 1;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            string root = Directory.CreateTempSubdirectory("porthole files ").FullName;
            try { Body(root); Console.WriteLine("ok    File copying"); result = 0; }
            catch (Exception e) { Console.WriteLine("FAIL  File copying\n      " + e); }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static void Body(string root)
    {
        foreach (var (name, safe) in new[]
        {
            ("..\\..\\evil.txt", ".._.._evil.txt"), ("C:\\x", "C__x"), ("a:b", "a_b"), ("CON.txt", "_CON.txt"), ("com1", "_com1"),
            ("dots...", "dots"), ("...", "_"), ("ok name.txt", "ok name.txt"), ("cafe\u0301", "caf\u00e9"), ("a\nb", "a_b"),
        }) Check(FileCopy.SafeName(name) == safe, $"{name} -> {FileCopy.SafeName(name)}");

        string home = Path.Combine(root, "home"), mine = Path.Combine(root, "mine"), back = Path.Combine(root, "back"), dropped = Path.Combine(root, "dropped");
        foreach (string d in new[] { home, mine, back, dropped }) Directory.CreateDirectory(d);
        Directory.CreateDirectory(Path.Combine(mine, "folder", "inner", "empty"));
        var big = RandomNumberGenerator.GetBytes(20_000_003);
        File.WriteAllBytes(Path.Combine(mine, "big.bin"), big);
        File.WriteAllText(Path.Combine(mine, "folder", "é ünï.txt"), "hello");
        File.WriteAllText(Path.Combine(mine, "folder", "inner", "zero"), "");
        string[] paths = [Path.Combine(mine, "big.bin"), Path.Combine(mine, "folder")];

        using var ssh = new TestSshServer { Folder = home };
        IRemoteFiles Connect() => new Sftp(new SshTunnel("127.0.0.1", ssh.Port, null, Path.Combine(root, "known_hosts"))
            { GetLogin = _ => new Credentials("mac", "secret"), TrustHost = (_, _) => true });

        using (var sftp = Connect())
        {
            Check(FileCopy.DropFolder(sftp) == sftp.Home + "/Porthole", "no desktop: uses ~/Porthole");
            Directory.Delete(Path.Combine(home, "Porthole"));
            Directory.CreateDirectory(Path.Combine(home, "Desktop"));
            string desk = FileCopy.DropFolder(sftp);
            Check(desk == sftp.Home + "/Desktop" && Directory.GetFileSystemEntries(Path.Combine(home, "Desktop")).Length == 0, "desktop, and no probe left");

            var clock = System.Diagnostics.Stopwatch.StartNew();
            long moved = 0;
            FileCopy.Upload(sftp, paths, desk, (_, n) => moved += n, default);
            Console.WriteLine($"      sent {moved / 1e6:0.0} MB in {clock.ElapsedMilliseconds} ms");
            Check(moved == FileCopy.Measure(paths), "progress adds up");
            Same(mine, Path.Combine(home, "Desktop"));
            FileCopy.Upload(sftp, paths, desk, (_, _) => { }, default);
            Check(File.Exists(Path.Combine(home, "Desktop", "big 2.bin")) && Directory.Exists(Path.Combine(home, "Desktop", "folder 2", "inner")), "never replaces");
            Directory.Delete(Path.Combine(home, "Desktop", "folder 2"), true);
            File.Delete(Path.Combine(home, "Desktop", "big 2.bin"));

            var stop = new CancellationTokenSource();
            long seen = 0;
            try { FileCopy.Upload(sftp, [paths[0]], sftp.Home, (_, n) => { if ((seen += n) > 3_000_000) stop.Cancel(); }, stop.Token); Check(false, "cancel"); }
            catch (OperationCanceledException) { }
            Check(!File.Exists(Path.Combine(home, "big.bin")), "a cancelled file is removed");

            clock.Restart();
            var all = FileCopy.Expand(sftp, sftp.List(desk));
            FileCopy.Save(sftp, all, back, (_, _) => { }, default);
            Console.WriteLine($"      fetched it in {clock.ElapsedMilliseconds} ms");
            Same(mine, back);
            var again = FileCopy.Save(sftp, all, back, (_, _) => { }, default);
            Check(again.Any(p => p.EndsWith("big 2.bin")) && again.Any(p => p.EndsWith("folder 2")), "never replaces here either");

            // Hand the dragged files to Windows' own folder code, as a real drop would.
            string? problem = null;
            var data = new VirtualFiles(sftp, sftp.List(desk), m => problem = m);
            ShellDrop(data, dropped);
            Until(() => problem != null || File.Exists(Path.Combine(dropped, "big.bin")) && new FileInfo(Path.Combine(dropped, "big.bin")).Length == big.Length
                && File.Exists(Path.Combine(dropped, "folder", "inner", "zero")));
            Check(problem == null, "shell drop: " + problem);
            Until(() => { try { Same(mine, dropped); return true; } catch (Exception) { return false; } });
            try { sftp.List("/no/such/folder"); Check(false, "missing folder"); } catch (RemoteFileException e) { Check(e.NotFound, "not found"); }
        }

        // The windows: sign in once through the session, drop a file on the picture, then browse.
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        using var vnc = new TestServer
        {
            Security = [30], Version = "003.889", Width = 64, Height = 48,
            OnRequest = (s, _) => { s.Send(s.ZrleRect(0, 0, 64, 48, true)); return false; }
        };
        var store = new ConnectionStore(root); // the key was accepted above
        var connection = new Connection
        {
            Host = "127.0.0.1", Port = vnc.Port, SshPort = ssh.Port, Ssh = true, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret"),
        };
        var window = new SessionWindow(store, connection) { ShowActivated = false };
        window.Show();
        var overlay = (UIElement)window.FindName("Overlay");
        var status = (TextBlock)window.FindName("SecurityText");
        Until(() => overlay.Visibility == Visibility.Collapsed && status.Text.Contains("Encrypted (SSH)"));
        var encrypt = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("Encrypt");
        foreach (bool on in new[] { false, true })
        {
            encrypt.IsChecked = on;
            encrypt.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Until(() => overlay.Visibility == Visibility.Collapsed && status.Text == (on ? "Encrypted (SSH)" : "Not encrypted"));
        }
        Console.WriteLine("      Encrypt turns off and on, using the Mac login for SSH");

        File.WriteAllText(Path.Combine(root, "note.txt"), "dropped");
        var bar = (TransferBar)window.FindName("Bar");
        var open = (Func<IRemoteFiles>)Delegate.CreateDelegate(typeof(Func<IRemoteFiles>), window, "OpenSftp");
        _ = FilesPanel.Send(bar, open, [Path.Combine(root, "note.txt")], FileCopy.DropFolder);
        Until(() => !bar.Busy);
        string said = ((TextBlock)bar.FindName("Message")).Text;
        Check(said == "Copied note.txt to the remote desktop." && File.Exists(Path.Combine(home, "Desktop", "note.txt")), said);

        ((Button)window.FindName("Files")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var files = window.OwnedWindows.OfType<FilesWindow>().Single();
        var list = (ListBox)((FilesPanel)files.FindName("Panel")).FindName("Files");
        Until(() => list.Items.Count > 0);
        Check(((FilesPanel.Row)list.Items[0]).File.Name == "Desktop", "home folder is listed");
        if (Environment.GetCommandLineArgs().Skip(2).FirstOrDefault() is { } folder)
        {
            Snap(window, Path.Combine(folder, "session.png"));
            Snap(files, Path.Combine(folder, "files.png"));
            var edit = new EditWindow(store, connection);
            edit.Show();
            Snap(edit, Path.Combine(folder, "edit.png"));
            edit.Close();
        }
        window.Close();
        Check(ssh.Error == null && vnc.Error == null, $"{ssh.Error} {vnc.Error}");
    }

    private static void Snap(Window w, string path)
    {
        var until = DateTime.Now.AddMilliseconds(300);
        Until(() => DateTime.Now > until);
        var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        image.Render(w);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }

    private static void Same(string a, string b)
    {
        string[] Tree(string d) => Directory.GetFileSystemEntries(d, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(d, p)).Order(StringComparer.Ordinal).ToArray();
        string[] x = Tree(a), y = Tree(b);
        Check(x.SequenceEqual(y), $"same names: {string.Join("|", x)} / {string.Join("|", y)}");
        foreach (string f in x.Where(f => File.Exists(Path.Combine(a, f))))
            Check(File.ReadAllBytes(Path.Combine(a, f)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(b, f))), "same bytes: " + f);
    }

    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }

    private static void Until(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > 10000) throw new Exception("Timed out.");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(5);
        }
    }

    // ---- The shell's side of a drop --------------------------------------------------------

    private static void ShellDrop(System.Runtime.InteropServices.ComTypes.IDataObject data, string folder)
    {
        var itemId = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        SHCreateItemFromParsingName(folder, null, ref itemId, out var item);
        var handler = new Guid("3981e225-f559-11d3-8e3a-00c04f6837d5"); // BHID_SFViewObject
        var targetId = typeof(IDropTarget).GUID;
        item.BindToHandler(null, ref handler, ref targetId, out object o);
        var target = (IDropTarget)o;
        int effect = 1;
        target.DragEnter(data, 1, 0, ref effect);
        Check((effect & 1) != 0, "Windows accepts the drag as a copy, effect " + effect);
        target.Drop(data, 0, 0, ref effect);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IBindCtx? context, ref Guid handler, ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        void DragEnter(System.Runtime.InteropServices.ComTypes.IDataObject data, int keys, long point, ref int effect);
        void DragOver(int keys, long point, ref int effect);
        void DragLeave();
        void Drop(System.Runtime.InteropServices.ComTypes.IDataObject data, int keys, long point, ref int effect);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IBindCtx? context, ref Guid id, out IShellItem item);
}
