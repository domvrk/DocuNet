using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace DocuNet.Core.Imaging;

/// <summary>The TIFF image file directory (IFD) an EXIF tag belongs to.</summary>
public enum ExifIfd
{
    /// <summary>Primary image directory (IFD0): Make, Model, Orientation, Software, DateTime, Artist, Copyright, resolution.</summary>
    Ifd0 = 0,

    /// <summary>EXIF sub-directory (referenced by IFD0 tag <c>0x8769</c>): ExposureTime, FNumber, ISO, FocalLength, DateTimeOriginal, lens info.</summary>
    ExifSubIfd = 1,

    /// <summary>GPS sub-directory (referenced by IFD0 tag <c>0x8825</c>): latitude, longitude, altitude.</summary>
    Gps = 2,
}

/// <summary>TIFF / EXIF field data types (TIFF 6.0 / EXIF 2.32).</summary>
public enum ExifDataType : ushort
{
    /// <summary>8-bit unsigned integer.</summary>
    Byte = 1,

    /// <summary>NUL-terminated ASCII string.</summary>
    Ascii = 2,

    /// <summary>16-bit unsigned integer.</summary>
    Short = 3,

    /// <summary>32-bit unsigned integer.</summary>
    Long = 4,

    /// <summary>Two 32-bit unsigned integers (numerator / denominator).</summary>
    Rational = 5,

    /// <summary>8-bit signed integer.</summary>
    SByte = 6,

    /// <summary>Opaque byte sequence.</summary>
    Undefined = 7,

    /// <summary>16-bit signed integer.</summary>
    SShort = 8,

    /// <summary>32-bit signed integer.</summary>
    SLong = 9,

    /// <summary>Two 32-bit signed integers (numerator / denominator).</summary>
    SRational = 10,

    /// <summary>32-bit IEEE 754 floating-point number.</summary>
    Float = 11,

    /// <summary>64-bit IEEE 754 floating-point number.</summary>
    Double = 12,
}

/// <summary>Unsigned rational number stored in EXIF (<c>RATIONAL</c>, type 5).</summary>
/// <param name="Numerator">The numerator.</param>
/// <param name="Denominator">The denominator.</param>
public readonly record struct ExifRational(uint Numerator, uint Denominator)
{
    /// <summary>Returns <c>Numerator / (double)Denominator</c>, or <c>double.NaN</c> when <see cref="Denominator"/> is 0.</summary>
    public double ToDouble() => Denominator == 0 ? double.NaN : Numerator / (double)Denominator;
}

/// <summary>Signed rational number stored in EXIF (<c>SRATIONAL</c>, type 10).</summary>
/// <param name="Numerator">The numerator.</param>
/// <param name="Denominator">The denominator.</param>
public readonly record struct ExifSignedRational(int Numerator, int Denominator)
{
    /// <summary>Returns <c>Numerator / (double)Denominator</c>, or <c>double.NaN</c> when <see cref="Denominator"/> is 0.</summary>
    public double ToDouble() => Denominator == 0 ? double.NaN : Numerator / (double)Denominator;
}

/// <summary>
/// Well-known EXIF tags across IFD0, Exif SubIFD, and GPS SubIFD.
/// Tag numbers in the GPS IFD are encoded with a distinct enum value; use <see cref="ExifTagExtensions.GetIfd"/> and
/// <see cref="ExifTagExtensions.GetTagId"/> to obtain the directory and raw 16-bit TIFF tag number.
/// </summary>
public enum ExifTag
{
    // IFD0 tags (raw TIFF tag IDs)
    /// <summary>Image title or description (IFD0 <c>0x010E</c>, ASCII).</summary>
    ImageDescription = 0x010E,

    /// <summary>Camera or scanner manufacturer (IFD0 <c>0x010F</c>, ASCII).</summary>
    Make = 0x010F,

    /// <summary>Camera or scanner model (IFD0 <c>0x0110</c>, ASCII).</summary>
    Model = 0x0110,

    /// <summary>Image orientation 1–8 (IFD0 <c>0x0112</c>, SHORT).</summary>
    Orientation = 0x0112,

    /// <summary>Horizontal resolution (IFD0 <c>0x011A</c>, RATIONAL).</summary>
    XResolution = 0x011A,

    /// <summary>Vertical resolution (IFD0 <c>0x011B</c>, RATIONAL).</summary>
    YResolution = 0x011B,

    /// <summary>Resolution unit: 2 = inches, 3 = centimeters (IFD0 <c>0x0128</c>, SHORT).</summary>
    ResolutionUnit = 0x0128,

    /// <summary>Software that created or edited the image (IFD0 <c>0x0131</c>, ASCII).</summary>
    Software = 0x0131,

    /// <summary>File change date and time, <c>"YYYY:MM:DD HH:MM:SS"</c> (IFD0 <c>0x0132</c>, ASCII).</summary>
    DateTime = 0x0132,

    /// <summary>Person who created the image (IFD0 <c>0x013B</c>, ASCII).</summary>
    Artist = 0x013B,

    /// <summary>
    /// Copyright holder notice (IFD0 <c>0x8298</c>, ASCII). Per EXIF 2.32 it may hold photographer and editor
    /// copyrights separated by a NUL (<c>"Photographer\0Editor"</c>); embedded NULs are preserved for this tag only.
    /// </summary>
    Copyright = 0x8298,

    // Exif SubIFD tags (encoded with 0x10000 | tagId)
    /// <summary>Exposure time in seconds (Exif SubIFD <c>0x829A</c>, RATIONAL).</summary>
    ExposureTime = 0x10000 | 0x829A,

    /// <summary>F-number / aperture (Exif SubIFD <c>0x829D</c>, RATIONAL).</summary>
    FNumber = 0x10000 | 0x829D,

    /// <summary>ISO speed rating (Exif SubIFD <c>0x8827</c>, SHORT).</summary>
    IsoSpeedRatings = 0x10000 | 0x8827,

    /// <summary>EXIF version, 4 ASCII bytes without NUL e.g. <c>"0232"</c> (Exif SubIFD <c>0x9000</c>, UNDEFINED).</summary>
    ExifVersion = 0x10000 | 0x9000,

    /// <summary>Date and time original image was captured (Exif SubIFD <c>0x9003</c>, ASCII).</summary>
    DateTimeOriginal = 0x10000 | 0x9003,

    /// <summary>Date and time image was digitized (Exif SubIFD <c>0x9004</c>, ASCII).</summary>
    DateTimeDigitized = 0x10000 | 0x9004,

    /// <summary>Exposure bias in EV (Exif SubIFD <c>0x9204</c>, SRATIONAL).</summary>
    ExposureBiasValue = 0x10000 | 0x9204,

    /// <summary>Metering mode (Exif SubIFD <c>0x9207</c>, SHORT).</summary>
    MeteringMode = 0x10000 | 0x9207,

    /// <summary>Flash status bitfield (Exif SubIFD <c>0x9209</c>, SHORT).</summary>
    Flash = 0x10000 | 0x9209,

    /// <summary>Lens focal length in millimeters (Exif SubIFD <c>0x920A</c>, RATIONAL).</summary>
    FocalLength = 0x10000 | 0x920A,

    /// <summary>User comment (Exif SubIFD <c>0x9286</c>, UNDEFINED).</summary>
    UserComment = 0x10000 | 0x9286,

    /// <summary>Color space: 1 = sRGB, 0xFFFF = uncalibrated (Exif SubIFD <c>0xA001</c>, SHORT).</summary>
    ColorSpace = 0x10000 | 0xA001,

