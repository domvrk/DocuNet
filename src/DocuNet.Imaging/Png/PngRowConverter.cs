using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Png;

/// <summary>Converts reconstructed PNG scanlines to the pixel format of the decoded image, a row at a time.</summary>
internal sealed class PngRowConverter
{
    private readonly int _bitDepth;
    private readonly int _colorType;
    private readonly PixelFormat _format;

    /// <summary>The number of palette entries; 0 for an image without a palette.</summary>
    private readonly int _paletteEntries;

    /// <summary>The output pixel (little-endian, 1, 3 or 4 bytes) of each sample value, for one packed sample per pixel.</summary>
    private readonly uint[]? _lookup;

    /// <summary>The transparent color of a gray or RGB image as full 16-bit samples, or null.</summary>
    private readonly (int R, int G, int B)? _key;

    /// <summary>The unpacked samples of a scanline with fewer than 8 bits per pixel.</summary>
    private readonly byte[] _samples = [];

    /// <summary>A converted row of an interlaced pass, before its pixels are spread over the image row.</summary>
    private readonly byte[] _pass = [];

    /// <param name="width">The image width.</param>
    /// <param name="bitDepth">Bits per sample.</param>
    /// <param name="colorType">The PNG color type.</param>
    /// <param name="interlaced">True for an Adam7 image.</param>
    /// <param name="palette">The <c>PLTE</c> entries, or null.</param>
    /// <param name="transparency">The <c>tRNS</c> chunk (already validated), or null.</param>
    /// <param name="format">The pixel format of the decoded image.</param>
    public PngRowConverter(int width, int bitDepth, int colorType, bool interlaced, byte[]? palette, byte[]? transparency, PixelFormat format)
    {
        _bitDepth = bitDepth;
        _colorType = colorType;
        _format = format;
        if (colorType is 0 or 2 && transparency is not null)
        {
            int Sample(int index) => BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(index * 2));
            _key = colorType == 0 ? (Sample(0), Sample(0), Sample(0)) : (Sample(0), Sample(1), Sample(2));
        }

        CopiesRows = !interlaced && bitDepth == 8 && (colorType == 6 || (colorType is 0 or 2 && _key is null));
        if (interlaced)
        {
            _pass = new byte[RowBytes(width)];
        }

        if (colorType == 3)
        {
            _paletteEntries = palette!.Length / 3;
            _lookup = PaletteLookup(palette, transparency);
        }
        else if (colorType == 0 && bitDepth <= 8 && format != PixelFormat.Mono1 && !CopiesRows)
        {
            _lookup = GrayLookup();
        }

