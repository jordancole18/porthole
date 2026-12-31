using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Porthole.Rfb;

namespace Porthole.Tests;

/// <summary>"serve": a pretend desktop on 127.0.0.1:5900 (password "secret") that shows the input it receives.</summary>
public static class Demo
{
    public static int Serve()
    {
        var server = new TestServer(IPAddress.Loopback, 5900) { Security = [2], Width = 1280, Height = 800 };
        server.OnRequest = (s, step) =>
        {
            if (step > 0) Thread.Sleep(50);
            List<string> lines;
            lock (server.Input)
                lines = server.Input.Where(m => m[0] >= 4).TakeLast(16).Select(m => m[0] switch
                {
                    4 => $"key {(m[1] == 1 ? "down" : "up")} 0x{Convert.ToHexString(m, 4, 4).TrimStart('0')}",
                    5 => $"mouse {m[2] << 8 | m[3]},{m[4] << 8 | m[5]} buttons {m[1]}",
                    _ => $"clipboard, {m.Length - 1} bytes",
                }).ToList();
            Exception? error = null;
            var thread = new Thread(() => { try { Draw(s.Fb, step, lines); } catch (Exception e) { error = e; } });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) Console.WriteLine(error);
            s.Send(s.ZrleRect(0, 0, s.Fb.Width, s.Fb.Height, rle: true));
            return true;
        };
        Console.WriteLine("Serving on 127.0.0.1:5900, password \"secret\".");
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static void Draw(Framebuffer fb, int step, List<string> lines)
    {
        var v = new DrawingVisual();
        using (var d = v.RenderOpen())
        {
            d.DrawRectangle(Brushes.SteelBlue, null, new System.Windows.Rect(0, 0, fb.Width, fb.Height));
            d.DrawRectangle(Brushes.Red, null, new System.Windows.Rect(0, 0, 40, 40));
            d.DrawRectangle(Brushes.Lime, null, new System.Windows.Rect(fb.Width - 40, 0, 40, 40));
            d.DrawRectangle(Brushes.Blue, null, new System.Windows.Rect(0, fb.Height - 40, 40, 40));
            d.DrawText(Text($"Test desktop, frame {step}", 34), new Point(60, 40));
            d.DrawText(Text(string.Join("\n", lines), 20), new Point(60, 120));
        }
        var bitmap = new RenderTargetBitmap(fb.Width, fb.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(v);
        bitmap.CopyPixels(fb.Pixels, fb.Width * 4, 0);
        for (int i = 0; i < fb.Pixels.Length; i++) fb.Pixels[i] &= 0xFFFFFF;
    }

    private static FormattedText Text(string s, double size) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        new Typeface("Segoe UI"), size, Brushes.White, 1);
}
