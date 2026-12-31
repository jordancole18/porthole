using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Porthole.Data;
using Porthole.Rfb;
using Porthole.UI;

namespace Porthole.Tests;

/// <summary>Uses the app's windows as a person would, with real mouse and key events. Give a folder to keep pictures of them.</summary>
public static class UiTests
{
    private static string? _pictures;
    private static int _result = 1;

    [STAThread]
    public static int Main(string[] args)
    {
        if (SshTunnel.AnswerIfAsked(args, out int code)) return code;
        _pictures = args.FirstOrDefault() is "-" ? null : args.FirstOrDefault();
        string? only = args.ElementAtOrDefault(1);
        if (_pictures != null) Directory.CreateDirectory(_pictures);
        string root = Directory.CreateTempSubdirectory("porthole-ui").FullName;
        Environment.SetEnvironmentVariable("PORTHOLE_DATA", Path.Combine(root, "app"));
        var settings = Settings.Load();
        settings.AutoScan = false;
        settings.Save();
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont()
            .AfterSetup(_ => Dispatcher.UIThread.Post(async () =>
            {
                await Run(root, only);
                Environment.Exit(_result); // whatever is still open
            })).StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
        return _result;
    }

    private static async Task Run(string root, string? only)
    {
        int failed = 0;
        async Task Test(string name, Func<string, Task> body)
        {
            if (only != null && only != name) return;
            try
            {
                await body(Path.Combine(root, name.Replace(" ", "")));
                Console.WriteLine("ok    " + name);
            }
            catch (Exception e) { failed++; Console.WriteLine($"FAIL  {name}\n      {e}"); }
            foreach (var w in App.Windows.ToList()) w.Close();
        }
        await Test("Home", Home);
        await Test("Screen", Screen);
        await Test("Sign in", SignIn);
        await Test("Terminal", Terminal);
        await Test("Files", Files);
        await Test("Dialogs", Dialogs);
        try { Directory.Delete(root, true); } catch (IOException) { }
        _result = failed == 0 ? 0 : 1;
    }

    private static async Task Home(string data)
    {
        var store = new ConnectionStore(data);
        var home = new MainWindow(store, Settings.Load(data), "127.0.0.81-82");
        home.Show();
        await Snap(home, "home-empty");
        store.Upsert(new Connection { Name = "Studio Mac", Host = "127.0.0.81", Username = "mac", EncryptedPassword = "x", LastUsed = DateTime.Now });
        store.Upsert(new Connection { Name = "Office PC", Host = "office-pc", LastUsed = DateTime.Now.AddDays(-3) });
        store.Upsert(new Connection { Name = "Workshop Pi with a rather long name that has to be cut off", Host = "10.0.0.31", Port = 5901 });
        store.Upsert(new Connection { Type = ConnectionType.Ssh, Name = "Web server", Host = "web.example.com", Username = "deploy", LastUsed = DateTime.Now.AddDays(-1) });
        store.Upsert(new Connection { Type = ConnectionType.Ftp, Name = "Web server", Host = "web.example.com", Username = "deploy" });
        using var one = new TestServer(System.Net.IPAddress.Parse("127.0.0.81"), 5900);
        using var two = new TestServer(System.Net.IPAddress.Parse("127.0.0.82"), 5901);
        var found = Get<ListBox>(home, "FoundList");
        // It scans as it opens, before the servers above exist; then again.
        await Until(() => Equals(Get<Button>(home, "Scan").Content, "Scan"));
        await Pause(150); // the list has just grown, moving the button
        Click(home, Get<Button>(home, "Scan"));
        await Until(() => found.ItemCount == 1 && Equals(Get<Button>(home, "Scan").Content, "Scan"));
        await Snap(home, "home");
        await Pause(150);
        Click(home, All<Button>(found).First());
        await Until(() => found.ItemCount == 0 && store.Items.Any(c => c.Host == "127.0.0.82"));

        await Snap(home, "settings", () => Click(home, Get<Button>(home, "SettingsButton")));
        Get<Button>(home, "SettingsButton").Flyout!.Hide();
        foreach (var (theme, color) in new[] { ("dark", "#ff1a1b1d"), ("light", "#fff5f6f7") })
        {
            var choice = Get<StackPanel>(home, "Themes").Children.OfType<RadioButton>().Single(r => Equals(r.Tag, theme));
            await Pause(300);
            Click(home, Get<Button>(home, "SettingsButton"));
            await Until(() => choice.IsEffectivelyVisible && choice.Bounds.Width > 0);
            await Pause(100);
            Click((Window?)null, choice);
            await Pause(50);
            Check(home.Background!.ToString() == color && Settings.Load(data).Theme == theme, $"{theme}: {home.Background}");
            home.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await Snap(home, "home-" + theme);
        }
        ((App)Application.Current!).ApplyTheme(Environment.GetEnvironmentVariable("THEME") ?? "dark");
    }

