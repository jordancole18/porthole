using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Porthole.Data;
using Porthole.UI;

namespace Porthole;

public partial class App : Application
{
    private static readonly (string Name, string Dark, string Light)[] Palette =
    [
        ("Bg", "#1A1B1D", "#F5F6F7"),
        ("Panel", "#232528", "#FFFFFF"),
        ("Control", "#2B2E32", "#FFFFFF"),
        ("Hover", "#34383D", "#E7EAED"),
        ("Line", "#3B3F45", "#D5D9DE"),
        ("Field", "#121314", "#FFFFFF"),
        ("FieldLine", "#666C74", "#868D96"),
        ("Text", "#EDEEF0", "#1B1D20"),
        ("Muted", "#A4AAB2", "#59616A"),
        ("Accent", "#E8B04A", "#BD8000"),
        ("AccentHover", "#F3C266", "#D0921A"),
        ("OnAccent", "#1E1603", "#1E1603"),
        ("AccentSoft", "#3D3420", "#F6E9CC"),
        ("AccentText", "#F3C871", "#6E4900"),
        ("Good", "#55C08A", "#1B7F50"),
        ("Bad", "#F0857B", "#B3261E"),
        ("OnBad", "#2A0A07", "#FFFFFF"),
    ];

    private bool _dark;
    private string _theme = "";

    public App()
    {
        ApplyTheme("");
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Porthole;component/ui/theme.xaml") });
        SystemEvents.UserPreferenceChanged += WindowsChanged;
        Exit += (_, _) => SystemEvents.UserPreferenceChanged -= WindowsChanged;
    }

    /// <summary>Changes the look of every open window. "light", "dark", or "" to match Windows.</summary>
    public void ApplyTheme(string theme)
    {
        _theme = theme;
        // PORTHOLE_THEME overrides the setting.
        if (Environment.GetEnvironmentVariable("PORTHOLE_THEME") is { Length: > 0 } forced) theme = forced;
        _dark = theme.Length > 0 ? theme != "light"
            : Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        foreach (var (name, dark, light) in Palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_dark ? dark : light));
            brush.Freeze();
            Resources[name] = brush;
        }
        foreach (Window w in Windows) StyleTitleBar(w);
    }

    private void WindowsChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General) Dispatcher.BeginInvoke(() => { if (_theme.Length == 0) ApplyTheme(""); });
    }

    private void OnStartup(object sender, StartupEventArgs e)
    {
        var store = new ConnectionStore();
        var settings = Settings.Load();
        ApplyTheme(settings.Theme);
        var window = new MainWindow(store, settings);
        window.Show();
        if (store.LoadWarning != null) Ask.Tell(window, "Your saved connections couldn't be read", store.LoadWarning);
    }

    /// <summary>Gives a window the app's look, including a title bar that matches.</summary>
    public static void Style(Window w)
    {
        w.SetResourceReference(Window.BackgroundProperty, "Bg");
        w.SetResourceReference(Window.ForegroundProperty, "Text");
        w.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        w.FontSize = 13.5;
        w.UseLayoutRounding = true;
        w.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Porthole;component/app.ico"));
        w.SourceInitialized += (_, _) => StyleTitleBar(w);
    }

    private static void StyleTitleBar(Window w)
    {
        var handle = new WindowInteropHelper(w).Handle;
        if (handle == IntPtr.Zero) return;
        int dark = ((App)Current)._dark ? 1 : 0;
        DwmSetWindowAttribute(handle, 20 /* dark title bar */, ref dark, sizeof(int));
        var c = ((SolidColorBrush)Current.Resources["Bg"]).Color;
        int color = c.R | c.G << 8 | c.B << 16;
        DwmSetWindowAttribute(handle, 35 /* title bar colour, Windows 11 */, ref color, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
