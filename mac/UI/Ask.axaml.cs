using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Porthole.UI;

/// <summary>A question or message in the app's own style. Risky questions start on Cancel.</summary>
public partial class Ask : Window
{
    public Ask() => InitializeComponent();

    private Ask(string heading, string body, string yes, string style) : this()
    {
        Heading.Text = heading;
        Body.Text = body;
        Yes.Content = yes;
        Yes.Classes.Add(style);
    }

    /// <param name="yes">What the button does, such as "Remove".</param>
    /// <param name="code">Something to compare or copy, shown in a fixed-width box.</param>
    public static Task<bool> Confirm(Window owner, string heading, string body, string yes, bool danger = false, string? code = null)
    {
        var w = new Ask(heading, body, yes, danger ? "danger" : "primary");
        if (code != null)
        {
            w.Code.Text = code;
            w.CodePanel.IsVisible = true;
        }
        w.Opened += (_, _) => w.No.Focus();
        return w.ShowDialog<bool>(owner);
    }

    /// <summary>Asks for a line of text. Null if cancelled.</summary>
    public static async Task<string?> For(Window owner, string heading, string yes, string start = "", int select = -1)
    {
        var w = new Ask(heading, "", yes, "primary");
        w.Body.IsVisible = false;
        w.Input.IsVisible = true;
        AutomationProperties.SetName(w.Input, heading);
        w.Input.Text = start;
        w.Yes.IsDefault = true;
        void Check() => w.Yes.IsEnabled = w.Input.Text().Length > 0;
        w.Input.TextChanged += (_, _) => Check();
        Check();
        w.Opened += (_, _) =>
        {
            w.Input.Focus();
            w.Input.SelectionStart = 0;
            w.Input.SelectionEnd = select < 0 ? start.Length : select;
        };
        return await w.ShowDialog<bool>(owner) ? w.Input.Text() : null;
    }

    public static Task Tell(Window owner, string heading, string body)
    {
        var w = new Ask(heading, body, "OK", "primary");
        w.No.IsVisible = false;
        w.Yes.IsDefault = w.Yes.IsCancel = true;
        w.Opened += (_, _) => w.Yes.Focus();
        return w.ShowDialog<bool>(owner);
    }

    private void Yes_Click(object? sender, RoutedEventArgs e) => Close(true);
    private void No_Click(object? sender, RoutedEventArgs e) => Close(false);
}
