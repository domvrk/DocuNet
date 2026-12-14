using System.Buffers.Binary;
using System.Text;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Builds synthetic ICC profiles byte by byte, plus an independent double-precision reference of the Matrix/TRC → sRGB
/// math, so tests check the library against first principles rather than against itself. Shared with the PDF tests.
/// </summary>
internal static class IccTestProfiles
{
    public static readonly double[] D50 = [0.9642, 1.0, 0.8249];
    public static readonly double[] D65 = [0.95047, 1.0, 1.08883];

    /// <summary>sRGB primaries: linear sRGB → XYZ (D65), row-major.</summary>
    public static readonly double[] SrgbToXyzD65 =
    [
        0.4124564, 0.3575761, 0.1804375,
        0.2126729, 0.7151522, 0.0721750,
        0.0193339, 0.1191920, 0.9503041,
    ];

    /// <summary>Display P3 primaries: linear P3 → XYZ (D65), row-major.</summary>
    public static readonly double[] P3ToXyzD65 =
    [
        0.4865709, 0.2656677, 0.1982173,
        0.2289746, 0.6917385, 0.0792869,
        0.0000000, 0.0451134, 1.0439444,
    ];

    /// <summary>The sRGB transfer function as a parametric type 3 curve: g, a, b, c, d.</summary>
    public static readonly double[] SrgbParameters = [2.4, 1 / 1.055, 0.055 / 1.055, 1 / 12.92, 0.04045];

    private static readonly double[] BradfordCone =
    [
        0.8951, 0.2664, -0.1614,
        -0.7502, 1.7135, 0.0367,
        0.0389, -0.0685, 1.0296,
    ];

    // ---- Profiles ---------------------------------------------------------------------------------------------

    /// <summary>A v4 sRGB-equivalent Matrix/TRC profile (D50-adapted colorants, parametric sRGB curves, chad, wtpt).</summary>
    public static byte[] Srgb() => RgbMatrixTrc(SrgbToXyzD65, Para(3, SrgbParameters));

    /// <summary>A Display-P3-like wide-gamut profile (P3 primaries, sRGB curves).</summary>
    public static byte[] DisplayP3() => RgbMatrixTrc(P3ToXyzD65, Para(3, SrgbParameters));

    /// <summary>An RGB Matrix/TRC profile with sRGB primaries and the given curve for every channel.</summary>
    public static byte[] RgbWithCurve(byte[] curve, int version = 4) => RgbMatrixTrc(SrgbToXyzD65, curve, version);

    /// <summary>A Matrix/TRC RGB profile whose colorants are the D50-adapted columns of <paramref name="toXyzD65"/>.</summary>
    public static byte[] RgbMatrixTrc(double[] toXyzD65, byte[] curve, int version = 4, int paddingBytes = 0)
    {
        double[] toD50 = Multiply(Bradford(D65, D50), toXyzD65);
        var tags = new List<(string, byte[])>
        {
            ("desc", Desc("DocuNet test RGB")),
            ("wtpt", Xyz(D50[0], D50[1], D50[2])),
            ("rXYZ", Xyz(toD50[0], toD50[3], toD50[6])),
            ("gXYZ", Xyz(toD50[1], toD50[4], toD50[7])),
            ("bXYZ", Xyz(toD50[2], toD50[5], toD50[8])),
            ("rTRC", curve),
            ("gTRC", curve),
            ("bTRC", curve),
            ("chad", Sf32(Bradford(D65, D50))),
        };

        if (paddingBytes > 0)
        {
            tags.Add(("zPad", Padding(paddingBytes)));
        }

        return Build("RGB ", "XYZ ", "mntr", version, tags);
    }

    /// <summary>A gray TRC profile with the given <c>kTRC</c> curve.</summary>
    public static byte[] Gray(byte[] curve, string pcs = "XYZ ", int version = 4) =>
        Build("GRAY", pcs, "mntr", version, [("desc", Desc("DocuNet test gray")), ("wtpt", Xyz(D50[0], D50[1], D50[2])), ("kTRC", curve)]);

    /// <summary>A gray profile with a plain gamma curve (e.g. 2.8).</summary>
    public static byte[] GrayGamma(double gamma) => Gray(CurvGamma(gamma));

    /// <summary>A lookup-table-only RGB profile: an <c>A2B0</c> tag but no colorants or TRCs (unsupported for conversion).</summary>
    public static byte[] ClutOnlyRgb() =>
        Build("RGB ", "Lab ", "prtr", 4, [("desc", Desc("CLUT only")), ("A2B0", Padding(256)), ("wtpt", Xyz(D50[0], D50[1], D50[2]))]);

    /// <summary>A CMYK output profile (header and a few tags only).</summary>
    public static byte[] Cmyk() => Build("CMYK", "Lab ", "prtr", 2, [("desc", Desc("CMYK")), ("A2B0", Padding(64))]);

