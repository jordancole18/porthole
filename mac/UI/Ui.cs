using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Porthole.Data;

namespace Porthole.UI;

/// <summary>A window for one connection.</summary>
public interface IConnectionWindow { Connection Connection { get; } }

public static class Ui
{
    /// <summary>Runs something on the window's thread, such as a question, and waits for it. For other threads only.</summary>
    public static T Call<T>(Func<Task<T>> ask) => Dispatcher.UIThread.InvokeAsync(ask).GetAwaiter().GetResult();

    /// <summary>Opens a connection, or brings forward the window that already has it.</summary>
    public static void Open(ConnectionStore store, Connection c)
    {
        var open = App.Windows.OfType<IConnectionWindow>().FirstOrDefault(w => w.Connection.Id == c.Id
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

    public static Geometry? Icon(string name) => App.Current!.TryGetResource("Icon" + name, null, out var g) ? g as Geometry : null;

    public static MenuFlyout Menu(params (string Text, Action? Act)[] items)
    {
        var menu = new MenuFlyout();
        foreach (var (text, act) in items)
        {
            if (act == null) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>The list row something is in, unless it's on one of the row's buttons.</summary>
    public static ListBoxItem? RowOf(object? source)
    {
        for (var v = source as Avalonia.Visual; v != null; v = v.GetVisualParent())
        {
            if (v is Button) return null;
            if (v is ListBoxItem row) return row;
        }
        return null;
    }

    /// <summary>Asks before the window closes, if the check says no at first.</summary>
    public static void ConfirmClose(Window window, Func<bool> busy, Func<Task<bool>> ok)
    {
        bool sure = false;
        window.Closing += async (_, e) =>
        {
            if (sure || !busy()) return;
            e.Cancel = true;
            if (!await ok()) return;
            sure = true;
            window.Close();
        };
    }

    public static string Text(this TextBox box) => (box.Text ?? "").Trim();
}
