using System.Windows;

namespace Porthole.UI;

public partial class SignInWindow : Window
{
    public string Username => UsernameBox.Text.Trim();
    public string Password => PasswordBox.Password;
    public bool Remember => RememberBox.IsChecked == true;

    public SignInWindow(string computer, bool needUsername, string username, string? note = null, string? problem = null, bool once = false)
    {
        InitializeComponent();
        App.Style(this);
        Title = "Sign in";
        UsernameBox.Text = username;
        Heading.Text = $"Sign in to {computer}";
        if (problem != null)
        {
            Problem.Text = problem;
            ProblemPanel.Visibility = Visibility.Visible;
        }
        if (note != null)
        {
            Note.Text = note;
            Note.Visibility = Visibility.Visible;
        }
        if (once) RememberBox.Visibility = Visibility.Collapsed;
        UsernamePanel.Visibility = needUsername ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            if (needUsername && username.Length == 0) UsernameBox.Focus();
            else PasswordBox.Focus();
        };
    }

    private void SignIn_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
