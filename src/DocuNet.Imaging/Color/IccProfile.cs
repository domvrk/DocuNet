using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Color;

/// <summary>
/// A parsed ICC color profile (ICC.1:2001-04 / ICC.1:2010, versions 2 and 4): the 128-byte header, the tag table and
/// the tags needed for Matrix/TRC conversion.
/// </summary>
/// <remarks>
/// <para>Profile layout (all values big-endian):</para>
/// <code>
/// 0    size        declared profile size in bytes
/// 8    version     major (byte 8), minor.bugfix nibbles (byte 9)
/// 12   class       'mntr', 'scnr', 'prtr', 'spac', ...
/// 16   color space 'RGB ', 'GRAY', 'CMYK', ...
/// 20   PCS         'XYZ ' or 'Lab '
/// 36   'acsp'      file signature
/// 68   illuminant  PCS illuminant, XYZ as s15Fixed16 (D50)
/// 128  tag count, then 12 bytes per tag: signature, offset, size
/// </code>
/// <para>
/// A <em>Matrix/TRC</em> RGB profile maps each device channel through its tone curve (<c>rTRC</c>, <c>gTRC</c>,
/// <c>bTRC</c>) to linear light and then through the 3×3 colorant matrix (<c>rXYZ</c>, <c>gXYZ</c>, <c>bXYZ</c>
/// columns) to PCS XYZ (D50). A gray TRC profile maps its single channel through <c>kTRC</c> to PCS luminance.
/// Profiles that only carry lookup tables (<c>A2B0</c>) parse fine but are not supported for conversion.
/// </para>
/// <para>
/// Parsing is strictly bounded: the profile must pass <see cref="IsStructurallyValid"/> (declared size, signature,
/// tag table capped at <see cref="MaxTagCount"/> entries, aligned tags inside the profile, 64-bit arithmetic), and
/// only major versions 2 and 4 are parsed.
/// </para>
/// </remarks>
public sealed class IccProfile
{
    /// <summary>The size of the fixed profile header in bytes.</summary>
    public const int HeaderSize = 128;

    /// <summary>The most tag table entries accepted (real profiles hold a few dozen).</summary>
    public const int MaxTagCount = 1024;

    private const string Fmt = "ICC";

    private static readonly uint AcspSignature = Sig("acsp"u8);
    private static readonly uint XyzTypeSignature = Sig("XYZ "u8);
    private static readonly uint Sf32TypeSignature = Sig("sf32"u8);
    private static readonly uint RXyzTag = Sig("rXYZ"u8);
    private static readonly uint GXyzTag = Sig("gXYZ"u8);
    private static readonly uint BXyzTag = Sig("bXYZ"u8);
    private static readonly uint RTrcTag = Sig("rTRC"u8);
    private static readonly uint GTrcTag = Sig("gTRC"u8);
    private static readonly uint BTrcTag = Sig("bTRC"u8);
    private static readonly uint KTrcTag = Sig("kTRC"u8);
    private static readonly uint WtptTag = Sig("wtpt"u8);
    private static readonly uint ChadTag = Sig("chad"u8);

    private readonly Dictionary<uint, (int Offset, int Size)> _tags;

    private IccProfile(Dictionary<uint, (int Offset, int Size)> tags) => _tags = tags;

    /// <summary>The declared profile size in bytes (header bytes 0..3).</summary>
    public int Size { get; private init; }

    /// <summary>The major version (2 or 4 for current profiles).</summary>
    public int VersionMajor { get; private init; }

    /// <summary>The minor version (the high nibble of header byte 9).</summary>
    public int VersionMinor { get; private init; }

    /// <summary>The profile/device class.</summary>
    public IccProfileClass DeviceClass { get; private init; }

    /// <summary>The data (device) color space.</summary>
    public IccColorSpace ColorSpace { get; private init; }

    /// <summary>The profile connection space.</summary>
    public IccPcs ProfileConnectionSpace { get; private init; }

    /// <summary>The PCS illuminant from the header (D50 in every valid profile).</summary>
    public IccXyz Illuminant { get; private init; }

