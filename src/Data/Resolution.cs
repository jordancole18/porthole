namespace Porthole.Data;

/// <summary>A size a Mac can shrink its picture to. Height 0 is full size.</summary>
public sealed record Resolution(int Height, int Width, int PixelHeight, double Share)
{
    /// <summary>Exactly half, whatever the screen: what the old "Half size" setting meant.</summary>
    public const int Half = -1;
    private static readonly int[] Common = [1440, 1080, 900, 720, 540];

    /// <summary>How much a Mac should shrink a screen of this height for a chosen one.</summary>
    public static double Scale(int chosen, int nativeHeight) =>
        chosen == Half ? 0.5 : chosen <= 0 || chosen >= nativeHeight ? 1 : (double)chosen / nativeHeight;

    /// <summary>
    /// The choices for a screen: full size, the common heights below it, and exactly half, which
    /// replaces any common one close to it because it scales most cleanly.
    /// </summary>
    public static List<Resolution> For(int width, int height)
    {
        int half = (height + 1) / 2;
        var heights = Common.Where(h => h < height * 0.95 && h >= height * 0.3 && Math.Abs(h - half) > height * 0.06).Append(half).OrderDescending();
        return [new(0, width, height, 1), .. heights.Select(h =>
        {
            double scale = Scale(h, height);
            return new Resolution(h, (int)Math.Round(width * scale), h, scale * scale);
        })];
    }
}