    // ---- Tag builders ------------------------------------------------------------------------------------------

    public static byte[] CurvIdentity() => Curv([]);

    /// <summary>A <c>curv</c> gamma (count 1, u8Fixed8).</summary>
    public static byte[] CurvGamma(double gamma)
    {
        byte[] tag = Curv([(ushort)Math.Round(gamma * 256)]);
        return tag;
    }

    /// <summary>A <c>curv</c> table of 16-bit entries.</summary>
    public static byte[] Curv(ushort[] table)
    {
        byte[] tag = new byte[Align4(12 + (table.Length * 2))];
        "curv"u8.CopyTo(tag);
        BinaryPrimitives.WriteUInt32BigEndian(tag.AsSpan(8), (uint)table.Length);
        for (int i = 0; i < table.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(tag.AsSpan(12 + (i * 2)), table[i]);
        }

        return tag;
    }

    /// <summary>A <c>para</c> curve of function type 0..4 with its parameters (g, a, b, c, d, e, f).</summary>
    public static byte[] Para(int function, params double[] parameters)
    {
        byte[] tag = new byte[12 + (parameters.Length * 4)];
        "para"u8.CopyTo(tag);
        BinaryPrimitives.WriteUInt16BigEndian(tag.AsSpan(8), (ushort)function);
        for (int i = 0; i < parameters.Length; i++)
        {
            WriteS15(tag.AsSpan(12 + (i * 4)), parameters[i]);
        }

        return tag;
    }

    public static byte[] Xyz(double x, double y, double z)
    {
        byte[] tag = new byte[20];
        "XYZ "u8.CopyTo(tag);
        WriteS15(tag.AsSpan(8), x);
        WriteS15(tag.AsSpan(12), y);
        WriteS15(tag.AsSpan(16), z);
        return tag;
    }

    public static byte[] Sf32(double[] values)
    {
        byte[] tag = new byte[8 + (values.Length * 4)];
        "sf32"u8.CopyTo(tag);
        for (int i = 0; i < values.Length; i++)
        {
            WriteS15(tag.AsSpan(8 + (i * 4)), values[i]);
        }

        return tag;
    }

    /// <summary>A v2-style <c>desc</c> (textDescriptionType) tag.</summary>
    public static byte[] Desc(string text)
    {
        byte[] ascii = Encoding.ASCII.GetBytes(text + "\0");
        byte[] tag = new byte[Align4(12 + ascii.Length + 12 + 67)];
        "desc"u8.CopyTo(tag);
        BinaryPrimitives.WriteUInt32BigEndian(tag.AsSpan(8), (uint)ascii.Length);
        ascii.CopyTo(tag, 12);
        return tag;
    }

    /// <summary>A private tag of deterministic filler bytes (makes large profiles for multi-chunk tests).</summary>
    public static byte[] Padding(int bytes)
    {
        byte[] tag = new byte[Align4(Math.Max(8, bytes))];
        "data"u8.CopyTo(tag);
        for (int i = 8; i < tag.Length; i++)
        {
            tag[i] = (byte)((i * 31) ^ (i >> 7));
        }

        return tag;
    }

