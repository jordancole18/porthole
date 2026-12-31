using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Porthole.Rfb;

/// <summary>
/// The Mac clipboard's wire format: a zlib-compressed run of items, each a count of flavors (types), each
/// flavor a counted name, a reserved number, counted key and value tags, and counted data. We use only text.
/// </summary>
public static class AppleClipboard
{
    private const string TextFlavor = "public.utf8-plain-text";
    private const int MaxText = 8 * 1024 * 1024;
    public const int MaxPacked = 100 * 1024 * 1024;

    /// <summary>
    /// ViewerInfo, saying that we take status messages (0x14) and clipboard contents (0x1f), then
    /// AutoPasteboard, asking to hear when the clipboard changes.
    /// </summary>
    public static byte[] Start()
    {
        var m = new byte[66 + 8];
        m[0] = 0x21;
        m[3] = 62;  // bytes that follow
        m[5] = 1;   // application class, then id, version and system version
        m[9] = 2;
        m[13] = 6;
        m[17] = 1;
        m[25] = 26;
        m[29] = 6;
        m[33] = 2;
        m[36] = 0x08; // bit 20, counted from the most significant
        m[37] = 0x01; // bit 31
        m[66] = 0x15;
        m[69] = 1;
        return m;
    }

    /// <summary>Asks for the Mac's clipboard contents.</summary>
    public static byte[] Fetch() => [0x0b, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>The message that puts text on the Mac's clipboard, or null if it's too long.</summary>
    public static byte[]? Set(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > MaxText) return null;
        var name = Encoding.ASCII.GetBytes(TextFlavor);
        byte[] archive = [.. U32(1), .. U32(name.Length), .. name, .. U32(0), .. U32(0), .. U32(data.Length), .. data];

        using var packed = new MemoryStream();
        using var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize);
        zlib.Write(archive);
        zlib.Flush(); // the Mac expects a flushed stream, not a finished one
        return [0x1f, 0, 0, 0, 0, 0, 0, 0, .. U32(archive.Length), .. U32((int)packed.Length), .. packed.ToArray()];
    }

    /// <summary>The first text in a clipboard archive, or null if there's none or it's damaged.</summary>
    public static string? Text(byte[] packed)
    {
        using var zlib = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
        var number = new byte[4];
        try
        {
            while (true)
            {
                for (uint flavors = Number(); flavors > 0; flavors--)
                {
                    uint nameLength = Number();
                    if (nameLength > 4096) return null;
                    string name = Encoding.UTF8.GetString(Take(nameLength));
                    Number();
                    for (long tags = Number() * 2L; tags > 0; tags--) Skip(Number());
                    uint length = Number();
                    // No data is only a promise of some.
                    if (name == TextFlavor && length > 0)
                        return length > MaxText ? null : Encoding.UTF8.GetString(Take(length));
                    Skip(length);
                }
            }
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException)
        {
            return null;
        }

        uint Number()
        {
            zlib.ReadExactly(number);
            return BinaryPrimitives.ReadUInt32BigEndian(number);
        }

        byte[] Take(uint count)
        {
            var bytes = new byte[count];
            zlib.ReadExactly(bytes);
            return bytes;
        }

        void Skip(uint count)
        {
            var scrap = new byte[Math.Min(count, 65536)];
            for (long left = count; left > 0; left -= scrap.Length)
                zlib.ReadExactly(scrap, 0, (int)Math.Min(left, scrap.Length));
        }
    }

    private static byte[] U32(int value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        return b;
    }
}
