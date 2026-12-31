namespace Porthole.Rfb;

/// <summary>Remote screen contents as 32-bit BGRX pixels.</summary>
public sealed class Framebuffer
{
    public int Width { get; }
    public int Height { get; }
    public int[] Pixels { get; }

    public Framebuffer(int width, int height)
    {
        // The size comes from the server, so don't let it ask for unlimited memory.
        if (width > 16384 || height > 16384 || (long)width * height > 67_108_864)
            throw new RfbException($"The server reported an unreasonable screen size ({width}x{height}).");
        Width = width;
        Height = height;
        Pixels = new int[width * height];
    }

    public void Fill(int x, int y, int w, int h, int color)
    {
        for (int row = y; row < y + h; row++)
            Pixels.AsSpan(row * Width + x, w).Fill(color);
    }

    public void Copy(int srcX, int srcY, int x, int y, int w, int h)
    {
        // Pick the row order so overlapping copies don't read rows already overwritten.
        for (int i = 0; i < h; i++)
        {
            int row = srcY < y ? h - 1 - i : i;
            Array.Copy(Pixels, (srcY + row) * Width + srcX, Pixels, (y + row) * Width + x, w);
        }
    }
}

public readonly record struct Rect(int X, int Y, int W, int H)
{
    public Rect Union(Rect o)
    {
        int x = Math.Min(X, o.X), y = Math.Min(Y, o.Y);
        return new Rect(x, y, Math.Max(X + W, o.X + o.W) - x, Math.Max(Y + H, o.Y + o.H) - y);
    }
}

public class RfbException(string message) : Exception(message);

/// <summary>The server rejected the username or password.</summary>
public sealed class RfbAuthException(string message) : RfbException(message);