    /// <summary>Assembles a profile: 128-byte header, tag table, tag data (4-byte aligned).</summary>
    public static byte[] Build(string colorSpace, string pcs, string deviceClass, int version, IReadOnlyList<(string Signature, byte[] Data)> tags)
    {
        int tableEnd = 128 + 4 + (tags.Count * 12);
        int size = tableEnd + tags.Sum(t => Align4(t.Data.Length));
        byte[] profile = new byte[size];
        Span<byte> p = profile;
        BinaryPrimitives.WriteUInt32BigEndian(p, (uint)size);
        p[8] = (byte)version;
        p[9] = version == 4 ? (byte)0x30 : (byte)0x10;
        Encoding.ASCII.GetBytes(deviceClass).CopyTo(p[12..]);
        Encoding.ASCII.GetBytes(colorSpace).CopyTo(p[16..]);
        Encoding.ASCII.GetBytes(pcs).CopyTo(p[20..]);
        "acsp"u8.CopyTo(p[36..]);
        WriteS15(p[68..], D50[0]);
        WriteS15(p[72..], D50[1]);
        WriteS15(p[76..], D50[2]);
        BinaryPrimitives.WriteUInt32BigEndian(p[128..], (uint)tags.Count);

        int offset = tableEnd;
        for (int i = 0; i < tags.Count; i++)
        {
            Span<byte> entry = p.Slice(132 + (i * 12), 12);
            Encoding.ASCII.GetBytes(tags[i].Signature).CopyTo(entry);
            BinaryPrimitives.WriteUInt32BigEndian(entry[4..], (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(entry[8..], (uint)tags[i].Data.Length);
            tags[i].Data.CopyTo(profile, offset);
            offset += Align4(tags[i].Data.Length);
        }

        return profile;
    }

    // ---- Reference math (independent of the library) -------------------------------------------------------------

    /// <summary>
    /// The reference sRGB result of a Matrix/TRC pixel: <paramref name="curve"/> per channel, D65 colorants
    /// <paramref name="toXyzD65"/>, then XYZ → linear sRGB and the sRGB transfer function, rounded to bytes.
    /// </summary>
    public static (byte R, byte G, byte B) ReferenceRgb(double[] toXyzD65, Func<double, double> curve, byte r, byte g, byte b)
    {
        double[] linear = Apply(toXyzD65, curve(r / 255.0), curve(g / 255.0), curve(b / 255.0));
        double[] srgb = Apply(Invert(SrgbToXyzD65), linear[0], linear[1], linear[2]);
        return (ToByte(SrgbEncode(srgb[0])), ToByte(SrgbEncode(srgb[1])), ToByte(SrgbEncode(srgb[2])));
    }

    /// <summary>The reference sRGB gray of a gray TRC pixel.</summary>
    public static byte ReferenceGray(Func<double, double> curve, byte value) => ToByte(SrgbEncode(curve(value / 255.0)));

    public static double SrgbDecode(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    public static double SrgbEncode(double linear)
    {
        linear = Math.Clamp(linear, 0, 1);
        return linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
    }

    public static byte ToByte(double unit) => (byte)Math.Round(Math.Clamp(unit, 0, 1) * 255);

    /// <summary>The ICC parametric curve functions, evaluated directly from their definitions.</summary>
    public static double ParametricReference(int function, double[] p, double x)
    {
        double g = p[0];
        double a = p.Length > 1 ? p[1] : 0, b = p.Length > 2 ? p[2] : 0, c = p.Length > 3 ? p[3] : 0;
        double d = p.Length > 4 ? p[4] : 0, e = p.Length > 5 ? p[5] : 0, f = p.Length > 6 ? p[6] : 0;
        double y = function switch
        {
            0 => Math.Pow(x, g),
            1 => x >= -b / a ? Math.Pow((a * x) + b, g) : 0,
            2 => x >= -b / a ? Math.Pow((a * x) + b, g) + c : c,
            3 => x >= d ? Math.Pow((a * x) + b, g) : c * x,
            _ => x >= d ? Math.Pow((a * x) + b, g) + e : (c * x) + f,
        };
        return Math.Clamp(y, 0, 1);
    }

    public static double[] Bradford(double[] source, double[] target)
    {
        double[] s = Apply(BradfordCone, source[0], source[1], source[2]);
        double[] t = Apply(BradfordCone, target[0], target[1], target[2]);
        double[] scale = [t[0] / s[0], 0, 0, 0, t[1] / s[1], 0, 0, 0, t[2] / s[2]];
        return Multiply(Invert(BradfordCone), Multiply(scale, BradfordCone));
    }

    public static double[] Multiply(double[] a, double[] b)
    {
        double[] r = new double[9];
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                for (int k = 0; k < 3; k++)
                {
                    r[(row * 3) + col] += a[(row * 3) + k] * b[(k * 3) + col];
                }
            }
        }

        return r;
    }

    public static double[] Apply(double[] m, double x, double y, double z) =>
        [(m[0] * x) + (m[1] * y) + (m[2] * z), (m[3] * x) + (m[4] * y) + (m[5] * z), (m[6] * x) + (m[7] * y) + (m[8] * z)];

    public static double[] Invert(double[] m)
    {
        double det = (m[0] * ((m[4] * m[8]) - (m[5] * m[7]))) - (m[1] * ((m[3] * m[8]) - (m[5] * m[6]))) + (m[2] * ((m[3] * m[7]) - (m[4] * m[6])));
        return
        [
            ((m[4] * m[8]) - (m[5] * m[7])) / det, ((m[2] * m[7]) - (m[1] * m[8])) / det, ((m[1] * m[5]) - (m[2] * m[4])) / det,
            ((m[5] * m[6]) - (m[3] * m[8])) / det, ((m[0] * m[8]) - (m[2] * m[6])) / det, ((m[2] * m[3]) - (m[0] * m[5])) / det,
            ((m[3] * m[7]) - (m[4] * m[6])) / det, ((m[1] * m[6]) - (m[0] * m[7])) / det, ((m[0] * m[4]) - (m[1] * m[3])) / det,
        ];
    }

    private static void WriteS15(Span<byte> target, double value) =>
        BinaryPrimitives.WriteInt32BigEndian(target, (int)Math.Round(value * 65536));

    private static int Align4(int value) => (value + 3) & ~3;
}
