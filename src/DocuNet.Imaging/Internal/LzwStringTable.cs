namespace DocuNet.Imaging.Internal;

/// <summary>Reusable 4096-entry LZW decoder string table shared by GIF and TIFF.</summary>
internal class LzwStringTable
{
    public const int TableSize = 4096;

    public short[] Prefix { get; } = new short[TableSize];

    public byte[] Suffix { get; } = new byte[TableSize];

    public byte[] First { get; } = new byte[TableSize];

    public short[] Length { get; } = new short[TableSize];

    /// <summary>Sets up the single-symbol strings <c>0..count - 1</c>; higher entries are always written before use.</summary>
    protected void Initialize(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Suffix[i] = (byte)i;
            First[i] = (byte)i;
            Length[i] = 1;
        }
    }
}
