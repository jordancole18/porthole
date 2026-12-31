using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Porthole.Data;
using Porthole.UI;

namespace Porthole.Tests;

/// <summary>"tour folder": saves a picture of every screen, using made-up computers. PORTHOLE_THEME picks light or dark.</summary>
public static class Tour
{
    public static int Run(string folder)
    {
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            string data = Directory.CreateTempSubdirectory("porthole-tour").FullName;
            try { Body(folder, data); }
            catch (Exception e) { Console.WriteLine("FAIL  " + e); }
            finally { Directory.Delete(data, true); }
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return 0;
    }

    private static void Body(string folder, string data)
    {
        string theme = Environment.GetEnvironmentVariable("PORTHOLE_THEME") ?? "auto";
        string Name(string s) => Path.Combine(folder, $"{theme}-{s}.png");
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var store = new ConnectionStore(data);

        var home = new MainWindow(store, new Settings { AutoScan = false }, "127.0.1.90-95") { ShowActivated = false };
        home.Show();
        Snap(home, Name("home-empty"));

        using var mac = new TestServer(System.Net.IPAddress.Parse("127.0.1.94"), 5900) { Version = "003.889", Security = [30], Width = 1920, Height = 1080, OnRequest = Picture };
        using var other = new TestServer(System.Net.IPAddress.Parse("127.0.1.95"), 5901);
        var studio = new Connection { Name = "Studio Mac", Host = "127.0.1.94", Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret"), LastUsed = DateTime.Now };
        store.Upsert(studio);
        store.Upsert(new Connection { Name = "Office PC", Host = "office-pc", LastUsed = DateTime.Now.AddDays(-3) });
        store.Upsert(new Connection { Name = "Workshop Pi with a rather long name that has to be cut off", Host = "10.0.0.31", Port = 5901, ViewOnly = true });
        store.Upsert(new Connection { Type = ConnectionType.Ssh, Name = "Studio Mac", Host = "127.0.1.94", Username = "mac" });
        store.Upsert(new Connection { Type = ConnectionType.Sftp, Name = "Studio Mac", Host = "127.0.1.94", Username = "mac" });
        store.Upsert(new Connection { Type = ConnectionType.Ssh, Name = "Web server", Host = "web.example.com", Username = "deploy", LastUsed = DateTime.Now.AddDays(-1) });
        store.Upsert(new Connection { Type = ConnectionType.Ftp, Name = "Web server", Host = "web.example.com", Username = "deploy" });
        ((Button)home.FindName("Scan")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => ((ListBox)home.FindName("FoundList")).Items.Count == 1 && (string)((Button)home.FindName("Scan")).Content == "Scan");
        ((ListBox)home.FindName("SavedList")).SelectedIndex = 1;
        Snap(home, Name("home"));
        Popup(home, "SettingsPanel", Name("settings"));
        home.Close();

        var session = new SessionWindow(store, studio) { ShowActivated = false };
        session.Show();
        Wait(() => ((UIElement)session.FindName("Overlay")).Visibility == Visibility.Collapsed && ((UIElement)session.FindName("Security")).IsVisible);
        Snap(session, Name("session"));
        ((Button)session.FindName("ViewButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Popup(session, "ViewPanel", Name("picture-settings"));
        Popup(session, "SecurityPanel", Name("security"));
        session.Width = 500;
        Snap(session, Name("session-narrow"));
        session.Close();

        var failed = new SessionWindow(store, new Connection { Name = "Office PC", Host = "127.0.1.93" }) { ShowActivated = false };
        failed.Show();
        Snap(failed, Name("connecting"), 0);
        Wait(() => ((UIElement)failed.FindName("Reconnect")).IsVisible);
        Snap(failed, Name("failed"));
        failed.Close();

        Dialog(new SignInWindow("Studio Mac", true, "jamie", null, "Login failed. Check the password."), Name("sign-in"));
        Dialog(new EditWindow(store, new Connection { Name = "Studio Mac", Host = "192.168.1.20", Username = "jamie", Ssh = true }), Name("edit"));
        Dialog(new EditWindow(store, new Connection { Type = ConnectionType.Ssh }), Name("edit-terminal"));
        Terminal(data, store, Name);
        var owner = new Window { Width = 10, Height = 10, ShowActivated = false };
        owner.Show();
        var ask = (Window)Activator.CreateInstance(typeof(Ask), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [owner, "First encrypted connection", "Porthole hasn't used SSH with this computer before. If you want to be sure it's the right one, compare this fingerprint with the one it shows."], null)!;
        ((TextBox)ask.FindName("Code")).Text = "SHA256:e7r4U83x4NyyKYqxavMsyDpOxFEv2UcNGzxue8sY7aQ";
        ((UIElement)ask.FindName("CodePanel")).Visibility = Visibility.Visible;
        ((Button)ask.FindName("Yes")).Content = "Trust and connect";
        ((Button)ask.FindName("Yes")).Style = (Style)ask.FindResource("Primary");
        Dialog(ask, Name("ask"));
        owner.Close();
    }

    private static void Terminal(string data, ConnectionStore store, Func<string, string> name)
    {
        string files = Directory.CreateDirectory(Path.Combine(data, "files")).FullName;
        foreach (string d in new[] { "Desktop", "Documents", "Projects", "Pictures" }) Directory.CreateDirectory(Path.Combine(files, d));
        File.WriteAllText(Path.Combine(files, "notes.txt"), new string('x', 4200));
        File.WriteAllText(Path.Combine(files, "a rather long file name that has to be cut off.pdf"), new string('x', 90000));
        using var ssh = new TestSshServer
        {
            Folder = files,
            OnShell = t => t == "" ? "Last login: Tue Dec 30 09:12:44\r\n\x1b[1;32mmac@studio\x1b[0m:\x1b[1;34m~\x1b[0m$ ls -l\r\ntotal 192\r\ndrwxr-xr-x  3 mac  staff     96 Dec 28 11:02 \x1b[34mDesktop\x1b[0m\r\n"
                + "-rw-r--r--  1 mac  staff   4200 Dec 30 08:41 notes.txt\r\n\x1b[31mred \x1b[33myellow \x1b[36mcyan \x1b[7m inverse \x1b[0m \x1b[4munderline\x1b[0m 日本語 ✓ 😀\r\n┌──────┬──────┐\r\n│ box  │ art  │\r\n└──────┴──────┘\r\n"
                + "\x1b[1;32mmac@studio\x1b[0m:\x1b[1;34m~\x1b[0m$ " : t,
        };
        using (var trust = new Porthole.Rfb.SshTunnel("127.0.0.1", ssh.Port, null, store.KnownHosts)
            { GetLogin = _ => new Porthole.Rfb.Credentials("mac", "secret"), TrustHost = (_, _) => true }) new Porthole.Rfb.Sftp(trust).Dispose();
        var c = new Connection { Type = ConnectionType.Ssh, Name = "Studio Mac", Host = "127.0.0.1", Port = ssh.Port, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret") };
        var w = new TerminalWindow(store, c) { ShowActivated = false };
        w.Show();
        Wait(() => ((UIElement)w.FindName("Overlay")).Visibility == Visibility.Collapsed && ((ListBox)((FilesPanel)w.FindName("Files")).FindName("Files")).Items.Count == 6);
        Snap(w, name("terminal"));
        w.Close();
        var f = new FilesWindow(store, new Connection { Type = ConnectionType.Sftp, Name = "Studio Mac", Host = "127.0.0.1", Port = ssh.Port, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret") }) { ShowActivated = false };
        f.Show();
        Wait(() => ((ListBox)((FilesPanel)f.FindName("Panel")).FindName("Files")).Items.Count == 6);
        Snap(f, name("files"));
        f.Close();
    }

    private static bool Picture(Session s, int step)
    {
        Program.Pattern(s.Fb, 1);
        s.Send(s.ZrleRect(0, 0, s.Fb.Width, s.Fb.Height, true));
        return false;
    }

    private static void Dialog(Window w, string path)
    {
        w.ShowActivated = false;
        w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Show();
        Snap(w, path);
        w.Close();
    }

    private static void Popup(Window w, string name, string path)
    {
        var popup = (Popup)w.FindName(name);
        popup.IsOpen = true;
        Pause(200);
        Save((FrameworkElement)popup.Child, path);
        popup.IsOpen = false;
    }

    private static void Snap(Window w, string path, int wait = 300)
    {
        Pause(wait);
        Save((FrameworkElement)w.Content, path);
    }

    private static void Save(FrameworkElement e, string path)
    {
        var visual = new DrawingVisual();
        double width = e.ActualWidth + e.Margin.Left + e.Margin.Right, height = e.ActualHeight + e.Margin.Top + e.Margin.Bottom;
        using (var d = visual.RenderOpen())
        {
            d.DrawRectangle((Brush)Application.Current.Resources["Bg"], null, new Rect(0, 0, width, height));
            d.DrawRectangle(new VisualBrush(e) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(e.Margin.Left, e.Margin.Top, e.ActualWidth, e.ActualHeight));
        }
        var image = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }

    private static void Pause(int ms)
    {
        var until = DateTime.Now.AddMilliseconds(ms);
        Wait(() => DateTime.Now >= until);
    }

    private static void Wait(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > 8000) throw new Exception("Timed out.");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(5);
        }
    }
}
