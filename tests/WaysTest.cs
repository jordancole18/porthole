using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Porthole.Data;
using Porthole.Rfb;
using Porthole.UI;

namespace Porthole.Tests;

/// <summary>"ways": the home window's connection types, and the terminal and file windows, against test servers.</summary>
public static class WaysTest
{
    public static int Run()
    {
        int result = 1;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            string root = Directory.CreateTempSubdirectory("porthole-ways").FullName;
            try
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                Addresses();
                Home(root);
                Console.WriteLine("ok    Home shows each computer once, with its ways to connect");
                Terminal(root);
                Console.WriteLine("ok    Terminal window with files beside it");
                Ftp(root);
                Console.WriteLine("ok    FTP window");
                result = 0;
            }
            catch (Exception e) { Console.WriteLine("FAIL  " + e); }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static void Addresses()
    {
        string Show(string text, ConnectionType type) => Connection.Parse(text, type) is { } c ? $"{c.Type} {c.Username}@{c.Host}:{c.Port}" : "null";
        foreach (var (text, type, wanted) in new[]
        {
            ("192.168.1.5", ConnectionType.Vnc, "Vnc @192.168.1.5:5900"), ("pc:1", ConnectionType.Vnc, "Vnc @pc:5901"),
            ("jamie@box", ConnectionType.Ssh, "Ssh jamie@box:22"), ("box:2222", ConnectionType.Sftp, "Sftp @box:2222"),
            ("ssh://a@b:23/", ConnectionType.Vnc, "Ssh a@b:23"), ("ftp://files", ConnectionType.Vnc, "Ftp @files:21"),
            ("http://x", ConnectionType.Vnc, "null"), ("-oProxyCommand=x", ConnectionType.Ssh, "null"), ("a@-oX", ConnectionType.Ssh, "null"),
        }) Check(Show(text, type) == wanted, $"{text}: {Show(text, type)}");
    }

    private static void Home(string root)
    {
        var store = new ConnectionStore(Path.Combine(root, "home"));
        store.Upsert(new Connection { Name = "Mac", Host = "127.0.2.10", Username = "mac", EncryptedPassword = "x" });
        using var banner = new Banner("127.0.2.10", 22, "SSH-2.0-Test\r\n");
        using var ftp = new Banner("127.0.2.11", 21, "220 hi\r\n");
        using var ssh = new Banner("127.0.2.11", 22, "SSH-2.0-Test\r\n");
        var home = new MainWindow(store, new Settings { AutoScan = false }, "127.0.2.10-11") { ShowActivated = false };
        home.Show();
        Click(home, "Scan");
        Until(() => (string)((Button)home.FindName("Scan")).Content == "Scan" && Rows(home, "FoundList").Count == 1);
        Check(Rows(home, "SavedList") is ["Screen,Terminal,Files"], "a saved Mac also offers what the scan found: " + string.Join("|", Rows(home, "SavedList")));
        Check(Rows(home, "FoundList") is ["Terminal,Files,FTP"], "a found computer: " + string.Join("|", Rows(home, "FoundList")));
        var star = All<Button>((ListBox)home.FindName("FoundList")).First(b => (b.ToolTip as string) == "Save this computer");
        star.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(store.Items.Count(c => c.Host == "127.0.2.11") == 3 && Rows(home, "FoundList").Count == 0 && Rows(home, "SavedList").Count == 2, "saved with every way");
        Check(new ConnectionStore(Path.Combine(root, "home")).Items.Select(c => c.Type).Distinct().Count() == 4, "types are kept");

        var another = store.Items[0].Another(ConnectionType.Ssh);
        Check(another is { Host: "127.0.2.10", Port: 22, Username: "mac", EncryptedPassword: "x", Name: "Mac" }, "a new way starts with the same login");
        home.Close();

        static List<string> Rows(Window w, string list)
        {
            var box = (ListBox)w.FindName(list);
            box.UpdateLayout();
            return Enumerable.Range(0, box.Items.Count).Select(i => string.Join(",", All<Button>(box.ItemContainerGenerator.ContainerFromIndex(i))
                .Where(b => b.Content is StackPanel).Select(b => ((TextBlock)((StackPanel)b.Content).Children[1]).Text))).ToList();
        }
    }

