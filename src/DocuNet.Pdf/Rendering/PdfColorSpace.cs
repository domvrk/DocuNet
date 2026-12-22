using DocuNet.Imaging.Color;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Rendering;

/// <summary>An 8-bit sRGB color.</summary>
internal readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static RgbColor Black { get; } = new(0, 0, 0);

    /// <summary>Converts unit-range components (clamped) to bytes.</summary>
    public static RgbColor FromUnit(double r, double g, double b) => new(ToByte(r), ToByte(g), ToByte(b));

    public static byte ToByte(double unit) => double.IsNaN(unit) ? (byte)0 : (byte)Math.Round(Math.Clamp(unit, 0, 1) * 255);
}

/// <summary>
/// A color space for painting operators (§8.6): converts color components set by <c>sc</c>, <c>scn</c>, <c>g</c>,
/// <c>rg</c>, <c>k</c>, ... into sRGB.
/// </summary>
/// <remarks>
/// Device, CIE-based (<c>CalGray</c>, <c>CalRGB</c>, <c>Lab</c>) and <c>Indexed</c> spaces are converted directly.
/// <c>ICCBased</c> spaces whose profile is a Matrix/TRC RGB or gray TRC profile are color managed to sRGB (when the
/// caller supplies an ICC resolver); any other <c>ICCBased</c> space falls back to its <c>/N</c> device space or its
/// <c>/Alternate</c>. <c>Separation</c> and <c>DeviceN</c> evaluate an exponential
/// (type 2) tint transform into their alternate space and otherwise fall back to treating the tint as ink coverage
/// (gray). <c>Pattern</c> spaces are recognised, but patterns and shadings are not painted.
/// </remarks>
internal sealed class PdfColorSpace
{
    private const int MaxDepth = 8;
    private const int MaxComponents = 32;
    private const int MaxLookupBytes = 256 * MaxComponents;

    /// <summary>Work charged to the render budget per resolved (or nested) color space.</summary>
    private const long ResolveWork = 256;

    private readonly Kind _kind;
    private readonly PdfColorSpace? _base;
    private readonly byte[]? _lookup;
    private readonly int _hival;
    private readonly double[]? _c0;
    private readonly double[]? _c1;
    private readonly double _exponent;
    private readonly double[]? _whitePoint;
    private readonly double[]? _range;
    private readonly IccTransform? _icc;

    private PdfColorSpace(Kind kind, int components, PdfColorSpace? baseSpace = null)
    {
        _kind = kind;
        Components = components;
        _base = baseSpace;
    }

    private PdfColorSpace(PdfColorSpace baseSpace, int hival, byte[] lookup)
        : this(Kind.Indexed, 1, baseSpace)
    {
        _hival = hival;
        _lookup = lookup;
    }

    private PdfColorSpace(int components, PdfColorSpace alternate, double[]? c0, double[]? c1, double exponent)
        : this(Kind.Tint, components, alternate)
    {
        _c0 = c0;
        _c1 = c1;
        _exponent = exponent;
    }

    private PdfColorSpace(double[] whitePoint, double[] range)
        : this(Kind.Lab, 3)
    {
        _whitePoint = whitePoint;
        _range = range;
    }

    /// <summary>An <c>ICCBased</c> space converted through its profile; <paramref name="fallback"/> is its device space.</summary>
    private PdfColorSpace(IccTransform icc, PdfColorSpace fallback)
        : this(Kind.Icc, icc.Components, fallback)
    {
        _icc = icc;
    }

    private enum Kind
    {
        Gray,
        Rgb,
        Cmyk,
        Lab,
        Indexed,
        Tint,
        Pattern,
        Icc,
    }

    public static PdfColorSpace DeviceGray { get; } = new(Kind.Gray, 1);

    public static PdfColorSpace DeviceRgb { get; } = new(Kind.Rgb, 3);

    public static PdfColorSpace DeviceCmyk { get; } = new(Kind.Cmyk, 4);

    public static PdfColorSpace Pattern { get; } = new(Kind.Pattern, 0);

    /// <summary>The number of color components an <c>sc</c> operator sets.</summary>
    public int Components { get; }

    /// <summary>True for <c>/Pattern</c> spaces (whose paint this renderer skips).</summary>
    public bool IsPattern => _kind == Kind.Pattern;

    /// <summary>True for an <c>ICCBased</c> space color managed through its ICC profile.</summary>
    public bool IsIccManaged => _kind == Kind.Icc;

    /// <summary>The initial color after <c>cs</c> / <c>CS</c> selects this space (§8.6.8).</summary>
    public RgbColor InitialColor => _kind switch
    {
        Kind.Cmyk => ToRgb([0, 0, 0, 1]),
        Kind.Indexed => ToRgb([0]),
        Kind.Lab => RgbColor.Black,
        Kind.Tint => ToRgb(Enumerable.Repeat(1.0, Components).ToArray()),
        Kind.Icc => ToRgb([0, 0, 0]),
        _ => RgbColor.Black,
    };