    /// <summary>Valid image width (Exif SubIFD <c>0xA002</c>, LONG/SHORT).</summary>
    PixelXDimension = 0x10000 | 0xA002,

    /// <summary>Valid image height (Exif SubIFD <c>0xA003</c>, LONG/SHORT).</summary>
    PixelYDimension = 0x10000 | 0xA003,

    /// <summary>Lens manufacturer (Exif SubIFD <c>0xA433</c>, ASCII).</summary>
    LensMake = 0x10000 | 0xA433,

    /// <summary>Lens model name (Exif SubIFD <c>0xA434</c>, ASCII).</summary>
    LensModel = 0x10000 | 0xA434,

    // GPS SubIFD tags (encoded with 0x20000 | tagId)
    /// <summary>GPS tag version, 4 bytes e.g. <c>[2, 3, 0, 0]</c> (GPS <c>0x0000</c>, BYTE).</summary>
    GpsVersionId = 0x20000 | 0x0000,

    /// <summary>North (<c>"N"</c>) or South (<c>"S"</c>) latitude (GPS <c>0x0001</c>, ASCII).</summary>
    GpsLatitudeRef = 0x20000 | 0x0001,

    /// <summary>Latitude as three rationals: degrees, minutes, seconds (GPS <c>0x0002</c>, RATIONAL[3]).</summary>
    GpsLatitude = 0x20000 | 0x0002,

    /// <summary>East (<c>"E"</c>) or West (<c>"W"</c>) longitude (GPS <c>0x0003</c>, ASCII).</summary>
    GpsLongitudeRef = 0x20000 | 0x0003,

    /// <summary>Longitude as three rationals: degrees, minutes, seconds (GPS <c>0x0004</c>, RATIONAL[3]).</summary>
    GpsLongitude = 0x20000 | 0x0004,

    /// <summary>Altitude reference: 0 = above sea level, 1 = below sea level (GPS <c>0x0005</c>, BYTE).</summary>
    GpsAltitudeRef = 0x20000 | 0x0005,

    /// <summary>Altitude in meters (GPS <c>0x0006</c>, RATIONAL).</summary>
    GpsAltitude = 0x20000 | 0x0006,
}

/// <summary>Helpers mapping <see cref="ExifTag"/> values to their <see cref="ExifIfd"/> and 16-bit TIFF tag ID.</summary>
public static class ExifTagExtensions
{
    /// <summary>Returns the directory (<see cref="ExifIfd"/>) that owns <paramref name="tag"/>.</summary>
    public static ExifIfd GetIfd(this ExifTag tag)
    {
        if (!Enum.IsDefined(tag))
        {
            throw new ArgumentOutOfRangeException(nameof(tag), tag, "Undefined ExifTag value.");
        }

        return (ExifIfd)((int)tag >> 16);
    }

    /// <summary>Returns the raw 16-bit TIFF tag identifier of <paramref name="tag"/>.</summary>
    public static ushort GetTagId(this ExifTag tag)
    {
        if (!Enum.IsDefined(tag))
        {
            throw new ArgumentOutOfRangeException(nameof(tag), tag, "Undefined ExifTag value.");
        }

        return (ushort)((int)tag & 0xFFFF);
    }
}

/// <summary>
/// A single typed EXIF tag entry in an <see cref="ExifProfile"/>. Entries are immutable: array values are copied on
/// construction and every read of <see cref="Value"/> returns a fresh copy.
/// </summary>
public sealed class ExifEntry
{
    private readonly object _value;

    /// <summary>Creates a typed EXIF entry, validating that <paramref name="value"/> is compatible with <paramref name="dataType"/>.</summary>
    /// <param name="ifd">The directory the entry belongs to.</param>
    /// <param name="tagId">The 16-bit TIFF tag identifier.</param>
    /// <param name="dataType">The TIFF / EXIF data type.</param>
    /// <param name="value">The value (see <see cref="Value"/> for the accepted CLR types). Arrays are copied.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ifd"/> or <paramref name="dataType"/> is undefined.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> does not match <paramref name="dataType"/> (array
    /// element types must match exactly, so an <see cref="int"/>[] is not accepted as <see cref="uint"/>[]), is an empty
    /// array, or is a string containing a NUL character (except IFD0 <c>Copyright</c>, see <see cref="ExifTag.Copyright"/>).</exception>
    /// <remarks>
    /// A 1-element numeric or rational array is stored as its scalar (as the parser does for a count of 1), so
    /// <see cref="Value"/> returns the scalar. <see cref="ExifDataType.Undefined"/> values always stay <see cref="byte"/>[].
    /// </remarks>
    public ExifEntry(ExifIfd ifd, ushort tagId, ExifDataType dataType, object value)
        : this(ifd, tagId, dataType, Validate(ifd, tagId, dataType, value), trusted: true)
    {
    }

    // Used by the parser for freshly decoded, already-valid values: no validation or copy needed.
    internal ExifEntry(ExifIfd ifd, ushort tagId, ExifDataType dataType, object value, bool trusted)
    {
        _ = trusted;
        Ifd = ifd;
        TagId = tagId;
        DataType = dataType;
        _value = value;
    }

    /// <summary>The directory this entry belongs to.</summary>
    public ExifIfd Ifd { get; }

    /// <summary>The 16-bit TIFF tag identifier.</summary>
    public ushort TagId { get; }

    /// <summary>The TIFF / EXIF data type.</summary>
    public ExifDataType DataType { get; }

    /// <summary>
    /// The typed value: <see cref="string"/> for <see cref="ExifDataType.Ascii"/>, <see cref="byte"/>[] for
    /// <see cref="ExifDataType.Undefined"/>, and either a scalar or array of the corresponding CLR type for numeric
    /// and rational types (<see cref="byte"/>, <see cref="ushort"/>, <see cref="uint"/>, <see cref="ExifRational"/>,
    /// <see cref="sbyte"/>, <see cref="short"/>, <see cref="int"/>, <see cref="ExifSignedRational"/>, <see cref="float"/>,
    /// <see cref="double"/>). Array values are returned as a copy, so mutating them never changes the entry.
    /// </summary>
    public object Value => CloneValue(_value);

    internal object RawValue => _value;

    internal static object CloneValue(object value) => value is Array array ? array.Clone() : value;

    private static object Validate(ExifIfd ifd, ushort tagId, ExifDataType dataType, object value)
    {
        if (!Enum.IsDefined(ifd))
        {
            throw new ArgumentOutOfRangeException(nameof(ifd), ifd, "Undefined ExifIfd value.");
        }

        if (!Enum.IsDefined(dataType))
        {
            throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Undefined ExifDataType value.");
        }

        ArgumentNullException.ThrowIfNull(value);
        if (value is Array { Length: 0 })
        {
            throw new ArgumentException("EXIF array values must contain at least one element.", nameof(value));
        }

        bool dualString = ExifProfile.AllowsEmbeddedNul(ifd, tagId);
        if (value is string s)
        {
            if (dualString)
            {
                // EXIF 2.32 Copyright: "Photographer\0Editor\0". Trailing NULs are the terminator, written once.
                value = s.TrimEnd('\0');
            }
            else if (s.Contains('\0'))
            {
                throw new ArgumentException("EXIF ASCII values must not contain embedded NUL characters.", nameof(value));
            }
        }

        // Validate serialization eagerly so ExifProfile.ToByteArray() never fails on mismatched types.
        _ = ExifProfile.EncodeValue(dataType, value, bigEndian: false, dualString, out _);

