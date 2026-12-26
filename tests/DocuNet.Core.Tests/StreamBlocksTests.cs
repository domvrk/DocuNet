using System.Buffers;
using DocuNet.Core.Internal;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>What <see cref="StreamBlocks"/> returns, how often it reads the stream for it, and what a stream that cannot be read does.</summary>
public sealed class StreamBlocksTests
{
    private const int BlockSize = StreamBlocks.BlockSize;

    [Theory]
    [InlineData(0, int.MaxValue)]
    [InlineData(777, 1400)] // starts inside the stream, which returns fewer bytes than asked for
    public void Random_Reads_Return_The_Bytes_Of_The_Stream(int origin, int maxRead)
    {
        byte[] data = Noise(6_000_000);
        using var stream = new TestStream(data) { MaxRead = maxRead };
        using var blocks = Open(stream, origin, data.Length - origin);
        var random = new Random(3);
        for (int i = 0; i < 3000; i++)
        {
            int length = random.Next(4) == 0 ? random.Next(1, 100_000) : random.Next(1, 3000);
            int position = random.Next(data.Length - origin - length + 1);
            Assert.Equal(data.AsSpan(origin + position, length).ToArray(), Get(blocks, position, length, data.Length - origin));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Neighbouring_Reads_Share_Blocks_In_Either_Direction(bool backwards)
    {
        byte[] data = Noise(2_000_000);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        for (int i = 0; i < 2000; i++)
        {
            int position = (backwards ? 1999 - i : i) * 1000;
            Assert.Equal(data.AsSpan(position, 1000).ToArray(), Get(blocks, position, 1000, data.Length));
        }

        Assert.Equal((data.Length + BlockSize - 1) / BlockSize, stream.Reads);
        Assert.Equal(data.Length, stream.BytesRead);
    }

    [Fact]
    public void A_Stream_Of_Up_To_1_MiB_Is_Never_Read_Twice()
    {
        // At worst every block but the last fills a gap just over half as large as its array.
        byte[] data = Noise(StreamBlocks.MaxHeldBytes / 2);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        var random = new Random(5);
        for (int i = 0; i < 5000; i++)
        {
            Get(blocks, random.Next(data.Length - 500), 500, data.Length);
        }

        Assert.True(stream.BytesRead <= data.Length, $"{stream.BytesRead} bytes read");
        Assert.True(stream.Reads <= 2 * data.Length / BlockSize, $"{stream.Reads} reads");
    }

    [Theory]
    [InlineData(200, 300)] // small objects, stored in the order they are asked for
    [InlineData(200, 90_000)] // each in a place of its own
    [InlineData(50_000, 60_000)] // nearly a block each: a small read of the start, then the whole object
    [InlineData(65_000, 65_100)]
    public void There_Are_No_More_Reads_Than_With_One_Window(int size, int distance)
    {
        byte[] data = Noise(12_000_000);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        int windowReads = 0;
        long window = long.MinValue / 2;
        for (int position = 7; position + size <= data.Length; position += distance)
        {
            foreach (int length in new[] { Math.Min(size, 16 * 1024), size })
            {
                Assert.Equal(data.AsSpan(position, length).ToArray(), Get(blocks, position, length, data.Length));
                if (position < window || position + length > window + BlockSize)
                {
                    window = position;
                    windowReads++;
                }
            }
        }

        Assert.True(stream.Reads <= windowReads, $"{stream.Reads} reads, {windowReads} with a window");
        Assert.True(stream.BytesRead <= (long)windowReads * BlockSize, $"{stream.BytesRead} bytes read");
    }

    [Fact]
    public void The_Least_Recently_Used_Blocks_Are_Dropped()
    {
        const int kept = StreamBlocks.MaxHeldBytes / BlockSize;
        byte[] data = Noise((kept + 4) * BlockSize);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        void Touch(int block) => Get(blocks, block * BlockSize, 10, data.Length);

        for (int i = 0; i < kept; i++)
        {
            Touch(i);
        }

        Touch(0);
        Assert.Equal(kept, stream.Reads);

        Touch(kept); // takes the place of block 1, as block 0 was used since
        Touch(0);
        Assert.Equal(kept + 1, stream.Reads);
        Touch(1);
        Assert.Equal(kept + 2, stream.Reads);
    }

    [Fact]
    public void A_New_Block_Uses_The_Memory_Of_The_One_It_Replaces()
    {
        byte[] data = Noise(12_000_000);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        byte[] read = new byte[10];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            blocks.Read(i * 7L % 180 * BlockSize, read, data.Length);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1000, stream.Reads);
        Assert.True(allocated < StreamBlocks.MaxHeldBytes + 300_000, $"{allocated} bytes allocated");

        // A read that fails half way leaves nothing behind in the blocks.
        stream.FailAt = 181 * BlockSize;
        Assert.Throws<IOException>(() => blocks.Read((181 * BlockSize) - 10, new byte[20], data.Length));
        stream.FailAt = -1;
        for (int i = 0; i < 180; i++)
        {
            Assert.Equal(data.AsSpan(i * BlockSize, 10).ToArray(), Get(blocks, i * BlockSize, 10, data.Length));
        }
    }

    [Fact]
    public void Large_Requests_Are_Read_Directly_And_Not_Kept()
    {
        byte[] data = Noise(1_000_000);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        for (int i = 1; i <= 2; i++)
        {
            Assert.Equal(data.AsSpan(100, BlockSize).ToArray(), Get(blocks, 100, BlockSize, data.Length));
            Assert.Equal(i, stream.Reads);
            Assert.Equal(i * BlockSize, stream.BytesRead);
        }
    }

    [Fact]
    public void Bytes_That_Were_Not_Asked_For_May_Be_Unreadable()
    {
        byte[] data = Noise(300_000);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        Get(blocks, 200_000, 10, data.Length);

        // The block for 180,000 ends where the held one starts, and so begins at 134,464.
        stream.FailAt = 150_000;
        byte[] read = new byte[100];
        blocks.Read(180_000, read, end: 180_100);
        Assert.Equal(data.AsSpan(180_000, 100).ToArray(), read);
    }

    [Fact]
    public void A_Failed_Read_Throws_The_Error_Of_The_Stream_And_Is_Not_Remembered()
    {
        byte[] data = Noise(300_000);
        using var stream = new TestStream(data) { FailAt = 50_000 };
        using var blocks = Open(stream, 0, data.Length);
        for (int i = 1; i <= 2; i++)
        {
            Assert.Equal("unreadable", Assert.Throws<IOException>(() => Get(blocks, 1000, 10, data.Length)).Message);
            Assert.Equal(i, stream.Reads); // the same bytes are not tried a second time
        }

        stream.FailAt = -1;
        Assert.Equal(data.AsSpan(49_000, 2000).ToArray(), Get(blocks, 49_000, 2000, data.Length));
    }

    [Fact]
    public void Errors_Of_Other_Types_Pass_At_Once()
    {
        byte[] data = Noise(300_000);
        var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        Get(blocks, 200_000, 10, data.Length);
        stream.Dispose();
        Assert.Throws<ObjectDisposedException>(() => Get(blocks, 180_000, 10, data.Length));
        Assert.Equal(1, stream.Reads);
    }

    [Fact]
    public void A_Stream_Has_To_Be_Readable_As_Far_As_The_Caller_Says()
    {
        byte[] data = Noise(300_000);
        using var stream = new TestStream(data) { EndsAt = 120_000 }; // shorter than when it was opened
        byte[] read = new byte[100];
        Open(stream, 0, data.Length).Read(119_900, read, end: 120_000);
        Assert.Equal(data.AsSpan(119_900, 100).ToArray(), read);
        Assert.Throws<EndOfStreamException>(() => Open(stream, 0, data.Length).Read(100_000, read, end: 120_001));
    }

    [Fact]
    public void A_Request_Inside_What_An_Earlier_One_Looked_Ahead_To_Needs_No_More()
    {
        byte[] data = Noise(300_000);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        Get(blocks, 0, 10, data.Length); // holds 0 to 65,536
        Get(blocks, 200_000, 10, data.Length);
        Get(blocks, 60_000, 10, data.Length); // held, and looks ahead to 125,536
        stream.EndsAt = 126_000;
        Assert.Equal(data.AsSpan(70_000, 100).ToArray(), Get(blocks, 70_000, 100, data.Length)); // would look ahead to 135,536
        Assert.Throws<EndOfStreamException>(() => Get(blocks, 125_500, 100, data.Length));
    }

    [Fact]
    public void An_Exact_Request_Needs_No_More_After_A_Request_That_Looked_Ahead_And_Failed()
    {
        byte[] data = Noise(300_000);
        using var stream = new TestStream(data) { FailAt = 50_000 };
        using var blocks = Open(stream, 0, data.Length);
        Assert.Throws<IOException>(() => Get(blocks, 1000, 1, data.Length));

        byte[] read = new byte[1];
        blocks.Read(1000, read, end: 1001);
        Assert.Equal(data[1000], read[0]);
        Assert.Throws<IOException>(() => blocks.Read(1001, new byte[49_000], end: 50_001));
    }

    [Fact]
    public void An_Exact_Request_Needs_No_More_After_A_Request_That_Was_Held_And_Looked_Ahead()
    {
        byte[] data = Noise(300_000);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length);
        Get(blocks, 0, 10, data.Length); // holds 0 to 65,536
        Get(blocks, 200_000, 10, data.Length);
        Get(blocks, 60_000, 10, data.Length); // held, and looks ahead to 125,536
        stream.FailAt = 100_000;
        byte[] read = new byte[100];
        blocks.Read(65_500, read, end: 65_600);
        Assert.Equal(data.AsSpan(65_500, 100).ToArray(), read);
    }