    /// <summary>Converts components (missing ones count as 0) to sRGB.</summary>
    public RgbColor ToRgb(ReadOnlySpan<double> c)
    {
        switch (_kind)
        {
            case Kind.Gray:
                return RgbColor.FromUnit(At(c, 0), At(c, 0), At(c, 0));
            case Kind.Rgb:
                return RgbColor.FromUnit(At(c, 0), At(c, 1), At(c, 2));
            case Kind.Cmyk:
                double k = 1 - Math.Clamp(At(c, 3), 0, 1);
                return RgbColor.FromUnit((1 - Math.Clamp(At(c, 0), 0, 1)) * k, (1 - Math.Clamp(At(c, 1), 0, 1)) * k, (1 - Math.Clamp(At(c, 2), 0, 1)) * k);
            case Kind.Lab:
                return LabToRgb(At(c, 0), At(c, 1), At(c, 2), _whitePoint!);
            case Kind.Indexed:
                return IndexedToRgb(At(c, 0));
            case Kind.Tint:
                return TintToRgb(c);
            case Kind.Icc:
                (double r, double g, double b) = _icc!.ToSrgb(c);
                return RgbColor.FromUnit(r, g, b);
            default:
                return RgbColor.Black;
        }
    }

    private static double At(ReadOnlySpan<double> c, int i) => i < c.Length && double.IsFinite(c[i]) ? c[i] : 0;

    /// <summary>
    /// Resolves a color space operand or resource value: a family name (<c>/DeviceRGB</c>, <c>/G</c>, ...), the name
    /// of an entry in the resources' <c>/ColorSpace</c> dictionary, or a color space array. Unknown spaces give null.
    /// </summary>
    /// <param name="value">The color space operand or resource value.</param>
    /// <param name="resources">The resources that named color spaces are looked up in.</param>
    /// <param name="document">The document that resolves indirect references.</param>
    /// <param name="icc">
    /// Returns the sRGB transform of an <c>ICCBased</c> profile stream (or null when the profile is unsupported); when
    /// omitted, <c>ICCBased</c> spaces use their device fallback.
    /// </param>
    /// <param name="budget">The render budget charged for the resolution, if any.</param>
    public static PdfColorSpace? Resolve(
        PdfObject? value, PdfDictionary resources, PdfDocument document, Func<PdfStream, IccTransform?>? icc = null, RenderBudget? budget = null) =>
        Resolve(value, resources, document, icc, budget, 0);

    private static PdfColorSpace? Resolve(PdfObject? value, PdfDictionary resources, PdfDocument document, Func<PdfStream, IccTransform?>? icc, RenderBudget? budget, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        budget?.AddWork(ResolveWork);
        switch (document.Resolve(value))
        {
            case PdfName name:
                return FromName(name.Value)
                    ?? (resources.TryGetDictionary("ColorSpace", out PdfDictionary named, document) && named.Get(name.Value) is { } entry
                        ? Resolve(entry, resources, document, icc, budget, depth + 1)
                        : null);
            case PdfArray { Count: > 0 } array when array.TryGetName(0, out PdfName family, document):
                return FromArray(array, family.Value, resources, document, icc, budget, depth);
            default:
                return null;
        }
    }

    private static PdfColorSpace? FromName(string name) => name switch
    {
        "DeviceGray" or "G" or "CalGray" => DeviceGray,
        "DeviceRGB" or "RGB" or "CalRGB" => DeviceRgb,
        "DeviceCMYK" or "CMYK" => DeviceCmyk,
        "Pattern" => Pattern,
        _ => null,
    };

