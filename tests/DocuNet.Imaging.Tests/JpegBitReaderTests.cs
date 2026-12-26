using DocuNet.Imaging.Jpeg;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>The table shortcut of the bit reader against decoding symbol by symbol.</summary>
public sealed class JpegBitReaderTests
{
    public static TheoryData<int> Seeds() => [.. Enumerable.Range(0, 60)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Coefficient_Lookups_Decode_And_Read_Ahead_Like_Single_Symbols(int seed)
    {
        var random = new Random(seed);
        JpegHuffmanTable table = seed % 3 == 0
            ? new JpegHuffmanTable(JpegTables.AcLuminanceBits, JpegTables.AcLuminanceValues)
            : RandomTable(random);
        for (int run = 0; run < 200; run++)
        {
            byte[] data = RandomScan(random, random.Next(0, 60));
            var fast = new JpegBitReader(data, 0);
            var slow = new JpegBitReader(data, 0);
            int skipped = random.Next(0, 15);
            string expected = Read(ref slow, skipped, table, useLookup: false);
            Assert.Equal(expected, Read(ref fast, skipped, table, useLookup: true));
            Assert.Equal((slow.Position, slow.AtMarker), (fast.Position, fast.AtMarker));

            // These depend on what has been read ahead.
            Assert.Equal(Finish(ref slow, run % 2 == 0), Finish(ref fast, run % 2 == 0));
        }
    }

    /// <summary>Decodes blocks until the data ends or is invalid, and describes everything decoded.</summary>
    private static string Read(ref JpegBitReader reader, int skipped, JpegHuffmanTable table, bool useLookup)
    {
        var result = new List<string>();
        var recorder = new Recorder(result);
        try
        {
            reader.ReadBits(skipped);
            for (int block = 0; block < 40; block++)
            {
                result.Add($"block {reader.Position}");
                int k = 1;
                while (k < 64)
                {
                    if (useLookup)
                    {
                        k = reader.ReadCoefficients(table.Coefficients, k, 63, recorder);
                        if (k > 63)
                        {
                            break;
                        }
                    }

                    int symbol = table.Decode(ref reader);
                    if (symbol == 0)
                    {
                        break;
                    }

                    int size = symbol & 15;
                    k += symbol >> 4;
                    if (size > 10 || k > 63)
                    {
                        result.Add($"invalid {symbol} at {k}");
                        return string.Join('\n', result);
                    }

                    int value = reader.ReceiveExtend(size);
                    if (size > 0)
                    {
                        recorder.Set(k, value);
                    }

                    k++;
                }
            }
        }
        catch (ImageCodecException ex)
        {
            result.Add(ex.Message);
        }

        return string.Join('\n', result);
    }

    private static string Finish(ref JpegBitReader reader, bool restart)
    {
        try
        {
            if (restart)
            {
                reader.Restart(3);
            }
            else
            {
                reader.FinishScan();
            }

            return $"ends at {reader.Position}";
        }
        catch (ImageCodecException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Random entropy-coded data with stuffed FF bytes, followed by nothing, a cut-off FF, fill bytes or a marker.</summary>
    private static byte[] RandomScan(Random random, int length)
    {
        var data = new List<byte>();
        for (int i = 0; i < length; i++)
        {
            byte value = random.Next(6) == 0 ? (byte)0xFF : (byte)random.Next(256);
            data.Add(value);
            if (value == 0xFF)
            {
                data.Add(0);
            }
        }

        data.AddRange((byte[])(random.Next(5) switch
        {
            0 => [],
            1 => [0xFF],
            2 => [0xFF, 0xFF, 0xD3, 1, 2, 3, 4, 5, 6, 7],
            3 => [0xFF, 0xD3, 1, 2, 3, 4, 5, 6, 7],
            _ => [0xFF, 0xD9],
        }));
        return [.. data];
    }

    /// <summary>A valid table with random code lengths and symbols, usually with some codes left unused.</summary>
    private static JpegHuffmanTable RandomTable(Random random)
    {
        byte[] counts = new byte[16];
        int free = 2; // codes left at this length
        int total = 0;
        for (int i = 0; i < 16; i++, free *= 2)
        {
            counts[i] = (byte)random.Next(0, Math.Min(Math.Min(free - 1, 256 - total), 40) + 1);
            free -= counts[i];
            total += counts[i];
        }

        byte[] values = new byte[total];
        random.NextBytes(values);
        return new JpegHuffmanTable(counts, values);
    }

    private readonly struct Recorder(List<string> result) : ICoefficientBlock
    {
        public void Set(int position, int value) => result.Add($"{position}={value}");
    }
}
