using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Porthole.Data;

namespace Porthole.UI;

public partial class MainWindow : Window
{
    /// <summary>One way to connect to a computer: a button in its row.</summary>
    private sealed record Way(Connection Connection, bool IsSaved, string Extra)
    {
        public string Name => Connection.Type switch
        {
            ConnectionType.Vnc => "Screen",
            ConnectionType.Ssh => "Terminal",
            ConnectionType.Sftp => "Files",
            _ => "FTP",
        };
        public string Label => Extra.Length > 0 ? $"{Name} ({Extra})" : Name;
        public string Icon => Connection.Type switch
        {
            ConnectionType.Vnc => "\uE7F4",
            ConnectionType.Ssh => "\uE756",
            _ => "\uE8B7",
        };
        public string Tip => $"{Connection.Describe(Connection.Type)}: {(Connection.Username.Length > 0 && Connection.Type != ConnectionType.Vnc ? Connection.Username + "@" : "")}{Connection.Address}";
    }

    /// <summary>A computer in either list, with every way to connect to it.</summary>
    private sealed record Row(List<Way> Ways, List<ScanResult> Found, bool IsSaved)
    {
        public Connection First => Ways[0].Connection;
        public bool IsNew => !IsSaved;
        public bool Online => IsSaved && Found.Count > 0;
        public DateTime? LastUsed => Ways.Max(w => w.Connection.LastUsed);
        public string Title => Ways.Select(w => w.Connection.Name).FirstOrDefault(n => n.Length > 0) ?? (Ways.Count == 1 ? First.Address : First.Host);
        /// <summary>What a double-click opens: whatever was used last.</summary>
        public Connection Usual => Ways.Select(w => w.Connection).OrderByDescending(c => c.LastUsed ?? DateTime.MinValue).First();
        public string Subtitle
        {
            get
            {
                var parts = new List<string>();
                string address = Ways.Count == 1 ? First.Address : First.Host;
                if (Title != address) parts.Add(address);
                if (IsNew) parts.AddRange(Found.Select(f => f.Protocol).Distinct());
                if (Online) parts.Add("Available now");
                if (IsSaved && LastUsed is { } used) parts.Add("Last used " + Ago(used));
                if (Ways.Any(w => w.Connection.ViewOnly)) parts.Add("View only");
                return parts.Count > 0 ? string.Join("  ·  ", parts) : "Not used yet";
            }
        }
        public string SaveLabel => "Save " + Title;
        public string MoreLabel => "Edit or remove " + Title;

        private static string Ago(DateTime when) => (DateTime.Today - when.Date).Days switch
        {
            <= 0 => "today",
            1 => "yesterday",
            < 7 and var days => $"{days} days ago",
            _ => when.ToString("d MMM yyyy"),
        };
    }

    private readonly ConnectionStore _store;
    private readonly Settings _settings;
    private readonly List<ScanResult> _found = [];
    private CancellationTokenSource? _scan;
    private int _settingsClosed;

    /// <param name="range">Networks to scan; by default, the ones this PC is on.</param>
    public MainWindow(ConnectionStore store, Settings settings, string? range = null)
    {
        InitializeComponent();
        App.Style(this);
        _store = store;
        _settings = settings;
        Range.Text = range ?? NetworkScanner.LocalRanges();
        AutoScan.IsChecked = settings.AutoScan;
        foreach (RadioButton choice in Themes.Children) choice.IsChecked = (string)choice.Tag == settings.Theme;
        SettingsPanel.Closed += (_, _) => _settingsClosed = Environment.TickCount;
        _store.Changed += Refresh;
        Closed += (_, _) =>
        {
            _store.Changed -= Refresh;
            _scan?.Cancel();
        };
        Refresh();
        Loaded += (_, _) =>
        {
            Address.Focus();
            // With no network there's nothing to scan, and nobody asked, so don't complain.
            if (settings.AutoScan && Range.Text.Length > 0) Scan_Click(this, new RoutedEventArgs());
        };
    }

    // ---- Quick connect ---------------------------------------------------------------------

    private void QuickConnect_Click(object sender, RoutedEventArgs e)
    {
        if (Connection.Parse(Address.Text, _type) is not { } typed)
        {
            Ask.Tell(this, "That isn't an address", "Enter a computer name or address, such as 192.168.1.20 or mypc:5901. For a terminal or files, you can add a username, like jamie@192.168.1.20.");
            Address.Focus();
            return;
        }
        // Reuse the saved entry, with its password, if there is one for this address.
        var saved = _store.Items.FirstOrDefault(c => c.Type == typed.Type && c.Port == typed.Port && c.SameComputer(typed)
            && (typed.Username.Length == 0 || c.Username == typed.Username));
        if (saved == null && typed.Username.Length == 0 && _store.Items.FirstOrDefault(typed.SameComputer) is { } sibling)
        {
            int port = typed.Port;
            typed = sibling.Another(typed.Type);
            typed.Port = port;
        }
        Open(saved ?? typed);
    }

