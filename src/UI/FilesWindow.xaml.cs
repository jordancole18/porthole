using System.Windows;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>A window of remote files: an SFTP or FTP connection of its own, or part of a screen sharing session.</summary>
public partial class FilesWindow : Window, IConnectionWindow
{
    public Connection Connection { get; }

    private FilesWindow(Connection connection, string title)
    {
        InitializeComponent();
        App.Style(this);
        Title = title;
        Connection = connection;
        Panel.Cancelled += Close;
        Closing += (_, e) => e.Cancel = !Panel.Bar.OkToClose(this);
        Closed += (_, _) => Panel.Stop();
    }

    /// <summary>For a session that signs in itself.</summary>
    public FilesWindow(string computer, Func<IRemoteFiles> connect) : this(new Connection(), $"Files on {computer}") =>
        Loaded += (_, _) => Panel.Start(connect);

    public FilesWindow(ConnectionStore store, Connection connection) : this(connection, $"{connection.DisplayName} - {Connection.Describe(connection.Type)}")
    {
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var login = new Login(store, connection, this);
        Closed += (_, _) => login.Close();
        Loaded += (_, _) => Panel.Start(login.OpenFiles);
    }
}
