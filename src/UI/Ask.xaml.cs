using System.Windows;

namespace Porthole.UI;

/// <summary>A question or message in the app's own style. Risky questions start on Cancel.</summary>
public partial class Ask : Window
{
    private Ask(Window owner, string heading, string body)
    {
        InitializeComponent();
        App.Style(this);
        Owner = owner;
        Heading.Text = heading;
        Body.Text = body;
    }

    /// <param name="yes">What the button does, such as "Remove".</param>
    /// <param name="code">Something to compare or copy, shown in a fixed-width box.</param>
    public static bool Confirm(Window owner, string heading, string body, string yes, bool danger = false, string? code = null)
    {
        var w = new Ask(owner, heading, body);
        w.Yes.Content = yes;
        w.Yes.Style = (Style)w.FindResource(danger ? "Danger" : "Primary");
        if (code != null)
        {
            w.Code.Text = code;
            w.CodePanel.Visibility = Visibility.Visible;
        }
        w.Loaded += (_, _) => w.No.Focus();
        return w.ShowDialog() == true;
    }

    /// <summary>Asks for a line of text. Null if cancelled.</summary>
    public static string? Text(Window owner, string heading, string yes, string start = "", int select = -1)
    {
        var w = new Ask(owner, heading, "");
        w.Body.Visibility = Visibility.Collapsed;
        w.Input.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(w.Input, heading);
        w.Input.Text = start;
        w.Yes.Content = yes;
        w.Yes.IsDefault = true;
        w.Yes.Style = (Style)w.FindResource("Primary");
        void Check() => w.Yes.IsEnabled = w.Input.Text.Trim().Length > 0;
        w.Input.TextChanged += (_, _) => Check();
        Check();
        w.Loaded += (_, _) =>
        {
            w.Input.Focus();
            w.Input.Select(0, select < 0 ? start.Length : select);
        };
        return w.ShowDialog() == true ? w.Input.Text.Trim() : null;
    }

    public static void Tell(Window owner, string heading, string body)
    {
        var w = new Ask(owner, heading, body);
        w.No.Visibility = Visibility.Collapsed;
        w.Yes.Content = "OK";
        w.Yes.IsDefault = w.Yes.IsCancel = true;
        w.Yes.Style = (Style)w.FindResource("Primary");
        w.Loaded += (_, _) => w.Yes.Focus();
        w.ShowDialog();
    }

    private void Yes_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