        if (_lookup is not null && bitDepth < 8)
        {
            _samples = new byte[width];
        }
    }

    /// <summary>True when a scanline already is a row of the image, so it can be reconstructed in place there.</summary>
    public bool CopiesRows { get; }

    /// <summary>
    /// Converts the pixels of one scanline into <paramref name="output"/>, a row of the image. Returns the first palette
    /// index that has no entry, in which case the row is incomplete, or -1.
    /// </summary>
    /// <param name="row">The reconstructed scanline.</param>
    /// <param name="count">The number of pixels in it.</param>
    /// <param name="output">The image row.</param>
    /// <param name="x0">The column of the first pixel.</param>
    /// <param name="dx">The distance between the columns of two pixels; 1 outside interlaced passes.</param>
    public int Convert(ReadOnlySpan<byte> row, int count, Span<byte> output, int x0, int dx)
    {
        Span<byte> pixels = dx == 1 ? output : _pass.AsSpan(0, RowBytes(count));
        int invalid = ConvertPixels(row, count, pixels);
        if (dx != 1 && invalid < 0)
        {
            Spread(pixels, count, output, x0, dx);
        }

        return invalid;
    }

    private int RowBytes(int count) => _format == PixelFormat.Mono1 ? (count + 7) / 8 : count * (_format.GetBitsPerPixel() / 8);

    private int ConvertPixels(ReadOnlySpan<byte> row, int count, Span<byte> pixels)
    {
        if (_lookup is not null)
        {
            return MapSamples(row, count, pixels);
        }

        if (_format == PixelFormat.Mono1)
        {
            row.CopyTo(pixels);
            if ((count & 7) != 0)
            {
                pixels[row.Length - 1] &= (byte)(0xFF00 >> (count & 7)); // the unused bits of the last byte stay zero
            }
        }
        else if (_colorType == 4 || _key is not null)
        {
            if (_bitDepth == 16)
            {
                ExpandWide(row, count, pixels);
            }
            else if (_colorType == 4)
            {
                ExpandGrayAlpha(row, count, pixels);
            }
            else
            {
                ExpandRgbKey(row, count, pixels);
            }
        }
        else if (_bitDepth == 8)
        {
            row.CopyTo(pixels);
        }
        else if (_format.Is16Bit())
        {
            SwapSamples(row, pixels);
        }
        else
        {
            TakeHighBytes(row, pixels);
        }

        return -1;
    }

    /// <summary>Gray and palette images of at most 8 bits per sample: looks every pixel up.</summary>
    private int MapSamples(ReadOnlySpan<byte> row, int count, Span<byte> pixels)
    {
        ReadOnlySpan<byte> samples = row;
        if (_bitDepth < 8)
        {
            Unpack(row, _samples.AsSpan(0, count), _bitDepth);
            samples = _samples.AsSpan(0, count);
        }

        if (_colorType == 3)
        {
            int position = samples.IndexOfAnyExceptInRange((byte)0, (byte)(_paletteEntries - 1));
            if (position >= 0)
            {
                return samples[position];
            }
        }

        switch (_format.GetBitsPerPixel())
        {
            case 8:
                Map8(samples, _lookup, pixels);
                break;
            case 24:
                Map24(samples, _lookup, pixels);
                break;
            default:
                Map32(samples, _lookup, pixels);
                break;
        }

        return -1;
    }

    private uint[] GrayLookup()
    {
        var lookup = new uint[256];
        for (int sample = 0; sample < 1 << _bitDepth; sample++)
        {
            uint gray = SampleReader.To8Bit(sample, _bitDepth);
            uint alpha = sample == _key?.R ? 0u : 255u;
            lookup[sample] = _format == PixelFormat.Gray8 ? gray : (gray * 0x010101) | (alpha << 24);
        }

        return lookup;
    }

    private static uint[] PaletteLookup(byte[] palette, byte[]? alphas)
    {
        var lookup = new uint[256];
        for (int i = 0; i < palette.Length / 3; i++)
        {
            uint alpha = alphas is not null && i < alphas.Length ? alphas[i] : 255u;
            lookup[i] = palette[i * 3] | ((uint)palette[(i * 3) + 1] << 8) | ((uint)palette[(i * 3) + 2] << 16) | (alpha << 24);
        }

        return lookup;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Unpack(ReadOnlySpan<byte> row, Span<byte> samples, int bitDepth)
    {
        int mask = (1 << bitDepth) - 1;
        int perByte = 8 / bitDepth;
        int next = 0;
        foreach (byte packed in row)
        {
            int bits = packed;
            Span<byte> target = samples.Slice(next, Math.Min(perByte, samples.Length - next));
            for (int i = 0; i < target.Length; i++)
            {
                bits <<= bitDepth;
                target[i] = (byte)((bits >> 8) & mask);
            }

            next += target.Length;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Map8(ReadOnlySpan<byte> samples, ReadOnlySpan<uint> lookup, Span<byte> pixels)
    {
        pixels = pixels[..samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            pixels[i] = (byte)lookup[samples[i]];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Map24(ReadOnlySpan<byte> samples, ReadOnlySpan<uint> lookup, Span<byte> pixels)
    {
        int last = samples.Length - 1;
        for (int i = 0; i < last; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(pixels[(i * 3)..], lookup[samples[i]]); // the next pixel overwrites the fourth byte
        }

        uint color = lookup[samples[last]];
        BinaryPrimitives.WriteUInt16LittleEndian(pixels[(last * 3)..], (ushort)color);
        pixels[(last * 3) + 2] = (byte)(color >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Map32(ReadOnlySpan<byte> samples, ReadOnlySpan<uint> lookup, Span<byte> pixels)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(pixels[(i * 4)..], lookup[samples[i]]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ExpandGrayAlpha(ReadOnlySpan<byte> row, int count, Span<byte> pixels)
    {
        for (int i = 0; i < count; i++)
        {
            uint pixel = BinaryPrimitives.ReadUInt16LittleEndian(row[(i * 2)..]); // gray, then alpha
            BinaryPrimitives.WriteUInt32LittleEndian(pixels[(i * 4)..], ((pixel & 0xFF) * 0x0101) | (pixel << 16));
        }
    }

    /// <summary>8-bit RGB with a transparent color.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ExpandRgbKey(ReadOnlySpan<byte> row, int count, Span<byte> pixels)
    {
        (int keyR, int keyG, int keyB) = _key!.Value;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> pixel = row.Slice(i * 3, 3);
            bool transparent = pixel[0] == keyR && pixel[1] == keyG && pixel[2] == keyB;
            uint color = pixel[0] | ((uint)pixel[1] << 8) | ((uint)pixel[2] << 16);
            BinaryPrimitives.WriteUInt32LittleEndian(pixels[(i * 4)..], transparent ? color : color | 0xFF000000);
        }
    }

    /// <summary>16-bit gray + alpha, or 16-bit gray or RGB with a transparent color, to <c>Rgba64</c> or <c>Rgba32</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ExpandWide(ReadOnlySpan<byte> row, int count, Span<byte> pixels)
    {
        int channels = _colorType switch { 0 => 1, 4 => 2, _ => 3 };
        bool wide = _format == PixelFormat.Rgba64;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> pixel = row.Slice(i * channels * 2, channels * 2);
            int r = BinaryPrimitives.ReadUInt16BigEndian(pixel);
            int g = channels == 3 ? BinaryPrimitives.ReadUInt16BigEndian(pixel[2..]) : r;
            int b = channels == 3 ? BinaryPrimitives.ReadUInt16BigEndian(pixel[4..]) : r;
            int a = (r, g, b) == _key ? 0 : 65535;
            if (channels == 2)
            {
                a = BinaryPrimitives.ReadUInt16BigEndian(pixel[2..]);
            }

            if (wide)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(pixels[(i * 8)..], (uint)(r | (g << 16)) | ((ulong)(uint)(b | (a << 16)) << 32));
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(pixels[(i * 4)..], (uint)((r >> 8) | (g & 0xFF00) | ((b & 0xFF00) << 8) | ((a & 0xFF00) << 16)));
            }
        }
    }

    /// <summary>Stores big-endian 16-bit samples as little-endian ones.</summary>
    private static void SwapSamples(ReadOnlySpan<byte> row, Span<byte> pixels)
    {
        if (BitConverter.IsLittleEndian)
        {
            BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, ushort>(row), MemoryMarshal.Cast<byte, ushort>(pixels));
        }
        else
        {
            for (int i = 0; i < row.Length; i += 2)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(pixels[i..], BinaryPrimitives.ReadUInt16BigEndian(row[i..]));
            }
        }
    }

    /// <summary>Reduces big-endian 16-bit samples to their high byte, the first of the two.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TakeHighBytes(ReadOnlySpan<byte> row, Span<byte> samples)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Vector128<ushort> first = Vector128.Create((ushort)0xFF);
            for (; i <= (row.Length / 2) - 16; i += 16)
            {
                Vector128<ushort> lower = Vector128.Create(row[(i * 2)..]).AsUInt16() & first;
                Vector128<ushort> upper = Vector128.Create(row[((i * 2) + 16)..]).AsUInt16() & first;
                Vector128.Narrow(lower, upper).CopyTo(samples[i..]);
            }
        }

        for (; i < row.Length / 2; i++)
        {
            samples[i] = row[i * 2];
        }
    }

    /// <summary>Stores the pixels of an interlaced pass at their columns.</summary>
    private void Spread(ReadOnlySpan<byte> pixels, int count, Span<byte> output, int x0, int dx)
    {
        switch (_format.GetBitsPerPixel())
        {
            case 1:
                for (int i = 0, x = x0; i < count; i++, x += dx)
                {
                    int bit = (pixels[i >> 3] >> (7 - (i & 7))) & 1;
                    output[x >> 3] |= (byte)(bit << (7 - (x & 7)));
                }

                break;
            case 8:
                Spread<byte>(pixels, output, x0, dx);
                break;
            case 16:
                Spread<ushort>(pixels, output, x0, dx);
                break;
            case 24:
                Spread<Rgb24Pixel>(pixels, output, x0, dx);
                break;
            case 32:
                Spread<uint>(pixels, output, x0, dx);
                break;
            case 48:
                Spread<Rgb48Pixel>(pixels, output, x0, dx);
                break;
            default:
                Spread<ulong>(pixels, output, x0, dx);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Spread<T>(ReadOnlySpan<byte> pixels, Span<byte> output, int x0, int dx)
        where T : struct
    {
        ReadOnlySpan<T> source = MemoryMarshal.Cast<byte, T>(pixels);
        Span<T> target = MemoryMarshal.Cast<byte, T>(output);
        for (int i = 0, x = x0; i < source.Length; i++, x += dx)
        {
            target[x] = source[i];
        }
    }

    private readonly record struct Rgb24Pixel(byte R, byte G, byte B);

    private readonly record struct Rgb48Pixel(ushort R, ushort G, ushort B);
}