    [Theory]
    [InlineData(1, 40_000)] // gaps of 33 KiB and more, whose arrays are nearly twice as long
    [InlineData(1, 65_537)]
    [InlineData(2, 65_536 + 20)] // tiny gaps: many blocks
    [InlineData(1, 100_000)]
    public void The_Whole_Arrays_Count_Against_The_Limit_And_All_Are_Returned(int poolFactor, int distance)
    {
        byte[] data = Noise(12_000_000);
        var pool = new TrackingPool(poolFactor);
        using var stream = new TestStream(data);
        var blocks = Open(stream, 0, data.Length, pool);
        var random = new Random(9);
        int failures = 0;
        for (int i = 0; i < 4000; i++)
        {
            // Every other block first, then the gaps between them; now and then a read fails.
            int step = i < 2000 ? i * 2 : ((i - 2000) * 2) + 1;
            int position = (int)((long)step * distance % (data.Length - 100));
            stream.FailAt = random.Next(5) == 0 ? position + random.Next(100) : -1;
            try
            {
                Assert.Equal(data.AsSpan(position, 100).ToArray(), Get(blocks, position, 100, data.Length));
            }
            catch (IOException)
            {
                failures++;
            }

            Assert.Equal(pool.RentedBytes, blocks.HeldBytes);
            Assert.InRange(blocks.Count, 0, StreamBlocks.MaxBlocks);
            Assert.Equal(blocks.Count, pool.RentedArrays);
        }

        Assert.True(failures > 0);
        Assert.InRange(pool.MostRentedBytes, StreamBlocks.MaxHeldBytes / 2, StreamBlocks.MaxHeldBytes + ((poolFactor - 1) * 2 * BlockSize));
        blocks.Dispose();
        blocks.Dispose();
        Assert.Equal((0, 0), (pool.RentedArrays, blocks.HeldBytes));
    }

