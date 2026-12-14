namespace DocuNet.Imaging.Internal;

/// <summary>Reads packed 1/2/4/8/16-bit big-endian samples out of a scanline (PNG and TIFF share this layout).</summary>
internal static class SampleReader
{
    /// <summary>Reads sample number <paramref name="index"/> of a row with <paramref name="bitDepth"/> bits per sample.</summary>
    public static int Read(ReadOnlySpan<byte> row, int index, int bitDepth) => bitDepth switch
    {
        8 => row[index],
        16 => (row[index * 2] << 8) | row[(index * 2) + 1],
        _ => ReadPacked(row, index, bitDepth),
    };

    /// <summary>Scales a sample of <paramref name="bitDepth"/> bits to the 0..255 range.</summary>
    public static byte To8Bit(int sample, int bitDepth) => bitDepth switch
    {
        8 => (byte)sample,
        16 => (byte)(sample >> 8),
        1 => sample != 0 ? (byte)255 : (byte)0,
        2 => (byte)(sample * 85),
        4 => (byte)(sample * 17),
        _ => (byte)(sample * 255 / ((1 << bitDepth) - 1)),
    };

    private static int ReadPacked(ReadOnlySpan<byte> row, int index, int bitDepth)
    {
        int bit = index * bitDepth;
        int shift = 8 - bitDepth - (bit & 7);
        return (row[bit >> 3] >> shift) & ((1 << bitDepth) - 1);
    }
}
