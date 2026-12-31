using System.IO;
using System.IO.Compression;

namespace Porthole.Rfb;

/// <summary>Decoders for the pixel encodings we advertise.</summary>
public sealed class Decoders : IDisposable
{
    private readonly FeedStream _feed = new();
    private readonly ZLibStream _zlib;
    private readonly Inflated _inflated;

    public Decoders()
    {
        // ZRLE uses one zlib stream for the whole session, so this must outlive each rectangle.
        _zlib = new ZLibStream(_feed, CompressionMode.Decompress);
        _inflated = new Inflated(_zlib);
    }

    public bool ReducedColor { get => _inflated.ReducedColor; set => _inflated.ReducedColor = value; }

    public static void Raw(WireReader r, Framebuffer fb, Rect a)
    {
        for (int row = 0; row < a.H; row++)
            r.Pixels(fb.Pixels.AsSpan((a.Y + row) * fb.Width + a.X, a.W));
    }

    public static void Hextile(WireReader r, Framebuffer fb, Rect a)
    {
        int bg = 0, fg = 0;
        for (int ty = a.Y; ty < a.Y + a.H; ty += 16)
        {
            int th = Math.Min(16, a.Y + a.H - ty);
            for (int tx = a.X; tx < a.X + a.W; tx += 16)
            {
                int tw = Math.Min(16, a.X + a.W - tx);
                int flags = r.U8();
                if ((flags & 1) != 0)
                {
                    Raw(r, fb, new Rect(tx, ty, tw, th));
                    continue;
                }
                if ((flags & 2) != 0) bg = r.Pixel();
                if ((flags & 4) != 0) fg = r.Pixel();
                fb.Fill(tx, ty, tw, th, bg);
                if ((flags & 8) == 0) continue;

                int count = r.U8();
                for (int i = 0; i < count; i++)
                {
                    int color = (flags & 16) != 0 ? r.Pixel() : fg;
                    int xy = r.U8(), wh = r.U8();
                    int sx = xy >> 4, sy = xy & 15, sw = (wh >> 4) + 1, sh = (wh & 15) + 1;
                    if (sx + sw > tw || sy + sh > th) throw new RfbException("Bad Hextile data from the server.");
                    fb.Fill(tx + sx, ty + sy, sw, sh, color);
                }
            }
        }
    }

    public void Zrle(WireReader r, Framebuffer fb, Rect a)
    {
        uint length = r.U32();
        if (length > 256 * 1024 * 1024) throw new RfbException("Bad ZRLE data from the server.");
        _feed.Append(r.Bytes((int)length));

        Span<int> palette = stackalloc int[128];
        Span<byte> packed = stackalloc byte[32];
        Span<int> tile = stackalloc int[64 * 64];

        for (int ty = a.Y; ty < a.Y + a.H; ty += 64)
        {
            int th = Math.Min(64, a.Y + a.H - ty);
            for (int tx = a.X; tx < a.X + a.W; tx += 64)
            {
                int tw = Math.Min(64, a.X + a.W - tx);
                int total = tw * th;
                int mode = _inflated.U8();
                int paletteSize = mode & 127;
                bool rle = (mode & 128) != 0;

                if (mode is > 16 and < 128 or 129) throw new RfbException("Bad ZRLE tile from the server.");
                for (int i = 0; i < paletteSize; i++) palette[i] = _inflated.CPixel();

                if (mode == 1)
                {
                    fb.Fill(tx, ty, tw, th, palette[0]);
                    continue;
                }

                if (mode == 0)
                {
                    for (int i = 0; i < total; i++) tile[i] = _inflated.CPixel();
                }
                else if (!rle)
                {
                    int bits = paletteSize == 2 ? 1 : paletteSize <= 4 ? 2 : 4;
                    int rowBytes = (tw * bits + 7) / 8;
                    for (int y = 0; y < th; y++)
                    {
                        _inflated.Fill(packed[..rowBytes]);
                        for (int x = 0; x < tw; x++)
                        {
                            int bit = x * bits;
                            int index = packed[bit >> 3] >> (8 - bits - (bit & 7)) & ((1 << bits) - 1);
                            if (index >= paletteSize) throw new RfbException("Bad ZRLE palette index.");
                            tile[y * tw + x] = palette[index];
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < total;)
                    {
                        int color, run = 1;
                        if (paletteSize == 0)
                        {
                            color = _inflated.CPixel();
                            run = RunLength();
                        }
                        else
                        {
                            int index = _inflated.U8();
                            if ((index & 127) >= paletteSize) throw new RfbException("Bad ZRLE palette index.");
                            color = palette[index & 127];
                            if ((index & 128) != 0) run = RunLength();
                        }
                        if (run > total - i) throw new RfbException("Bad ZRLE run length.");
                        tile.Slice(i, run).Fill(color);
                        i += run;
                    }
                }

                for (int y = 0; y < th; y++)
                    tile.Slice(y * tw, tw).CopyTo(fb.Pixels.AsSpan((ty + y) * fb.Width + tx, tw));
            }
        }
    }

    private int RunLength()
    {
        int length = 1, b;
        do
        {
            b = _inflated.U8();
            length += b;
            if (length > 64 * 64) throw new RfbException("Bad ZRLE run length.");
        } while (b == 255);
        return length;
    }

    public void Dispose() => _zlib.Dispose();

    /// <summary>
    /// Buffers decompressed bytes. Tiles are read a few bytes at a time, and going to zlib for each
    /// read made whole frames about 40 times slower.
    /// </summary>
    private sealed class Inflated(Stream zlib)
    {
        private readonly byte[] _buffer = new byte[65536];
        private int _next, _end;

        public bool ReducedColor;

        public int U8()
        {
            if (_next == _end) Refill(1);
            return _buffer[_next++];
        }

        public int CPixel()
        {
            if (ReducedColor)
            {
                if (_end - _next < 2) Refill(2);
                int at = _next;
                _next = at + 2;
                return WireReader.Expand565(_buffer[at] | _buffer[at + 1] << 8);
            }
            if (_end - _next < 3) Refill(3);
            int i = _next;
            _next = i + 3;
            return _buffer[i] | _buffer[i + 1] << 8 | _buffer[i + 2] << 16;
        }

        public void Fill(Span<byte> target)
        {
            if (_end - _next < target.Length) Refill(target.Length);
            _buffer.AsSpan(_next, target.Length).CopyTo(target);
            _next += target.Length;
        }

        private void Refill(int needed)
        {
            _buffer.AsSpan(_next, _end - _next).CopyTo(_buffer);
            _end -= _next;
            _next = 0;
            while (_end < needed)
            {
                int n = zlib.Read(_buffer, _end, _buffer.Length - _end);
                if (n == 0) throw new RfbException("Truncated ZRLE data from the server.");
                _end += n;
            }
        }
    }

    /// <summary>Hands queued compressed chunks to the inflater, across rectangles.</summary>
    private sealed class FeedStream : Stream
    {
        private readonly Queue<byte[]> _chunks = new();
        private int _offset;

        public void Append(byte[] data)
        {
            if (data.Length > 0) _chunks.Enqueue(data);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (!_chunks.TryPeek(out var chunk)) return 0;
            int n = Math.Min(buffer.Length, chunk.Length - _offset);
            chunk.AsSpan(_offset, n).CopyTo(buffer);
            _offset += n;
            if (_offset == chunk.Length)
            {
                _chunks.Dequeue();
                _offset = 0;
            }
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