        // A 1-element array has the same encoding as its scalar; store the scalar, as the parser does.
        if (dataType != ExifDataType.Undefined && value is Array { Length: 1 } single)
        {
            return single.GetValue(0)!;
        }

        return CloneValue(value);
    }
}

/// <summary>
/// Typed reader and writer for EXIF metadata profiles (TIFF IFD0, Exif SubIFD <c>0x8769</c>, and GPS SubIFD
/// <c>0x8825</c>). Serializes to the raw TIFF EXIF bytes stored in <see cref="RasterImage.ExifProfile"/>.
/// </summary>
/// <remarks>
/// <para>Parsing never throws on malformed input: entries with unknown types, a zero count, out-of-range offsets or
/// payloads that do not fit in the data are skipped; when a tag occurs twice in one directory the first occurrence wins;
/// sub-IFD pointers that are invalid, truncated or point back at another directory are ignored. Only IFD0 and its
/// Exif / GPS sub-directories are read (IFD1 thumbnails and the Interoperability IFD are not kept).</para>
/// <para><see cref="ExifDataType.Ascii"/> values are written as UTF-8 (identical to ASCII for 7-bit text) with a single
/// terminating NUL, and read as UTF-8 when the bytes are valid UTF-8, otherwise as Latin-1; reading stops at the first NUL.
/// Strings containing NUL characters are rejected when set, except IFD0 <c>Copyright</c> (<c>0x8298</c>), which EXIF 2.32
/// allows to hold <c>"Photographer\0Editor"</c>: its embedded NULs are kept and only trailing NULs are trimmed.</para>
/// <para>To bound memory, <see cref="TryParse"/> fails when the decoded entries would exceed a budget proportional to the
/// input size (for example, many tags pointing at one shared payload).</para>
/// </remarks>
public sealed class ExifProfile
{
    private const ushort ExifIfdPointerTag = 0x8769;
    private const ushort GpsIfdPointerTag = 0x8825;
    private const int EntrySize = 12;
    private const ushort InteropIfdPointerTag = 0xA005; // Exif SubIFD -> Interoperability IFD (not kept).
    private const ushort CopyrightTag = 0x8298;
    private const ushort IfdDataType = 13; // TIFF technote 1 "IFD" type, occasionally used for sub-IFD pointers.

    private readonly Dictionary<(ExifIfd Ifd, ushort TagId), ExifEntry> _entries = [];
    private readonly int[] _countsPerIfd = new int[3];

    /// <summary>Creates an empty EXIF profile.</summary>
    /// <param name="bigEndian">True for Motorola (<c>MM</c>) byte order, false for Intel (<c>II</c>) byte order.</param>
    public ExifProfile(bool bigEndian = false) => BigEndian = bigEndian;

    /// <summary>True when serialized in Motorola (<c>MM</c>) big-endian byte order; false for Intel (<c>II</c>) little-endian.</summary>
    public bool BigEndian { get; set; }

    /// <summary>Number of tag entries across all directories.</summary>
    public int Count => _entries.Count;

    /// <summary>Returns all entries across IFD0, Exif SubIFD, and GPS SubIFD, ordered by directory then tag ID.</summary>
    public IReadOnlyList<ExifEntry> GetEntries() =>
        _entries.Values.OrderBy(e => e.Ifd).ThenBy(e => e.TagId).ToArray();

    /// <summary>
    /// Parses a raw EXIF profile (a TIFF structure, optionally preceded by a JPEG <c>"Exif\0\0"</c> header).
    /// Returns false without throwing on malformed or truncated data.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out ExifProfile? profile)
    {
        profile = null;
        data = ExifMetadata.SkipJpegIdentifier(data);
        if (data.Length < 8)
        {
            return false;
        }

        bool bigEndian;
        if (data[0] == 'I' && data[1] == 'I')
        {
            bigEndian = false;
        }
        else if (data[0] == 'M' && data[1] == 'M')
        {
            bigEndian = true;
        }
        else
        {
            return false;
        }

        if (ReadUInt16(data[2..], bigEndian) != 42)
        {
            return false;
        }

        uint ifd0Offset = ReadUInt32(data[4..], bigEndian);
        if (ifd0Offset < 8 || ifd0Offset > (uint)data.Length - 2)
        {
            return false;
        }

        var state = new ParseState(bigEndian, ifd0Offset, Math.Max(data.Length * 2L, MinDecodeBudget));
        var result = new ExifProfile(bigEndian);

        if (!ParseIfd(data, ifd0Offset, ExifIfd.Ifd0, result, state) || state.BudgetExceeded)
        {
            return false;
        }

        // Each sub-IFD is read at most once and never at IFD0's (or the other sub-IFD's) offset, so pointer cycles
        // cannot cause repeated work; a malformed sub-IFD is skipped without failing the whole profile.
        if (state.ExifSubIfd is { } exifOff)
        {
            _ = ParseIfd(data, exifOff, ExifIfd.ExifSubIfd, result, state);
        }

        if (state.GpsSubIfd is { } gpsOff && gpsOff != state.ExifSubIfd)
        {
            _ = ParseIfd(data, gpsOff, ExifIfd.Gps, result, state);
        }

        if (state.BudgetExceeded)
        {
            return false;
        }

        profile = result;
        return true;
    }

    /// <summary>Parses a raw EXIF profile, throwing <see cref="FormatException"/> when the header or IFD0 is invalid.</summary>
    public static ExifProfile Parse(ReadOnlySpan<byte> data) =>
        TryParse(data, out ExifProfile? profile)
            ? profile!
            : throw new FormatException("The data does not contain a valid EXIF TIFF structure.");

    // ---------------------------------------------------------------- Accessors

    /// <summary>Looks up a well-known <see cref="ExifTag"/>.</summary>
    public bool TryGetValue(ExifTag tag, out ExifEntry? entry) =>
        TryGetValue(tag.GetIfd(), tag.GetTagId(), out entry);

    /// <summary>Looks up an entry by directory and 16-bit tag ID.</summary>
    public bool TryGetValue(ExifIfd ifd, ushort tagId, out ExifEntry? entry) =>
        _entries.TryGetValue((ifd, tagId), out entry);