    private ConnectionType _type;

    private void Type_Click(object sender, RoutedEventArgs e)
    {
        _type = Enum.Parse<ConnectionType>((string)((FrameworkElement)sender).Tag);
        AddressHint.Text = _type == ConnectionType.Vnc ? "Connect to a name or address, like 192.168.1.20" : "Connect to a name or address, like jamie@192.168.1.20";
        Address.Focus();
    }

    private void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) QuickConnect_Click(sender, e);
    }

    private void Address_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = Address.Text.Trim().Length == 0;
        AddressHint.Visibility = Address.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        QuickConnect.IsEnabled = !empty;
    }

    private void Open(Connection c) => Launcher.Open(_store, c);

    // ---- Computers -------------------------------------------------------------------------

    /// <summary>Shows each computer once: under Your computers if it's saved, otherwise under the network.</summary>
    private void Refresh()
    {
        Fill(SavedList, _store.Items.GroupBy(c => c.Host, StringComparer.OrdinalIgnoreCase).Select(SavedRow)
            .OrderByDescending(r => r.LastUsed ?? DateTime.MinValue).ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase));
        Fill(FoundList, _found.Where(r => !_store.Items.Any(c => IsAt(c, r))).GroupBy(r => r.Address).Select(g => NewRow([.. g])));
        SavedEmpty.Visibility = SavedList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FoundEmpty.Visibility = FoundList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_scan == null && _found.Count > 0) FoundEmpty.Text = "Everything found is already saved.";

        static void Fill(ListBox list, IEnumerable<Row> rows)
        {
            string? selected = (list.SelectedItem as Row)?.First.Host;
            var all = rows.ToList();
            list.ItemsSource = all;
            list.SelectedItem = all.FirstOrDefault(r => r.First.Host == selected);
        }
    }

    private Row SavedRow(IGrouping<string, Connection> computer)
    {
        var saved = computer.OrderBy(c => c.Type).ThenBy(c => c.Port).ToList();
        var found = _found.Where(r => IsAt(saved[0], r)).ToList();
        // Offer what the scan found here as well, with the login that's already saved.
        var extra = found.SelectMany(TypesOf).Where(t => saved.All(c => c.Type != t.Type)).DistinctBy(t => t.Type).Select(t =>
        {
            var c = (saved.FirstOrDefault(s => s.Username.Length > 0) ?? saved[0]).Another(t.Type);
            c.Port = t.Port;
            return new Way(c, false, "");
        });
        return new Row([.. saved.Select(c => new Way(c, true, Difference(c))).Concat(extra).OrderBy(w => w.Connection.Type)], found, true);

        string Difference(Connection c)
        {
            var same = saved.Where(x => x.Type == c.Type).ToList();
            return same.Count == 1 ? "" : c.Username.Length > 0 && same.Count(x => x.Username == c.Username) == 1 ? c.Username : c.Port.ToString();
        }
    }

    private static Row NewRow(List<ScanResult> found) => new([.. found.SelectMany(r => TypesOf(r)
        .Select(t => new Way(new Connection { Type = t.Type, Name = r.HostName, Host = r.Address, Port = t.Port }, false,
            found.Count(x => x.Type == r.Type) > 1 ? t.Port.ToString() : ""))).OrderBy(w => w.Connection.Type)], found, false);

    /// <summary>SSH servers nearly always do files too.</summary>
    private static IEnumerable<(ConnectionType Type, int Port)> TypesOf(ScanResult r) =>
        r.Type == ConnectionType.Ssh ? [(ConnectionType.Ssh, r.Port), (ConnectionType.Sftp, r.Port)] : [(r.Type, r.Port)];

    private static bool IsAt(Connection c, ScanResult r) =>
        c.Host == r.Address || r.HostName.Length > 0 && c.Host.Equals(r.HostName, StringComparison.OrdinalIgnoreCase);

    private static Row? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as Row;

    private void Way_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is Way way) Open(way.Connection);
    }

    private void Star_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) foreach (var way in row.Ways) _store.Upsert(way.Connection);
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ShowMenu(row, (UIElement)sender);
    }

    private void List_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e) is { DataContext: Row { IsSaved: true } row }) ShowMenu(row, null);
    }

    /// <param name="under">The button to open under, or null to open at the mouse.</param>
    private void ShowMenu(Row row, UIElement? under)
    {
        var menu = new ContextMenu { PlacementTarget = under ?? this };
        if (under != null) menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        void Item(string text, Action act)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        void Line() => menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
        var saved = row.Ways.Where(w => w.IsSaved).ToList();
        foreach (var w in saved) Item($"Edit {w.Label.ToLowerInvariant().Replace("ftp", "FTP")}", () => EditConnection(w.Connection));
        var missing = Enum.GetValues<ConnectionType>().Where(t => saved.All(w => w.Connection.Type != t)).ToList();
        if (missing.Count > 0) Line();
        foreach (var t in missing)
            Item("Add " + t switch { ConnectionType.Vnc => "screen", ConnectionType.Ssh => "terminal", ConnectionType.Sftp => "files", _ => "FTP" }, () =>
                EditConnection((saved.FirstOrDefault(w => w.Connection.Username.Length > 0) ?? saved[0]).Connection.Another(t)));
        Line();
        if (saved.Count > 1)
            foreach (var w in saved) Item($"Remove {w.Label.ToLowerInvariant().Replace("ftp", "FTP")}", () => ConfirmDelete($"{w.Label} on {row.Title}", [w.Connection]));
        Item("Remove computer", () => ConfirmDelete(row.Title, saved.Select(w => w.Connection)));
        menu.IsOpen = true;
    }

    private void Add_Click(object sender, RoutedEventArgs e) => EditConnection(new Connection { Type = _type });

    private void EditConnection(Connection c) => new EditWindow(_store, c) { Owner = this }.ShowDialog();

    private void ConfirmDelete(string what, IEnumerable<Connection> connections)
    {
        if (!Ask.Confirm(this, $"Remove {what}?", "Its saved login and settings will be deleted from this PC.", "Remove", danger: true)) return;
        foreach (var c in connections.ToList()) _store.Remove(c);
    }

    private void List_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e) is { DataContext: Row row }) Open(row.Usual);
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        // A focused button in the row handles its own keys.
        if (e.OriginalSource is not ListBoxItem { DataContext: Row row }) return;
        if (e.Key == Key.Enter) Open(row.Usual);
        if (e.Key == Key.Delete && row.IsSaved) ConfirmDelete(row.Title, row.Ways.Where(w => w.IsSaved).Select(w => w.Connection));
    }

    // ---- Network scan ----------------------------------------------------------------------

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_scan != null)
        {
            _scan.Cancel();
            return;
        }

        List<IPAddress> hosts;
        try { hosts = NetworkScanner.ParseRanges(Range.Text); }
        catch (FormatException ex)
        {
            Ask.Tell(this, "Check the networks to scan", ex.Message);
            SettingsPanel.IsOpen = true;
            return;
        }

        _scan = new CancellationTokenSource();
        _found.Clear();
        Refresh();
        Scan.Content = "Stop";
        ScanProgress.Value = 0;
        ScanProgress.Visibility = Visibility.Visible;
        FoundEmpty.Text = "Looking for computers…";

        string outcome = "No computers found. Check that screen sharing or remote login is turned on, or type an address above.";
        var found = new Progress<ScanResult>(r =>
        {
            _found.Add(r);
            Refresh();
        });
        try
        {
            var progress = new Progress<double>(p => ScanProgress.Value = Math.Max(ScanProgress.Value, p));
            await Task.Run(() => NetworkScanner.ScanAsync(hosts, found, progress, _scan.Token));
        }
        catch (OperationCanceledException)
        {
            outcome = "Scan stopped.";
        }
        finally
        {
            _scan.Dispose();
            _scan = null;
            Scan.Content = "Scan";
            ScanProgress.Visibility = Visibility.Hidden;
            FoundEmpty.Text = outcome;
            Refresh();
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        // Pressing the button again has already closed the panel by the time the click arrives.
        if (Environment.TickCount - _settingsClosed > 250) SettingsPanel.IsOpen = true;
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        _settings.Theme = (string)((FrameworkElement)sender).Tag;
        _settings.Save();
        ((App)Application.Current).ApplyTheme(_settings.Theme);
    }

    private void AutoScan_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoScan = AutoScan.IsChecked == true;
        _settings.Save();
    }

    /// <summary>The list row under the mouse, unless it's on one of the row's buttons.</summary>
    private static ListBoxItem? RowAt(MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
        {
            if (d is Button) return null;
            if (d is ListBoxItem row) return row;
        }
        return null;
    }
}