    private static void Terminal(string root)
    {
        string files = Directory.CreateDirectory(Path.Combine(root, "files")).FullName;
        File.WriteAllText(Path.Combine(files, "here.txt"), "x");
        string typed = "";
        using var ssh = new TestSshServer { Folder = files };
        ssh.OnShell = t =>
        {
            typed += t;
            return t == "" ? "ready$ " : t.Contains('\x04') ? null : typed.EndsWith("flood\r") ? string.Concat(Enumerable.Range(0, 3000).Select(i => $"line {i}\r\n")) + "end$ " : t;
        };
        var store = new ConnectionStore(Path.Combine(root, "term"));
        Trust(ssh, store);
        store.Upsert(new Connection { Name = "Box", Host = "127.0.0.1", Port = 5999 });
        var c = new Connection { Type = ConnectionType.Ssh, Name = "Box", Host = "127.0.0.1", Port = ssh.Port, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret") };
        var w = new TerminalWindow(store, c) { ShowActivated = false };
        w.Show();
        var view = (TerminalView)w.FindName("View");
        var panel = (FilesPanel)w.FindName("Files");
        var list = (ListBox)panel.FindName("Files");
        string Shown() => TerminalTests.Shown(view.Screen);
        Until(() => Shown().Contains("ready$") && list.Items.Count == 1);
        Check(store.Items.Any(x => x.Type == ConnectionType.Ssh), "kept with the saved computer");
        Check(ssh.Size == $"{view.Screen.Columns}x{view.Screen.Rows}" && view.Screen.Columns > 60, "told the size: " + ssh.Size);

        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, view, "é"));
        Until(() => typed.EndsWith("é"));
        Check(TerminalView.CodeFor(Key.C, ModifierKeys.Control) == "\x03" && TerminalView.CodeFor(Key.Up, ModifierKeys.Control) == "\x1b[1;5A"
            && TerminalView.CodeFor(Key.B, ModifierKeys.Alt) == "\x1b" + "b" && TerminalView.CodeFor(Key.A, 0) == null, "key codes");
        view.PasteText("one\x1b[31m\x03\r\n");
        Until(() => typed.EndsWith("one[31m\r"));

        view.PasteText("flood\r");
        Until(() => Shown().EndsWith("end$"));
        Check(view.ScrollMaximum > 2900, "history: " + view.ScrollMaximum);
        view.ScrollPosition = 0;
        view.SelectAll();
        Check(view.SelectedText().Contains(string.Join(Environment.NewLine, Enumerable.Range(1, 2999).Select(i => $"line {i}"))), "every line is there, and can be copied");

        double before = view.ActualWidth;
        Click(w, "FilesToggle", b => b.IsChecked = false);
        Until(() => view.ActualWidth > before + 200 && ssh.Size == $"{view.Screen.Columns}x{view.Screen.Rows}");

        view.PasteText("bye");
        typeof(TerminalWindow).GetMethod("Send", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, ["\x04"]);
        Until(() => ((UIElement)w.FindName("EndedBar")).Visibility == Visibility.Visible);
        w.Close();

        var refused = new TerminalWindow(store, new Connection { Type = ConnectionType.Ssh, Host = "127.0.0.1", Port = 1, Username = "x" }) { ShowActivated = false };
        refused.Show();
        Until(() => ((UIElement)refused.FindName("Reconnect")).IsVisible);
        Check(((TextBlock)refused.FindName("OverlayText")).Text.Contains("isn't accepting SSH"), "says why");
        refused.Close();
    }

    private static void Ftp(string root)
    {
        string files = Directory.CreateDirectory(Path.Combine(root, "ftp")).FullName;
        Directory.CreateDirectory(Path.Combine(files, "inside", "deeper"));
        using var server = new TestFtpServer(files);
        var store = new ConnectionStore(Path.Combine(root, "ftpstore"));
        var w = new FilesWindow(store, new Connection
        {
            Type = ConnectionType.Ftp, Host = "127.0.0.1", Port = server.Port, Username = "me", EncryptedPassword = ConnectionStore.Protect("secret"), Fingerprint = "none",
        }) { ShowActivated = false };
        w.Show();
        var panel = (FilesPanel)w.FindName("Panel");
        var list = (ListBox)panel.FindName("Files");
        Until(() => list.Items.Count == 1);
        list.SelectedIndex = 0;
        typeof(FilesPanel).GetMethod("OpenSelected", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(panel, null);
        Until(() => ((TextBox)panel.FindName("FolderBox")).Text == "/inside" && list.Items.Count == 1);
        w.Close();
    }

    private static void Trust(TestSshServer ssh, ConnectionStore store)
    {
        using var sftp = new Sftp(new SshTunnel("127.0.0.1", ssh.Port, null, store.KnownHosts) { GetLogin = _ => new Credentials("mac", "secret"), TrustHost = (_, _) => true });
    }

    /// <summary>Greets whoever connects, for the scan to recognise.</summary>
    private sealed class Banner : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _l;
        public Banner(string address, int port, string text)
        {
            _l = new(System.Net.IPAddress.Parse(address), port);
            _l.Start();
            new Thread(() =>
            {
                try { while (true) { var c = _l.AcceptTcpClient(); c.GetStream().Write(System.Text.Encoding.ASCII.GetBytes(text)); } }
                catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException) { }
            }) { IsBackground = true }.Start();
        }
        public void Dispose() => _l.Stop();
    }

    private static void Click(Window w, string name, Action<ToggleButton>? first = null)
    {
        var button = (ButtonBase)w.FindName(name);
        if (button is ToggleButton t) first?.Invoke(t);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static IEnumerable<T> All<T>(DependencyObject? from) where T : UIElement
    {
        for (int i = 0; from != null && i < VisualTreeHelper.GetChildrenCount(from); i++)
        {
            var child = VisualTreeHelper.GetChild(from, i);
            if (child is T { IsVisible: true } match) yield return match;
            foreach (var x in All<T>(child)) yield return x;
        }
    }

    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }

    private static void Until(Func<bool> done, [System.Runtime.CompilerServices.CallerArgumentExpression("done")] string what = "")
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > 9000) throw new Exception("Timed out: " + what);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(5);
        }
    }
}