    /// <summary>Reads an ASCII string tag.</summary>
    public bool TryGetString(ExifTag tag, out string? value)
    {
        if (TryGetValue(tag, out ExifEntry? entry) && entry!.RawValue is string s)
        {
            value = s;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>Reads a single 16-bit unsigned integer tag (accepts <c>BYTE</c>, <c>SHORT</c>, or <c>LONG</c> in range).</summary>
    public bool TryGetUInt16(ExifTag tag, out ushort value)
    {
        if (TryGetValue(tag, out ExifEntry? entry))
        {
            switch (entry!.RawValue)
            {
                case ushort u16:
                    value = u16;
                    return true;
                case byte u8:
                    value = u8;
                    return true;
                case uint u32 when u32 <= ushort.MaxValue:
                    value = (ushort)u32;
                    return true;
            }
        }

        value = 0;
        return false;
    }

    /// <summary>Reads a single 32-bit unsigned integer tag (accepts <c>BYTE</c>, <c>SHORT</c>, or <c>LONG</c>).</summary>
    public bool TryGetUInt32(ExifTag tag, out uint value)
    {
        if (TryGetValue(tag, out ExifEntry? entry))
        {
            switch (entry!.RawValue)
            {
                case uint u32:
                    value = u32;
                    return true;
                case ushort u16:
                    value = u16;
                    return true;
                case byte u8:
                    value = u8;
                    return true;
            }
        }

        value = 0;
        return false;
    }

    /// <summary>Reads a single unsigned rational tag.</summary>
    public bool TryGetRational(ExifTag tag, out ExifRational value)
    {
        if (TryGetValue(tag, out ExifEntry? entry) && entry!.RawValue is ExifRational r)
        {
            value = r;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Reads a single signed rational tag.</summary>
    public bool TryGetSignedRational(ExifTag tag, out ExifSignedRational value)
    {
        if (TryGetValue(tag, out ExifEntry? entry) && entry!.RawValue is ExifSignedRational r)
        {
            value = r;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Reads a rational array tag (or wraps a single rational in a 1-element array).</summary>
    public bool TryGetRationals(ExifTag tag, out ExifRational[]? values)
    {
        if (TryGetValue(tag, out ExifEntry? entry))
        {
            if (entry!.RawValue is ExifRational[] arr)
            {
                values = (ExifRational[])arr.Clone();
                return true;
            }

            if (entry.RawValue is ExifRational single)
            {
                values = [single];
                return true;
            }
        }

        values = null;
        return false;
    }

    /// <summary>Reads an opaque or byte-array tag.</summary>
    public bool TryGetBytes(ExifTag tag, out byte[]? value)
    {
        if (TryGetValue(tag, out ExifEntry? entry))
        {
            if (entry!.DataType is not (ExifDataType.Byte or ExifDataType.Undefined))
            {
                value = null;
                return false;
            }

            if (entry.RawValue is byte[] bytes && bytes.GetType() == typeof(byte[]))
            {
                value = (byte[])bytes.Clone();
                return true;
            }

            if (entry.RawValue is byte single)
            {
                value = [single];
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Reads signed decimal GPS latitude and longitude from the GPS SubIFD. Returns false (leaving both 0) unless both
    /// references (<c>N</c>/<c>S</c>, <c>E</c>/<c>W</c>, case-insensitive) and both 3-component degree/minute/second
    /// values are present, every component is finite and non-negative (zero denominators are rejected; signed rationals
    /// are accepted when non-negative), minutes and seconds are below 60, and the result lies within ±90° / ±180°.
    /// A zero coordinate (including one stored as <c>0/-1</c>) is returned as +0.
    /// </summary>
    public bool TryGetGpsCoordinates(out double latitude, out double longitude)
    {
        latitude = 0;
        longitude = 0;
        if (!TryGetString(ExifTag.GpsLatitudeRef, out string? latRef)
            || !TryGetString(ExifTag.GpsLongitudeRef, out string? lonRef)
            || !TryGetDmsDegrees(ExifTag.GpsLatitude, out double lat)
            || !TryGetDmsDegrees(ExifTag.GpsLongitude, out double lon))
        {
            return false;
        }

        switch (latRef!.Trim())
        {
            case "N" or "n":
                break;
            case "S" or "s":
                lat = 0.0 - lat; // 0.0 - 0.0 is +0.0, so a zero coordinate never becomes -0
                break;
            default:
                return false;
        }

        switch (lonRef!.Trim())
        {
            case "E" or "e":
                break;
            case "W" or "w":
                lon = 0.0 - lon;
                break;
            default:
                return false;
        }

        if (lat is < -90.0 or > 90.0 || lon is < -180.0 or > 180.0)
        {
            return false;
        }

        // Normalize -0.0 (e.g. a stored 0/-1 signed rational) to +0.0: in IEEE 754, -0.0 + 0.0 is +0.0.
        lat += 0.0;
        lon += 0.0;

        latitude = lat;
        longitude = lon;
        return true;
    }

    private bool TryGetDmsDegrees(ExifTag tag, out double degrees)
    {
        degrees = 0;
        if (!TryGetValue(tag, out ExifEntry? entry))
        {
            return false;
        }

        Span<double> parts = stackalloc double[3];
        switch (entry!.RawValue)
        {
            case ExifRational[] { Length: 3 } r:
                for (int i = 0; i < 3; i++)
                {
                    parts[i] = r[i].ToDouble();
                }

                break;
            case ExifSignedRational[] { Length: 3 } sr:
                for (int i = 0; i < 3; i++)
                {
                    parts[i] = sr[i].ToDouble();
                }

                break;
            default:
                return false;
        }

        foreach (double part in parts)
        {
            if (!double.IsFinite(part) || part < 0)
            {
                return false;
            }
        }

        if (parts[1] >= 60.0 || parts[2] >= 60.0)
        {
            return false;
        }

        degrees = parts[0] + (parts[1] / 60.0) + (parts[2] / 3600.0);
        return double.IsFinite(degrees);
    }

    // ---------------------------------------------------------------- Mutators

    /// <summary>Sets an ASCII string tag.</summary>
    public ExifProfile SetString(ExifTag tag, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return SetValue(tag.GetIfd(), tag.GetTagId(), ExifDataType.Ascii, value);
    }

    /// <summary>Sets a 16-bit unsigned integer tag (<see cref="ExifDataType.Short"/>).</summary>
    public ExifProfile SetUInt16(ExifTag tag, ushort value) =>
        SetValue(tag.GetIfd(), tag.GetTagId(), ExifDataType.Short, value);

    /// <summary>Sets a 32-bit unsigned integer tag (<see cref="ExifDataType.Long"/>).</summary>
    public ExifProfile SetUInt32(ExifTag tag, uint value) =>
        SetValue(tag.GetIfd(), tag.GetTagId(), ExifDataType.Long, value);

    /// <summary>Sets an unsigned rational tag (<see cref="ExifDataType.Rational"/>).</summary>
    public ExifProfile SetRational(ExifTag tag, ExifRational value) =>
        SetValue(tag.GetIfd(), tag.GetTagId(), ExifDataType.Rational, value);

    /// <summary>Sets an array of unsigned rationals (<see cref="ExifDataType.Rational"/>).</summary>
    public ExifProfile SetRationals(ExifTag tag, ExifRational[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return SetValue(tag.GetIfd(), tag.GetTagId(), ExifDataType.Rational, values);
    }

    /// <summary>Sets a signed rational tag (<see cref="ExifDataType.SRational"/>).</summary>
    public ExifProfile SetSignedRational(ExifTag tag, ExifSignedRational value) =>
        SetValue(tag.GetIfd(), tag.GetTagId(), ExifDataType.SRational, value);

    /// <summary>Sets a byte-sequence tag (<see cref="ExifDataType.Undefined"/> or <see cref="ExifDataType.Byte"/>).</summary>
    public ExifProfile SetBytes(ExifTag tag, byte[] value, ExifDataType dataType = ExifDataType.Undefined)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (dataType is not (ExifDataType.Undefined or ExifDataType.Byte))
        {
            throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Byte sequences require Undefined or Byte data type.");
        }

        return SetValue(tag.GetIfd(), tag.GetTagId(), dataType, value);
    }

    /// <summary>
    /// Sets GPS latitude and longitude in the GPS SubIFD from signed decimal degrees (degrees, minutes, and seconds to
    /// 1/10000"), plus <c>GPSVersionID</c> 2.3.0.0 when absent. Zero (including <c>-0.0</c>) is written as N / E.
    /// </summary>
    /// <param name="latitude">Latitude in degrees, from -90 to 90.</param>
    /// <param name="longitude">Longitude in degrees, from -180 to 180.</param>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is NaN, infinite, or out of range.</exception>
    public ExifProfile SetGpsCoordinates(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || latitude is < -90.0 or > 90.0)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), latitude, "Latitude must be finite and between -90 and 90.");
        }

        if (!double.IsFinite(longitude) || longitude is < -180.0 or > 180.0)
        {
            throw new ArgumentOutOfRangeException(nameof(longitude), longitude, "Longitude must be finite and between -180 and 180.");
        }

        ExifRational[] latDms = DegreesToDms(Math.Abs(latitude));
        ExifRational[] lonDms = DegreesToDms(Math.Abs(longitude));

        // A value that rounds to 0°0'0" gets the positive reference, so tiny negatives never read back as -0.
        SetString(ExifTag.GpsLatitudeRef, latitude < 0 && !IsZeroDms(latDms) ? "S" : "N");
        SetRationals(ExifTag.GpsLatitude, latDms);
        SetString(ExifTag.GpsLongitudeRef, longitude < 0 && !IsZeroDms(lonDms) ? "W" : "E");
        SetRationals(ExifTag.GpsLongitude, lonDms);
        if (!TryGetValue(ExifTag.GpsVersionId, out _))
        {
            SetBytes(ExifTag.GpsVersionId, [2, 3, 0, 0], ExifDataType.Byte);
        }

        return this;
    }

    /// <summary>Sets an arbitrary EXIF entry by directory, 16-bit tag ID, data type, and value.</summary>
    public ExifProfile SetValue(ExifIfd ifd, ushort tagId, ExifDataType dataType, object value)
    {
        if (ifd == ExifIfd.Ifd0 && tagId is ExifIfdPointerTag or GpsIfdPointerTag)
        {
            throw new ArgumentException("Sub-IFD pointer tags (0x8769, 0x8825) are managed automatically.", nameof(tagId));
        }

        if (ifd == ExifIfd.ExifSubIfd && tagId == InteropIfdPointerTag)
        {
            throw new ArgumentException("The Interoperability IFD pointer (0xA005) is not supported: it would dangle.", nameof(tagId));
        }

        // ExifEntry validates the value against the data type and copies arrays, so later caller mutations are not seen.
        var entry = new ExifEntry(ifd, tagId, dataType, value);
        if (!_entries.ContainsKey((ifd, tagId)))
        {
            EnsureCapacityForNewEntry(ifd);
        }

        AddOrReplace(entry);
        return this;
    }

    /// <summary>Sets an entry (replacing any entry with the same directory and tag ID).</summary>
    /// <param name="entry">The entry to store.</param>
    public ExifProfile SetValue(ExifEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return SetValue(entry.Ifd, entry.TagId, entry.DataType, entry.RawValue);
    }

    // IFD0 needs up to two slots for the automatically generated sub-IFD pointers.
    private static int MaxEntriesPerIfd(ExifIfd ifd) => ifd == ExifIfd.Ifd0 ? ushort.MaxValue - 2 : ushort.MaxValue;

    private int CountIn(ExifIfd ifd) => _countsPerIfd[(int)ifd];

    private void EnsureCapacityForNewEntry(ExifIfd ifd)
    {
        if (CountIn(ifd) >= MaxEntriesPerIfd(ifd))
        {
            throw new InvalidOperationException($"The {ifd} directory cannot hold more than {MaxEntriesPerIfd(ifd)} entries.");
        }

        // The first entry of a sub-IFD adds a pointer entry to IFD0, which (for a parsed profile) may already be full.
        if (ifd != ExifIfd.Ifd0 && CountIn(ifd) == 0)
        {
            int pointers = (CountIn(ExifIfd.ExifSubIfd) > 0 ? 1 : 0) + (CountIn(ExifIfd.Gps) > 0 ? 1 : 0);
            if (CountIn(ExifIfd.Ifd0) + pointers + 1 > ushort.MaxValue)
            {
                throw new InvalidOperationException(
                    $"IFD0 has no room for the {ifd} pointer: an EXIF directory cannot hold more than 65535 entries.");
            }
        }
    }

    private void AddOrReplace(ExifEntry entry)
    {
        if (_entries.TryAdd((entry.Ifd, entry.TagId), entry))
        {
            _countsPerIfd[(int)entry.Ifd]++;
        }
        else
        {
            _entries[(entry.Ifd, entry.TagId)] = entry;
        }
    }

    /// <summary>Removes a well-known tag, returning true if it was present.</summary>
    public bool Remove(ExifTag tag) => Remove(tag.GetIfd(), tag.GetTagId());

    /// <summary>Removes an entry by directory and tag ID, returning true if it was present.</summary>
    public bool Remove(ExifIfd ifd, ushort tagId)
    {
        if (!_entries.Remove((ifd, tagId)))
        {
            return false;
        }

        _countsPerIfd[(int)ifd]--;
        return true;
    }

    internal static bool AllowsEmbeddedNul(ExifIfd ifd, ushort tagId) => ifd == ExifIfd.Ifd0 && tagId == CopyrightTag;

    // ---------------------------------------------------------------- Serialization

    /// <summary>
    /// Serializes this profile to a TIFF EXIF byte array (without a leading JPEG <c>"Exif\0\0"</c> prefix), suitable
    /// for <see cref="RasterImage.WithExifProfile(ReadOnlySpan{byte})"/>.
    /// </summary>
    public byte[] ToByteArray()
    {
        List<ExifEntry> ifd0 = [];
        List<ExifEntry> exifSub = [];
        List<ExifEntry> gpsSub = [];
        foreach (ExifEntry entry in _entries.Values)
        {
            switch (entry.Ifd)
            {
                case ExifIfd.Ifd0:
                    ifd0.Add(entry);
                    break;
                case ExifIfd.ExifSubIfd:
                    exifSub.Add(entry);
                    break;
                case ExifIfd.Gps:
                    gpsSub.Add(entry);
                    break;
            }
        }

        ifd0.Sort((a, b) => a.TagId.CompareTo(b.TagId));
        exifSub.Sort((a, b) => a.TagId.CompareTo(b.TagId));
        gpsSub.Sort((a, b) => a.TagId.CompareTo(b.TagId));

        bool hasExifSub = exifSub.Count > 0;
        bool hasGpsSub = gpsSub.Count > 0;

        // Reserve space: 8-byte TIFF header + IFD0 (with optional sub-IFD pointers) + IFD0 out-of-line data
        // + Exif SubIFD + its data + GPS SubIFD + its data.
        var encodedIfd0 = EncodeEntries(ifd0, BigEndian);
        var encodedExif = EncodeEntries(exifSub, BigEndian);
        var encodedGps = EncodeEntries(gpsSub, BigEndian);

        int ifd0Count = encodedIfd0.Count + (hasExifSub ? 1 : 0) + (hasGpsSub ? 1 : 0);
        if (ifd0Count > ushort.MaxValue || encodedExif.Count > ushort.MaxValue || encodedGps.Count > ushort.MaxValue)
        {
            throw new InvalidOperationException("An EXIF directory cannot hold more than 65535 entries.");
        }

        // Every directory and every out-of-line value starts on an even (word) offset, as TIFF requires.
        int ifd0Start = 8;
        int ifd0TableSize = 2 + (ifd0Count * EntrySize) + 4;
        int ifd0DataStart = ifd0Start + ifd0TableSize;
        int exifStart, exifDataStart, gpsStart, gpsDataStart, totalSize;
        try
        {
            checked
            {
                int ifd0DataSize = SumOutOfLineSize(encodedIfd0);

                exifStart = AlignEven(ifd0DataStart + ifd0DataSize);
                int exifTableSize = hasExifSub ? 2 + (encodedExif.Count * EntrySize) + 4 : 0;
                exifDataStart = exifStart + exifTableSize;
                int exifDataSize = hasExifSub ? SumOutOfLineSize(encodedExif) : 0;

                gpsStart = AlignEven(exifDataStart + exifDataSize);
                int gpsTableSize = hasGpsSub ? 2 + (encodedGps.Count * EntrySize) + 4 : 0;
                gpsDataStart = gpsStart + gpsTableSize;
                int gpsDataSize = hasGpsSub ? SumOutOfLineSize(encodedGps) : 0;

                totalSize = AlignEven(gpsDataStart + gpsDataSize);
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException("The EXIF profile is too large to serialize.", ex);
        }

        byte[] buffer = new byte[totalSize];

        // TIFF header
        if (BigEndian)
        {
            buffer[0] = (byte)'M';
            buffer[1] = (byte)'M';
        }
        else
        {
            buffer[0] = (byte)'I';
            buffer[1] = (byte)'I';
        }

        WriteUInt16(buffer.AsSpan(2), 42, BigEndian);
        WriteUInt32(buffer.AsSpan(4), (uint)ifd0Start, BigEndian);

        // Merge IFD0 entries with sub-IFD pointer entries in ascending tag order.
        List<(ushort TagId, ExifDataType Type, uint Count, byte[] Payload)> mergedIfd0 = new(ifd0Count);
        mergedIfd0.AddRange(encodedIfd0);
        if (hasExifSub)
        {
            byte[] ptr = new byte[4];
            WriteUInt32(ptr, (uint)exifStart, BigEndian);
            mergedIfd0.Add((ExifIfdPointerTag, ExifDataType.Long, 1, ptr));
        }

        if (hasGpsSub)
        {
            byte[] ptr = new byte[4];
            WriteUInt32(ptr, (uint)gpsStart, BigEndian);
            mergedIfd0.Add((GpsIfdPointerTag, ExifDataType.Long, 1, ptr));
        }

        mergedIfd0.Sort((a, b) => a.TagId.CompareTo(b.TagId));

        WriteIfd(buffer, ifd0Start, ifd0DataStart, mergedIfd0, BigEndian);
        if (hasExifSub)
        {
            WriteIfd(buffer, exifStart, exifDataStart, encodedExif, BigEndian);
        }

        if (hasGpsSub)
        {
            WriteIfd(buffer, gpsStart, gpsDataStart, encodedGps, BigEndian);
        }

        return buffer;
    }

    // ---------------------------------------------------------------- Parsing internals

    // Minimum decode budget, so small but legitimate profiles are never limited by the 2x-input rule.
    private const long MinDecodeBudget = 65536;

    private sealed class ParseState(bool bigEndian, uint ifd0Offset, long budget)
    {
        public bool BigEndian { get; } = bigEndian;

        public uint Ifd0Offset { get; } = ifd0Offset;

        public uint? ExifSubIfd { get; set; }

        public uint? GpsSubIfd { get; set; }

        public long RemainingBudget { get; set; } = budget;

        public bool BudgetExceeded => RemainingBudget < 0;
    }

    // The directory must fit entirely: 2-byte count, count * 12-byte entries, and the 4-byte next-IFD pointer.
    private static bool IsValidIfdOffset(ReadOnlySpan<byte> data, uint ifdOffset, bool bigEndian)
    {
        if (ifdOffset < 8 || ifdOffset > (uint)data.Length - 2)
        {
            return false;
        }

        int count = ReadUInt16(data[(int)ifdOffset..], bigEndian);
        return ifdOffset + 2L + ((long)count * EntrySize) + 4 <= data.Length;
    }

    private static bool ParseIfd(ReadOnlySpan<byte> data, uint ifdOffset, ExifIfd ifd, ExifProfile target, ParseState state)
    {
        bool bigEndian = state.BigEndian;
        if (!IsValidIfdOffset(data, ifdOffset, bigEndian))
        {
            return false;
        }

        int start = (int)ifdOffset;
        int count = ReadUInt16(data[start..], bigEndian);

        for (int i = 0; i < count; i++)
        {
            int e = start + 2 + (i * EntrySize);
            ushort tagId = ReadUInt16(data[e..], bigEndian);
            ushort rawType = ReadUInt16(data[(e + 2)..], bigEndian);
            uint valueCount = ReadUInt32(data[(e + 4)..], bigEndian);
            ReadOnlySpan<byte> inlineField = data.Slice(e + 8, 4);

            if (ifd == ExifIfd.Ifd0 && tagId is ExifIfdPointerTag or GpsIfdPointerTag)
            {
                // Pointer tags are structural, never stored as entries (ToByteArray regenerates them). Accept LONG or
                // IFD (13) with a single value; the first pointer to an in-bounds directory other than IFD0 wins.
                if (valueCount == 1 && rawType is (ushort)ExifDataType.Long or IfdDataType)
                {
                    uint ptr = ReadUInt32(inlineField, bigEndian);
                    if (ptr != state.Ifd0Offset && IsValidIfdOffset(data, ptr, bigEndian))
                    {
                        if (tagId == ExifIfdPointerTag)
                        {
                            state.ExifSubIfd ??= ptr;
                        }
                        else
                        {
                            state.GpsSubIfd ??= ptr;
                        }
                    }
                }

                continue;
            }

            // The Interoperability IFD is not read, so its pointer would dangle once re-serialized.
            if (ifd == ExifIfd.ExifSubIfd && tagId == InteropIfdPointerTag)
            {
                continue;
            }

            if (valueCount == 0 || !TryGetElementSize(rawType, out int elemSize) || target._entries.ContainsKey((ifd, tagId)))
            {
                continue;
            }

            long byteLength = (long)valueCount * elemSize;
            if (byteLength > data.Length)
            {
                continue;
            }

            ReadOnlySpan<byte> payload;
            if (byteLength <= 4)
            {
                payload = inlineField[..(int)byteLength];
            }
            else
            {
                uint offset = ReadUInt32(inlineField, bigEndian);
                if (offset > (uint)data.Length || byteLength > data.Length - offset)
                {
                    continue;
                }

                payload = data.Slice((int)offset, (int)byteLength);
            }

            // Several entries may share one payload offset; charge every decoded byte against the budget so a small
            // input cannot amplify into huge allocations (strings count double: UTF-16 in memory, Latin-1 -> UTF-8).
            ExifDataType dataType = (ExifDataType)rawType;
            state.RemainingBudget -= dataType == ExifDataType.Ascii ? byteLength * 2 : byteLength;
            if (state.BudgetExceeded)
            {
                return false;
            }

            object value = DecodeValue(dataType, (int)valueCount, payload, bigEndian, AllowsEmbeddedNul(ifd, tagId));
            target.AddOrReplace(new ExifEntry(ifd, tagId, dataType, value, trusted: true));
        }

        return true;
    }

    private static bool TryGetElementSize(ushort rawType, out int size)
    {
        size = (ExifDataType)rawType switch
        {
            ExifDataType.Byte or ExifDataType.Ascii or ExifDataType.SByte or ExifDataType.Undefined => 1,
            ExifDataType.Short or ExifDataType.SShort => 2,
            ExifDataType.Long or ExifDataType.SLong or ExifDataType.Float => 4,
            ExifDataType.Rational or ExifDataType.SRational or ExifDataType.Double => 8,
            _ => 0,
        };
        return size > 0;
    }

    private static object DecodeValue(ExifDataType type, int count, ReadOnlySpan<byte> payload, bool bigEndian, bool dualString)
    {
        switch (type)
        {
            case ExifDataType.Ascii:
            {
                ReadOnlySpan<byte> trimmed;
                if (dualString)
                {
                    trimmed = payload.TrimEnd((byte)0);
                }
                else
                {
                    int len = payload.IndexOf((byte)0);
                    trimmed = len >= 0 ? payload[..len] : payload;
                }

                return Utf8.IsValid(trimmed) ? Encoding.UTF8.GetString(trimmed) : Encoding.Latin1.GetString(trimmed);
            }
            case ExifDataType.Undefined:
                return payload.ToArray();
            case ExifDataType.Byte:
                return count == 1 ? payload[0] : payload.ToArray();
            case ExifDataType.SByte:
                if (count == 1)
                {
                    return unchecked((sbyte)payload[0]);
                }

                sbyte[] sb = new sbyte[count];
                for (int i = 0; i < count; i++)
                {
                    sb[i] = unchecked((sbyte)payload[i]);
                }

                return sb;
            case ExifDataType.Short:
                if (count == 1)
                {
                    return ReadUInt16(payload, bigEndian);
                }

                ushort[] us = new ushort[count];
                for (int i = 0; i < count; i++)
                {
                    us[i] = ReadUInt16(payload[(i * 2)..], bigEndian);
                }

                return us;
            case ExifDataType.SShort:
                if (count == 1)
                {
                    return ReadInt16(payload, bigEndian);
                }

                short[] ss = new short[count];
                for (int i = 0; i < count; i++)
                {
                    ss[i] = ReadInt16(payload[(i * 2)..], bigEndian);
                }

                return ss;
            case ExifDataType.Long:
                if (count == 1)
                {
                    return ReadUInt32(payload, bigEndian);
                }

                uint[] ul = new uint[count];
                for (int i = 0; i < count; i++)
                {
                    ul[i] = ReadUInt32(payload[(i * 4)..], bigEndian);
                }

                return ul;
            case ExifDataType.SLong:
                if (count == 1)
                {
                    return ReadInt32(payload, bigEndian);
                }

                int[] sl = new int[count];
                for (int i = 0; i < count; i++)
                {
                    sl[i] = ReadInt32(payload[(i * 4)..], bigEndian);
                }

                return sl;
            case ExifDataType.Rational:
                if (count == 1)
                {
                    return new ExifRational(ReadUInt32(payload, bigEndian), ReadUInt32(payload[4..], bigEndian));
                }

                ExifRational[] rat = new ExifRational[count];
                for (int i = 0; i < count; i++)
                {
                    rat[i] = new ExifRational(ReadUInt32(payload[(i * 8)..], bigEndian), ReadUInt32(payload[((i * 8) + 4)..], bigEndian));
                }

                return rat;
            case ExifDataType.SRational:
                if (count == 1)
                {
                    return new ExifSignedRational(ReadInt32(payload, bigEndian), ReadInt32(payload[4..], bigEndian));
                }

                ExifSignedRational[] srat = new ExifSignedRational[count];
                for (int i = 0; i < count; i++)
                {
                    srat[i] = new ExifSignedRational(ReadInt32(payload[(i * 8)..], bigEndian), ReadInt32(payload[((i * 8) + 4)..], bigEndian));
                }

                return srat;
            case ExifDataType.Float:
                if (count == 1)
                {
                    return BitConverter.Int32BitsToSingle(ReadInt32(payload, bigEndian));
                }

                float[] fl = new float[count];
                for (int i = 0; i < count; i++)
                {
                    fl[i] = BitConverter.Int32BitsToSingle(ReadInt32(payload[(i * 4)..], bigEndian));
                }

                return fl;
            case ExifDataType.Double:
                if (count == 1)
                {
                    return BitConverter.Int64BitsToDouble(ReadInt64(payload, bigEndian));
                }

                double[] db = new double[count];
                for (int i = 0; i < count; i++)
                {
                    db[i] = BitConverter.Int64BitsToDouble(ReadInt64(payload[(i * 8)..], bigEndian));
                }

                return db;
            default:
                return payload.ToArray();
        }
    }

    // ---------------------------------------------------------------- Encoding internals

    private static List<(ushort TagId, ExifDataType Type, uint Count, byte[] Payload)> EncodeEntries(List<ExifEntry> entries, bool bigEndian)
    {
        var encoded = new List<(ushort, ExifDataType, uint, byte[])>(entries.Count);
        foreach (ExifEntry e in entries)
        {
            byte[] payload = EncodeValue(e.DataType, e.RawValue, bigEndian, AllowsEmbeddedNul(e.Ifd, e.TagId), out uint count);
            encoded.Add((e.TagId, e.DataType, count, payload));
        }

        return encoded;
    }

    // Array cases match exact runtime types: the CLR treats int[] as uint[] (and sbyte[] as byte[], etc.).
    private static bool IsExact<T>(object value) => value.GetType() == typeof(T);

    internal static byte[] EncodeValue(ExifDataType type, object value, bool bigEndian, bool dualString, out uint count)
    {
        switch (type)
        {
            case ExifDataType.Ascii when value is string s:
            {
                // Text after an embedded NUL could never be read back, so it is dropped (setters reject such strings),
                // except for the EXIF 2.32 Copyright dual string, which keeps its embedded NULs.
                int nul = dualString ? -1 : s.IndexOf('\0');
                ReadOnlySpan<char> clean = nul >= 0 ? s.AsSpan(0, nul) : s.AsSpan();
                byte[] bytes = new byte[Encoding.UTF8.GetByteCount(clean) + 1];
                Encoding.UTF8.GetBytes(clean, bytes);
                count = (uint)bytes.Length;
                return bytes;
            }
            case ExifDataType.Undefined when value is byte[] u && IsExact<byte[]>(value):
                count = (uint)u.Length;
                return (byte[])u.Clone();
            case ExifDataType.Byte when value is byte b:
                count = 1;
                return [b];
            case ExifDataType.Byte when value is byte[] ba && IsExact<byte[]>(value):
                count = (uint)ba.Length;
                return (byte[])ba.Clone();
            case ExifDataType.SByte when value is sbyte sb:
                count = 1;
                return [unchecked((byte)sb)];
            case ExifDataType.SByte when value is sbyte[] sba && IsExact<sbyte[]>(value):
            {
                byte[] bytes = new byte[sba.Length];
                for (int i = 0; i < sba.Length; i++)
                {
                    bytes[i] = unchecked((byte)sba[i]);
                }

                count = (uint)sba.Length;
                return bytes;
            }
            case ExifDataType.Short when value is ushort u16:
            {
                byte[] bytes = new byte[2];
                WriteUInt16(bytes, u16, bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.Short when value is ushort[] u16a && IsExact<ushort[]>(value):
            {
                byte[] bytes = new byte[u16a.Length * 2];
                for (int i = 0; i < u16a.Length; i++)
                {
                    WriteUInt16(bytes.AsSpan(i * 2), u16a[i], bigEndian);
                }

                count = (uint)u16a.Length;
                return bytes;
            }
            case ExifDataType.SShort when value is short s16:
            {
                byte[] bytes = new byte[2];
                WriteInt16(bytes, s16, bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.SShort when value is short[] s16a && IsExact<short[]>(value):
            {
                byte[] bytes = new byte[s16a.Length * 2];
                for (int i = 0; i < s16a.Length; i++)
                {
                    WriteInt16(bytes.AsSpan(i * 2), s16a[i], bigEndian);
                }

                count = (uint)s16a.Length;
                return bytes;
            }
            case ExifDataType.Long when value is uint u32:
            {
                byte[] bytes = new byte[4];
                WriteUInt32(bytes, u32, bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.Long when value is uint[] u32a && IsExact<uint[]>(value):
            {
                byte[] bytes = new byte[u32a.Length * 4];
                for (int i = 0; i < u32a.Length; i++)
                {
                    WriteUInt32(bytes.AsSpan(i * 4), u32a[i], bigEndian);
                }

                count = (uint)u32a.Length;
                return bytes;
            }
            case ExifDataType.SLong when value is int s32:
            {
                byte[] bytes = new byte[4];
                WriteInt32(bytes, s32, bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.SLong when value is int[] s32a && IsExact<int[]>(value):
            {
                byte[] bytes = new byte[s32a.Length * 4];
                for (int i = 0; i < s32a.Length; i++)
                {
                    WriteInt32(bytes.AsSpan(i * 4), s32a[i], bigEndian);
                }

                count = (uint)s32a.Length;
                return bytes;
            }
            case ExifDataType.Rational when value is ExifRational r:
            {
                byte[] bytes = new byte[8];
                WriteUInt32(bytes, r.Numerator, bigEndian);
                WriteUInt32(bytes.AsSpan(4), r.Denominator, bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.Rational when value is ExifRational[] ra:
            {
                byte[] bytes = new byte[ra.Length * 8];
                for (int i = 0; i < ra.Length; i++)
                {
                    WriteUInt32(bytes.AsSpan(i * 8), ra[i].Numerator, bigEndian);
                    WriteUInt32(bytes.AsSpan((i * 8) + 4), ra[i].Denominator, bigEndian);
                }

                count = (uint)ra.Length;
                return bytes;
            }
            case ExifDataType.SRational when value is ExifSignedRational sr:
            {
                byte[] bytes = new byte[8];
                WriteInt32(bytes, sr.Numerator, bigEndian);
                WriteInt32(bytes.AsSpan(4), sr.Denominator, bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.SRational when value is ExifSignedRational[] sra:
            {
                byte[] bytes = new byte[sra.Length * 8];
                for (int i = 0; i < sra.Length; i++)
                {
                    WriteInt32(bytes.AsSpan(i * 8), sra[i].Numerator, bigEndian);
                    WriteInt32(bytes.AsSpan((i * 8) + 4), sra[i].Denominator, bigEndian);
                }

                count = (uint)sra.Length;
                return bytes;
            }
            case ExifDataType.Float when value is float f:
            {
                byte[] bytes = new byte[4];
                WriteInt32(bytes, BitConverter.SingleToInt32Bits(f), bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.Float when value is float[] fa:
            {
                byte[] bytes = new byte[fa.Length * 4];
                for (int i = 0; i < fa.Length; i++)
                {
                    WriteInt32(bytes.AsSpan(i * 4), BitConverter.SingleToInt32Bits(fa[i]), bigEndian);
                }

                count = (uint)fa.Length;
                return bytes;
            }
            case ExifDataType.Double when value is double d:
            {
                byte[] bytes = new byte[8];
                WriteInt64(bytes, BitConverter.DoubleToInt64Bits(d), bigEndian);
                count = 1;
                return bytes;
            }
            case ExifDataType.Double when value is double[] da:
            {
                byte[] bytes = new byte[da.Length * 8];
                for (int i = 0; i < da.Length; i++)
                {
                    WriteInt64(bytes.AsSpan(i * 8), BitConverter.DoubleToInt64Bits(da[i]), bigEndian);
                }

                count = (uint)da.Length;
                return bytes;
            }
            default:
                throw new ArgumentException($"Value of type '{value.GetType().Name}' is not compatible with ExifDataType.{type}.", nameof(value));
        }
    }

    private static int SumOutOfLineSize(List<(ushort TagId, ExifDataType Type, uint Count, byte[] Payload)> entries)
    {
        int total = 0;
        foreach (var e in entries)
        {
            if (e.Payload.Length > 4)
            {
                total = checked(AlignEven(total) + e.Payload.Length);
            }
        }

        return total;
    }

    private static void WriteIfd(
        byte[] buffer,
        int tableOffset,
        int dataOffset,
        List<(ushort TagId, ExifDataType Type, uint Count, byte[] Payload)> entries,
        bool bigEndian)
    {
        WriteUInt16(buffer.AsSpan(tableOffset), (ushort)entries.Count, bigEndian);
        int cursor = tableOffset + 2;
        int dataCursor = dataOffset;

        foreach (var (tagId, type, count, payload) in entries)
        {
            WriteUInt16(buffer.AsSpan(cursor), tagId, bigEndian);
            WriteUInt16(buffer.AsSpan(cursor + 2), (ushort)type, bigEndian);
            WriteUInt32(buffer.AsSpan(cursor + 4), count, bigEndian);
            if (payload.Length <= 4)
            {
                payload.CopyTo(buffer, cursor + 8);
            }
            else
            {
                dataCursor = AlignEven(dataCursor);
                WriteUInt32(buffer.AsSpan(cursor + 8), (uint)dataCursor, bigEndian);
                payload.CopyTo(buffer, dataCursor);
                dataCursor += payload.Length;
            }

            cursor += EntrySize;
        }

        // Next-IFD pointer = 0 (already zeroed).
    }

    private static int AlignEven(int offset) => checked(offset + 1) & ~1;

    private static bool IsZeroDms(ExifRational[] dms) =>
        dms[0].Numerator == 0 && dms[1].Numerator == 0 && dms[2].Numerator == 0;

    private static ExifRational[] DegreesToDms(double absDegrees)
    {
        uint degrees = (uint)Math.Floor(absDegrees);
        double remMin = (absDegrees - degrees) * 60.0;
        uint minutes = (uint)Math.Floor(remMin);
        double remSec = (remMin - minutes) * 60.0;
        uint secScaled = (uint)Math.Round(remSec * 10000.0, MidpointRounding.AwayFromZero);
        if (secScaled >= 600000)
        {
            secScaled -= 600000;
            minutes++;
            if (minutes >= 60)
            {
                minutes -= 60;
                degrees++;
            }
        }

        return [new ExifRational(degrees, 1), new ExifRational(minutes, 1), new ExifRational(secScaled, 10000)];
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> s, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s);

    private static short ReadInt16(ReadOnlySpan<byte> s, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadInt16BigEndian(s) : BinaryPrimitives.ReadInt16LittleEndian(s);

    private static uint ReadUInt32(ReadOnlySpan<byte> s, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s);

    private static int ReadInt32(ReadOnlySpan<byte> s, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadInt32BigEndian(s) : BinaryPrimitives.ReadInt32LittleEndian(s);

    private static long ReadInt64(ReadOnlySpan<byte> s, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadInt64BigEndian(s) : BinaryPrimitives.ReadInt64LittleEndian(s);

    private static void WriteUInt16(Span<byte> s, ushort v, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(s, v);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(s, v);
        }
    }

    private static void WriteInt16(Span<byte> s, short v, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteInt16BigEndian(s, v);
        }
        else
        {
            BinaryPrimitives.WriteInt16LittleEndian(s, v);
        }
    }

    private static void WriteUInt32(Span<byte> s, uint v, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt32BigEndian(s, v);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s, v);
        }
    }

    private static void WriteInt32(Span<byte> s, int v, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteInt32BigEndian(s, v);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(s, v);
        }
    }

    private static void WriteInt64(Span<byte> s, long v, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteInt64BigEndian(s, v);
        }
        else
        {
            BinaryPrimitives.WriteInt64LittleEndian(s, v);
        }
    }
}