    /// <summary>The media white point (<c>wtpt</c>), or null when absent or malformed.</summary>
    public IccXyz? MediaWhitePoint { get; private init; }

    /// <summary>
    /// The chromatic adaptation matrix (<c>chad</c>, row-major 3×3) from the actual illuminant to the PCS illuminant,
    /// or null when absent or malformed. The colorants of a Matrix/TRC profile are already adapted to D50 by it.
    /// </summary>
    public IReadOnlyList<double>? ChromaticAdaptation { get; private init; }

    /// <summary>The red colorant (<c>rXYZ</c>) in PCS XYZ, or null when absent or malformed.</summary>
    public IccXyz? RedColorant { get; private init; }

    /// <summary>The green colorant (<c>gXYZ</c>) in PCS XYZ, or null when absent or malformed.</summary>
    public IccXyz? GreenColorant { get; private init; }

    /// <summary>The blue colorant (<c>bXYZ</c>) in PCS XYZ, or null when absent or malformed.</summary>
    public IccXyz? BlueColorant { get; private init; }

    /// <summary>The number of distinct tags in the tag table.</summary>
    public int TagCount => _tags.Count;

    /// <summary>
    /// True for an RGB profile with an XYZ PCS whose colorant (<c>rXYZ</c>, <c>gXYZ</c>, <c>bXYZ</c>) and tone curve
    /// (<c>rTRC</c>, <c>gTRC</c>, <c>bTRC</c>) tags are all present and well formed.
    /// </summary>
    public bool IsMatrixTrcRgb => RgbCurves is not null;

    /// <summary>True for a gray profile (XYZ or Lab PCS) with a well-formed <c>kTRC</c> tone curve.</summary>
    public bool IsGrayTrc => GrayCurve is not null;

    /// <summary>The red, green and blue tone curves of a Matrix/TRC profile; null otherwise.</summary>
    internal IccCurve[]? RgbCurves { get; private init; }

    /// <summary>The gray tone curve of a gray TRC profile; null otherwise.</summary>
    internal IccCurve? GrayCurve { get; private init; }

    /// <summary>True when the tag table holds <paramref name="signature"/> (a four-character tag name such as <c>"A2B0"</c>).</summary>
    public bool HasTag(string signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        if (signature.Length != 4)
        {
            return false;
        }

        uint value = 0;
        foreach (char c in signature)
        {
            if (c > 0xFF)
            {
                return false;
            }

            value = (value << 8) | c;
        }

        return _tags.ContainsKey(value);
    }

    /// <summary>
    /// True when the profile's color space can describe pixels of <paramref name="format"/>: RGB profiles for
    /// <c>Rgb24</c>/<c>Rgba32</c>, gray profiles for <c>Gray8</c>/<c>Mono1</c>.
    /// </summary>
    public bool MatchesPixelFormat(PixelFormat format) => Matches(ColorSpace, format);

    /// <summary>Parses a profile, returning false (and null) when the data is not a valid ICC profile.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IccProfile? profile)
    {
        try
        {
            profile = Parse(data);
            return true;
        }
        catch (ImageCodecException)
        {
            profile = null;
            return false;
        }
    }

