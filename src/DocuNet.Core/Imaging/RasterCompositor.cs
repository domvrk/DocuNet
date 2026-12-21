using System.Runtime.CompilerServices;

namespace DocuNet.Core.Imaging;

/// <summary>
/// The W3C compositing model (separable <see cref="BlendMode"/>s followed by a Porter–Duff
/// <see cref="AlphaCompositionMode"/>) in normalized <c>[0, 1]</c> straight-alpha channels, and reading and writing
/// single pixels of every <see cref="PixelFormat"/> in that space.
/// </summary>
/// <remarks>
/// Formats without alpha (<see cref="PixelFormat.Rgb24"/>, <see cref="PixelFormat.Bgr24"/>, <see cref="PixelFormat.Rgb48"/>,
/// <see cref="PixelFormat.Gray8"/>, <see cref="PixelFormat.Gray16"/>, <see cref="PixelFormat.Mono1"/>) are read as opaque.
/// When a result is not opaque there, it is flattened onto white (the library's default background for these formats):
/// <c>C = co + (1 − αo)</c>. Gray pixels are composited as <c>R = G = B = gray</c> and reduced back with the BT.601
/// weights of <see cref="RgbaColor.ToGray8"/> (<see cref="Rgba64Color.ToGray16"/> for 16-bit gray);
/// <see cref="PixelFormat.Mono1"/> stores white when that gray is at least 128. On the formats with alpha a result whose
/// rounded alpha is 0 is stored as transparent black. 16-bit formats are read and written at 16-bit precision.
/// </remarks>
internal static class RasterCompositor
{
    /// <summary>The separable blend function <c>B(Cb, Cs)</c> of <paramref name="mode"/>.</summary>
    public static double Blend(BlendMode mode, double cb, double cs)
    {
        switch (mode)
        {
            case BlendMode.Normal:
                return cs;
            case BlendMode.Multiply:
                return cb * cs;
            case BlendMode.Screen:
                return Screen(cb, cs);
            case BlendMode.Overlay:
                return HardLight(cs, cb);
            case BlendMode.Darken:
                return Math.Min(cb, cs);
            case BlendMode.Lighten:
                return Math.Max(cb, cs);
            case BlendMode.ColorDodge:
                if (cb <= 0)
                {
                    return 0;
                }

                return cs >= 1 ? 1 : Math.Min(1, cb / (1 - cs));
            case BlendMode.ColorBurn:
                if (cb >= 1)
                {
                    return 1;
                }

                return cs <= 0 ? 0 : 1 - Math.Min(1, (1 - cb) / cs);
            case BlendMode.HardLight:
                return HardLight(cb, cs);
            case BlendMode.SoftLight:
                if (cs <= 0.5)
                {
                    return cb - ((1 - (2 * cs)) * cb * (1 - cb));
                }

                double d = cb <= 0.25 ? ((((16 * cb) - 12) * cb) + 4) * cb : Math.Sqrt(cb);
                return cb + (((2 * cs) - 1) * (d - cb));
            case BlendMode.Difference:
                return Math.Abs(cb - cs);
            case BlendMode.Exclusion:
                return cb + cs - (2 * cb * cs);
            case BlendMode.Add:
                return Math.Min(1, cb + cs);
            case BlendMode.Subtract:
                return Math.Max(0, cb - cs);
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported blend mode.");
        }
    }

    private static double Screen(double cb, double cs) => cb + cs - (cb * cs);

    /// <summary><c>HardLight(Cb, Cs)</c>; Overlay is the same function with the arguments swapped.</summary>
    private static double HardLight(double lower, double upper) =>
        upper <= 0.5 ? lower * (2 * upper) : Screen(lower, (2 * upper) - 1);

    /// <summary>The Porter–Duff fractions <c>(Fa, Fb)</c> of <paramref name="mode"/>.</summary>
    public static (double Fa, double Fb) Factors(AlphaCompositionMode mode, double alphaSource, double alphaBackdrop) => mode switch
    {
        AlphaCompositionMode.SrcOver => (1, 1 - alphaSource),
        AlphaCompositionMode.Src => (1, 0),
        AlphaCompositionMode.SrcAtop => (alphaBackdrop, 1 - alphaSource),
        AlphaCompositionMode.SrcIn => (alphaBackdrop, 0),
        AlphaCompositionMode.SrcOut => (1 - alphaBackdrop, 0),
        AlphaCompositionMode.Dest => (0, 1),
        AlphaCompositionMode.DestOver => (1 - alphaBackdrop, 1),
        AlphaCompositionMode.DestAtop => (1 - alphaBackdrop, alphaSource),
        AlphaCompositionMode.DestIn => (0, alphaSource),
        AlphaCompositionMode.DestOut => (0, 1 - alphaSource),
        AlphaCompositionMode.Clear => (0, 0),
        AlphaCompositionMode.Xor => (1 - alphaBackdrop, 1 - alphaSource),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported alpha composition mode."),
    };

    /// <summary>
    /// Composites straight-alpha source <c>(sr, sg, sb, sa)</c> onto backdrop <c>(br, bg, bb, ba)</c>, all in
    /// <c>[0, 1]</c>, and returns the premultiplied result color and its alpha.
    /// </summary>
    public static void Composite(
        BlendMode blend,
        AlphaCompositionMode alphaMode,
        double sr, double sg, double sb, double sa,
        double br, double bg, double bb, double ba,
        out double pr, out double pg, out double pb, out double alpha)
    {
        (double fa, double fb) = Factors(alphaMode, sa, ba);
        double ws = sa * fa;
        double wb = ba * fb;
        alpha = ws + wb;
        if (blend != BlendMode.Normal && ws > 0)
        {
            // Cs' = (1 − αb) · Cs + αb · B(Cb, Cs)
            sr = ((1 - ba) * sr) + (ba * Blend(blend, br, sr));
            sg = ((1 - ba) * sg) + (ba * Blend(blend, bg, sg));
            sb = ((1 - ba) * sb) + (ba * Blend(blend, bb, sb));
        }

        pr = (ws * sr) + (wb * br);
        pg = (ws * sg) + (wb * bg);
        pb = (ws * sb) + (wb * bb);
    }

