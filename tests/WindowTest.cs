using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Porthole.Data;
using Porthole.Rfb;
using Porthole.UI;

namespace Porthole.Tests;

/// <summary>"window": raises input events on a real session window and checks what the server receives.</summary>
public static class WindowTest
{
    public static int Run()
    {
        int result = 1;
        var thread = new Thread(() =>
        {
            try
            {
                Body();
                Console.WriteLine("ok    Session window input");
                ScanAndStar(Environment.GetCommandLineArgs().Skip(2).FirstOrDefault());
                Console.WriteLine("ok    Automatic scan and star");
                AutomaticSignIn();
                Console.WriteLine("ok    Signs in automatically after the first time");
                ThemeSwitches();
                Console.WriteLine("ok    Theme changes at once and is remembered");
                UnlocksMac();
                Console.WriteLine("ok    Types the password only on a locked Mac");
                FasterReconnects();
                Console.WriteLine("ok    Faster reconnects to a Mac, both ways");
                result = 0;
            }
            catch (Exception e) { Console.WriteLine("FAIL  Window test\n      " + e); }
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static void Body()
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        using var server = new TestServer
        {
            Security = [2], Width = 800, Height = 600,
            OnRequest = (s, _) =>
            {
                Program.Pattern(s.Fb, 1);
                var arrow = new byte[16 * 16 * (s.Reduced ? 2 : 4) + 32];
                Array.Fill(arrow, (byte)0xFF);
                s.Send([.. Session.Header(3, 4, 16, 16, -239), .. arrow], s.ZrleRect(0, 0, 800, 600, true));
                return false;
            }
        };
        var folder = System.IO.Directory.CreateTempSubdirectory("porthole-ui").FullName;
        var connection = new Connection { Host = "127.0.0.1", Port = server.Port, EncryptedPassword = ConnectionStore.Protect("secret") };
        var window = new SessionWindow(new ConnectionStore(folder), connection) { ShowActivated = false };
        try
        {
            window.Show();
            var picture = (Image)window.FindName("Picture");
            try { Until(() => picture.Source != null && picture.ActualWidth > 0 && picture.Cursor != null); }
            catch (Exception)
            {
                throw new Exception($"No picture: source {picture.Source}, width {picture.ActualWidth}, cursor {picture.Cursor}, " +
                    $"message \"{((TextBlock)window.FindName("OverlayText")).Text}\", server error {server.Error}");
            }

            Expect("left click", () => { Button(MouseButton.Left, true); Button(MouseButton.Left, false); }, [1, 0]);
            Expect("right click", () => { Button(MouseButton.Right, true); Button(MouseButton.Right, false); }, [4, 0]);
            Expect("both buttons", () =>
            {
                Button(MouseButton.Left, true); Button(MouseButton.Right, true);
                Button(MouseButton.Left, false); Button(MouseButton.Right, false);
            }, [1, 5, 4, 0]);
            Expect("wheel up", () => Wheel(120), [8, 0]);
            Expect("wheel down two notches in parts", () => { Wheel(-60); Wheel(-180); }, [16, 0, 16, 0]);

            var menu = ((Button)window.FindName("SendKeys")).ContextMenu;
            int mark = Count();
            ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Until(() => Keys(mark).Length == 6);
            Check(string.Join(" ", Keys(mark)) == "+FFE3 +FFE9 +FFFF -FFFF -FFE9 -FFE3", "Ctrl+Alt+Del: " + string.Join(" ", Keys(mark)));

            // Actual size turns scaling off, so the picture keeps the remote pixel size.
            var fit = (ToggleButton)window.FindName("Fit");
            fit.IsChecked = false;
            fit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
            Until(() => Math.Abs(picture.ActualWidth * dpi.DpiScaleX - 800) < 1);

            void Button(MouseButton b, bool down) => picture.RaiseEvent(
                new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, b)
                { RoutedEvent = down ? Mouse.MouseDownEvent : Mouse.MouseUpEvent });
            void Wheel(int delta) => picture.RaiseEvent(
                new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        }
        finally
        {
            window.Close();
            System.IO.Directory.Delete(folder, true);
        }

        int Count() { lock (server.Input) return server.Input.Count; }
        string[] Keys(int from)
        {
            lock (server.Input)
                return server.Input.Skip(from).Where(m => m[0] == 4)
                    .Select(m => (m[1] == 1 ? "+" : "-") + Convert.ToHexString(m, 6, 2)).ToArray();
        }
        void Expect(string what, Action act, int[] buttons)
        {
            int from = Count();
            act();
            int[] Changes()
            {
                // The real mouse may add moves; only changes in button state matter.
                var list = new List<int> { 0 };
                lock (server.Input)
                    foreach (var m in server.Input.Skip(from).Where(m => m[0] == 5))
                        if (list[^1] != m[1]) list.Add(m[1]);
                return list.Skip(1).ToArray();
            }
            try { Until(() => Changes().SequenceEqual(buttons)); }
            catch (Exception) { throw new Exception($"{what}: got {string.Join(",", Changes())}"); }
        }
    }

    private static void AutomaticSignIn()
    {
        using var server = new TestServer
        {
            Security = [30], Version = "003.889", Width = 64, Height = 48,
            OnRequest = (s, _) => { s.Send(s.ZrleRect(0, 0, 64, 48, true)); return false; }
        };
        var folder = System.IO.Directory.CreateTempSubdirectory("porthole-ui").FullName;
        // Fills in the sign-in window whenever one appears; it's modal, so this has to run from a timer.
        var passwords = new Queue<string>(); // one for each time it asks
        bool remember = true;
        int asked = 0;
        var typist = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        typist.Tick += (_, _) =>
        {
            if (Application.Current.Windows.OfType<SignInWindow>().FirstOrDefault(w => w.IsLoaded) is not { } dialog) return;
            asked++;
            var box = (CheckBox)dialog.FindName("RememberBox");
            Check(box.IsChecked == true, "ticked by default");
            box.IsChecked = remember;
            ((TextBox)dialog.FindName("UsernameBox")).Text = "mac";
            ((PasswordBox)dialog.FindName("PasswordBox")).Password = passwords.Dequeue();
            if (asked == 3) Check(((UIElement)dialog.FindName("ProblemPanel")).IsVisible, "says why it asks again");
            dialog.DialogResult = true;
        };
        typist.Start();
        try
        {
            var unsaved = new Connection { Host = "127.0.0.1", Port = server.Port };

            passwords.Enqueue("secret");
            remember = false;
            Session(unsaved, w => Shown(w));
            Check(asked == 1 && Saved().Count == 0, "unticked, nothing is saved");

            unsaved = new Connection { Host = "127.0.0.1", Port = server.Port };
            remember = true;
            passwords.Enqueue("wrong");
            passwords.Enqueue("secret");
            Session(unsaved, w => Shown(w));
            Check(asked == 3 && Saved().Count == 1, "a wrong login asks again, and the working one is saved with the computer");
            Check(ConnectionStore.Unprotect(Saved()[0].EncryptedPassword) == "secret", "the right one is saved");
            Check(!System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "connections.json")).Contains("secret"), "encrypted on disk");

            Session(Saved()[0], w =>
            {
                Shown(w);
                Check(asked == 3, "the next time doesn't ask");
                int from;
                lock (server.Input) from = server.Input.Count;
                ((MenuItem)w.FindName("TypePassword")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                string Typed()
                {
                    lock (server.Input)
                        return string.Concat(server.Input.Skip(from).Where(m => m[0] == 4 && m[1] == 1).Select(m => m[6] == 0xFF ? '\n' : (char)m[7]));
                }
                Until(() => Typed() == "secret\n");
            });
        }
        finally
        {
            typist.Stop();
            System.IO.Directory.Delete(folder, true);
        }

        List<Connection> Saved() => new ConnectionStore(folder).Items;
        void Session(Connection c, Action<SessionWindow> body)
        {
            var window = new SessionWindow(new ConnectionStore(folder), c) { ShowActivated = false };
            window.Show();
            try { body(window); }
            finally { window.Close(); }
        }
        static void Shown(SessionWindow w) =>
            Until(() => ((Image)w.FindName("Picture")).Source != null && ((UIElement)w.FindName("Overlay")).Visibility == Visibility.Collapsed);
    }

    private static void ThemeSwitches()
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("porthole-ui").FullName;
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "connections.json"), "[{\"Host\":\"a\",\"HalfSize\":true},{\"Host\":\"b\"}]");
            var store = new ConnectionStore(folder);
            Check(store.Items[0] is { PictureHeight: Resolution.Half, HalfSize: false } && store.Items[1].PictureHeight == 0, "Half size carries over");

            var settings = Settings.Load(folder);
            settings.AutoScan = false;
            var window = new MainWindow(store, settings) { ShowActivated = false };
            window.Show();
            var add = (Button)window.FindName("Add"); // takes its colour from a style
            var row = (ListBox)window.FindName("SavedList");
            var colors = new List<string>();
            foreach (var choice in ((StackPanel)window.FindName("Themes")).Children.Cast<RadioButton>().Reverse()) // dark, light, match
            {
                choice.IsChecked = true;
                choice.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                row.UpdateLayout();
                colors.Add($"{window.Background} {add.Foreground} {((ListBoxItem)row.ItemContainerGenerator.ContainerFromIndex(0)).Foreground}");
                Check(Settings.Load(folder).Theme == (string)choice.Tag, "remembered");
            }
            Check(colors[0] == "#FF1A1B1D #FFEDEEF0 #FFEDEEF0" && colors[1] == "#FFF5F6F7 #FF1B1D20 #FF1B1D20", string.Join(" | ", colors));
            window.Close();
        }
        finally { System.IO.Directory.Delete(folder, true); }
    }

    private static void UnlocksMac()
    {
        string State(string user, bool console, bool locked) =>
            "{\"kCGSSessionAuditIDKey\"=100003,\"kCGSSessionUserNameKey\"=\"" + user + "\",\"kCGSSessionOnConsoleKey\"=" + (console ? "Yes" : "No") +
            (locked ? ",\"CGSSessionScreenIsLocked\"=Yes" : "") + ",\"kCGSessionLoginDoneKey\"=Yes}";
        string Output(params string[] sessions) =>
            "mac\n+-o Root  <class IORegistryEntry, id 0x100000100, retain 30>\n    {\n      \"IOConsoleLocked\" = Yes\n      \"IOConsoleUsers\" = (" + string.Join(",", sessions) + ")\n    }\n";
        Check(Porthole.Rfb.MacLock.Parse(Output(State("mac", true, true))), "locked");
        Check(!Porthole.Rfb.MacLock.Parse(Output(State("mac", true, false))), "not locked");
        Check(!Porthole.Rfb.MacLock.Parse(Output(State("mac", false, true))), "locked, but not on the screen");
        Check(!Porthole.Rfb.MacLock.Parse(Output(State("mac", true, false), State("other", true, true))), "someone else's lock");
        Check(!Porthole.Rfb.MacLock.Parse(Output(State("macy", true, true))) && !Porthole.Rfb.MacLock.Parse("") && !Porthole.Rfb.MacLock.Parse("mac\nsh: ioreg: not found"), "anything else");

        using var ssh = new TestSshServer();
        using var server = new TestServer
        {
            Security = [30], Version = "003.889", Width = 64, Height = 48,
            OnRequest = (s, _) => { s.Send(s.ZrleRect(0, 0, 64, 48, true)); return false; }
        };
        var folder = System.IO.Directory.CreateTempSubdirectory("porthole-ui").FullName;
        try
        {
            var store = new ConnectionStore(folder);
            using (var tunnel = new Porthole.Rfb.SshTunnel("127.0.0.1", ssh.Port, server.Port, store.KnownHosts) // trusts the key
                { GetLogin = _ => new Porthole.Rfb.Credentials("mac", "secret"), TrustHost = (_, _) => true }) tunnel.Open().Dispose();

            // lockedFor: how many times the Mac answers "locked" before it says it isn't.
            string Typed(int lockedFor, bool on = true, bool interrupt = false)
            {
                int asked = 0, before = ssh.Commands, from;
                ssh.OnCommand = (_, q) => Output(State("mac", true, asked++ < lockedFor)) + $"=={q}\n";
                lock (server.Input) from = server.Input.Count;
                var window = new SessionWindow(store, new Connection
                {
                    Host = "127.0.0.1", Port = server.Port, SshPort = ssh.Port, Username = "mac", EncryptedPassword = ConnectionStore.Protect("secret"), AutoUnlock = on,
                }) { ShowActivated = false };
                window.Show();
                Until(() => ((UIElement)window.FindName("Overlay")).Visibility == Visibility.Collapsed);
                if (on) Until(() => ssh.Commands > before && asked > 0);
                if (interrupt) ((MenuItem)window.FindName("TypePassword")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Until(() => clock.ElapsedMilliseconds > 2600);
                window.Close();
                if (!on) Check(ssh.Commands == before, "turned off, it doesn't even ask");
                lock (server.Input)
                    return string.Concat(server.Input.Skip(from).Where(m => m[0] == 4 && m[1] == 1).Select(m => (m[6], m[7]) switch { (0xFF, 0x0D) => "\n", (0xFF, _) => "^", _ => ((char)m[7]).ToString() }));
            }
            void Expect(string what, string got, string wanted) => Check(got == wanted, $"{what}: typed \"{got}\"");
            Expect("locked", Typed(3), "^secret\n");
            Expect("not locked", Typed(0), "");
            Expect("unlocked while waking", Typed(1), "^");
            Expect("unlocked while typing", Typed(2), "^secret");
            Expect("turned off", Typed(99, on: false), "");
            Expect("the user types first", Typed(99, interrupt: true).TrimStart('^'), "secret\n");
        }
        finally { System.IO.Directory.Delete(folder, true); }
    }

    private static void FasterReconnects()
    {
        using var server = new TestServer
        {
            Security = [2], Version = "003.889", Width = 64, Height = 48,
            OnRequest = (s, _) =>
            {
                s.Fb.Fill(0, 0, 64, 48, 0x0000FF);
                s.Send(s.ZrleRect(0, 0, 64, 48, true));
                return false;
            }
        };
        var folder = System.IO.Directory.CreateTempSubdirectory("porthole-ui").FullName;
        var connection = new Connection { Host = "127.0.0.1", Port = server.Port, EncryptedPassword = ConnectionStore.Protect("secret") };
        var window = new SessionWindow(new ConnectionStore(folder), connection) { ShowActivated = false };
        try
        {
            window.Show();
            var picture = (Image)window.FindName("Picture");
            var overlay = (UIElement)window.FindName("Overlay");
            var faster = (ToggleButton)window.FindName("Faster");
            Until(() => picture.Source != null && overlay.Visibility == Visibility.Collapsed);
            Check(faster.IsChecked == true && Format() == 16, "on by default");
            foreach (int bits in new[] { 32, 16 })
            {
                faster.IsChecked = bits == 16;
                faster.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(overlay.Visibility == Visibility.Visible, "reconnecting");
                Until(() => overlay.Visibility == Visibility.Collapsed && Format() == bits);
            }
            int Format() { lock (server.Input) return server.Input.Last(m => m[0] == 0)[^16]; }
        }
        finally
        {
            window.Close();
            System.IO.Directory.Delete(folder, true);
        }
    }

    private static void ScanAndStar(string? picture)
    {
        // Only loopback addresses, so the test never touches the real network.
        using var one = new TestServer(System.Net.IPAddress.Parse("127.0.0.91"), 5900);
        using var two = new TestServer(System.Net.IPAddress.Parse("127.0.0.92"), 5901) { Version = "003.889" };
        var folder = System.IO.Directory.CreateTempSubdirectory("porthole-ui").FullName;
        try
        {
            var store = new ConnectionStore(folder);
            var window = new MainWindow(store, Settings.Load(folder), "127.0.0.90-93") { ShowActivated = false };
            window.Show();
            var list = (ListBox)window.FindName("FoundList");
            var saved = (ListBox)window.FindName("SavedList");
            var scan = (Button)window.FindName("Scan");
            Until(() => list.Items.Count == 2 && (string)scan.Content == "Scan");

            list.SelectedIndex = 0;
            Click(Stars()[0]);
            Check(store.Items.Count == 1 && store.Items[0].Host.StartsWith("127.0.0.9"), "the star saves the computer");
            Check(list.Items.Count == 1 && saved.Items.Count == 1, "it moves up to the saved computers, and is only listed once");
            Check(new ConnectionStore(folder).Items.Count == 1, "it is on disk");
            if (picture != null)
            {
                var content = (FrameworkElement)window.Content;
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(window);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using var file = System.IO.File.Create(picture);
                png.Save(file);
            }

            var auto = (CheckBox)window.FindName("AutoScan");
            Check(auto.IsChecked == true, "on by default");
            auto.IsChecked = false;
            auto.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.Close();

            window = new MainWindow(store, Settings.Load(folder), "127.0.0.90-93") { ShowActivated = false };
            window.Show();
            var idle = System.Diagnostics.Stopwatch.StartNew();
            Until(() => idle.ElapsedMilliseconds > 300);
            Check((string)((Button)window.FindName("Scan")).Content == "Scan" && ((ListBox)window.FindName("FoundList")).Items.Count == 0,
                "turned off, it doesn't scan");
            window.Close();

            List<Button> Stars()
            {
                list.UpdateLayout();
                return list.Items.Cast<object>().Select(i => Find<Button>(list.ItemContainerGenerator.ContainerFromItem(i))!).ToList();
            }
        }
        finally { System.IO.Directory.Delete(folder, true); }

        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        static T? Find<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if ((child as T ?? Find<T>(child)) is { } hit) return hit;
            }
            return null;
        }
    }

    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }

    private static void Until(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > 5000) throw new Exception("Timed out.");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
    }
}
