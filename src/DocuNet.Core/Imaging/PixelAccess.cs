using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Reads and writes single pixels of every <see cref="PixelFormat"/> as 8-bit (<see cref="RgbaColor"/>), 16-bit
/// (<see cref="Rgba64Color"/>) or normalized <c>[0, 1]</c> straight-alpha channels, in R, G, B, A order whatever the
/// storage order.
/// </summary>
/// <remarks>
/// <para>
/// Conversions between precisions are exact where possible: 8-bit values widen by <c>× 257</c> and 16-bit values narrow
/// by rounding <c>(v + 128) / 257</c>. Gray formats store the BT.601 luma of the color
/// (<see cref="RgbaColor.ToGray8"/>, or <see cref="Rgba64Color.ToGray16"/> when the color has 16-bit precision, narrowed
/// afterwards for an 8-bit gray target). Formats without alpha drop it; <see cref="PixelFormat.Mono1"/> stores white
/// when the 8-bit gray level is at least the threshold (128 unless given).
/// </para>
/// </remarks>
internal static class PixelAccess
{
    /// <summary>Reads the little-endian 16-bit channel at byte offset <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort ReadU16(ReadOnlySpan<byte> row, int index) => BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(index, 2));

    /// <summary>Writes a little-endian 16-bit channel at byte offset <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteU16(Span<byte> row, int index, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(index, 2), value);

    /// <summary>True when bit <paramref name="x"/> of a <see cref="PixelFormat.Mono1"/> row is set (white).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MonoBit(ReadOnlySpan<byte> row, int x) => ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0;

    /// <summary>Sets or clears bit <paramref name="x"/> of a <see cref="PixelFormat.Mono1"/> row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetMonoBit(Span<byte> row, int x, bool white)
    {
        byte mask = (byte)(0x80 >> (x & 7));
        if (white)
        {
            row[x >> 3] |= mask;
        }
        else
        {
            row[x >> 3] &= (byte)~mask;
        }
    }

