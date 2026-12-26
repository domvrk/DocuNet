using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Pdf;

/// <summary>
/// Converts rows of packed PDF image samples (§8.9.5.2) into one byte per sample, and those into Gray8 or Rgb24 pixels.
/// </summary>
/// <remarks>
/// An instance holds the lookup tables of one image, built once for all of its rows. The row methods are compiled fully
/// optimized from their first call: converting a single image takes only a few thousand calls, most of which would
/// otherwise run before the runtime replaces its quickly compiled first version.
/// </remarks>
internal sealed class PdfSampleConverter
{
    /// <summary>Images with fewer samples are unpacked one by one: filling the expansion table would take longer.</summary>
    private const int MinSamplesForExpansion = 256;

    private readonly int _bitsPerComponent;

    /// <summary>
    /// For 1-, 2- and 4-bit samples: what each source byte expands to, its first sample in the lowest byte. Empty for
    /// other samples and for small images.
    /// </summary>
    private readonly ulong[] _expanded = [];

    /// <summary>One table per component still to be applied to each output byte; empty when there is nothing left to map.</summary>
    private readonly byte[][] _luts = [];

    /// <summary>Creates a converter mapping the samples of component <c>c</c> through <c>luts[c]</c>.</summary>
    /// <param name="bitsPerComponent">1, 2, 4, 8 or 16; only the high byte of a 16-bit sample is used.</param>
    /// <param name="luts">One table per component, with an entry for every sample value (256 for 16-bit samples).</param>
    /// <param name="sampleCount">The number of samples in the image, which decides whether a table pays off.</param>
    public PdfSampleConverter(int bitsPerComponent, byte[][] luts, long sampleCount)
    {
        _bitsPerComponent = bitsPerComponent;
        bool sameForAll = Array.TrueForAll(luts, lut => lut.AsSpan().SequenceEqual(luts[0]));
        if (bitsPerComponent < 8 && sampleCount >= MinSamplesForExpansion)
        {
            // A mapping shared by all components is folded into the expansion.
            _expanded = BuildExpansion(bitsPerComponent, sameForAll ? luts[0] : null);
            _luts = sameForAll ? [] : luts;
        }
        else if (bitsPerComponent < 8 || !sameForAll || !IsIdentity(luts[0]))
        {
            _luts = luts;
        }
    }

    /// <summary>True when the samples, as stored, already are the output of <see cref="MapRow"/>.</summary>
    public bool IsIdentityMapping => _bitsPerComponent == 8 && _luts.Length == 0;

    /// <summary>Converts one row of samples, starting at a byte boundary, to one mapped byte per sample.</summary>
    /// <param name="row">The packed samples.</param>
    /// <param name="output">Receives the row; its length is the number of samples to convert.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void MapRow(ReadOnlySpan<byte> row, Span<byte> output)
    {
        switch (_bitsPerComponent)
        {
            case 8:
                row[..output.Length].CopyTo(output);
                break;
            case 16:
                for (int i = 0; i < output.Length; i++)
                {
                    output[i] = row[i * 2]; // keep the high byte
                }

                break;
            default:
                Expand(row, output);
                break;
        }

        for (int c = 0; c < _luts.Length; c++)
        {
            byte[] lut = _luts[c];
            for (int i = c; i < output.Length; i += _luts.Length)
            {
                output[i] = lut[output[i]];
            }
        }
    }

    /// <summary>
    /// Converts CMYK pixels (4 bytes each) to RGB (3 bytes each) with a simple, device-independent formula:
    /// <c>(255 − ink) × (255 − black) / 255</c>, rounded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void CmykToRgb(ReadOnlySpan<byte> cmyk, Span<byte> rgb)
    {
        int width = rgb.Length / 3;
        int x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<ushort> blackOfEachPixel = Vector128.Create((ushort)3, 3, 3, 3, 7, 7, 7, 7);
            Vector128<byte> dropFourth = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0xFF, 0xFF, 0xFF, 0xFF);

