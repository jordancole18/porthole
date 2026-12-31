using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Porthole.Rfb;

namespace Porthole.UI;

internal static class RemoteCursor
{
    /// <summary>Builds a Windows cursor. Null (the normal arrow) if the remote pointer is invisible or unusable.</summary>
    public static Cursor? Create(CursorShape shape)
    {
        if (shape.Width is 0 or > 256 || shape.Height is 0 or > 256 || shape.Pixels.All(p => p == 0)) return null;

        // An in-memory .cur file: directory, bitmap header, bottom-up BGRA pixels, then an unused mask.
        int maskStride = (shape.Width + 31) / 32 * 4;
        int size = 40 + shape.Width * shape.Height * 4 + maskStride * shape.Height;
        var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((ushort)0); w.Write((ushort)2); w.Write((ushort)1);
        w.Write((byte)shape.Width); w.Write((byte)shape.Height); w.Write((ushort)0); // 256 wraps to 0, as the format wants
        w.Write((ushort)Math.Min(shape.HotX, shape.Width - 1)); w.Write((ushort)Math.Min(shape.HotY, shape.Height - 1));
        w.Write(size); w.Write(22);
        w.Write(40); w.Write(shape.Width); w.Write(shape.Height * 2);
        w.Write((ushort)1); w.Write((ushort)32);
        w.Write(new byte[24]);
        for (int y = shape.Height - 1; y >= 0; y--)
            w.Write(MemoryMarshal.AsBytes(shape.Pixels.AsSpan(y * shape.Width, shape.Width)));
        w.Write(new byte[maskStride * shape.Height]);
        w.Flush();
        stream.Position = 0;
        try { return new Cursor(stream); }
        catch (Exception e) when (e is IOException or ArgumentException or System.ComponentModel.Win32Exception) { return null; }
    }
}
