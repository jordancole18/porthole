using Avalonia;

namespace Porthole;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (Rfb.SshTunnel.AnswerIfAsked(args, out int code)) return code;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
