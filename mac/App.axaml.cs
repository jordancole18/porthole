using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Porthole.Data;
using Porthole.UI;

namespace Porthole;

public partial class App : Application
{
    private ConnectionStore? _store;
    private Settings? _settings;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _store = new ConnectionStore();
            _settings = Settings.Load();
            ApplyTheme(_settings.Theme);
            var window = new MainWindow(_store, _settings);
            desktop.MainWindow = window;
            if (_store.LoadWarning is { } warning)
                window.Opened += (_, _) => _ = Ask.Tell(window, "Your saved connections couldn't be read", warning);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>"light", "dark", or "" to match the system.</summary>
    public void ApplyTheme(string theme) =>
        RequestedThemeVariant = theme switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };

    public static IReadOnlyList<Window> Windows => (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows ?? [];

    /// <summary>The home window, opened again if it has been closed.</summary>
    private MainWindow Home()
    {
        var home = Windows.OfType<MainWindow>().FirstOrDefault() ?? new MainWindow(_store!, _settings!);
        home.Show();
        home.Activate();
        return home;
    }

    private void Home_Click(object? sender, EventArgs e) => Home();

    private void About_Click(object? sender, EventArgs e) => _ = Ask.Tell(Home(), "Porthole " + typeof(App).Assembly.GetName().Version?.ToString(3),
        "A small remote desktop, terminal and file client.\nFree, from github.com/jordancole18/porthole");
}
