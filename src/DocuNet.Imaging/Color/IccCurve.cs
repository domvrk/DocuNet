using System.Buffers.Binary;

namespace DocuNet.Imaging.Color;

/// <summary>
/// A one-dimensional tone reproduction curve (TRC) from an ICC <c>curveType</c> (<c>'curv'</c>) or
/// <c>parametricCurveType</c> (<c>'para'</c>) tag, mapping a device value in 0..1 to a linear (PCS) value.
/// </summary>
/// <remarks>
/// <para><c>curv</c> (ICC.1 §10.6): 0 entries is the identity, 1 entry a u8Fixed8 gamma, more entries a 16-bit
/// table sampled evenly over 0..1 and interpolated linearly.</para>
/// <para><c>para</c> (ICC.1 §10.18), with parameters g, a, b, c, d, e, f:</para>
/// <code>
/// 0: Y = X^g
/// 1: Y = (aX + b)^g               for X ≥ -b/a, else 0
/// 2: Y = (aX + b)^g + c           for X ≥ -b/a, else c
/// 3: Y = (aX + b)^g               for X ≥ d,    else cX
/// 4: Y = (aX + b)^g + e           for X ≥ d,    else cX + f
/// </code>
/// </remarks>
internal sealed class IccCurve
{
    private const int CurvHeaderBytes = 12;
    private const int ParaHeaderBytes = 12;

    private static readonly uint CurvSignature = BinaryPrimitives.ReadUInt32BigEndian("curv"u8);
    private static readonly uint ParaSignature = BinaryPrimitives.ReadUInt32BigEndian("para"u8);

    /// <summary>Number of s15Fixed16 parameters of each parametric function type.</summary>
    private static readonly int[] ParameterCounts = [1, 3, 4, 5, 7];

    private readonly ushort[]? _table;
    private readonly double _gamma = 1.0;
    private readonly int _function = -1;
    private readonly double[] _p = [];

    private IccCurve()
    {
    }

    private IccCurve(double gamma) => _gamma = gamma;

    private IccCurve(ushort[] table) => _table = table;

    private IccCurve(int function, double[] parameters)
    {
        _function = function;
        _p = parameters;
    }

    /// <summary>Reads a <c>curv</c> or <c>para</c> tag; null when it is malformed or of another type.</summary>
    public static IccCurve? TryRead(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 12)
        {
            return null;
        }

        uint type = BinaryPrimitives.ReadUInt32BigEndian(tag);
        if (type == CurvSignature)
        {
            return ReadCurv(tag);
        }

        return type == ParaSignature ? ReadPara(tag) : null;
    }

    private static IccCurve? ReadCurv(ReadOnlySpan<byte> tag)
    {
        uint count = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
        if (count > (uint)((tag.Length - CurvHeaderBytes) / 2))
        {
            return null; // the table runs past the end of the tag
        }

        if (count == 0)
        {
            return new IccCurve();
        }

        if (count == 1)
        {
            return new IccCurve(BinaryPrimitives.ReadUInt16BigEndian(tag[CurvHeaderBytes..]) / 256.0);
        }

        ushort[] table = new ushort[count];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = BinaryPrimitives.ReadUInt16BigEndian(tag[(CurvHeaderBytes + (i * 2))..]);
        }

        return new IccCurve(table);
    }

    private static IccCurve? ReadPara(ReadOnlySpan<byte> tag)
    {
        int function = BinaryPrimitives.ReadUInt16BigEndian(tag[8..]);
        if (function >= ParameterCounts.Length)
        {
            return null;
        }

        int count = ParameterCounts[function];
        if (tag.Length < ParaHeaderBytes + (count * 4))
        {
            return null;
        }

        double[] parameters = new double[7];
        for (int i = 0; i < count; i++)
        {
            parameters[i] = IccProfile.ReadS15Fixed16(tag[(ParaHeaderBytes + (i * 4))..]);
        }

        return new IccCurve(function, parameters);
    }

    /// <summary>Evaluates the curve at <paramref name="x"/> (clamped to 0..1); the result is clamped to 0..1.</summary>
    public double Evaluate(double x)
    {
        x = double.IsNaN(x) ? 0 : Math.Clamp(x, 0, 1);
        double y;
        if (_table is { } table)
        {
            double position = x * (table.Length - 1);
            int i = Math.Min((int)position, table.Length - 2);
            double fraction = position - i;
            y = ((table[i] * (1 - fraction)) + (table[i + 1] * fraction)) / 65535.0;
        }
        else if (_function >= 0)
        {
            y = EvaluateParametric(x);
        }
        else
        {
            y = Math.Pow(x, _gamma);
        }

        return double.IsNaN(y) ? 0 : Math.Clamp(y, 0, 1);
    }

    /// <summary>The curve sampled at the 256 values of an 8-bit channel.</summary>
    public float[] BuildLut256()
    {
        float[] lut = new float[256];
        for (int i = 0; i < lut.Length; i++)
        {
            lut[i] = (float)Evaluate(i / 255.0);
        }

        return lut;
    }

    private double EvaluateParametric(double x)
    {
        double g = _p[0], a = _p[1], b = _p[2], c = _p[3], d = _p[4], e = _p[5], f = _p[6];
        return _function switch
        {
            0 => Power(x, g),
            1 => (a * x) + b >= 0 ? Power((a * x) + b, g) : 0,
            2 => ((a * x) + b >= 0 ? Power((a * x) + b, g) : 0) + c,
            3 => x >= d ? Power((a * x) + b, g) : c * x,
            _ => x >= d ? Power((a * x) + b, g) + e : (c * x) + f,
        };
    }

    /// <summary><c>base^exponent</c> with a negative base clamped to 0 (curves are only defined on non-negative values).</summary>
    private static double Power(double value, double exponent) => Math.Pow(Math.Max(0, value), exponent);
}
