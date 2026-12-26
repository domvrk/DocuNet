using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// <c>IdentifyAsync</c> on large seekable streams that are not read in place: a TIFF whose directories are at its start and
/// end is identified from those (see <see cref="SparseReadStream"/>); any other is copied, for one more read elsewhere.
/// </summary>
public sealed class SparseIdentifyTests
{
    private const long Size = SparseReadStream.MinInputBytes + 5L;
    private const long Middle = Size / 2;
    private const int DirectoryBytes = 200;
    private const int TailBytes = (int)(Size / SparseReadStream.TailShare);

    /// <summary>Where the directories of a file that is not copied are: one at the start, the others at the end.</summary>
    private static readonly long[] AtTheEnds = [8, Size - 1001, Size - 501, Size - DirectoryBytes];

    private static readonly DocumentInfo Expected =
        new(DocumentFormat.Tiff, 1000, 2000, 72, 72, 4, PixelFormat.Mono1) { Orientation = ExifOrientation.RightTop };

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 12_345)]
    public async Task Reads_Only_The_Start_And_The_End(bool bigEndian, int origin)
    {
        await using LargeInputStream input = Tiff(AtTheEnds, bigEndian, origin);

        Assert.Equal(Expected, await new TiffCodec().IdentifyAsync(input));

        Assert.Equal((2, TailBytes + SparseReadStream.HeadBytes), (input.Seeks, input.BytesRead));
        Assert.Equal(Expected, Identify(Tiff(AtTheEnds, bigEndian, origin, synchronous: true)));
    }

    [Theory]
    [InlineData(Middle)]
    [InlineData(SparseReadStream.HeadBytes - 100)] // partly held
    [InlineData(Size - TailBytes - 1)]
    public async Task Any_Other_File_Is_Copied_For_One_More_Read_Elsewhere(long elsewhere)
    {
        foreach (int origin in new[] { 0, 777 })
        {
            await using LargeInputStream input = Tiff([8, Size - 1001, elsewhere, Size - DirectoryBytes], origin: origin);

            Assert.Equal(Expected, await new TiffCodec().IdentifyAsync(input));

            Assert.Equal((2, Size + TailBytes), (input.Seeks, input.BytesRead)); // a copy alone: 1 and Size
        }
    }

    [Fact]
    public void A_Read_In_Vain_Takes_A_Tenth_Of_The_Time_Of_A_Copy_At_Most()
    {
        const int ReadElsewhere = 10_000_000; // in bytes read in the same time: 100 ms at 100 MB/s, or 20 ms at 500 MB/s

        Assert.InRange(ReadElsewhere + TailBytes, 0, (ReadElsewhere + Size) / 10);
        Assert.InRange(TailBytes, 1, Size / 50); // also where reading elsewhere takes no time
    }

    [Fact]
    public async Task A_Shorter_File_Is_Only_Copied()
    {
        const long Shorter = SparseReadStream.MinInputBytes - 1L;
        await using var input = new LargeInputStream(Shorter, Header(8), (8, Directory(0)));

        Assert.Equal(1, (await new TiffCodec().IdentifyAsync(input)).PageCount);

        Assert.Equal((1, Shorter), (input.Seeks, input.BytesRead));
    }

    [Fact]
    public async Task The_Registry_Puts_The_Stream_Back()
    {
        foreach (long second in new[] { Size - 1001, Middle })
        {
            await using LargeInputStream input = Tiff([8, second, Size - 501, Size - DirectoryBytes], origin: 3);

            Assert.Equal(Expected, await new CodecRegistry().RegisterDefaultImageCodecs().IdentifyAsync(input));

            Assert.Equal(3, input.Position);
        }
    }

    [Theory]
    [InlineData(1, Size - 1001)]
    [InlineData(1021, Size - 1001)]
    [InlineData(1021, Middle)]
    public async Task Short_Reads_Are_Completed(int maxRead, long second)
    {
        long[] places = [8, second, Size - 501, Size - DirectoryBytes];
        await using var input = new LargeInputStream(Size, Tiff(places).Parts) { MaxRead = maxRead };

        Assert.Equal(Expected, await new TiffCodec().IdentifyAsync(input));

        Assert.Equal(2, input.Seeks);
    }

    [Fact]
    public async Task Damage_And_Limits_Are_Reported_Like_By_Identify()
    {
        ((long, byte[])[] Changes, ImageDecodeLimits Limits)[] cases =
        [
            ([(2, [43])], ImageDecodeLimits.Default), // BigTIFF
            ([(0, [0])], ImageDecodeLimits.Default),
            ([(4, [0, 0, 0, 0x7F])], ImageDecodeLimits.Default), // the first directory is outside the file
            ([(8, new byte[6])], ImageDecodeLimits.Default), // no fields, and no next directory
            ([(Size - DirectoryBytes, [0xFF, 0xFF])], ImageDecodeLimits.Default), // the last directory ends outside the file
            ([(Size - 1001, [0xFF, 0x7F])], ImageDecodeLimits.Default),
            ([], ImageDecodeLimits.Default with { MaxPages = 3 }),
            ([], ImageDecodeLimits.Default with { MaxWidth = 999 }),
            ([], ImageDecodeLimits.Default with { MaxInputBytes = Size - 1 }),
        ];
        foreach (((long, byte[])[] changes, ImageDecodeLimits limits) in cases)
        {
            var codec = new TiffCodec(limits);
            (long, byte[])[] parts = [.. Tiff(AtTheEnds).Parts, .. changes];
            Exception expected = Record.Exception(() => codec.Identify(new LargeInputStream(Size, parts) { AllowsSynchronousReads = true }));
            await using var input = new LargeInputStream(Size, parts);

            var actual = await Assert.ThrowsAsync<ImageCodecException>(async () => await codec.IdentifyAsync(input));

            Assert.Equal((expected.Message, ((ImageCodecException)expected).IsLimitExceeded), (actual.Message, actual.IsLimitExceeded));
            Assert.InRange(input.BytesRead, 0, limits.MaxInputBytes < Size ? 0 : TailBytes + SparseReadStream.HeadBytes);
        }
    }

    [Fact]
    public async Task A_Directory_Chain_That_Loops_Ends()
    {
        await using LargeInputStream input = Tiff(AtTheEnds);
        input.Parts = [.. input.Parts, (Size - DirectoryBytes, Directory(AtTheEnds[1]))];

        Assert.Equal(Expected, await new TiffCodec().IdentifyAsync(input));
    }

    [Theory]
    [InlineData(-TailBytes * 2)] // the last directories lie beyond the stated length
    [InlineData(-20)]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(TailBytes)]
    public async Task A_Stream_With_A_Wrong_Length_Is_Copied_To_Its_Real_End(int error)
    {
        const long Longer = Size + (3 * TailBytes);
        long[] places = [8, Longer - 1001, Longer - 501, Longer - DirectoryBytes];
        await using var input = new LargeInputStream(Longer, Tiff(places).Parts) { LengthError = error };

        Assert.Equal(Expected, await new TiffCodec().IdentifyAsync(input));

        Assert.Equal(Longer, input.Position);
        Assert.InRange(input.BytesRead, Longer, Longer + (Longer / SparseReadStream.TailShare) + 1);
    }

    [Fact]
    public async Task Limits_And_Errors_Follow_From_What_The_Stream_Really_Holds()
    {
        (long, byte[])[] parts = Tiff(AtTheEnds).Parts;
        await using var longer = new LargeInputStream(Size + 200_000, parts) { LengthError = -200_000 };
        var codec = new TiffCodec(ImageDecodeLimits.Default with { MaxInputBytes = Size });
        Assert.True((await Assert.ThrowsAsync<ImageCodecException>(async () => await codec.IdentifyAsync(longer))).IsLimitExceeded);

        await using var shorter = new LargeInputStream(Size - 300, parts) { LengthError = 300 };
        var cut = await Assert.ThrowsAsync<ImageCodecException>(async () => await new TiffCodec().IdentifyAsync(shorter));
        Assert.Equal(
            Assert.Throws<ImageCodecException>(() => Identify(new LargeInputStream(Size - 300, parts) { AllowsSynchronousReads = true })).Message,
            cut.Message);
    }

    [Fact]
    public async Task A_Stream_That_Changes_While_It_Is_Read_Gives_One_Of_Its_States()
    {
        foreach (long second in new[] { Size - 1001, Middle })
        {
            long[] places = [8, second, Size - 501, Size - DirectoryBytes];
            foreach (int changesAt in new[] { 1, 2, 3, 4, 5, 6, 100 })
            {
                (long, byte[])[] before = Tiff(places).Parts;
                (long, byte[])[] after = Tiff(places[..^1]).Parts;
                LargeInputStream? input = null;
                await using (input = new LargeInputStream(Size, before) { MaxRead = 1_000_000, OnRead = reads => input!.Parts = reads < changesAt ? before : after })
                {
                    int pages = (await new TiffCodec().IdentifyAsync(input)).PageCount;

                    Assert.InRange(pages, 3, 4);
                }
            }
        }
    }

    [Theory]
    [InlineData(1)] // reading the end
    [InlineData(2)]
    [InlineData(4)] // reading the start
    [InlineData(5)] // copying
    [InlineData(50)]
    public async Task Read_Errors_And_Cancellation_Partway_Stop_It(int partway)
    {
        (long, byte[])[] parts = Tiff([8, Middle]).Parts;
        await using var failing = new LargeInputStream(Size, parts)
        {
            MaxRead = 1_000_000,
            OnRead = reads => { if (reads == partway) { throw new IOException("reset"); } },
        };
        Assert.Equal("reset", (await Assert.ThrowsAsync<IOException>(async () => await new TiffCodec().IdentifyAsync(failing))).Message);
        Assert.Equal(partway, failing.Reads);

        // The input itself does not look at the token.
        using var source = new CancellationTokenSource();
        await using var cancelled = new LargeInputStream(Size, parts) { MaxRead = 1_000_000, OnRead = reads => { if (reads == partway) { source.Cancel(); } } };
        var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new TiffCodec().IdentifyAsync(cancelled, source.Token));
        Assert.Equal((source.Token, partway), (stopped.CancellationToken, cancelled.Reads));

        await using var untouched = new LargeInputStream(Size, parts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new TiffCodec().IdentifyAsync(untouched, source.Token));
        Assert.Equal(0, untouched.Reads);
    }

    [Fact]
    public async Task Holds_The_Right_Bytes_And_Refuses_All_Others()
    {
        byte[] start = new byte[SparseReadStream.HeadBytes + 10];
        byte[] end = new byte[TailBytes + 10];
        new Random(1).NextBytes(start);
        new Random(2).NextBytes(end);
        await using var input = new LargeInputStream(Size, (0, start), (Size - end.Length, end));
        SparseReadStream held = (await SparseReadStream.OpenAsync(input, Size, CancellationToken.None))!;
        byte[] buffer = new byte[100];

        int ReadAt(long position)
        {
            held.Position = position;
            return held.Read(buffer);
        }

        Assert.NotNull(held.TryParse(stream =>
        {
            Assert.Equal((Size, 0), (stream.Length, stream.Position));
            Assert.Equal(100, ReadAt(5));
            Assert.Equal(start[5..105], buffer);
            Assert.Equal(1, ReadAt(SparseReadStream.HeadBytes - 1));
            Assert.Equal(start[^11], buffer[0]);
            Assert.Equal(100, ReadAt(Size - TailBytes));
            Assert.Equal(end[10..110], buffer);
            Assert.Equal(7, ReadAt(Size - 7));
            Assert.Equal(end[^7..], buffer[..7]);
            Assert.Equal((0, 0), (ReadAt(Size), ReadAt(Size + 1)));
            return Expected;
        }));

        foreach (long position in new[] { SparseReadStream.HeadBytes, Middle, Size - TailBytes - 1 })
        {
            Assert.Null((await SparseReadStream.OpenAsync(new LargeInputStream(Size), Size, CancellationToken.None))!.TryParse(stream =>
            {
                stream.Position = position;
                stream.ReadExactly(buffer);
                return Expected;
            }));
        }
    }

    [Fact]
    public async Task A_Verdict_Without_The_Missing_Bytes_Does_Not_Count()
    {
        foreach (bool fails in new[] { false, true })
        {
            await using var input = new LargeInputStream(Size);
            SparseReadStream held = (await SparseReadStream.OpenAsync(input, Size, CancellationToken.None))!;

            Assert.Null(held.TryParse(stream =>
            {
                stream.Position = Middle;
                try
                {
                    stream.ReadExactly(new byte[1]);
                }
                catch (OperationCanceledException) when (!fails)
                {
                    // Taken for the end of the data.
                }
                catch (OperationCanceledException ex)
                {
                    throw new ImageCodecException("damaged", ex);
                }

                return Expected;
            }));
            Assert.Equal(0, held.Position);
        }
    }

    private static DocumentInfo Identify(LargeInputStream input) => new TiffCodec().Identify(input);

    /// <summary>A TIFF with a directory at each of <paramref name="places"/>, in this order.</summary>
    private static LargeInputStream Tiff(long[] places, bool bigEndian = false, int origin = 0, bool synchronous = false) =>
        new(Size + origin, [
            .. new[] { Header(places[0], bigEndian) }
                .Concat(places.Select((place, i) => (place, Directory(i + 1 < places.Length ? places[i + 1] : 0, bigEndian))))
                .Select(part => (part.Item1 + origin, part.Item2)),
        ])
        {
            AllowsSynchronousReads = synchronous,
            Position = origin,
        };

    private static (long Start, byte[] Bytes) Header(long firstDirectory, bool bigEndian = false) =>
        (0, bigEndian ? [.. "MM"u8, 0, 42, .. UInt32(firstDirectory, true)] : [.. "II"u8, 42, 0, .. UInt32(firstDirectory, false)]);

    /// <summary>A directory of a page of 1000 x 2000 pixels, turned by 90 degrees.</summary>
    private static byte[] Directory(long next, bool bigEndian = false)
    {
        (ushort Tag, uint Value)[] fields = [(256, 1000), (257, 2000), (258, 1), (259, 1), (262, 1), (273, 1000), (274, 6), (277, 1), (278, 2000), (279, 250_000)];
        return
        [
            .. UInt16((ushort)fields.Length, bigEndian),
            .. fields.SelectMany(f => (byte[])[.. UInt16(f.Tag, bigEndian), .. UInt16(4, bigEndian), .. UInt32(1, bigEndian), .. UInt32(f.Value, bigEndian)]),
            .. UInt32(next, bigEndian),
        ];
    }

    private static byte[] UInt16(ushort value, bool bigEndian) =>
        BitConverter.GetBytes(bigEndian == BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value);

    private static byte[] UInt32(long value, bool bigEndian) =>
        BitConverter.GetBytes(bigEndian == BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness((uint)value) : (uint)value);
}