    private static async Task Screen(string data)
    {
        using var server = new TestServer
        {
            Security = [30], Version = "003.889", Width = 800, Height = 600,
            OnRequest = (s, _) =>
            {
                for (int y = 0; y < 600; y++) for (int x = 0; x < 800; x++) s.Fb.Pixels[y * 800 + x] = x < 400 ? 0xFF0000 : 0x0000FF;
                var arrow = new byte[16 * 16 * (s.Reduced ? 2 : 4) + 32];
                Array.Fill(arrow, (byte)0xFF);
                s.Send([.. Session.Header(3, 4, 16, 16, -239), .. arrow], s.ZrleRect(0, 0, 800, 600, true));
                return false;
            },
        };
        var c = new Connection { Name = "Studio Mac", Host = "127.0.0.1", Port = server.Port, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret"), ShareClipboard = true };
        var w = new SessionWindow(new ConnectionStore(data), c);
        w.Show();
        var picture = Get<Image>(w, "Picture");
        await Until(() => picture.Source != null && !Get<Border>(w, "Overlay").IsVisible, () => $"{Get<TextBlock>(w, "OverlayText").Text} {server.Error}");
        await Pause(200);
        await Snap(w, "session");
        var middle = picture.TranslatePoint(new Point(picture.Bounds.Width / 2, picture.Bounds.Height / 2), w)!.Value;
        using (var frame = w.CaptureRenderedFrame()!)
        {
            Check(Pixel(frame, middle - new Point(100, 0)) is (> 240, < 10, < 10) && Pixel(frame, middle + new Point(100, 0)) is (< 10, < 10, > 240), "colours");
        }

        int from = Mark();
        w.MouseMove(middle);
        w.MouseDown(middle, MouseButton.Left);
        w.MouseUp(middle, MouseButton.Left);
        w.MouseDown(middle, MouseButton.Right);
        w.MouseUp(middle, MouseButton.Right);
        w.MouseWheel(middle, new Vector(0, 0.5));
        w.MouseWheel(middle, new Vector(0, 0.5));
        w.MouseWheel(middle, new Vector(0, -1));
        await Until(() => Buttons(from) == "1,0,4,0,8,0,16,0", () => Buttons(from));
        lock (server.Input)
        {
            byte[] m = server.Input.Skip(from).First(x => x[0] == 5);
            Check(Math.Abs((m[2] << 8 | m[3]) - 400) < 4 && Math.Abs((m[4] << 8 | m[5]) - 300) < 4, "position");
        }

        // A key goes through as typed; Command becomes the other Mac's Command, and a shortcut never leaves its key stuck.
        from = Mark();
        w.KeyPress(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        w.KeyPress(Key.H, RawInputModifiers.Shift, PhysicalKey.H, "H");
        w.KeyRelease(Key.H, RawInputModifiers.Shift, PhysicalKey.H, "H");
        w.KeyRelease(Key.LeftShift, RawInputModifiers.None, PhysicalKey.ShiftLeft, null);
        w.KeyPress(Key.LWin, RawInputModifiers.Meta, PhysicalKey.MetaLeft, null);
        w.KeyPress(Key.C, RawInputModifiers.Meta, PhysicalKey.C, "c");
        w.KeyRelease(Key.LWin, RawInputModifiers.None, PhysicalKey.MetaLeft, null);
        w.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
        w.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
        const string wanted = "+FFE1 +0048 -0048 -FFE1 +FFE9 +0063 -0063 -FFE9 +FF09 -FF09";
        await Until(() => Keys(from) == wanted, () => Keys(from));

        from = Mark();
        var menu = (MenuFlyout)Get<Button>(w, "SendKeys").Flyout!;
        ((MenuItem)menu.Items[0]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Until(() => Keys(from) == "+FFE9 +FF09 -FF09 -FFE9", () => Keys(from));

        await Snap(w, "session-picture", () => Click(w, Get<Button>(w, "ViewButton")));
        w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Snap(w, "session-security", () => Click(w, Get<Button>(w, "Security")));
        Get<Button>(w, "Security").Flyout!.Hide();

        w.WindowState = WindowState.FullScreen;
        await Until(() => !Get<Border>(w, "Toolbar").IsVisible);
        w.MouseMove(new Point(300, 1));
        await Until(() => Get<Border>(w, "Toolbar").IsVisible);
        w.WindowState = WindowState.Normal;
        w.Close();

        var failed = new SessionWindow(new ConnectionStore(data), new Connection { Name = "Office PC", Host = "127.0.0.1", Port = 1 });
        failed.Show();
        await Until(() => Get<Button>(failed, "Reconnect").IsVisible);
        await Snap(failed, "failed");

        int Mark() { lock (server.Input) return server.Input.Count; }
        string Keys(int after)
        {
            lock (server.Input) return string.Join(" ", server.Input.Skip(after).Where(m => m[0] == 4).Select(m => (m[1] == 1 ? "+" : "-") + Convert.ToHexString(m, 6, 2)));
        }
        string Buttons(int after)
        {
            var list = new List<int> { 0 };
            lock (server.Input)
                foreach (var m in server.Input.Skip(after).Where(m => m[0] == 5))
                    if (list[^1] != m[1]) list.Add(m[1]);
            return string.Join(",", list.Skip(1));
        }
    }

    private static async Task SignIn(string data)
    {
        using var server = new TestServer { Security = [30], Version = "003.889", Width = 64, Height = 48, OnRequest = (s, _) => { s.Send(s.ZrleRect(0, 0, 64, 48, true)); return false; } };
        var store = new ConnectionStore(data);
        var c = new Connection { Host = "127.0.0.1", Port = server.Port };
        var w = new SessionWindow(store, c);
        w.Show();
        foreach (string password in new[] { "wrong", "secret" })
        {
            await Until(() => Dialog() != null);
            var d = Dialog()!;
            Check(Get<Border>(d, "ProblemPanel").IsVisible == (password == "secret"), "says why it asks again");
            if (password == "secret") await Snap(d, "sign-in");
            Get<TextBox>(d, "UsernameBox").Text = "mac";
            Get<TextBox>(d, "PasswordBox").Text = password;
            d.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            await Until(() => Dialog() != d);
        }
        await Until(() => !Get<Border>(w, "Overlay").IsVisible);
        w.Close();
        var saved = new ConnectionStore(data).Items.Single();
        Check(ConnectionStore.Unprotect(saved.EncryptedPassword) == "secret", "the working login is saved");
        w = new SessionWindow(store, saved);
        w.Show();
        await Until(() => !Get<Border>(w, "Overlay").IsVisible || Dialog() != null);
        Check(Dialog() == null, "the next time doesn't ask");

        static SignInWindow? Dialog() => App.Windows.OfType<SignInWindow>().FirstOrDefault(d => d.IsVisible);
    }

    private static async Task Terminal(string data)
    {
        string files = MakeFiles(data), typed = "";
        using var ssh = new TestSshServer { Folder = files };
        ssh.OnShell = t =>
        {
            typed += t;
            return t.Contains('\x04') ? null : typed.EndsWith("flood\r") ? string.Concat(Enumerable.Range(0, 3000).Select(i => $"line {i}\r\n")) + "end$ " : t != "" ? t
                : "Last login: Tue Dec 30 09:12:44\r\n\x1b[1;32mmac@studio\x1b[0m:\x1b[1;34m~\x1b[0m$ ls -l\r\ntotal 192\r\ndrwxr-xr-x  3 mac  staff     96 Dec 28 11:02 \x1b[34mDesktop\x1b[0m\r\n"
                + "-rw-r--r--  1 mac  staff   4200 Dec 30 08:41 notes.txt\r\n\x1b[31mred \x1b[33myellow \x1b[36mcyan \x1b[7m inverse \x1b[0m \x1b[4munderline\x1b[0m 日本語 ✓ 😀\r\n┌──────┬──────┐\r\n│ box  │ art  │\r\n└──────┴──────┘\r\n"
                + "\x1b[1;32mmac@studio\x1b[0m:\x1b[1;34m~\x1b[0m$ ";
        };
        var store = new ConnectionStore(data);
        await Trust(ssh, store);
        var w = new TerminalWindow(store, new Connection { Type = ConnectionType.Ssh, Name = "Studio Mac", Host = "127.0.0.1", Port = ssh.Port, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret") });
        w.Show();
        var view = Get<TerminalView>(w, "View");
        var list = Get<ListBox>(Get<FilesPanel>(w, "Files"), "Files");
        await Until(() => Shown().EndsWith("~$") && list.ItemCount == 6, () => $"{Get<TextBlock>(w, "OverlayText").Text} {list.ItemCount} {Shown()} {ssh.Error}");
        Check(ssh.Size == $"{view.Screen.Columns}x{view.Screen.Rows}" && view.Screen.Columns > 60, "told the size: " + ssh.Size);
        await Snap(w, "terminal");

        view.Focus();
        w.KeyTextInput("é");
        w.KeyPress(Key.Up, RawInputModifiers.Control, PhysicalKey.ArrowUp, null);
        w.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
        await Until(() => typed.EndsWith("é\x1b[1;5A\x03"), () => typed);
        await view.PasteText("one\x1b[31m\x03\n");
        await Until(() => typed.EndsWith("one[31m\r"));
        await view.PasteText("flood\r");
        await Until(() => Shown().EndsWith("end$"));
        view.ScrollPosition = 0;
        w.KeyPress(Key.A, RawInputModifiers.Meta, PhysicalKey.A, "a");
        w.KeyPress(Key.C, RawInputModifiers.Meta, PhysicalKey.C, "c");
        await Pause(100);
        string? copied = await w.Clipboard!.TryGetTextAsync();

        Check(copied?.Contains(string.Join(Environment.NewLine, Enumerable.Range(5, 2995).Select(i => $"line {i}"))) == true, $"every line is there, and can be copied.");

        double before = view.Bounds.Width;
        Click(w, Get<ToggleButton>(w, "FilesToggle"));
        await Until(() => view.Bounds.Width > before + 200 && ssh.Size == $"{view.Screen.Columns}x{view.Screen.Rows}", () => $"{before} {view.Bounds.Width} {ssh.Size}");
        view.Focus();
        w.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        await Until(() => Get<Border>(w, "EndedBar").IsVisible);

        string Shown() => string.Join("\n", Enumerable.Range(0, view.Screen.LineCount).Select(i => view.Screen.LineAt(i).Text().TrimEnd())).TrimEnd();
    }

    private static async Task Files(string data)
    {
        using var ssh = new TestSshServer { Folder = MakeFiles(data) };
        var store = new ConnectionStore(data);
        await Trust(ssh, store);
        var w = new FilesWindow(store, new Connection { Type = ConnectionType.Sftp, Name = "Studio Mac", Host = "127.0.0.1", Port = ssh.Port, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret") });
        w.Show();
        var panel = Get<FilesPanel>(w, "Panel");
        var list = Get<ListBox>(panel, "Files");
        await Until(() => list.ItemCount == 6, () => Get<TextBlock>(panel, "Note").Text ?? "");
        await Pause(100);
        var row = list.ContainerFromIndex(0)!;
        var at = row.TranslatePoint(new Point(60, 10), w)!.Value;
        w.MouseDown(at, MouseButton.Left); w.MouseUp(at, MouseButton.Left);
        await Snap(w, "files");
        w.MouseDown(at, MouseButton.Right); w.MouseUp(at, MouseButton.Right);
        await Snap(w, "files-menu");
        w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        string folder = Get<TextBox>(panel, "FolderBox").Text!;
        w.MouseDown(at, MouseButton.Left); w.MouseUp(at, MouseButton.Left);
        w.MouseDown(at, MouseButton.Left); w.MouseUp(at, MouseButton.Left);
        await Until(() => Get<TextBox>(panel, "FolderBox").Text == folder.TrimEnd('/') + "/Desktop" && list.ItemCount == 0, () => Get<TextBox>(panel, "FolderBox").Text!);

        string send = Path.Combine(data, "sent.txt");
        File.WriteAllText(send, "hello");
        await FilesPanel.Send(Get<TransferBar>(panel, "Bar"), () => new Sftp(Tunnel(ssh, store)), [send], s => s.Home);
        Check(File.ReadAllText(Path.Combine(ssh.Folder!, "sent.txt")) == "hello", "sent");
    }

    private static async Task Dialogs(string data)
    {
        var store = new ConnectionStore(data);
        var owner = new Window { Width = 700, Height = 760 };
        owner.Show();
        var edit = new EditWindow(store, new Connection { Name = "Studio Mac", Host = "192.168.1.20", Username = "jamie", Ssh = true });
        var done = edit.ShowDialog<bool>(owner);
        await Snap(edit, "edit");
        edit.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Check(await done && store.Items.Count == 1, "saved");

        var ask = Login.TrustSsh(owner, "SHA256:e7r4U83x4NyyKYqxavMsyDpOxFEv2UcNGzxue8sY7aQ", true);
        var w = App.Windows.OfType<Ask>().Single();
        await Snap(w, "ask");
        w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Check(!await ask, "Escape says no");
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private static string MakeFiles(string data)
    {
        string files = Directory.CreateDirectory(Path.Combine(data, "files")).FullName;
        foreach (string d in new[] { "Desktop", "Documents", "Projects", "Pictures" }) Directory.CreateDirectory(Path.Combine(files, d));
        File.WriteAllText(Path.Combine(files, "notes.txt"), new string('x', 4200));
        File.WriteAllText(Path.Combine(files, "a rather long file name that has to be cut off.pdf"), new string('x', 90000));
        return files;
    }

    private static SshTunnel Tunnel(TestSshServer ssh, ConnectionStore store) =>
        new("127.0.0.1", ssh.Port, null, store.KnownHosts) { GetLogin = _ => new Credentials("mac", "secret"), TrustHost = (_, _) => true };

    private static Task Trust(TestSshServer ssh, ConnectionStore store) => Task.Run(() => new Sftp(Tunnel(ssh, store)).Dispose());

    private static T Get<T>(Control from, string name) where T : Control => from.FindControl<T>(name) ?? throw new Exception("no " + name);

    private static IEnumerable<T> All<T>(Visual from) where T : Visual => from.GetVisualDescendants().OfType<T>().Where(v => v.IsEffectivelyVisible);

    /// <summary>A real click in the middle of something. Without a window, in whichever popup it's in.</summary>
    private static void Click(Window? w, Control c)
    {
        var top = (TopLevel?)w ?? TopLevel.GetTopLevel(c)!;
        var at = c.TranslatePoint(new Point(Math.Min(c.Bounds.Width / 2, 40), c.Bounds.Height / 2), top)!.Value;
        top.MouseMove(at);
        top.MouseDown(at, MouseButton.Left);
        top.MouseUp(at, MouseButton.Left);
    }

    private static (int R, int G, int B) Pixel(WriteableBitmap b, Point p)
    {
        using var f = b.Lock();
        var bytes = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(f.Address + (int)p.Y * f.RowBytes + (int)p.X * 4, bytes, 0, 4);
        return f.Format == Avalonia.Platform.PixelFormat.Bgra8888 ? (bytes[2], bytes[1], bytes[0]) : (bytes[0], bytes[1], bytes[2]);
    }

    private static async Task Snap(Window w, string name, Action? first = null)
    {
        first?.Invoke();
        await Pause(250);
        if (_pictures == null) return;
        using var frame = w.CaptureRenderedFrame();
        frame?.Save(Path.Combine(_pictures, name + ".png"));
    }

    private static Task Pause(int ms) => Task.Delay(ms);

    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }

    private static async Task Until(Func<bool> done, Func<string>? state = null, [CallerArgumentExpression(nameof(done))] string what = "")
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > 10000) throw new Exception($"Timed out: {what}. {state?.Invoke()}");
            await Task.Delay(10);
        }
    }
}
