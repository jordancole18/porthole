using System.Windows;
using Porthole.Data;

namespace Porthole.UI;

public partial class EditWindow : Window
{
    private readonly ConnectionStore _store;
    private readonly Connection _connection;

    public EditWindow(ConnectionStore store, Connection connection)
    {
        InitializeComponent();
        App.Style(this);
        _store = store;
        _connection = connection;
        bool isNew = !store.Contains(connection);
        Title = isNew ? "Add a connection" : "Edit connection";
        Types.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
        foreach (System.Windows.Controls.RadioButton choice in Types.Children) choice.IsChecked = (string)choice.Tag == connection.Type.ToString();
        KeyBox.Text = connection.KeyFile;
        ShowType(connection.Type);
        NameBox.Text = connection.Name;
        AddressBox.Text = connection.Host.Length > 0 ? connection.Address : "";
        UsernameBox.Text = connection.Username;
        PasswordBox.Password = ConnectionStore.Unprotect(connection.EncryptedPassword);
        ViewOnlyBox.IsChecked = connection.ViewOnly;
        UnlockBox.IsChecked = connection.AutoUnlock;
        ClipboardBox.IsChecked = connection.ShareClipboard;
        SshBox.IsChecked = connection.Ssh;
        SshUsernameBox.Text = connection.SshUsername;
        SshPasswordBox.Password = ConnectionStore.Unprotect(connection.EncryptedSshPassword);
        SshPortBox.Text = connection.SshPort.ToString();
        Loaded += (_, _) => (connection.Host.Length > 0 ? NameBox : AddressBox).Focus();
    }

    private ConnectionType _type;

    private void Type_Click(object sender, RoutedEventArgs e) => ShowType(Enum.Parse<ConnectionType>((string)((FrameworkElement)sender).Tag));

    private void ShowType(ConnectionType type)
    {
        _type = type;
        ScreenPanel.Visibility = type == ConnectionType.Vnc ? Visibility.Visible : Visibility.Collapsed;
        KeyPanel.Visibility = type is ConnectionType.Ssh or ConnectionType.Sftp ? Visibility.Visible : Visibility.Collapsed;
        TypeNote.Text = type switch
        {
            ConnectionType.Vnc => "See and control its screen, using VNC.",
            ConnectionType.Ssh => "A command line with its files alongside, using SSH.",
            ConnectionType.Sftp => "Copy files securely, using SFTP. Works wherever SSH does.",
            _ => "Copy files with an FTP server. Encrypted only if the server offers it.",
        };
        LoginNote.Text = type == ConnectionType.Vnc ? "A Mac needs both. Leave the password empty to be asked each time." : "Leave the password empty to be asked each time.";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose a private key", CheckFileExists = true, Filter = "All files|*.*" };
        string ssh = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (System.IO.Directory.Exists(ssh)) dialog.InitialDirectory = ssh;
        if (dialog.ShowDialog(this) == true) KeyBox.Text = dialog.FileName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!Connection.TryParseAddress(AddressBox.Text, out string host, out int port, _type))
        {
            Ask.Tell(this, "Enter an address", _type == ConnectionType.Vnc ? "For example, 192.168.1.20 or mypc:5901." : "For example, 192.168.1.20 or myserver:2222. The username goes in its own box.");
            AddressBox.Focus();
            return;
        }
        if (!int.TryParse(SshPortBox.Text.Trim(), out int sshPort) || sshPort is < 1 or > 65535)
        {
            Ask.Tell(this, "Check the SSH port", "It needs to be a number from 1 to 65535. It's normally 22.");
            SshPortBox.Focus();
            return;
        }
        // A different computer has a different certificate, so forget the accepted one.
        if (host != _connection.Host || port != _connection.Port) _connection.Fingerprint = "";
        if (_type != ConnectionType.Vnc && (host.Contains('@') || host.StartsWith('-')))
        {
            Ask.Tell(this, "Check the address", "Put only the computer's name or address here. The username goes in its own box.");
            AddressBox.Focus();
            return;
        }
        string key = KeyBox.Text.Trim().Trim('"');
        if (KeyPanel.IsVisible && key.Length > 0 && !System.IO.File.Exists(key))
        {
            Ask.Tell(this, "Can't find that key file", "Check the path, or leave it empty to use a password or your usual keys.");
            KeyBox.Focus();
            return;
        }
        _connection.Type = _type;
        _connection.KeyFile = KeyPanel.IsVisible ? key : "";
        _connection.Name = NameBox.Text.Trim();
        _connection.Host = host;
        _connection.Port = port;
        _connection.Username = UsernameBox.Text.Trim();
        _connection.EncryptedPassword = ConnectionStore.Protect(PasswordBox.Password);
        _connection.ViewOnly = ViewOnlyBox.IsChecked == true;
        _connection.AutoUnlock = UnlockBox.IsChecked == true;
        _connection.ShareClipboard = ClipboardBox.IsChecked == true;
        _connection.Ssh = SshBox.IsChecked == true;
        _connection.SshPort = sshPort;
        _connection.SshUsername = SshUsernameBox.Text.Trim();
        _connection.EncryptedSshPassword = ConnectionStore.Protect(SshPasswordBox.Password);
        // The name belongs to the computer, so every way of connecting to it shares it.
        foreach (var c in _store.Items.Where(c => c.Id != _connection.Id && c.SameComputer(_connection))) c.Name = _connection.Name;
        _store.Upsert(_connection);
        DialogResult = true;
    }
}