    [Fact]
    public void The_Number_Of_Blocks_Is_Limited_However_Small_They_Are()
    {
        byte[] data = Noise(300_000);
        var pool = new TrackingPool(1);
        using var stream = new TestStream(data);
        using var blocks = Open(stream, 0, data.Length, pool);
        stream.FailAt = 299_999; // nothing can be read ahead
        for (int i = 0; i < 500; i++)
        {
            int position = 299_990 - (i * 2);
            byte[] read = new byte[1];
            stream.FailAt = position + 1;
            blocks.Read(position, read, end: position + 1);
            Assert.Equal(data[position], read[0]);
        }

        Assert.Equal(StreamBlocks.MaxBlocks, blocks.Count);
        Assert.Equal(StreamBlocks.MaxBlocks, pool.RentedArrays);
    }

    [Fact]
    public void A_Stream_That_Reads_Or_Closes_The_Blocks_During_A_Read_Leaves_No_Array_Behind()
    {
        byte[] data = Noise(12_000_000);
        var pool = new TrackingPool(1);
        StreamBlocks? blocks = null;
        int depth = 0;
        bool close = false;
        blocks = new StreamBlocks(
            (position, destination, _) =>
            {
                if (close)
                {
                    blocks!.Dispose();
                }
                else if (depth < 3)
                {
                    depth++;
                    Get(blocks!, (position + 5_000_000) % 11_000_000, 10, data.Length);
                    depth--;
                }

                data.AsSpan((int)position, destination.Length).CopyTo(destination);
            },
            data.Length,
            pool);
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(data.AsSpan(i * 70_000, 10).ToArray(), Get(blocks, i * 70_000, 10, data.Length));
            Assert.Equal(pool.RentedBytes, blocks.HeldBytes);
            Assert.InRange(blocks.HeldBytes, 0, StreamBlocks.MaxHeldBytes);
        }

