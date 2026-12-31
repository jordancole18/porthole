using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace Porthole.Rfb;

/// <summary>Reads big-endian RFB values from a stream.</summary>
public sealed class WireReader(Stream stream)
{
    private readonly byte[] _small = new byte[4];
    private byte[] _row = [];

    /// <summary>Pixels arrive as 16-bit 5-6-5 instead of 32-bit.</summary>
    public bool ReducedColor { get; set; }

    /// <summary>Total bytes read, for the speed display.</summary>
    public long BytesRead { get; private set; }

    public static int Expand565(int c)
    {
        int r = c >> 11 & 31, g = c >> 5 & 63, b = c & 31;
        return (r << 3 | r >> 2) << 16 | (g << 2 | g >> 4) << 8 | b << 3 | b >> 2;
    }

    public void Fill(Span<byte> buffer) => stream.ReadExactly(buffer);

    public byte[] Bytes(int count)
    {
        var data = new byte[count];
        stream.ReadExactly(data);
        BytesRead += count;
        return data;
    }

    public byte U8()
    {
        stream.ReadExactly(_small, 0, 1);
        return _small[0];
    }

    public ushort U16()
    {
        stream.ReadExactly(_small, 0, 2);
        return BinaryPrimitives.ReadUInt16BigEndian(_small);
    }

    public uint U32()
    {
        stream.ReadExactly(_small, 0, 4);
        return BinaryPrimitives.ReadUInt32BigEndian(_small);
    }

    public int S32() => unchecked((int)U32());

    /// <summary>One 4-byte pixel, in the BGRX layout we ask the server for.</summary>
    public int Pixel()
    {
        if (ReducedColor)
        {
            stream.ReadExactly(_small, 0, 2);
            return Expand565(_small[0] | _small[1] << 8);
        }
        stream.ReadExactly(_small, 0, 4);
        return BinaryPrimitives.ReadInt32LittleEndian(_small) & 0xFFFFFF;
    }

    public void Pixels(Span<int> destination)
    {
        BytesRead += destination.Length * (ReducedColor ? 2 : 4);
        if (!ReducedColor)
        {
            stream.ReadExactly(MemoryMarshal.AsBytes(destination));
            return;
        }
        int length = destination.Length * 2;
        if (_row.Length < length) _row = new byte[length];
        stream.ReadExactly(_row, 0, length);
        for (int i = 0; i < destination.Length; i++)
            destination[i] = Expand565(_row[i * 2] | _row[i * 2 + 1] << 8);
    }

    public void Skip(long count)
    {
        var scratch = new byte[(int)Math.Min(count, 8192)];
        while (count > 0)
        {
            int n = (int)Math.Min(count, scratch.Length);
            stream.ReadExactly(scratch, 0, n);
            count -= n;
        }
    }
}
