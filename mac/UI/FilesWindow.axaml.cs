using Avalonia.Controls;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>A window of remote files: an SFTP or FTP connection of its own, or part of a screen sharing session.</summary>
public partial class FilesWindow : Window, IConnectionWindow
{
    public Connection Connection { get; } = new();

    public FilesWindow()
    {
        InitializeComponent();
        Panel.Cancelled += Close;
        Ui.ConfirmClose(this, () => Panel.Bar.Busy, () => Panel.Bar.OkToClose(this));
        Closed += (_, _) => Panel.Stop();
    }

    /// <summary>For a session that signs in itself.</summary>
    public FilesWindow(string computer, Func<IRemoteFiles> connect) : this()
    {
        Title = $"Files on {computer}";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Opened += (_, _) => Panel.Start(connect);
    }

    public FilesWindow(ConnectionStore store, Connection connection) : this()
    {
        Connection = connection;
        Title = $"{connection.DisplayName} - {Connection.Describe(connection.Type)}";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var login = new Login(store, connection, this);
        Closed += (_, _) => login.Close();
        Opened += (_, _) => Panel.Start(login.OpenFiles);
    }
}