    /// <summary>Reads pixel <paramref name="x"/> of <paramref name="row"/> as straight-alpha channels in <c>[0, 1]</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Read(ReadOnlySpan<byte> row, PixelFormat format, int x, out double r, out double g, out double b, out double a)
    {
        const double Scale = 255.0; // divided by, not multiplied by its reciprocal, so exact midpoints stay exact
        switch (format)
        {
            case PixelFormat.Rgba32:
            {
                int i = x * 4;
                r = row[i] / Scale;
                g = row[i + 1] / Scale;
                b = row[i + 2] / Scale;
                a = row[i + 3] / Scale;
                return;
            }
            case PixelFormat.Rgb24:
            {
                int i = x * 3;
                r = row[i] / Scale;
                g = row[i + 1] / Scale;
                b = row[i + 2] / Scale;
                a = 1;
                return;
            }
            case PixelFormat.Gray8:
                r = g = b = row[x] / Scale;
                a = 1;
                return;
            case PixelFormat.Mono1:
                r = g = b = (row[x >> 3] >> (7 - (x & 7))) & 1;
                a = 1;
                return;
            default:
                PixelAccess.ReadUnit(row, format, x, out r, out g, out b, out a);
                return;
        }
    }

    /// <summary>
    /// Writes a premultiplied result <c>(pr, pg, pb, alpha)</c> to pixel <paramref name="x"/> of <paramref name="row"/>,
    /// as described on <see cref="RasterCompositor"/>.
    /// </summary>
    public static void Write(Span<byte> row, PixelFormat format, int x, double pr, double pg, double pb, double alpha)
    {
        if (format.IsExtended())
        {
            WriteExtended(row, format, x, pr, pg, pb, alpha);
            return;
        }

        if (format == PixelFormat.Rgba32)
        {
            int i = x * 4;
            byte a = ToByte(alpha);
            if (a == 0)
            {
                row[i] = row[i + 1] = row[i + 2] = row[i + 3] = 0;
                return;
            }

            row[i] = ToByte(pr / alpha);
            row[i + 1] = ToByte(pg / alpha);
            row[i + 2] = ToByte(pb / alpha);
            row[i + 3] = a;
            return;
        }

        // Opaque formats: flatten what is left onto white.
        double white = 1 - alpha;
        byte r = ToByte(pr + white);
        byte g = ToByte(pg + white);
        byte b = ToByte(pb + white);
        switch (format)
        {
            case PixelFormat.Rgb24:
            {
                int i = x * 3;
                row[i] = r;
                row[i + 1] = g;
                row[i + 2] = b;
                return;
            }
            case PixelFormat.Gray8:
                row[x] = new RgbaColor(r, g, b).ToGray8();
                return;
            default:
            {
                byte mask = (byte)(1 << (7 - (x & 7)));
                if (new RgbaColor(r, g, b).ToGray8() >= 128)
                {
                    row[x >> 3] |= mask;
                }
                else
                {
                    row[x >> 3] &= (byte)~mask;
                }

                return;
            }
        }
    }

    /// <summary>
    /// <see cref="Write"/> for the formats added after <see cref="PixelFormat.Mono1"/>, at the format's own precision:
    /// with alpha, un-premultiplied (transparent black when the alpha rounds to 0); without, flattened onto white.
    /// </summary>
    private static void WriteExtended(Span<byte> row, PixelFormat format, int x, double pr, double pg, double pb, double alpha)
    {
        if (format.HasAlpha())
        {
            bool transparent = format.Is16Bit() ? PixelAccess.ToU16(alpha) == 0 : PixelAccess.ToU8(alpha) == 0;
            if (transparent)
            {
                row.Slice(x * format.GetBytesPerPixel(), format.GetBytesPerPixel()).Clear();
                return;
            }

            PixelAccess.WriteUnit(row, format, x, pr / alpha, pg / alpha, pb / alpha, alpha);
            return;
        }

        double white = 1 - alpha;
        PixelAccess.WriteUnit(row, format, x, pr + white, pg + white, pb + white, 1.0);
    }

    /// <summary>
    /// Composites straight-alpha source <c>(sr, sg, sb, sa)</c> onto pixel <paramref name="x"/> of
    /// <paramref name="row"/> in place.
    /// </summary>
    public static void CompositePixel(
        Span<byte> row, PixelFormat format, int x,
        double sr, double sg, double sb, double sa,
        BlendMode blend, AlphaCompositionMode alphaMode)
    {
        Read(row, format, x, out double br, out double bg, out double bb, out double ba);
        Composite(blend, alphaMode, sr, sg, sb, sa, br, bg, bb, ba, out double pr, out double pg, out double pb, out double alpha);
        Write(row, format, x, pr, pg, pb, alpha);
    }

    /// <summary>A <c>[0, 1]</c> value (clamped) rounded to 8 bits, halves up.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ToByte(double value) => (byte)((Math.Clamp(value, 0.0, 1.0) * 255.0) + 0.5);
}
