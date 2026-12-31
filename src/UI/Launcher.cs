using System.Windows;
using Porthole.Data;

namespace Porthole.UI;

/// <summary>A window for one connection.</summary>
public interface IConnectionWindow { Connection Connection { get; } }

public static class Launcher
{
    /// <summary>Opens a connection, or brings forward the window that already has it.</summary>
    public static void Open(ConnectionStore store, Connection c)
    {
        var open = Application.Current.Windows.OfType<IConnectionWindow>().FirstOrDefault(w => w.Connection.Id == c.Id
            || w.Connection.Type == c.Type && w.Connection.Port == c.Port && w.Connection.Username == c.Username && w.Connection.SameComputer(c));
        if (open is Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            return;
        }
        (c.Type switch
        {
            ConnectionType.Vnc => (Window)new SessionWindow(store, c),
            ConnectionType.Ssh => new TerminalWindow(store, c),
            _ => new FilesWindow(store, c),
        }).Show();
    }
}