    private static PdfColorSpace? FromArray(PdfArray array, string family, PdfDictionary resources, PdfDocument document, Func<PdfStream, IccTransform?>? icc, RenderBudget? budget, int depth)
    {
        switch (family)
        {
            case "ICCBased":
                if (!array.TryGetStream(1, out PdfStream profile, document))
                {
                    return null;
                }

                return FromIccBased(profile, resources, document, icc, budget, depth);
            case "Indexed" or "I":
                return ParseIndexed(array, resources, document, icc, budget, depth);
            case "Separation":
                return ParseTint(array, components: 1, alternateIndex: 2, resources, document, icc, budget, depth);
            case "DeviceN":
                int count = array.TryGetArray(1, out PdfArray names, document) ? names.Count : 0;
                return count is > 0 and <= MaxComponents ? ParseTint(array, count, alternateIndex: 2, resources, document, icc, budget, depth) : null;
            case "Lab":
                PdfDictionary lab = array.TryGetDictionary(1, out PdfDictionary labDictionary, document) ? labDictionary : PdfDictionary.Empty;
                double[] white = lab.TryGetArray("WhitePoint", out PdfArray wp, document) && wp.Count == 3
                    && wp.TryGetNumbers(out double[] values, document) && values.All(v => double.IsFinite(v) && v > 0)
                    ? values
                    : [0.9505, 1.0, 1.089];
                double[] range = lab.TryGetArray("Range", out PdfArray r, document) && r.Count == 4
                    && r.TryGetNumbers(out double[] bounds, document) && bounds.All(double.IsFinite) && bounds[0] <= bounds[1] && bounds[2] <= bounds[3]
                    ? bounds
                    : [-100, 100, -100, 100];
                return new PdfColorSpace(white, range);
            case "Pattern":
                return Pattern;
            default:
                return FromName(family);
        }
    }

    /// <summary>
    /// An <c>/ICCBased</c> space (ISO 32000-1 §8.6.5.5, Table 66). A supported profile with <c>/N</c> components is
    /// color managed. When the profile cannot be used (unsupported, e.g. lookup-table-only; corrupt or truncated;
    /// oversized; not matching <c>/N</c>), the explicit <c>/Alternate</c> space is used if it has <c>/N</c> components,
    /// else the default device space for <c>/N</c> (<c>/DeviceGray</c>, <c>/DeviceRGB</c>, <c>/DeviceCMYK</c>).
    /// </summary>
    private static PdfColorSpace? FromIccBased(
        PdfStream profile, PdfDictionary resources, PdfDocument document, Func<PdfStream, IccTransform?>? icc, RenderBudget? budget, int depth)
    {
        bool hasN = profile.Dictionary.TryGetInt("N", out int n, document);
        PdfColorSpace? device = !hasN ? null : n switch { 1 => DeviceGray, 3 => DeviceRgb, 4 => DeviceCmyk, _ => null };
        if (device is not null && icc?.Invoke(profile) is { } transform && transform.Components == n)
        {
            return new PdfColorSpace(transform, device);
        }

        PdfColorSpace? alternate = profile.Dictionary.Get("Alternate", document) is { } value and not PdfNull
            ? Resolve(value, resources, document, icc, budget, depth + 1)
            : null;
        if (alternate is not null && alternate._kind is Kind.Pattern or Kind.Indexed)
        {
            alternate = null; // not a valid alternate for an ICC space
        }

        if (!hasN)
        {
            return alternate;
        }

        return alternate is not null && alternate.Components == n ? alternate : device;
    }

    private static PdfColorSpace? ParseIndexed(PdfArray array, PdfDictionary resources, PdfDocument document, Func<PdfStream, IccTransform?>? icc, RenderBudget? budget, int depth)
    {
        if (array.Count < 4 || !array.TryGetInt(2, out int hival, document) || hival is < 0 or > 255)
        {
            return null;
        }

        PdfColorSpace? baseSpace = Resolve(array[1], resources, document, icc, budget, depth + 1);
        if (baseSpace is null || baseSpace._kind is Kind.Indexed or Kind.Pattern)
        {
            return null;
        }

        int required = (hival + 1) * baseSpace.Components;
        byte[]? lookup = array.Get(3, document) switch
        {
            PdfString text => text.Bytes[..Math.Min(text.Bytes.Length, required)].ToArray(), // longer tables are allowed, not kept
            PdfStream stream => DecodeLookup(stream, document, budget),
            _ => null,
        };

        return lookup is not null && lookup.Length >= required ? new PdfColorSpace(baseSpace, hival, lookup) : null;
    }

    private static byte[]? DecodeLookup(PdfStream stream, PdfDocument document, RenderBudget? budget)
    {
        budget?.AddWork(stream.RawData.Length);
        try
        {
            return document.DecodeStreamDetailed(stream, MaxLookupBytes, budget?.CancellationToken ?? CancellationToken.None).Data;
        }
        catch (PdfFilterException ex) when (!ex.IsLimitExceeded)
        {
            return null;
        }
    }

