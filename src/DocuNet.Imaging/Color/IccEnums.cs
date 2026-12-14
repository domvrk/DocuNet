namespace DocuNet.Imaging.Color;

/// <summary>The data color space of an ICC profile (header bytes 16..19, ICC.1 §7.2.6).</summary>
public enum IccColorSpace
{
    /// <summary>An unrecognised or missing signature.</summary>
    Unknown,

    /// <summary><c>'RGB '</c>: three-channel RGB.</summary>
    Rgb,

    /// <summary><c>'GRAY'</c>: single-channel gray.</summary>
    Gray,

    /// <summary><c>'CMYK'</c>: four-channel process color.</summary>
    Cmyk,

    /// <summary><c>'CMY '</c>: three-channel subtractive color.</summary>
    Cmy,

    /// <summary><c>'Lab '</c>: CIE L*a*b*.</summary>
    Lab,

    /// <summary><c>'XYZ '</c>: CIE XYZ.</summary>
    Xyz,

    /// <summary><c>'YCbr'</c>: YCbCr.</summary>
    YCbCr,

    /// <summary>Any other recognised ICC color space (HSV, HLS, Luv, Yxy, n-color, ...).</summary>
    Other,
}

/// <summary>The profile connection space (PCS) of an ICC profile (header bytes 20..23).</summary>
public enum IccPcs
{
    /// <summary>An unrecognised signature (e.g. a device link profile's output space).</summary>
    Unknown,

    /// <summary>CIE XYZ relative to the D50 PCS illuminant.</summary>
    Xyz,

    /// <summary>CIE L*a*b* relative to the D50 PCS illuminant.</summary>
    Lab,
}

/// <summary>The profile/device class of an ICC profile (header bytes 12..15).</summary>
public enum IccProfileClass
{
    /// <summary>An unrecognised signature.</summary>
    Unknown,

    /// <summary><c>'scnr'</c>: input device (scanner, camera).</summary>
    Input,

    /// <summary><c>'mntr'</c>: display device.</summary>
    Display,

    /// <summary><c>'prtr'</c>: output device (printer).</summary>
    Output,

    /// <summary><c>'link'</c>: device link.</summary>
    DeviceLink,

    /// <summary><c>'spac'</c>: color space conversion.</summary>
    ColorSpace,

    /// <summary><c>'abst'</c>: abstract.</summary>
    Abstract,

    /// <summary><c>'nmcl'</c>: named color.</summary>
    NamedColor,
}

/// <summary>A CIE XYZ triple, as stored in ICC <c>XYZType</c> tags and the profile header.</summary>
/// <param name="X">The X tristimulus value.</param>
/// <param name="Y">The Y tristimulus value (luminance, 1.0 for the white point).</param>
/// <param name="Z">The Z tristimulus value.</param>
public readonly record struct IccXyz(double X, double Y, double Z)
{
    /// <summary>The D50 PCS illuminant of ICC profiles (ICC.1 §7.2.16), as encoded in s15Fixed16.</summary>
    public static IccXyz D50 { get; } = new(0.9642, 1.0, 0.8249);

    /// <summary>The D65 white point of sRGB (IEC 61966-2-1).</summary>
    public static IccXyz D65 { get; } = new(0.95047, 1.0, 1.08883);
}
