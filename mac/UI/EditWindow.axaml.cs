using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Porthole.Data;

namespace Porthole.UI;

public partial class EditWindow : Window
{
    private readonly ConnectionStore _store = null!;
    private readonly Connection _connection = null!;
    private ConnectionType _type;

    public EditWindow() => InitializeComponent();

    public EditWindow(ConnectionStore store, Connection connection) : this()
    {
        _store = store;
        _connection = connection;
        bool isNew = !store.Contains(connection);
        Title = isNew ? "Add a connection" : "Edit connection";
        Types.IsVisible = isNew;
        foreach (var choice in Types.Children.OfType<RadioButton>()) choice.IsChecked = (string?)choice.Tag == connection.Type.ToString();
        KeyBox.Text = connection.KeyFile;
        ShowType(connection.Type);
        NameBox.Text = connection.Name;
        AddressBox.Text = connection.Host.Length > 0 ? connection.Address : "";
        UsernameBox.Text = connection.Username;
        PasswordBox.Text = ConnectionStore.Unprotect(connection.EncryptedPassword);
        ViewOnlyBox.IsChecked = connection.ViewOnly;
        UnlockBox.IsChecked = connection.AutoUnlock;
        ClipboardBox.IsChecked = connection.ShareClipboard;
        SshBox.IsChecked = connection.Ssh;
        SshUsernameBox.Text = connection.SshUsername;
        SshPasswordBox.Text = ConnectionStore.Unprotect(connection.EncryptedSshPassword);
        SshPortBox.Text = connection.SshPort.ToString();
        Opened += (_, _) => (connection.Host.Length > 0 ? NameBox : AddressBox).Focus();
    }

    private void Type_Click(object? sender, RoutedEventArgs e) => ShowType(Enum.Parse<ConnectionType>((string)((Control)sender!).Tag!));

    private void ShowType(ConnectionType type)
    {
        _type = type;
        ScreenPanel.IsVisible = type == ConnectionType.Vnc;
        KeyPanel.IsVisible = type is ConnectionType.Ssh or ConnectionType.Sftp;
        TypeNote.Text = type switch
        {
            ConnectionType.Vnc => "See and control its screen, using VNC.",
            ConnectionType.Ssh => "A command line with its files alongside, using SSH.",
            ConnectionType.Sftp => "Copy files securely, using SFTP. Works wherever SSH does.",
            _ => "Copy files with an FTP server. Encrypted only if the server offers it.",
        };
        LoginNote.Text = type == ConnectionType.Vnc ? "A Mac needs both. Leave the password empty to be asked each time." : "Leave the password empty to be asked each time.";
    }

    private async void Browse_Click(object? sender, RoutedEventArgs e)
    {
        string ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a private key",
            SuggestedStartLocation = Directory.Exists(ssh) ? await StorageProvider.TryGetFolderFromPathAsync(ssh) : null,
        });
        if (files is [var file] && file.TryGetLocalPath() is { } path) KeyBox.Text = path;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        async Task Problem(string heading, string body, Control box)
        {
            await Ask.Tell(this, heading, body);
            box.Focus();
        }
        if (!Connection.TryParseAddress(AddressBox.Text ?? "", out string host, out int port, _type))
        {
            await Problem("Enter an address", _type == ConnectionType.Vnc ? "For example, 192.168.1.20 or mypc:5901." : "For example, 192.168.1.20 or myserver:2222. The username goes in its own box.", AddressBox);
            return;
        }
        if (!int.TryParse(SshPortBox.Text(), out int sshPort) || sshPort is < 1 or > 65535)
        {
            await Problem("Check the SSH port", "It needs to be a number from 1 to 65535. It's normally 22.", SshPortBox);
            return;
        }
        if (_type != ConnectionType.Vnc && (host.Contains('@') || host.StartsWith('-')))
        {
            await Problem("Check the address", "Put only the computer's name or address here. The username goes in its own box.", AddressBox);
            return;
        }
        string key = KeyBox.Text().Trim('"');
        if (KeyPanel.IsVisible && key.Length > 0 && !File.Exists(key))
        {
            await Problem("Can't find that key file", "Check the path, or leave it empty to use a password or your usual keys.", KeyBox);
            return;
        }
        string password, sshPassword;
        try { (password, sshPassword) = (ConnectionStore.Protect(PasswordBox.Text ?? ""), ConnectionStore.Protect(SshPasswordBox.Text ?? "")); }
        catch (IOException ex)
        {
            await Problem("The password couldn't be saved", ex.Message, PasswordBox);
            return;
        }
        // A different computer has a different certificate, so forget the accepted one.
        if (host != _connection.Host || port != _connection.Port) _connection.Fingerprint = "";
        _connection.Type = _type;
        _connection.KeyFile = KeyPanel.IsVisible ? key : "";
        _connection.Name = NameBox.Text();
        _connection.Host = host;
        _connection.Port = port;
        _connection.Username = UsernameBox.Text();
        _connection.EncryptedPassword = password;
        _connection.ViewOnly = ViewOnlyBox.IsChecked == true;
        _connection.AutoUnlock = UnlockBox.IsChecked == true;
        _connection.ShareClipboard = ClipboardBox.IsChecked == true;
        _connection.Ssh = SshBox.IsChecked == true;
        _connection.SshPort = sshPort;
        _connection.SshUsername = SshUsernameBox.Text();
        _connection.EncryptedSshPassword = sshPassword;
        // The name belongs to the computer, so every way of connecting to it shares it.
        foreach (var c in _store.Items.Where(c => c.Id != _connection.Id && c.SameComputer(_connection))) c.Name = _connection.Name;
        _store.Upsert(_connection);
        Close(true);
    }
}
