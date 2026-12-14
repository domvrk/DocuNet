namespace TestPdfGenerator;

/// <summary>
/// Generates a minimal, 100% spec-compliant 16x16 baseline JFIF JPEG (4:4:4 YCbCr)
/// with 4 solid color quadrants (Red, Green, Blue, Yellow) using DC-only DCT blocks.
/// Used for testing /DCTDecode embedded JPEG streams in PDFs without external dependencies.
/// </summary>
internal static class MinimalJpeg
{
    /// <param name="mcuCount">How many of the 4 MCUs to write (fewer simulates a truncated scan).</param>
    /// <param name="writeEoi">False omits the EOI marker (a truncated file).</param>
    public static byte[] Create16x16ColorQuadrants(int mcuCount = 4, bool writeEoi = true)
    {
        using var ms = new MemoryStream();

        // SOI (Start of Image)
        ms.Write([0xFF, 0xD8]);

        // APP0 (JFIF header)
        WriteSegment(ms, 0xE0, [
            (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00,
            0x01, 0x01,       // JFIF 1.01
            0x00,             // No aspect units
            0x00, 0x01,       // Xdensity = 1
            0x00, 0x01,       // Ydensity = 1
            0x00, 0x00        // No thumbnail
        ]);

        // DQT (Quantization Table 0: all 1s for exact lossless DC values)
        byte[] dqt = new byte[65];
        dqt[0] = 0x00; // 8-bit precision, table ID 0
        Array.Fill(dqt, (byte)1, 1, 64);
        WriteSegment(ms, 0xDB, dqt);

        // SOF0 (Baseline DCT, 8-bit precision, 16x16, 3 components Y/Cb/Cr, 4:4:4)
        WriteSegment(ms, 0xC0, [
            0x08,             // Precision = 8 bits
            0x00, 0x10,       // Height = 16
            0x00, 0x10,       // Width = 16
            0x03,             // 3 components
            0x01, 0x11, 0x00, // Component 1 (Y):  1x1 sampling, quant table 0
            0x02, 0x11, 0x00, // Component 2 (Cb): 1x1 sampling, quant table 0
            0x03, 0x11, 0x00  // Component 3 (Cr): 1x1 sampling, quant table 0
        ]);

        // DHT (DC Huffman Table 0: standard luminance DC table from JPEG Annex K.3.3.1)
        WriteSegment(ms, 0xC4, [
            0x00, // Class 0 (DC), Table ID 0
            0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01,
            0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B
        ]);

        // DHT (AC Huffman Table 0: minimal table with only EOB symbol 0x00 coded as 1-bit '0')
        WriteSegment(ms, 0xC4, [
            0x10, // Class 1 (AC), Table ID 0
            0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00  // Symbol 0x00 = EOB -> code '0' (1 bit)
        ]);

        // SOS (Start of Scan)
        WriteSegment(ms, 0xDA, [
            0x03,       // 3 components
            0x01, 0x00, // Y:  DC table 0, AC table 0
            0x02, 0x00, // Cb: DC table 0, AC table 0
            0x03, 0x00, // Cr: DC table 0, AC table 0
            0x00, 0x3F, 0x00 // Spectral selection 0..63, successive approx 0
        ]);

        // Entropy-coded scan data for 4 MCUs (2x2 grid of 8x8 blocks):
        // Top-Left: Red, Top-Right: Green, Bottom-Left: Blue, Bottom-Right: Yellow
        (byte R, byte G, byte B)[] quadrants =
        [
            (220, 40, 40),   // Red
            (40, 180, 70),   // Green
            (40, 90, 220),   // Blue
            (240, 200, 30)   // Yellow
        ];

        var writer = new JpegBitWriter(ms);
        int prevY = 0, prevCb = 0, prevCr = 0;

        foreach (var (r, g, b) in quadrants.Take(mcuCount))
        {
            // Standard JFIF RGB -> YCbCr conversion, level-shifted by -128, scaled by 8 for 8x8 DCT DC coefficient
            int y = (int)Math.Round(((0.299 * r) + (0.587 * g) + (0.114 * b) - 128.0) * 8.0);
            int cb = (int)Math.Round(((-0.168736 * r) - (0.331264 * g) + (0.5 * b)) * 8.0);
            int cr = (int)Math.Round(((0.5 * r) - (0.418688 * g) - (0.081312 * b)) * 8.0);

            WriteDcOnlyBlock(writer, y - prevY);
            prevY = y;

            WriteDcOnlyBlock(writer, cb - prevCb);
            prevCb = cb;

            WriteDcOnlyBlock(writer, cr - prevCr);
            prevCr = cr;
        }

        writer.Flush();

        // EOI (End of Image)
        if (writeEoi)
        {
            ms.Write([0xFF, 0xD9]);
        }

        return ms.ToArray();
    }

    private static void WriteDcOnlyBlock(JpegBitWriter writer, int dcDiff)
    {
        // Standard luminance DC Huffman codes (length, code) for category 0..11
        ReadOnlySpan<(int Bits, int Code)> dcCodes =
        [
            (2, 0b00),
            (3, 0b010),
            (3, 0b011),
            (3, 0b100),
            (3, 0b101),
            (3, 0b110),
            (4, 0b1110),
            (5, 0b11110),
            (6, 0b111110),
            (7, 0b1111110),
            (8, 0b11111110),
            (9, 0b111111110)
        ];

        int absVal = Math.Abs(dcDiff);
        int category = 0;
        while ((absVal >> category) != 0)
        {
            category++;
        }

        var (huffLen, huffCode) = dcCodes[category];
        writer.WriteBits(huffCode, huffLen);

        if (category > 0)
        {
            int additionalBits = dcDiff > 0 ? dcDiff : dcDiff + ((1 << category) - 1);
            writer.WriteBits(additionalBits, category);
        }

        // AC EOB symbol (0x00) is coded as single bit '0' in our minimal AC table
        writer.WriteBits(0, 1);
    }

    private static void WriteSegment(Stream stream, byte marker, byte[] payload)
    {
        int length = payload.Length + 2;
        stream.WriteByte(0xFF);
        stream.WriteByte(marker);
        stream.WriteByte((byte)((length >> 8) & 0xFF));
        stream.WriteByte((byte)(length & 0xFF));
        stream.Write(payload);
    }

    private sealed class JpegBitWriter(Stream output)
    {
        private int _bitBuffer;
        private int _bitCount;

        public void WriteBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _bitBuffer = (_bitBuffer << 1) | ((value >> i) & 1);
                _bitCount++;

                if (_bitCount == 8)
                {
                    EmitByte((byte)_bitBuffer);
                    _bitBuffer = 0;
                    _bitCount = 0;
                }
            }
        }

        public void Flush()
        {
            if (_bitCount > 0)
            {
                int pad = 8 - _bitCount;
                _bitBuffer = (_bitBuffer << pad) | ((1 << pad) - 1); // JPEG pads trailing bits with 1s
                EmitByte((byte)_bitBuffer);
                _bitBuffer = 0;
                _bitCount = 0;
            }
        }

        private void EmitByte(byte b)
        {
            output.WriteByte(b);
            if (b == 0xFF)
            {
                output.WriteByte(0x00); // Byte stuffing required by JPEG spec
            }
        }
    }
}