    /// <summary>Parses a profile.</summary>
    /// <exception cref="ImageCodecException">
    /// The data is not a structurally valid ICC profile (see <see cref="IsStructurallyValid"/>) or its major version is
    /// not 2 or 4.
    /// </exception>
    public static IccProfile Parse(ReadOnlySpan<byte> data)
    {
        if (ValidateStructure(data, out IccColorSpace colorSpace) is { } error)
        {
            throw new ImageCodecException($"{Fmt}: {error}");
        }

        data = data[..(int)BinaryPrimitives.ReadUInt32BigEndian(data)];
        if (data[8] is not (2 or 4))
        {
            throw new ImageCodecException($"{Fmt}: unsupported profile major version {data[8]} (only versions 2 and 4 are supported)");
        }

        Dictionary<uint, (int Offset, int Size)> tags = ReadTagTable(data);
        IccPcs pcs = BinaryPrimitives.ReadUInt32BigEndian(data[20..]) switch
        {
            0x58595A20 => IccPcs.Xyz, // 'XYZ '
            0x4C616220 => IccPcs.Lab, // 'Lab '
            _ => IccPcs.Unknown,
        };

        var reader = new TagReader(data, tags);
        IccXyz? red = reader.ReadXyz(RXyzTag);
        IccXyz? green = reader.ReadXyz(GXyzTag);
        IccXyz? blue = reader.ReadXyz(BXyzTag);
        IccCurve[]? rgbCurves = null;
        if (colorSpace == IccColorSpace.Rgb && pcs == IccPcs.Xyz && red is not null && green is not null && blue is not null
            && reader.ReadCurve(RTrcTag) is { } r && reader.ReadCurve(GTrcTag) is { } g && reader.ReadCurve(BTrcTag) is { } b)
        {
            rgbCurves = [r, g, b];
        }

        return new IccProfile(tags)
        {
            Size = data.Length,
            VersionMajor = data[8],
            VersionMinor = data[9] >> 4,
            DeviceClass = ReadClass(BinaryPrimitives.ReadUInt32BigEndian(data[12..])),
            ColorSpace = colorSpace,
            ProfileConnectionSpace = pcs,
            Illuminant = ReadXyzNumber(data[68..]),
            MediaWhitePoint = reader.ReadXyz(WtptTag),
            ChromaticAdaptation = reader.ReadMatrix(ChadTag),
            RedColorant = red,
            GreenColorant = green,
            BlueColorant = blue,
            RgbCurves = rgbCurves,
            GrayCurve = colorSpace == IccColorSpace.Gray && pcs != IccPcs.Unknown ? reader.ReadCurve(KTrcTag) : null,
        };
    }

