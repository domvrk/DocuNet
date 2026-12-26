using System.Buffers.Binary;
using DocuNet.Core.Imaging;

namespace DocuNet.Core.Tests;

/// <summary>Synthetic EXIF profile builders shared between the Core and Imaging test suites.</summary>
internal static class ExifTestProfiles
{
    /// <summary>
    /// An EXIF profile whose IFD0 holds a Make tag (ASCII "DocuNet", out of line at the end) and, unless null, an
    /// Orientation tag.
    /// </summary>
    public static byte[] ExifWithMakeTag(ExifOrientation? orientation, bool bigEndian)
    {
        int entries = orientation is null ? 1 : 2;
        int ifdSize = 2 + (entries * 12) + 4;
        byte[] exif = new byte[8 + ifdSize + 8];
        exif[0] = exif[1] = bigEndian ? (byte)'M' : (byte)'I';
        WriteU16(exif.AsSpan(2), 42, bigEndian);
        WriteU32(exif.AsSpan(4), 8, bigEndian);
        WriteU16(exif.AsSpan(8), (ushort)entries, bigEndian);
        int valueOffset = 8 + ifdSize;
        WriteU16(exif.AsSpan(10), 0x010F, bigEndian); // Make
        WriteU16(exif.AsSpan(12), 2, bigEndian); // ASCII
        WriteU32(exif.AsSpan(14), 8, bigEndian);
        WriteU32(exif.AsSpan(18), (uint)valueOffset, bigEndian);
        if (orientation is { } value)
        {
            WriteU16(exif.AsSpan(22), ExifMetadata.OrientationTag, bigEndian);
            WriteU16(exif.AsSpan(24), 3, bigEndian);
            WriteU32(exif.AsSpan(26), 1, bigEndian);
            WriteU16(exif.AsSpan(30), (ushort)value, bigEndian);
        }

        "DocuNet\0"u8.CopyTo(exif.AsSpan(valueOffset));
        return exif;
    }

    public static void WriteU16(Span<byte> data, ushort value, bool bigEndian)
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

    public static void WriteU32(Span<byte> data, uint value, bool bigEndian)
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
