using System.Buffers.Binary;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Reads and edits the <c>Orientation</c> tag of a raw EXIF profile: a TIFF structure (byte-order mark <c>II</c> or
/// <c>MM</c>, the number 42, the offset of IFD0, then IFD0 itself), as stored in a PNG <c>eXIf</c> chunk and, after its
/// 6-byte <c>"Exif\0\0"</c> identifier, in a JPEG <c>APP1</c> segment. This is the form <see cref="RasterImage.ExifProfile"/> holds.
/// </summary>
/// <remarks>
/// Nothing here throws on malformed data: a profile without a valid header, with an IFD0 outside the data, or with an
/// <c>Orientation</c> entry of an unexpected type or value simply has no orientation. Only IFD0 is looked at, and no
/// offset is followed beyond the given bytes.
/// </remarks>
public static class ExifMetadata
{
    /// <summary>The TIFF tag number of <c>Orientation</c> (274).</summary>
    public const ushort OrientationTag = 0x0112;

    private const ushort TypeByte = 1;
    private const ushort TypeShort = 3;
    private const ushort TypeLong = 4;
    private const ushort TypeRational = 5;
    private const ushort XResolutionTag = 0x011A;
    private const ushort YResolutionTag = 0x011B;
    private const ushort ResolutionUnitTag = 0x0128;
    private const int EntrySize = 12;
    private const int HeaderSize = 8;

    /// <summary>The resolutions, in dots per inch, taken for real; anything outside is a damaged or placeholder value.</summary>
    private const double MinPlausibleDpi = 1e-3;
    private const double MaxPlausibleDpi = 1e6;

    /// <summary>The length of the profile <see cref="Create"/> returns.</summary>
    internal const int MinimalProfileLength = 8 + 2 + EntrySize + 4;

    /// <summary>The identifier that precedes the TIFF structure in a JPEG <c>APP1</c> EXIF segment.</summary>
    internal static ReadOnlySpan<byte> JpegIdentifier => "Exif\0\0"u8;

    /// <summary>
    /// Reads the <c>Orientation</c> tag from IFD0 of <paramref name="exif"/> (a leading JPEG <c>"Exif\0\0"</c>
    /// identifier is skipped). Returns false, without throwing, when the profile is malformed, has no such tag, or the
    /// tag holds a value other than 1 to 8.
    /// </summary>
    /// <param name="exif">The raw EXIF profile.</param>
    /// <param name="orientation">The orientation, when found.</param>
    /// <returns>True when a valid orientation was found.</returns>
    public static bool TryGetOrientation(ReadOnlySpan<byte> exif, out ExifOrientation orientation)
    {
        exif = SkipJpegIdentifier(exif);
        orientation = default;
        if (!TryFindEntry(exif, OrientationTag, out bool bigEndian, out int entry))
        {
            return false;
        }

        ushort type = ReadUInt16(exif[(entry + 2)..], bigEndian);
        uint count = ReadUInt32(exif[(entry + 4)..], bigEndian);
        if (count != 1)
        {
            // Orientation is a single value; a multi-valued entry may be stored out of line, so its value field would
            // hold an offset rather than the orientation.
            return false;
        }

        ReadOnlySpan<byte> value = exif.Slice(entry + 8, 4);
        uint raw = type switch
        {
            TypeShort => ReadUInt16(value, bigEndian),
            TypeLong => ReadUInt32(value, bigEndian),
            TypeByte => value[0],
            _ => 0,
        };

        if (raw is < 1 or > 8)
        {
            return false;
        }

        orientation = (ExifOrientation)raw;
        return true;
    }

    /// <summary>
    /// Creates a minimal EXIF profile holding only an IFD0 with the <c>Orientation</c> tag set to <paramref name="orientation"/>.
    /// </summary>
    /// <param name="orientation">The orientation to store.</param>
    /// <param name="bigEndian">True for a Motorola (<c>MM</c>) profile, false for an Intel (<c>II</c>) one.</param>
    /// <returns>The 26-byte profile.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="orientation"/> is not a value from 1 to 8.</exception>
    public static byte[] Create(ExifOrientation orientation, bool bigEndian = false)
    {
        ExifOrientationHelpers.ThrowIfUndefined(orientation);
        byte[] exif = new byte[MinimalProfileLength];
        WriteHeader(exif, bigEndian, ifdOffset: 8);
        WriteUInt16(exif.AsSpan(8), 1, bigEndian);
        WriteEntry(exif.AsSpan(10), OrientationTag, TypeShort, 1, (ushort)orientation, bigEndian);
        return exif; // the next-IFD pointer stays 0
    }

    /// <summary>
    /// Returns a copy of <paramref name="exif"/> whose <c>Orientation</c> tag is <paramref name="orientation"/>, keeping
    /// every other tag and the byte order (a leading JPEG <c>"Exif\0\0"</c> identifier is dropped).
    /// </summary>
    /// <remarks>
    /// An existing single-valued <c>Orientation</c> entry is overwritten in place. Otherwise (no such entry, or one of
    /// an unexpected type), a rebuilt IFD0 with the entry added is appended to the end of the profile and the header is
    /// pointed at it; every other offset in the profile is absolute, so it stays valid. A profile without a valid TIFF
    /// header is replaced by <see cref="Create"/>.
    /// </remarks>
    /// <param name="exif">The raw EXIF profile (may be empty).</param>
    /// <param name="orientation">The orientation to store.</param>
    /// <returns>The edited profile, newly allocated.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="orientation"/> is not a value from 1 to 8.</exception>
    public static byte[] WithOrientation(ReadOnlySpan<byte> exif, ExifOrientation orientation)
    {
        ExifOrientationHelpers.ThrowIfUndefined(orientation);
        exif = SkipJpegIdentifier(exif);
        if (!TryReadHeader(exif, out bool bigEndian, out uint ifdOffset))
        {
            return Create(orientation);
        }

        if (TryFindEntry(exif, OrientationTag, out _, out int entry))
        {
            ushort type = ReadUInt16(exif[(entry + 2)..], bigEndian);
            uint count = ReadUInt32(exif[(entry + 4)..], bigEndian);
            if (count == 1 && type is TypeShort or TypeLong or TypeByte)
            {
                byte[] patched = exif.ToArray();
                Span<byte> value = patched.AsSpan(entry + 8, 4);
                value.Clear();
                switch (type)
                {
                    case TypeShort:
                        WriteUInt16(value, (ushort)orientation, bigEndian);
                        break;
                    case TypeLong:
                        WriteUInt32(value, (uint)orientation, bigEndian);
                        break;
                    default:
                        value[0] = (byte)orientation;
                        break;
                }

                return patched;
            }
        }

        return AppendIfd0(exif, bigEndian, ifdOffset, orientation);
    }

    /// <summary>
    /// Returns <paramref name="exif"/> itself when it has no valid orientation or already says <see cref="ExifOrientation.TopLeft"/>,
    /// otherwise a copy with the orientation set to <see cref="ExifOrientation.TopLeft"/>. For transforms that store
    /// the pixels reoriented, so viewers do not apply the old orientation on top.
    /// </summary>
    internal static byte[] NormalizeOrientation(byte[] exif) =>
        TryGetOrientation(exif, out ExifOrientation orientation) && orientation != ExifOrientation.TopLeft
            ? WithOrientation(exif, ExifOrientation.TopLeft)
            : exif;

    /// <summary>
    /// Reads the resolution stated by the <c>XResolution</c>, <c>YResolution</c> and <c>ResolutionUnit</c> tags (282, 283
    /// and 296) of IFD0, in dots per inch. The unit is 2 (inches, also the default when the tag is absent) or 3
    /// (centimetres). Returns false, without throwing, when the profile is malformed, a resolution is missing, zero or not a
    /// single RATIONAL, the unit is another one (1 states an aspect ratio only), or a resolution is implausible (outside
    /// 0.001 to 1,000,000 dots per inch), so that callers fall back to their default.
    /// </summary>
    internal static bool TryGetResolution(ReadOnlySpan<byte> exif, out double dpiX, out double dpiY)
    {
        exif = SkipJpegIdentifier(exif);
        dpiY = 0;
        if (!TryReadRational(exif, XResolutionTag, out dpiX) || !TryReadRational(exif, YResolutionTag, out dpiY))
        {
            return false;
        }

        int unit = 2;
        if (TryFindEntry(exif, ResolutionUnitTag, out bool bigEndian, out int entry))
        {
            unit = ReadUInt16(exif[(entry + 2)..], bigEndian) == TypeShort && ReadUInt32(exif[(entry + 4)..], bigEndian) == 1
                ? ReadUInt16(exif[(entry + 8)..], bigEndian)
                : 0;
        }

        if (unit == 3)
        {
            dpiX *= 2.54;
            dpiY *= 2.54;
        }

        return unit is 2 or 3 && IsPlausibleDpi(dpiX) && IsPlausibleDpi(dpiY);
    }

    private static bool IsPlausibleDpi(double dpi) => dpi is >= MinPlausibleDpi and <= MaxPlausibleDpi;

    /// <summary>
    /// Reads a positive single-valued RATIONAL entry of IFD0, whose 8 bytes are stored out of line (never inside the TIFF
    /// header, which an offset below 8 would point at).
    /// </summary>
    private static bool TryReadRational(ReadOnlySpan<byte> exif, ushort tag, out double value)
    {
        value = 0;
        if (!TryFindEntry(exif, tag, out bool bigEndian, out int entry)
            || ReadUInt16(exif[(entry + 2)..], bigEndian) != TypeRational || ReadUInt32(exif[(entry + 4)..], bigEndian) != 1)
        {
            return false;
        }

        uint offset = ReadUInt32(exif[(entry + 8)..], bigEndian);
        if (offset < HeaderSize || offset > (uint)exif.Length || (uint)exif.Length - offset < 8)
        {
            return false;
        }

        uint numerator = ReadUInt32(exif[(int)offset..], bigEndian);
        uint denominator = ReadUInt32(exif[((int)offset + 4)..], bigEndian);
        if (numerator == 0 || denominator == 0)
        {
            return false;
        }

        value = numerator / (double)denominator;
        return true;
    }

    /// <summary>Drops a leading JPEG <c>"Exif\0\0"</c> identifier, if any.</summary>
    internal static ReadOnlySpan<byte> SkipJpegIdentifier(ReadOnlySpan<byte> exif) =>
        exif.StartsWith(JpegIdentifier) ? exif[JpegIdentifier.Length..] : exif;

    /// <summary>True when <paramref name="exif"/> starts with a TIFF header (<c>II*\0</c> or <c>MM\0*</c>).</summary>
    internal static bool HasTiffHeader(ReadOnlySpan<byte> exif) => TryReadHeader(exif, out _, out _);

    private static bool TryReadHeader(ReadOnlySpan<byte> exif, out bool bigEndian, out uint ifdOffset)
    {
        bigEndian = false;
        ifdOffset = 0;
        if (exif.Length < 8)
        {
            return false;
        }

        if (exif[0] == 'I' && exif[1] == 'I')
        {
            bigEndian = false;
        }
        else if (exif[0] == 'M' && exif[1] == 'M')
        {
            bigEndian = true;
        }
        else
        {
            return false;
        }

        if (ReadUInt16(exif[2..], bigEndian) != 42)
        {
            return false;
        }

        ifdOffset = ReadUInt32(exif[4..], bigEndian);
        return true;
    }

    /// <summary>
    /// Finds the start of the first entry of IFD0 with the given <paramref name="tag"/>, checking that all the entries IFD0
    /// declares lie inside the data: a truncated IFD0 is malformed, so it has no tags even when the entry itself is complete.
    /// </summary>
    private static bool TryFindEntry(ReadOnlySpan<byte> exif, ushort tag, out bool bigEndian, out int entry)
    {
        entry = -1;
        if (!TryReadHeader(exif, out bigEndian, out uint ifdOffset) || ifdOffset < 8 || ifdOffset > (uint)exif.Length - 2)
        {
            return false;
        }

        int ifd = (int)ifdOffset;
        int count = ReadUInt16(exif[ifd..], bigEndian);
        if (ifd + 2 + ((long)count * EntrySize) > exif.Length)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            int e = ifd + 2 + (i * EntrySize);
            if (ReadUInt16(exif[e..], bigEndian) == tag)
            {
                entry = e;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Appends a copy of IFD0 (the entries that lie inside the data, minus any <c>Orientation</c> entry, plus a new SHORT
    /// one, sorted by tag) to the end of the profile and points the header at it.
    /// </summary>
    private static byte[] AppendIfd0(ReadOnlySpan<byte> exif, bool bigEndian, uint ifdOffset, ExifOrientation orientation)
    {
        var entries = new List<(ushort Tag, byte[] Bytes)>();
        uint nextIfd = 0;
        if (ifdOffset >= 8 && ifdOffset <= (uint)exif.Length - 2)
        {
            int ifd = (int)ifdOffset;
            int count = ReadUInt16(exif[ifd..], bigEndian);
            int available = Math.Min(count, (exif.Length - ifd - 2) / EntrySize);
            for (int i = 0; i < available; i++)
            {
                ReadOnlySpan<byte> raw = exif.Slice(ifd + 2 + (i * EntrySize), EntrySize);
                ushort tag = ReadUInt16(raw, bigEndian);
                if (tag != OrientationTag)
                {
                    entries.Add((tag, raw.ToArray()));
                }
            }

            int nextPointer = ifd + 2 + (count * EntrySize);
            if (available == count && nextPointer + 4 <= exif.Length)
            {
                nextIfd = ReadUInt32(exif[nextPointer..], bigEndian);
            }
        }

        byte[] orientationEntry = new byte[EntrySize];
        WriteEntry(orientationEntry, OrientationTag, TypeShort, 1, (ushort)orientation, bigEndian);
        entries.Add((OrientationTag, orientationEntry));
        if (entries.Count > ushort.MaxValue)
        {
            entries.RemoveRange(ushort.MaxValue - 1, entries.Count - ushort.MaxValue); // keep the new entry (last)
        }

        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));

        int newIfd = (exif.Length + 1) & ~1; // IFDs start on a word boundary
        byte[] result = new byte[newIfd + 2 + (entries.Count * EntrySize) + 4];
        exif.CopyTo(result);
        WriteUInt32(result.AsSpan(4), (uint)newIfd, bigEndian);
        WriteUInt16(result.AsSpan(newIfd), (ushort)entries.Count, bigEndian);
        for (int i = 0; i < entries.Count; i++)
        {
            entries[i].Bytes.CopyTo(result.AsSpan(newIfd + 2 + (i * EntrySize)));
        }

        WriteUInt32(result.AsSpan(newIfd + 2 + (entries.Count * EntrySize)), nextIfd, bigEndian);
        return result;
    }

    private static void WriteHeader(Span<byte> exif, bool bigEndian, uint ifdOffset)
    {
        exif[0] = exif[1] = bigEndian ? (byte)'M' : (byte)'I';
        WriteUInt16(exif[2..], 42, bigEndian);
        WriteUInt32(exif[4..], ifdOffset, bigEndian);
    }

    private static void WriteEntry(Span<byte> entry, ushort tag, ushort type, uint count, ushort value, bool bigEndian)
    {
        WriteUInt16(entry, tag, bigEndian);
        WriteUInt16(entry[2..], type, bigEndian);
        WriteUInt32(entry[4..], count, bigEndian);
        entry.Slice(8, 4).Clear();
        WriteUInt16(entry[8..], value, bigEndian);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data) : BinaryPrimitives.ReadUInt16LittleEndian(data);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);

    private static void WriteUInt16(Span<byte> data, ushort value, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(data, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data, value);
        }
    }

    private static void WriteUInt32(Span<byte> data, uint value, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt32BigEndian(data, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data, value);
        }
    }
}
