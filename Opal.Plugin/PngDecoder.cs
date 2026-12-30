using System.Buffers.Binary;
using System.IO.Compression;

namespace Opal.Plugin;

/// Minimal zero-dependency PNG decoder returning straight RGBA8888 pixels.
/// Handles standard 8-bit and 16-bit non-interlaced PNGs produced by Jellyfin's IImageProcessor.
internal static class PngDecoder
{
    private const int MaxDimension = 4096;
    private const int MaxPixelBytes = 16 * 1024 * 1024;
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static bool TryDecode(ReadOnlySpan<byte> data, out int width, out int height, out byte[] rgba)
    {
        width = 0;
        height = 0;
        rgba = [];
        if (data.Length < 33 || !data[..8].SequenceEqual(Signature))
        {
            return false;
        }

        var bitDepth = 0;
        var colorType = 0;
        var interlace = 0;
        var seenIhdr = false;
        byte[]? palette = null;
        byte[]? transparency = null;
        using var idat = new MemoryStream();

        var offset = 8;
        while (offset + 12 <= data.Length)
        {
            var chunkLength = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));
            if (chunkLength < 0 || offset + 12L + chunkLength > data.Length)
            {
                return false;
            }
            var type = data.Slice(offset + 4, 4);
            var payload = data.Slice(offset + 8, chunkLength);
            offset += 12 + chunkLength;

            if (type.SequenceEqual("IHDR"u8))
            {
                if (chunkLength != 13) return false;
                width = BinaryPrimitives.ReadInt32BigEndian(payload[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
                bitDepth = payload[8];
                colorType = payload[9];
                var compression = payload[10];
                var filter = payload[11];
                interlace = payload[12];
                if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension
                    || (long)width * height * 4 > MaxPixelBytes
                    || compression != 0 || filter != 0 || interlace != 0)
                {
                    return false;
                }
                if (bitDepth != 8 && bitDepth != 16) return false;
                if (colorType == 3 && bitDepth != 8) return false;
                seenIhdr = true;
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                palette = payload.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                transparency = payload.ToArray();
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(payload);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
        }

        if (!seenIhdr || idat.Length == 0)
        {
            return false;
        }

        var channels = colorType switch
        {
            0 => 1, // Grayscale
            2 => 3, // RGB
            3 => 1, // Indexed
            4 => 2, // Grayscale + Alpha
            6 => 4, // RGBA
            _ => 0,
        };
        if (channels == 0) return false;

        var bytesPerSample = bitDepth / 8;
        var bpp = channels * bytesPerSample;
        var stride = width * bpp;
        var expectedRaw = (long)height * (stride + 1);
        if (expectedRaw > MaxPixelBytes * 2L) return false;

        var raw = new byte[expectedRaw];
        try
        {
            idat.Position = 0;
            using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
            var read = 0;
            while (read < raw.Length)
            {
                var n = zlib.Read(raw, read, raw.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < raw.Length) return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }

        var prior = new byte[stride];
        var current = new byte[stride];
        rgba = new byte[width * height * 4];

        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (stride + 1);
            var filterType = raw[rowStart];
            var src = raw.AsSpan(rowStart + 1, stride);
            if (!Unfilter(filterType, src, prior, current, bpp))
            {
                return false;
            }

            var outRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var dst = outRow + x * 4;
                var idx = x * bpp;
                switch (colorType)
                {
                    case 0:
                    {
                        var g = current[idx];
                        byte a = 255;
                        if (transparency is { Length: >= 2 } && bitDepth == 8 && g == transparency[1]) a = 0;
                        rgba[dst] = g;
                        rgba[dst + 1] = g;
                        rgba[dst + 2] = g;
                        rgba[dst + 3] = a;
                        break;
                    }
                    case 2:
                    {
                        var r = current[idx];
                        var g = current[idx + bytesPerSample];
                        var b = current[idx + 2 * bytesPerSample];
                        byte a = 255;
                        if (transparency is { Length: >= 6 } && bitDepth == 8
                            && r == transparency[1] && g == transparency[3] && b == transparency[5])
                        {
                            a = 0;
                        }
                        rgba[dst] = r;
                        rgba[dst + 1] = g;
                        rgba[dst + 2] = b;
                        rgba[dst + 3] = a;
                        break;
                    }
                    case 3:
                    {
                        if (palette is null) return false;
                        var pi = current[idx];
                        if (pi * 3 + 2 >= palette.Length) return false;
                        rgba[dst] = palette[pi * 3];
                        rgba[dst + 1] = palette[pi * 3 + 1];
                        rgba[dst + 2] = palette[pi * 3 + 2];
                        rgba[dst + 3] = transparency is not null && pi < transparency.Length ? transparency[pi] : (byte)255;
                        break;
                    }
                    case 4:
                    {
                        var g = current[idx];
                        var a = current[idx + bytesPerSample];
                        rgba[dst] = g;
                        rgba[dst + 1] = g;
                        rgba[dst + 2] = g;
                        rgba[dst + 3] = a;
                        break;
                    }
                    case 6:
                    {
                        rgba[dst] = current[idx];
                        rgba[dst + 1] = current[idx + bytesPerSample];
                        rgba[dst + 2] = current[idx + 2 * bytesPerSample];
                        rgba[dst + 3] = current[idx + 3 * bytesPerSample];
                        break;
                    }
                }
            }

            (prior, current) = (current, prior);
        }

        return true;
    }

    private static bool Unfilter(byte filter, ReadOnlySpan<byte> src, ReadOnlySpan<byte> prior, Span<byte> dst, int bpp)
    {
        switch (filter)
        {
            case 0: // None
                src.CopyTo(dst);
                return true;
            case 1: // Sub
                for (var i = 0; i < src.Length; i++)
                {
                    var left = i >= bpp ? dst[i - bpp] : 0;
                    dst[i] = (byte)(src[i] + left);
                }
                return true;
            case 2: // Up
                for (var i = 0; i < src.Length; i++)
                {
                    dst[i] = (byte)(src[i] + prior[i]);
                }
                return true;
            case 3: // Average
                for (var i = 0; i < src.Length; i++)
                {
                    var left = i >= bpp ? dst[i - bpp] : 0;
                    dst[i] = (byte)(src[i] + ((left + prior[i]) >> 1));
                }
                return true;
            case 4: // Paeth
                for (var i = 0; i < src.Length; i++)
                {
                    var a = i >= bpp ? dst[i - bpp] : 0;
                    var b = prior[i];
                    var c = i >= bpp ? prior[i - bpp] : 0;
                    dst[i] = (byte)(src[i] + Paeth(a, b, c));
                }
                return true;
            default:
                return false;
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
