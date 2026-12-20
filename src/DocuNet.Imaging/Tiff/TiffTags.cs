namespace DocuNet.Imaging.Tiff;

/// <summary>TIFF 6.0 tag numbers used by the codec.</summary>
internal static class TiffTags
{
    public const ushort ImageWidth = 256;
    public const ushort ImageLength = 257;
    public const ushort BitsPerSample = 258;
    public const ushort Compression = 259;
    public const ushort PhotometricInterpretation = 262;
    public const ushort FillOrder = 266;
    public const ushort StripOffsets = 273;
    /// <summary>Orientation (274): how the stored rows and columns map onto the displayed image (EXIF values 1 to 8).</summary>
    public const ushort Orientation = 274;
    public const ushort SamplesPerPixel = 277;
    public const ushort RowsPerStrip = 278;
    public const ushort StripByteCounts = 279;
    public const ushort XResolution = 282;
    public const ushort YResolution = 283;
    public const ushort PlanarConfiguration = 284;
    public const ushort T4Options = 292;
    public const ushort T6Options = 293;
    public const ushort ResolutionUnit = 296;
    public const ushort PageNumber = 297;
    public const ushort Predictor = 317;
    public const ushort ColorMap = 320;
    public const ushort TileWidth = 322;
    public const ushort ExtraSamples = 338;

    /// <summary>XMP (700): an embedded XMP packet (XMP Specification Part 3), BYTE or UNDEFINED values.</summary>
    public const ushort Xmp = 700;

    /// <summary>InterColorProfile: an embedded ICC profile (TIFF/EP, ICC.1 Annex B.5), UNDEFINED or BYTE values.</summary>
    public const ushort InterColorProfile = 34675;

    // Field types.
    public const ushort TypeByte = 1;
    public const ushort TypeAscii = 2;
    public const ushort TypeShort = 3;
    public const ushort TypeLong = 4;
    public const ushort TypeRational = 5;
    public const ushort TypeUndefined = 7;

    /// <summary>Size in bytes of one value of a TIFF field type (0 for unknown types).</summary>
    public static int TypeSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,  // BYTE, ASCII, SBYTE, UNDEFINED
        3 or 8 => 2,            // SHORT, SSHORT
        4 or 9 or 11 or 13 => 4, // LONG, SLONG, FLOAT, IFD
        5 or 10 or 12 => 8,      // RATIONAL, SRATIONAL, DOUBLE
        _ => 0,
    };
}
