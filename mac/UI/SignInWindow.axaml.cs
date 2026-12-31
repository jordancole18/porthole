using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Porthole.UI;

public partial class SignInWindow : Window
{
    public string Username => UsernameBox.Text();
    public string Password => PasswordBox.Text ?? "";
    public bool Remember => RememberBox.IsChecked == true;

    public SignInWindow() => InitializeComponent();

    public SignInWindow(string computer, bool needUsername, string username, string? note = null, string? problem = null, bool once = false) : this()
    {
        UsernameBox.Text = username;
        Heading.Text = $"Sign in to {computer}";
        Problem.Text = problem;
        ProblemPanel.IsVisible = problem != null;
        Note.Text = note;
        Note.IsVisible = note != null;
        RememberBox.IsVisible = !once;
        UsernamePanel.IsVisible = needUsername;
        Opened += (_, _) => (needUsername && username.Length == 0 ? UsernameBox : PasswordBox).Focus();
    }

    private void SignIn_Click(object? sender, RoutedEventArgs e) => Close(true);
    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
