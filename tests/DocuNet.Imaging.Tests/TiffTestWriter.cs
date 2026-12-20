using System.Buffers.Binary;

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