    /// <summary>
    /// Reads just the data color space from a profile header, without parsing the rest; <see cref="IccColorSpace.Unknown"/>
    /// when the data is too short or lacks the <c>'acsp'</c> signature.
    /// </summary>
    public static IccColorSpace ReadColorSpace(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && BinaryPrimitives.ReadUInt32BigEndian(data[36..]) == AcspSignature
            ? ReadColorSpaceSignature(BinaryPrimitives.ReadUInt32BigEndian(data[16..]))
            : IccColorSpace.Unknown;

    /// <summary>
    /// A lightweight structural check of an ICC profile, shared by every codec before a profile is attached to an image
    /// or written to a file. It does not interpret any tag, so valid lookup-table-only (CLUT) profiles pass and are
    /// preserved as opaque bytes.
    /// </summary>
    /// <remarks>
    /// The checks: at least a header and a tag count; the <c>'acsp'</c> signature at offset 36; a declared size of at
    /// least 132 bytes that fits <paramref name="data"/>; at most <see cref="MaxTagCount"/> tags whose table fits the
    /// declared size; and every tag starting at or after the end of the tag table, on a 4-byte boundary (ICC.1 §7.3.1),
    /// and ending inside the declared size. All arithmetic is in 64 bits.
    /// </remarks>
    /// <param name="data">The profile bytes (bytes past the declared size are ignored).</param>
    /// <param name="colorSpace">The data color space of a valid profile; <see cref="IccColorSpace.Unknown"/> otherwise.</param>
    /// <returns>True when the profile is structurally valid.</returns>
    public static bool IsStructurallyValid(ReadOnlySpan<byte> data, out IccColorSpace colorSpace) =>
        ValidateStructure(data, out colorSpace) is null;

    /// <summary>
    /// True when the profile bytes are structurally valid (see <see cref="IsStructurallyValid"/>) and their color space
    /// can describe pixels of <paramref name="format"/> (see <see cref="MatchesPixelFormat"/>).
    /// </summary>
    public static bool IsCompatible(ReadOnlySpan<byte> data, PixelFormat format) =>
        IsStructurallyValid(data, out IccColorSpace colorSpace) && Matches(colorSpace, format);

    /// <summary>The structural checks of <see cref="IsStructurallyValid"/>: null when valid, else what is wrong.</summary>
    private static string? ValidateStructure(ReadOnlySpan<byte> data, out IccColorSpace colorSpace)
    {
        colorSpace = IccColorSpace.Unknown;
        if (data.Length < HeaderSize + 4)
        {
            return $"a profile needs at least {HeaderSize + 4} bytes, found {data.Length}";
        }

        uint declared = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (declared < HeaderSize + 4 || declared > (uint)data.Length)
        {
            return $"declared profile size {declared} does not fit the {data.Length} bytes of data";
        }

        data = data[..(int)declared];
        if (BinaryPrimitives.ReadUInt32BigEndian(data[36..]) != AcspSignature)
        {
            return "missing 'acsp' profile file signature";
        }

        uint count = BinaryPrimitives.ReadUInt32BigEndian(data[HeaderSize..]);
        if (count > MaxTagCount)
        {
            return $"tag count {count} exceeds the limit of {MaxTagCount}";
        }

        long tableEnd = HeaderSize + 4 + (count * 12L);
        if (tableEnd > declared)
        {
            return $"the tag table of {count} entries runs past the end of the profile";
        }

        var seenSignatures = new HashSet<uint>((int)count);
        var uniqueSpans = new HashSet<(uint Offset, uint Size)>((int)count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = data.Slice(HeaderSize + 4 + (i * 12), 12);
            uint sig = BinaryPrimitives.ReadUInt32BigEndian(entry);
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            if (!seenSignatures.Add(sig))
            {
                return $"duplicate tag signature 0x{sig:X8}";
            }

            if (offset < tableEnd || (offset & 3) != 0 || (long)offset + size > declared)
            {
                return $"tag {i} (offset {offset}, size {size}) lies outside the tag data area or is not 4-byte aligned";
            }

            if (size > 0)
            {
                uniqueSpans.Add((offset, size));
            }
        }

        // ICC.1 allows multiple tags to share the exact same (offset, size) payload, but distinct payloads must not
        // partially overlap.
        if (uniqueSpans.Count > 1)
        {
            var sorted = new (uint Offset, uint Size)[uniqueSpans.Count];
            uniqueSpans.CopyTo(sorted);
            Array.Sort(sorted, static (a, b) =>
            {
                int cmp = a.Offset.CompareTo(b.Offset);
                return cmp != 0 ? cmp : a.Size.CompareTo(b.Size);
            });
            for (int i = 1; i < sorted.Length; i++)
            {
                if ((long)sorted[i - 1].Offset + sorted[i - 1].Size > sorted[i].Offset)
                {
                    return $"tag payloads at offsets {sorted[i - 1].Offset} and {sorted[i].Offset} partially overlap";
                }
            }
        }

        colorSpace = ReadColorSpaceSignature(BinaryPrimitives.ReadUInt32BigEndian(data[16..]));
        return null;
    }

    private static bool Matches(IccColorSpace colorSpace, PixelFormat format) => format switch
    {
        PixelFormat.Rgb24 or PixelFormat.Rgba32 => colorSpace == IccColorSpace.Rgb,
        PixelFormat.Gray8 or PixelFormat.Mono1 => colorSpace == IccColorSpace.Gray,
        _ => false,
    };

    /// <summary>Reads an s15Fixed16Number (signed 16.16 fixed point).</summary>
    internal static double ReadS15Fixed16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data) / 65536.0;

    private static IccXyz ReadXyzNumber(ReadOnlySpan<byte> data) =>
        new(ReadS15Fixed16(data), ReadS15Fixed16(data[4..]), ReadS15Fixed16(data[8..]));

    private static uint Sig(ReadOnlySpan<byte> fourCc) => BinaryPrimitives.ReadUInt32BigEndian(fourCc);