    /// <summary>Reads pixel <paramref name="x"/> as an 8-bit color (16-bit channels rounded).</summary>
    public static RgbaColor Read(ReadOnlySpan<byte> row, PixelFormat format, int x)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            {
                int i = x * 4;
                return new RgbaColor(row[i], row[i + 1], row[i + 2], row[i + 3]);
            }
            case PixelFormat.Rgb24:
            {
                int i = x * 3;
                return new RgbaColor(row[i], row[i + 1], row[i + 2], 255);
            }
            case PixelFormat.Gray8:
                return new RgbaColor(row[x], row[x], row[x], 255);
            case PixelFormat.Mono1:
                return MonoBit(row, x) ? RgbaColor.White : RgbaColor.Black;
            case PixelFormat.Bgra32:
            {
                int i = x * 4;
                return new RgbaColor(row[i + 2], row[i + 1], row[i], row[i + 3]);
            }
            case PixelFormat.Bgr24:
            {
                int i = x * 3;
                return new RgbaColor(row[i + 2], row[i + 1], row[i], 255);
            }
            case PixelFormat.GrayAlpha16:
            {
                byte g = row[x * 2];
                return new RgbaColor(g, g, g, row[(x * 2) + 1]);
            }
            case PixelFormat.Rgb48:
            case PixelFormat.Rgba64:
            case PixelFormat.Gray16:
                return Read64(row, format, x).ToRgbaColor();
            default:
                throw new InvalidOperationException($"Unsupported pixel format: {format}");
        }
    }

    /// <summary>Reads pixel <paramref name="x"/> as a 16-bit color (8-bit channels widened by × 257).</summary>
    public static Rgba64Color Read64(ReadOnlySpan<byte> row, PixelFormat format, int x)
    {
        switch (format)
        {
            case PixelFormat.Rgb48:
            {
                int i = x * 6;
                return new Rgba64Color(ReadU16(row, i), ReadU16(row, i + 2), ReadU16(row, i + 4), ushort.MaxValue);
            }
            case PixelFormat.Rgba64:
            {
                int i = x * 8;
                return new Rgba64Color(ReadU16(row, i), ReadU16(row, i + 2), ReadU16(row, i + 4), ReadU16(row, i + 6));
            }
            case PixelFormat.Gray16:
            {
                ushort g = ReadU16(row, x * 2);
                return new Rgba64Color(g, g, g, ushort.MaxValue);
            }
            default:
                return Rgba64Color.FromRgbaColor(Read(row, format, x));
        }
    }

    /// <summary>
    /// Writes an 8-bit color to pixel <paramref name="x"/> (widened exactly for 16-bit formats; BT.601 luma for gray;
    /// <see cref="PixelFormat.Mono1"/> white at a gray level of at least <paramref name="monoThreshold"/>).
    /// </summary>
    public static void Write(Span<byte> row, PixelFormat format, int x, RgbaColor color, byte monoThreshold = 128)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            {
                int i = x * 4;
                row[i] = color.R;
                row[i + 1] = color.G;
                row[i + 2] = color.B;
                row[i + 3] = color.A;
                return;
            }
            case PixelFormat.Rgb24:
            {
                int i = x * 3;
                row[i] = color.R;
                row[i + 1] = color.G;
                row[i + 2] = color.B;
                return;
            }
            case PixelFormat.Gray8:
                row[x] = color.ToGray8();
                return;
            case PixelFormat.Mono1:
                SetMonoBit(row, x, color.ToGray8() >= monoThreshold);
                return;
            case PixelFormat.Bgra32:
            {
                int i = x * 4;
                row[i] = color.B;
                row[i + 1] = color.G;
                row[i + 2] = color.R;
                row[i + 3] = color.A;
                return;
            }
            case PixelFormat.Bgr24:
            {
                int i = x * 3;
                row[i] = color.B;
                row[i + 1] = color.G;
                row[i + 2] = color.R;
                return;
            }
            case PixelFormat.GrayAlpha16:
                row[x * 2] = color.ToGray8();
                row[(x * 2) + 1] = color.A;
                return;
            case PixelFormat.Rgb48:
            case PixelFormat.Rgba64:
            case PixelFormat.Gray16:
                Write64(row, format, x, Rgba64Color.FromRgbaColor(color), monoThreshold);
                return;
            default:
                throw new InvalidOperationException($"Unsupported pixel format: {format}");
        }
    }

    /// <summary>
    /// Writes a 16-bit color to pixel <paramref name="x"/> (rounded to 8 bits for 8-bit formats; for gray targets the
    /// 16-bit luma <see cref="Rgba64Color.ToGray16"/> is computed first and then narrowed).
    /// </summary>
    public static void Write64(Span<byte> row, PixelFormat format, int x, Rgba64Color color, byte monoThreshold = 128)
    {
        switch (format)
        {
            case PixelFormat.Rgb48:
            {
                int i = x * 6;
                WriteU16(row, i, color.R);
                WriteU16(row, i + 2, color.G);
                WriteU16(row, i + 4, color.B);
                return;
            }
            case PixelFormat.Rgba64:
            {
                int i = x * 8;
                WriteU16(row, i, color.R);
                WriteU16(row, i + 2, color.G);
                WriteU16(row, i + 4, color.B);
                WriteU16(row, i + 6, color.A);
                return;
            }
            case PixelFormat.Gray16:
                WriteU16(row, x * 2, color.ToGray16());
                return;
            case PixelFormat.Gray8:
                row[x] = Rgba64Color.To8(color.ToGray16());
                return;
            case PixelFormat.Mono1:
                SetMonoBit(row, x, Rgba64Color.To8(color.ToGray16()) >= monoThreshold);
                return;
            case PixelFormat.GrayAlpha16:
                row[x * 2] = Rgba64Color.To8(color.ToGray16());
                row[(x * 2) + 1] = Rgba64Color.To8(color.A);
                return;
            default:
                Write(row, format, x, color.ToRgbaColor(), monoThreshold);
                return;
        }
    }

    /// <summary>The 8-bit BT.601 gray level of pixel <paramref name="x"/>, alpha ignored (as by <see cref="RasterImage.ConvertTo(PixelFormat, byte)"/>).</summary>
    public static byte Gray8(ReadOnlySpan<byte> row, PixelFormat format, int x) => format switch
    {
        PixelFormat.Gray8 => row[x],
        PixelFormat.GrayAlpha16 => row[x * 2],
        PixelFormat.Mono1 => MonoBit(row, x) ? (byte)255 : (byte)0,
        PixelFormat.Gray16 => Rgba64Color.To8(ReadU16(row, x * 2)),
        PixelFormat.Rgb48 or PixelFormat.Rgba64 => Rgba64Color.To8(Read64(row, format, x).ToGray16()),
        _ => Read(row, format, x).ToGray8(),
    };

    /// <summary>Reads pixel <paramref name="x"/> as straight-alpha channels in <c>[0, 1]</c> (alpha 1 for opaque formats).</summary>
    public static void ReadUnit(ReadOnlySpan<byte> row, PixelFormat format, int x, out double r, out double g, out double b, out double a)
    {
        if (format.Is16Bit())
        {
            // Divisions, not reciprocal multiplies: v × (1/65535) can land just below an exact midpoint and round the
            // other way than the same value read from another layout.
            Rgba64Color c = Read64(row, format, x);
            r = c.R / 65535.0;
            g = c.G / 65535.0;
            b = c.B / 65535.0;
            a = c.A / 65535.0;
            return;
        }

        RgbaColor color = Read(row, format, x);
        r = color.R / 255.0;
        g = color.G / 255.0;
        b = color.B / 255.0;
        a = color.A / 255.0;
    }

    /// <summary>
    /// Writes straight-alpha channels in <c>[0, 1]</c> (clamped, rounded half up to the format's precision) to pixel
    /// <paramref name="x"/>; gray formats store the luma of the rounded channels, and formats without alpha drop it.
    /// </summary>
    public static void WriteUnit(Span<byte> row, PixelFormat format, int x, double r, double g, double b, double a)
    {
        if (format.Is16Bit())
        {
            Write64(row, format, x, new Rgba64Color(ToU16(r), ToU16(g), ToU16(b), ToU16(a)));
        }
        else
        {
            Write(row, format, x, new RgbaColor(ToU8(r), ToU8(g), ToU8(b), ToU8(a)));
        }
    }

    /// <summary>
    /// The bytes of one pixel of <paramref name="format"/> showing <paramref name="color"/> (not for
    /// <see cref="PixelFormat.Mono1"/>); <paramref name="pixel"/> holds at least <see cref="PixelFormatExtensions.GetBytesPerPixel"/> bytes.
    /// </summary>
    public static void EncodeColor(RgbaColor color, PixelFormat format, Span<byte> pixel) => Write(pixel, format, 0, color);

    /// <summary>A <c>[0, 1]</c> value (clamped) rounded to 8 bits, halves up.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ToU8(double value) => (byte)((Math.Clamp(value, 0.0, 1.0) * 255.0) + 0.5);

    /// <summary>A <c>[0, 1]</c> value (clamped) rounded to 16 bits, halves up.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort ToU16(double value) => (ushort)((Math.Clamp(value, 0.0, 1.0) * 65535.0) + 0.5);

    /// <summary>
    /// A value on the 8-bit scale <c>[0, 255]</c> (clamped; NaN becomes 0) as a 16-bit channel: <c>round(v × 257)</c>,
    /// halves up. The float pipelines (resampling, filters) carry 16-bit channels as <c>v / 257</c>, so they share the
    /// 8-bit thresholds and formulas while keeping the fraction. The round trip through <c>/ 257</c> and <c>× 257</c> can
    /// land a few ulps below an exact half (e.g. the average of 66 and 67 as 66.49999999999999), so values within
    /// <see cref="MidpointSlack"/> of a half round up, as the exact arithmetic would.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort ScaledToU16(double value) => value >= 0 ? (ushort)((Math.Min(value, 255.0) * 257.0) + (0.5 + MidpointSlack)) : (ushort)0;

    /// <summary>
    /// The tolerance, in 16-bit steps, under which <see cref="ScaledToU16"/> treats a value as an exact half: far above the
    /// floating-point drift of the <c>/ 257</c> scale (about 1e-11 at 65535) and far below any meaningful fraction.
    /// </summary>
    private const double MidpointSlack = 1e-7;
}
