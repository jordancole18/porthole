namespace Porthole;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (Rfb.SshTunnel.AnswerIfAsked(args, out int code)) return code;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
