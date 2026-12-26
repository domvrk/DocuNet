using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>One page for <see cref="TiffTestWriter"/>: strips (already compressed) plus IFD fields.</summary>
internal sealed class TiffTestPage
{
    public required IReadOnlyList<byte[]> Strips { get; init; }

    /// <summary>Fields other than StripOffsets/StripByteCounts: (tag, type, values). Types: 1 = BYTE, 7 = UNDEFINED, 3 = SHORT, 4 = LONG, 5 = RATIONAL (pairs).</summary>
    public List<(ushort Tag, ushort Type, uint[] Values)> Fields { get; } = [];

    public TiffTestPage Field(ushort tag, ushort type, params uint[] values)
    {
        Fields.Add((tag, type, values));
        return this;
    }
}

/// <summary>An independent TIFF writer supporting both byte orders, for decoder tests.</summary>
internal static class TiffTestWriter
{
    public static byte[] Write(bool bigEndian, params TiffTestPage[] pages)
    {
        var w = new EndianWriter(bigEndian);
        w.Bytes(bigEndian ? "MM"u8.ToArray() : "II"u8.ToArray());
        w.U16(42);
        long nextPointer = w.Position;
        w.U32(0);

        foreach (TiffTestPage page in pages)
        {
            var offsets = new List<uint>();
            var counts = new List<uint>();
            foreach (byte[] strip in page.Strips)
            {
                w.Align();
                offsets.Add((uint)w.Position);
                counts.Add((uint)strip.Length);
                w.Bytes(strip);
            }

            var fields = new List<(ushort Tag, ushort Type, uint[] Values)>(page.Fields)
            {
                (273, 4, [.. offsets]),
                (279, 4, [.. counts]),
            };
            fields.Sort((a, b) => a.Tag.CompareTo(b.Tag));

            // Out-of-line values first.
            var valueOffsets = new Dictionary<int, uint>();
            for (int i = 0; i < fields.Count; i++)
            {
                if (ByteLength(fields[i]) > 4)
                {
                    w.Align();
                    valueOffsets[i] = (uint)w.Position;
                    WriteValues(w, fields[i]);
                }
            }

            w.Align();
            long ifd = w.Position;
            w.Patch(nextPointer, (uint)ifd);
            w.U16((ushort)fields.Count);
            for (int i = 0; i < fields.Count; i++)
            {
                var (tag, type, values) = fields[i];
                w.U16(tag);
                w.U16(type);
                w.U32((uint)(type == 5 ? values.Length / 2 : values.Length));
                if (valueOffsets.TryGetValue(i, out uint offset))
                {
                    w.U32(offset);
                }
                else
                {
                    long start = w.Position;
                    WriteValues(w, fields[i]);
                    while (w.Position < start + 4)
                    {
                        w.Bytes([0]);
                    }
                }
            }

            nextPointer = w.Position;
            w.U32(0);
        }

        return w.ToArray();
    }