        close = true;
        Assert.Throws<ObjectDisposedException>(() => Get(blocks, 11_900_000, 10, data.Length));
        Assert.Equal((0, 0), (pool.RentedArrays, blocks.HeldBytes));
    }

    private static StreamBlocks Open(Stream stream, long origin, long length, ArrayPool<byte>? pool = null) => new(
        (position, destination, _) =>
        {
            stream.Position = origin + position;
            stream.ReadExactly(destination);
        },
        length,
        pool);

    /// <summary>Reads as the PDF and TIFF sources do: the stream has to be readable a block from the position on.</summary>
    private static byte[] Get(StreamBlocks blocks, long position, int length, long streamLength)
    {
        byte[] result = new byte[length];
        blocks.Read(position, result, position + Math.Max(length, Math.Min(BlockSize, streamLength - position)));
        return result;
    }

    private static byte[] Noise(int length)
    {
        byte[] data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    private sealed class TestStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public int MaxRead { get; init; } = int.MaxValue;

        /// <summary>A read that takes in this position fails.</summary>
        public long FailAt { get; set; } = -1;

        public long EndsAt { get; set; } = data.Length;

        public int Reads { get; private set; }

        public long BytesRead { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            int count = (int)Math.Clamp(EndsAt - Position, 0, Math.Min(buffer.Length, MaxRead));
            if (FailAt >= Position && FailAt < Position + count)
            {
                throw new IOException("unreadable");
            }

            int read = base.Read(buffer[..count]);
            BytesRead += read;
            return read;
        }
    }

    /// <summary>Returns arrays of a power of two of bytes, times <paramref name="factor"/>, and knows those not given back.</summary>
    private sealed class TrackingPool(int factor) : ArrayPool<byte>
    {
        private readonly HashSet<byte[]> _rented = new(ReferenceEqualityComparer.Instance);

        public int RentedArrays => _rented.Count;

        public int RentedBytes { get; private set; }

        public int MostRentedBytes { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            byte[] array = new byte[factor * (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(minimumLength, 16))];
            _rented.Add(array);
            RentedBytes += array.Length;
            MostRentedBytes = Math.Max(MostRentedBytes, RentedBytes);
            return array;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.True(_rented.Remove(array), "returned twice");
            RentedBytes -= array.Length;
        }
    }
}