    /// <summary>Reads the tag table of a profile that passed <see cref="ValidateStructure"/>.</summary>
    private static Dictionary<uint, (int Offset, int Size)> ReadTagTable(ReadOnlySpan<byte> data)
    {
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(data[HeaderSize..]);
        var tags = new Dictionary<uint, (int Offset, int Size)>(count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = data.Slice(HeaderSize + 4 + (i * 12), 12);
            uint signature = BinaryPrimitives.ReadUInt32BigEndian(entry);
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            tags.TryAdd(signature, (offset, size)); // the first entry of a duplicated signature wins
        }

        return tags;
    }

    private static IccColorSpace ReadColorSpaceSignature(uint signature) => signature switch
    {
        0x52474220 => IccColorSpace.Rgb,   // 'RGB '
        0x47524159 => IccColorSpace.Gray,  // 'GRAY'
        0x434D594B => IccColorSpace.Cmyk,  // 'CMYK'
        0x434D5920 => IccColorSpace.Cmy,   // 'CMY '
        0x4C616220 => IccColorSpace.Lab,   // 'Lab '
        0x58595A20 => IccColorSpace.Xyz,   // 'XYZ '
        0x59436272 => IccColorSpace.YCbCr, // 'YCbr'
        0x4C757620 or 0x59787920 or 0x48535620 or 0x484C5320 => IccColorSpace.Other, // 'Luv ', 'Yxy ', 'HSV ', 'HLS '
        _ when IsMultiColor(signature) => IccColorSpace.Other,
        _ => IccColorSpace.Unknown,
    };

    /// <summary>True for the n-color signatures <c>'2CLR'</c> .. <c>'FCLR'</c>.</summary>
    private static bool IsMultiColor(uint signature)
    {
        byte first = (byte)(signature >> 24);
        return (signature & 0x00FFFFFF) == 0x00434C52 && ((first >= '2' && first <= '9') || (first >= 'A' && first <= 'F'));
    }

    private static IccProfileClass ReadClass(uint signature) => signature switch
    {
        0x73636E72 => IccProfileClass.Input,      // 'scnr'
        0x6D6E7472 => IccProfileClass.Display,    // 'mntr'
        0x70727472 => IccProfileClass.Output,     // 'prtr'
        0x6C696E6B => IccProfileClass.DeviceLink, // 'link'
        0x73706163 => IccProfileClass.ColorSpace, // 'spac'
        0x61627374 => IccProfileClass.Abstract,   // 'abst'
        0x6E6D636C => IccProfileClass.NamedColor, // 'nmcl'
        _ => IccProfileClass.Unknown,
    };

    /// <summary>Reads typed tag data out of the (already bounds-checked) tag table.</summary>
    private readonly ref struct TagReader(ReadOnlySpan<byte> data, Dictionary<uint, (int Offset, int Size)> tags)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public ReadOnlySpan<byte> Get(uint signature) =>
            tags.TryGetValue(signature, out (int Offset, int Size) tag) ? _data.Slice(tag.Offset, tag.Size) : default;

        /// <summary>The first XYZNumber of an <c>XYZType</c> tag, or null when absent or malformed.</summary>
        public IccXyz? ReadXyz(uint signature)
        {
            ReadOnlySpan<byte> tag = Get(signature);
            return tag.Length >= 20 && BinaryPrimitives.ReadUInt32BigEndian(tag) == XyzTypeSignature
                ? ReadXyzNumber(tag[8..])
                : null;
        }

        /// <summary>The nine values of an <c>s15Fixed16ArrayType</c> 3×3 matrix tag, or null when absent or malformed.</summary>
        public IReadOnlyList<double>? ReadMatrix(uint signature)
        {
            ReadOnlySpan<byte> tag = Get(signature);
            if (tag.Length < 8 + 36 || BinaryPrimitives.ReadUInt32BigEndian(tag) != Sf32TypeSignature)
            {
                return null;
            }

            double[] values = new double[9];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = ReadS15Fixed16(tag[(8 + (i * 4))..]);
            }

            return values;
        }

        public IccCurve? ReadCurve(uint signature) => IccCurve.TryRead(Get(signature));
    }
}