    /// <summary>The offset of the IFD entry with <paramref name="tag"/> in <paramref name="ifd"/> of a little-endian TIFF, or -1.</summary>
    public static int FindIfdEntry(byte[] tiff, uint ifd, ushort tag)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan((int)ifd));
        for (int i = 0; i < count; i++)
        {
            int entry = (int)ifd + 2 + (i * 12);
            if (BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry)) == tag)
            {
                return entry;
            }
        }

        return -1;
    }

    /// <summary>The offset of the first-IFD entry with <paramref name="tag"/> in a little-endian TIFF, or -1.</summary>
    public static int FindFirstIfdEntry(byte[] tiff, ushort tag) =>
        FindIfdEntry(tiff, BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(4)), tag);

    /// <summary>The offset of the first-IFD entry with <paramref name="tag"/> in a little-endian TIFF, throwing if absent.</summary>
    public static int RequireFirstIfdEntry(byte[] tiff, ushort tag)
    {
        int entry = FindFirstIfdEntry(tiff, tag);
        return entry >= 0 ? entry : throw new Xunit.Sdk.XunitException($"tag {tag} not found");
    }

    /// <summary>The value of a single-valued SHORT/LONG tag in <paramref name="ifd"/> of a little-endian TIFF.</summary>
    public static uint ReadTag(byte[] tiff, uint ifd, ushort tag)
    {
        int entry = FindIfdEntry(tiff, ifd, tag);
        if (entry < 0)
        {
            throw new Xunit.Sdk.XunitException($"tag {tag} not found");
        }

        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry + 2));
        return type == 3
            ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry + 8))
            : BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(entry + 8));
    }

    /// <summary>The value of a single-valued tag of the first IFD of a little-endian TIFF, or null when absent.</summary>
    public static uint? ReadFirstIfdTag(byte[] tiff, ushort tag)
    {
        int entry = FindFirstIfdEntry(tiff, tag);
        if (entry < 0)
        {
            return null;
        }

        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry + 2));
        return type == 3
            ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry + 8))
            : BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(entry + 8));
    }

    /// <summary>Asserts that the page is rejected by <see cref="TiffCodec.Decode"/> itself (header, IFD or page structure errors).</summary>
    public static void AssertRejected(TiffCodec codec, TiffTestPage page, string messagePart)
    {
        var ex = Assert.Throws<ImageCodecException>(() => TestImages.Decode(codec, Write(false, page)));
        Assert.Contains(messagePart, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Asserts that the file's structure is accepted by <see cref="TiffCodec.Decode"/> but its compressed strip data is
    /// rejected when the page is rendered.
    /// </summary>
    public static void AssertRejectedOnRender(TiffCodec codec, TiffTestPage page, string messagePart)
    {
        using Document document = TestImages.Decode(codec, Write(false, page));
        DocumentPage single = Assert.Single(document.Pages);
        var ex = Assert.Throws<ImageCodecException>(() => single.RenderToRaster());
        Assert.Contains(messagePart, ex.Message, StringComparison.Ordinal);
    }

    public static TiffTestPage Replace(TiffTestPage page, ushort tag, ushort type, params uint[] values)
    {
        page.Fields.RemoveAll(f => f.Tag == tag);
        return page.Field(tag, type, values);
    }

    public static TiffTestPage GrayPage(int width, int height, byte[] strip, ushort compression) =>
        new TiffTestPage { Strips = [strip] }
            .Field(256, 4, (uint)width)
            .Field(257, 4, (uint)height)
            .Field(258, 3, 8)
            .Field(259, 3, compression)
            .Field(262, 3, 1);

    /// <summary>PackBits using only literal runs, packing each row separately.</summary>
    public static byte[] PackBitsLiteral(byte[] data, int rowBytes, bool trailingNoOp = false)
    {
        var output = new List<byte>();
        for (int row = 0; row < data.Length; row += rowBytes)
        {
            for (int i = row; i < row + rowBytes; i += 128)
            {
                int n = Math.Min(128, row + rowBytes - i);
                output.Add((byte)(n - 1));
                output.AddRange(data.AsSpan(i, n).ToArray());
            }
        }

        if (trailingNoOp)
        {
            output.Add(0x80); // a no-op header, which decoders must skip
        }

        return [.. output];
    }

    private static int ByteLength((ushort Tag, ushort Type, uint[] Values) field) =>
        field.Values.Length * field.Type switch { 1 or 7 => 1, 3 => 2, _ => 4 };

    private static void WriteValues(EndianWriter w, (ushort Tag, ushort Type, uint[] Values) field)
    {
        foreach (uint v in field.Values)
        {
            if (field.Type is 1 or 7)
            {
                w.Bytes([(byte)v]);
            }
            else if (field.Type == 3)
            {
                w.U16((ushort)v);
            }
            else
            {
                w.U32(v);
            }
        }
    }

    private sealed class EndianWriter(bool bigEndian)
    {
        private readonly MemoryStream _stream = new();

        public long Position => _stream.Position;

        public void Bytes(byte[] data) => _stream.Write(data);

        public void Align()
        {
            if ((_stream.Position & 1) != 0)
            {
                _stream.WriteByte(0);
            }
        }

        public void U16(ushort value)
        {
            byte[] b = new byte[2];
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(b, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b, value);
            }

            _stream.Write(b);
        }

        public void U32(uint value)
        {
            byte[] b = new byte[4];
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(b, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b, value);
            }

            _stream.Write(b);
        }

        public void Patch(long position, uint value)
        {
            long end = _stream.Position;
            _stream.Position = position;
            U32(value);
            _stream.Position = end;
        }

        public byte[] ToArray() => _stream.ToArray();
    }
}