            // Storing 16 bytes (12 of them pixels) at pixel x needs x*3 + 16 <= width*3, i.e. x <= width - 6.
            for (; x <= width - 6; x += 4)
            {
                (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(~Vector128.Create(cmyk.Slice(x * 4, 16)));
                low = DivideBy255(low * Vector128.Shuffle(low, blackOfEachPixel));
                high = DivideBy255(high * Vector128.Shuffle(high, blackOfEachPixel));
                Vector128.Shuffle(Vector128.Narrow(low, high), dropFourth).CopyTo(rgb.Slice(x * 3, 16));
            }
        }

        for (; x < width; x++)
        {
            ReadOnlySpan<byte> source = cmyk.Slice(x * 4, 4);
            Span<byte> target = rgb.Slice(x * 3, 3);
            int k = 255 - source[3];
            target[0] = (byte)((((255 - source[0]) * k) + 127) / 255);
            target[1] = (byte)((((255 - source[1]) * k) + 127) / 255);
            target[2] = (byte)((((255 - source[2]) * k) + 127) / 255);
        }
    }

    /// <summary>Paints one pixel per palette index.</summary>
    /// <param name="indices">One index per pixel.</param>
    /// <param name="colors">256 colors, red in the lowest byte, then green and blue.</param>
    /// <param name="rgb">Receives 3 bytes per pixel.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void PaletteToRgb(ReadOnlySpan<byte> indices, ReadOnlySpan<uint> colors, Span<byte> rgb)
    {
        colors = colors[..256];
        int last = indices.Length - 1;
        for (int x = 0; x < last; x++)
        {
            // Four bytes are stored; the next pixel overwrites the fourth.
            BinaryPrimitives.WriteUInt32LittleEndian(rgb.Slice(x * 3, 4), colors[indices[x]]);
        }

        uint color = colors[indices[last]];
        Span<byte> end = rgb.Slice(last * 3, 3);
        end[0] = (byte)color;
        end[1] = (byte)(color >> 8);
        end[2] = (byte)(color >> 16);
    }

    /// <summary><c>(value + 127) / 255</c> for values up to 255 × 255.</summary>
    private static Vector128<ushort> DivideBy255(Vector128<ushort> value)
    {
        value += Vector128.Create((ushort)127);
        return (value + Vector128<ushort>.One + (value >>> 8)) >>> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Expand(ReadOnlySpan<byte> row, Span<byte> output)
    {
        int samplesPerByte = 8 / _bitsPerComponent;
        if (_expanded.Length == 0)
        {
            int maxSample = (1 << _bitsPerComponent) - 1;
            for (int s = 0; s < output.Length; s++)
            {
                output[s] = (byte)((row[s / samplesPerByte] >> (8 - (_bitsPerComponent * ((s % samplesPerByte) + 1)))) & maxSample);
            }

            return;
        }

        ReadOnlySpan<ulong> expanded = _expanded.AsSpan(0, 256);
        int source = 0;
        int i = 0;
        for (; i <= output.Length - 8; i += samplesPerByte)
        {
            // Eight bytes are stored; the next source byte overwrites those past its samples.
            BinaryPrimitives.WriteUInt64LittleEndian(output.Slice(i, 8), expanded[row[source++]]);
        }

        for (; i < output.Length; i++)
        {
            output[i] = (byte)(expanded[row[i / samplesPerByte]] >> (8 * (i % samplesPerByte)));
        }
    }

    /// <summary>Tabulates the samples packed in each byte value, mapped through <paramref name="lut"/> (as they are if null).</summary>
    private static ulong[] BuildExpansion(int bitsPerComponent, byte[]? lut)
    {
        int samplesPerByte = 8 / bitsPerComponent;
        int maxSample = (1 << bitsPerComponent) - 1;
        ulong[] expanded = new ulong[256];
        for (int value = 0; value < expanded.Length; value++)
        {
            ulong samples = 0;
            for (int i = 0; i < samplesPerByte; i++)
            {
                int sample = (value >> (8 - (bitsPerComponent * (i + 1)))) & maxSample;
                samples |= (ulong)(lut is null ? sample : lut[sample]) << (8 * i);
            }

            expanded[value] = samples;
        }

        return expanded;
    }

    private static bool IsIdentity(byte[] lut)
    {
        for (int i = 0; i < lut.Length; i++)
        {
            if (lut[i] != i)
            {
                return false;
            }
        }

        return true;
    }
}