    private static PdfColorSpace? ParseTint(PdfArray array, int components, int alternateIndex, PdfDictionary resources, PdfDocument document, Func<PdfStream, IccTransform?>? icc, RenderBudget? budget, int depth)
    {
        if (array.Count <= alternateIndex)
        {
            return null;
        }

        PdfColorSpace alternate = Resolve(array[alternateIndex], resources, document, icc, budget, depth + 1) ?? DeviceGray;
        if (alternate._kind is Kind.Pattern or Kind.Indexed or Kind.Tint)
        {
            alternate = DeviceGray;
        }

        // A type 2 (exponential) function with one input is evaluated exactly; any other transform is approximated.
        double[]? c0 = null, c1 = null;
        double exponent = 1;
        if (components == 1 && array.Get(alternateIndex + 1, document) is PdfDictionary function
            && function.TryGetInt("FunctionType", out int type, document) && type == 2)
        {
            c0 = ReadTintColor(function, "C0", 0.0, alternate.Components, document);
            c1 = ReadTintColor(function, "C1", 1.0, alternate.Components, document);
            exponent = function.TryGetNumber("N", out double nValue, document) && double.IsFinite(nValue) ? nValue : 1;
            if (c0 is null || c1 is null)
            {
                c0 = c1 = null;
            }
        }

        return new PdfColorSpace(components, alternate, c0, c1, exponent);
    }

    /// <summary>
    /// The <c>/C0</c> or <c>/C1</c> of an exponential function: <paramref name="components"/> numbers, one default value
    /// when it is absent or malformed, or null when the count is wrong (checked before any number is read).
    /// </summary>
    private static double[]? ReadTintColor(PdfDictionary function, string key, double defaultValue, int components, PdfDocument document)
    {
        double[] values = [defaultValue];
        if (function.TryGetArray(key, out PdfArray array, document))
        {
            if (array.Count != components)
            {
                return null;
            }

            if (array.TryGetNumbers(out double[] numbers, document))
            {
                values = numbers;
            }
        }

        return values.Length == components ? values : null;
    }

    private RgbColor IndexedToRgb(double index)
    {
        int i = (int)Math.Clamp(Math.Round(index), 0, _hival);
        int n = _base!.Components;
        Span<double> components = stackalloc double[MaxComponents];
        int count = Math.Min(n, components.Length);
        for (int c = 0; c < count; c++)
        {
            components[c] = _base.LookupComponent(c, _lookup![(i * n) + c]);
        }

        return _base.ToRgb(components[..count]);
    }

    /// <summary>
    /// Maps an <c>/Indexed</c> lookup byte to component <paramref name="c"/> of this (base) space: 0..1 for most
    /// spaces, and the component ranges of <c>/Lab</c> (L* 0..100, a* and b* from <c>/Range</c>), §8.6.6.3.
    /// </summary>
    private double LookupComponent(int c, byte value)
    {
        double unit = value / 255.0;
        if (_kind != Kind.Lab)
        {
            return unit;
        }

        return c switch
        {
            0 => unit * 100,
            1 => _range![0] + (unit * (_range[1] - _range[0])),
            _ => _range![2] + (unit * (_range[3] - _range[2])),
        };
    }

    private RgbColor TintToRgb(ReadOnlySpan<double> tints)
    {
        if (_c0 is not null && _c1 is not null)
        {
            double t = tints.Length > 0 && double.IsFinite(tints[0]) ? Math.Clamp(tints[0], 0, 1) : 0;
            double f = Math.Pow(t, _exponent);
            Span<double> output = stackalloc double[MaxComponents];
            output = output[..Math.Min(_c0.Length, MaxComponents)];
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = _c0[i] + (f * (_c1[i] - _c0[i]));
            }

            return _base!.ToRgb(output);
        }

        // Approximation: the tint is the coverage of a dark ink.
        double sum = 0;
        for (int i = 0; i < Components; i++)
        {
            sum += i < tints.Length && double.IsFinite(tints[i]) ? Math.Clamp(tints[i], 0, 1) : 0;
        }

        double gray = 1 - Math.Min(1, sum / Components);
        return RgbColor.FromUnit(gray, gray, gray);
    }

    /// <summary>CIE L*a*b* → XYZ (relative to the white point) → linear sRGB → gamma-encoded sRGB.</summary>
    private static RgbColor LabToRgb(double l, double a, double b, double[] white)
    {
        double fy = (l + 16) / 116;
        double fx = fy + (a / 500);
        double fz = fy - (b / 200);
        double x = white[0] * LabInverse(fx);
        double y = white[1] * LabInverse(fy);
        double z = white[2] * LabInverse(fz);

        double r = (3.2406 * x) - (1.5372 * y) - (0.4986 * z);
        double g = (-0.9689 * x) + (1.8758 * y) + (0.0415 * z);
        double bl = (0.0557 * x) - (0.2040 * y) + (1.0570 * z);
        return RgbColor.FromUnit(Gamma(r), Gamma(g), Gamma(bl));
    }

    private static double LabInverse(double t) => t > 6.0 / 29 ? t * t * t : 3 * (6.0 / 29) * (6.0 / 29) * (t - (4.0 / 29));

    private static double Gamma(double linear)
    {
        linear = Math.Clamp(linear, 0, 1);
        return linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
    }
}
