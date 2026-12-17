using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

#pragma warning disable S6966 // the tests deliberately run the synchronous and asynchronous APIs side by side

/// <summary>
/// <see cref="CodecRegistry.EncodePages"/>, <see cref="CodecRegistry.ConvertPages"/> and the format-preserving
/// <see cref="CodecRegistry.Rotate"/> family, against stub codecs whose lazy pages depend on a backing resource.
/// </summary>
public sealed class CodecRegistryPagesAndRotationTests
{
    // ---------------------------------------------------------------------------------------------------------
    // EncodePages / ConvertPages

    [Fact]
    public async Task EncodePages_Writes_Every_Page_As_A_Single_Page_Document()
    {
        var target = new LazyRawCodec(DocumentFormat.Png, "PNGX");
        CodecRegistry registry = new CodecRegistry().Register(target);
        using Document document = Pages(DocumentFormat.Tiff, (3, 2), (1, 4), (5, 1));

        var outputs = new List<TrackingStream>();
        Assert.Equal(3, registry.EncodePages(document, DocumentFormat.Png, i => Track(outputs, i)));
        AssertPages(outputs, (3, 2), (1, 4), (5, 1));
        Assert.All(outputs, o => Assert.True(o.DisposeCalls == 1 && o.DisposeAsyncCalls == 0, "each page stream is disposed once"));
        Assert.All(target.EncodedSourceFormats, f => Assert.Equal(DocumentFormat.Tiff, f));
        Assert.All(target.EncodedPageCounts, c => Assert.Equal(1, c));

        var asyncOutputs = new List<TrackingStream>();
        Assert.Equal(3, await registry.EncodePagesAsync(document, DocumentFormat.Png, i => Track(asyncOutputs, i)));
        AssertPages(asyncOutputs, (3, 2), (1, 4), (5, 1));
        Assert.All(asyncOutputs, o => Assert.True(o.DisposeAsyncCalls == 1 && o.SyncWrites == 0, "async: written and disposed asynchronously"));

        // leaveOpen keeps the streams open; an empty document writes nothing.
        var open = new List<TrackingStream>();
        Assert.Equal(3, registry.EncodePages(document, DocumentFormat.Png, i => Track(open, i), leaveOpen: true));
        var openAsync = new List<TrackingStream>();
        Assert.Equal(3, await registry.EncodePagesAsync(document, DocumentFormat.Png, i => Track(openAsync, i), leaveOpen: true));
        Assert.All(open.Concat(openAsync), o => Assert.Equal(0, o.DisposeCalls + o.DisposeAsyncCalls));
        AssertPages(openAsync, (3, 2), (1, 4), (5, 1));
        using var empty = new Document([]);
        Assert.Equal(0, registry.EncodePages(empty, DocumentFormat.Png, _ => throw new InvalidOperationException("not called")));
    }

    [Fact]
    public async Task EncodePages_Validates_Its_Arguments_Up_Front()
    {
        CodecRegistry registry = new CodecRegistry().Register(new LazyRawCodec(DocumentFormat.Png, "PNGX"))
            .Register(new LazyRawCodec(DocumentFormat.Bmp, "BMPX", canEncode: false));
        using Document document = Pages(DocumentFormat.Tiff, (2, 2));
        int calls = 0;
        Stream Factory(int _)
        {
            calls++;
            return new MemoryStream();
        }

        Assert.Throws<ArgumentNullException>(() => registry.EncodePages(null!, DocumentFormat.Png, Factory));
        Assert.Throws<ArgumentNullException>(() => registry.EncodePages(document, DocumentFormat.Png, null!));
        Assert.Throws<NotSupportedException>(() => registry.EncodePages(document, DocumentFormat.Jpeg, Factory));
        Assert.Throws<NotSupportedException>(() => registry.EncodePages(document, DocumentFormat.Bmp, Factory));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.EncodePagesAsync(null!, DocumentFormat.Png, Factory));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.EncodePagesAsync(document, DocumentFormat.Png, null!));
        await Assert.ThrowsAsync<NotSupportedException>(() => registry.EncodePagesAsync(document, DocumentFormat.Jpeg, Factory));
        Assert.Equal(0, calls);

        Assert.Throws<InvalidOperationException>(() => registry.EncodePages(document, DocumentFormat.Png, _ => null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.EncodePagesAsync(document, DocumentFormat.Png, _ => null!));
    }

    [Fact]
    public async Task A_Failing_Page_Stops_The_Run_And_Its_Stream_Is_Still_Disposed()
    {
        var target = new LazyRawCodec(DocumentFormat.Png, "PNGX") { FailOnWidth = 7 };
        CodecRegistry registry = new CodecRegistry().Register(target);
        using Document document = Pages(DocumentFormat.Tiff, (2, 2), (7, 1), (3, 3));

        var outputs = new List<TrackingStream>();
        Assert.Throws<InvalidOperationException>(() => registry.EncodePages(document, DocumentFormat.Png, i => Track(outputs, i)));
        Assert.Equal(2, outputs.Count);
        Assert.All(outputs, o => Assert.Equal(1, o.DisposeCalls));
        AssertPages(outputs[..1], (2, 2));

        var asyncOutputs = new List<TrackingStream>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.EncodePagesAsync(document, DocumentFormat.Png, i => Track(asyncOutputs, i)));
        Assert.Equal(2, asyncOutputs.Count);
        Assert.All(asyncOutputs, o => Assert.Equal(1, o.DisposeAsyncCalls));

        // With leaveOpen the failing page's stream stays open too.
        var open = new List<TrackingStream>();
        Assert.Throws<InvalidOperationException>(() => registry.EncodePages(document, DocumentFormat.Png, i => Track(open, i), leaveOpen: true));
        Assert.All(open, o => Assert.Equal(0, o.DisposeCalls));
    }

    [Fact]
    public async Task EncodePagesAsync_Honours_Cancellation_Between_And_Within_Pages()
    {
        CodecRegistry registry = new CodecRegistry().Register(new LazyRawCodec(DocumentFormat.Png, "PNGX"));
        using Document document = Pages(DocumentFormat.Tiff, (2, 2), (3, 3), (4, 4));

        using var cts = new CancellationTokenSource();
        var outputs = new List<TrackingStream>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.EncodePagesAsync(
            document,
            DocumentFormat.Png,
            i =>
            {
                if (i == 1)
                {
                    cts.Cancel(); // the codec sees the cancelled token while writing this page
                }

                return Track(outputs, i);
            },
            cancellationToken: cts.Token));
        Assert.Equal(2, outputs.Count);
        Assert.All(outputs, o => Assert.Equal(1, o.DisposeAsyncCalls));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.EncodePagesAsync(document, DocumentFormat.Png, _ => throw new InvalidOperationException("not called"), cancellationToken: cts.Token));
    }

    [Fact]
    public async Task ConvertPages_Decodes_Once_And_Releases_The_Source()
    {
        var source = new LazyRawCodec(DocumentFormat.Tiff, "TIFX");
        var target = new LazyRawCodec(DocumentFormat.Png, "PNGX");
        CodecRegistry registry = new CodecRegistry().Register(source).Register(target);
        byte[] input = source.Serialize((2, 3), (4, 1));

        var outputs = new List<TrackingStream>();
        Assert.Equal(2, registry.ConvertPages(new MemoryStream(input), DocumentFormat.Png, i => Track(outputs, i)));
        AssertPages(outputs, (2, 3), (4, 1));
        Assert.True(source.LastResource!.Disposed, "the decoded document is disposed after the conversion");

        var asyncOutputs = new List<TrackingStream>();
        Assert.Equal(2, await registry.ConvertPagesAsync(new MemoryStream(input), DocumentFormat.Png, i => Track(asyncOutputs, i)));
        AssertPages(asyncOutputs, (2, 3), (4, 1));
        Assert.True(source.LastResource!.Disposed);

        // The target is checked before the input is read.
        var unread = new MemoryStream(input);
        Assert.Throws<NotSupportedException>(() => registry.ConvertPages(unread, DocumentFormat.Jpeg, _ => new MemoryStream()));
        await Assert.ThrowsAsync<NotSupportedException>(() => registry.ConvertPagesAsync(unread, DocumentFormat.Jpeg, _ => new MemoryStream()));
        Assert.Equal(0, unread.Position);
        Assert.Throws<ArgumentNullException>(() => registry.ConvertPages(null!, DocumentFormat.Png, _ => new MemoryStream()));
        Assert.Throws<ArgumentNullException>(() => registry.ConvertPages(unread, DocumentFormat.Png, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.ConvertPagesAsync(null!, DocumentFormat.Png, _ => new MemoryStream()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.ConvertPagesAsync(unread, DocumentFormat.Png, null!));

        // A failure while encoding still releases the decoded document.
        target.FailOnWidth = 4;
        Assert.Throws<InvalidOperationException>(() => registry.ConvertPages(new MemoryStream(input), DocumentFormat.Png, _ => new MemoryStream()));
        Assert.True(source.LastResource!.Disposed);
    }

    [Fact]
    public async Task ConvertPages_Rejects_A_Page_Output_That_Is_The_Input_Without_Writing_Or_Disposing_It()
    {
        var source = new LazyRawCodec(DocumentFormat.Tiff, "TIFX");
        CodecRegistry registry = new CodecRegistry().Register(source).Register(new LazyRawCodec(DocumentFormat.Png, "PNGX"));
        byte[] data = source.Serialize((2, 3), (4, 1));
        var input = new TrackingStream();
        input.Write(data);
        int writesBefore = input.SyncWrites;

        foreach (bool leaveOpen in new[] { false, true })
        {
            input.Position = 0;
            var ex = Assert.Throws<ArgumentException>(() => registry.ConvertPages(input, DocumentFormat.Png, _ => input, leaveOpen: leaveOpen));
            Assert.Equal("pageOutputFactory", ex.ParamName);

            input.Position = 0;
            var asyncEx = await Assert.ThrowsAsync<ArgumentException>(
                () => registry.ConvertPagesAsync(input, DocumentFormat.Png, _ => input, leaveOpen: leaveOpen));
            Assert.Equal("pageOutputFactory", asyncEx.ParamName);
        }

        Assert.Equal(writesBefore, input.SyncWrites);
        Assert.Equal(data, input.ToArray());
        Assert.Equal(0, input.DisposeCalls + input.DisposeAsyncCalls);
        Assert.True(input.CanRead && input.CanWrite, "the input stays open");
        Assert.True(source.LastResource!.Disposed, "the decoded document is still released");

        // A later page aliasing the input fails too, after the earlier pages were written to their own streams.
        var outputs = new List<TrackingStream>();
        input.Position = 0;
        Assert.Throws<ArgumentException>(() => registry.ConvertPages(input, DocumentFormat.Png, i => i == 0 ? Track(outputs, i) : input));
        AssertPages(outputs, (2, 3));
        Assert.Equal(data, input.ToArray());
        Assert.Equal(0, input.DisposeCalls);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Rotate

    [Theory]
    [InlineData(RotationAngle.None)]
    [InlineData(RotationAngle.Clockwise90)]
    [InlineData(RotationAngle.Clockwise180)]
    [InlineData(RotationAngle.Clockwise270)]
    public async Task Rotate_Writes_The_Source_Format_With_Every_Lazy_Page_Rotated(RotationAngle angle)
    {
        var tiff = new LazyRawCodec(DocumentFormat.Tiff, "TIFX");
        var png = new LazyRawCodec(DocumentFormat.Png, "PNGX");
        CodecRegistry registry = new CodecRegistry().Register(png).Register(tiff);
        (int, int)[] sizes = [(2, 3), (4, 1)];
        byte[] input = tiff.Serialize(sizes);
        RasterImage[] expected = [.. sizes.Select(s => LazyRawCodec.PagePixels(s.Item1, s.Item2).Rotate(angle))];

        using var output = new MemoryStream();
        registry.Rotate(new MemoryStream(input), output, angle);
        AssertRaw(tiff, output.ToArray(), expected);
        Assert.True(tiff.LastResource!.Disposed, "the source document is released after encoding");
        Assert.Empty(png.EncodedPageCounts);

        using var asyncOutput = new MemoryStream();
        await registry.RotateAsync(new MemoryStream(input), asyncOutput, angle);
        AssertRaw(tiff, asyncOutput.ToArray(), expected);
        Assert.True(tiff.LastResource!.Disposed);

        // RotatePage rotates only the given page.
        RasterImage[] second = [LazyRawCodec.PagePixels(2, 3), expected[1]];
        using var pageOutput = new MemoryStream();
        registry.RotatePage(new MemoryStream(input), pageOutput, 1, angle);
        AssertRaw(tiff, pageOutput.ToArray(), second);
        using var asyncPageOutput = new MemoryStream();
        await registry.RotatePageAsync(new MemoryStream(input), asyncPageOutput, 1, angle);
        AssertRaw(tiff, asyncPageOutput.ToArray(), second);
    }

    [Fact]
    public async Task Rotate_Validates_Before_Reading_And_Rejects_Formats_That_Cannot_Be_Written()
    {
        var readOnly = new LazyRawCodec(DocumentFormat.Tiff, "TIFX", canEncode: false);
        CodecRegistry registry = new CodecRegistry().Register(readOnly);
        byte[] input = readOnly.Serialize((2, 2));
        var stream = new MemoryStream(input);
        var output = new MemoryStream();

        Assert.Throws<ArgumentNullException>(() => registry.Rotate(null!, output, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentNullException>(() => registry.Rotate(stream, null!, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentException>(() => registry.Rotate(stream, stream, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.Rotate(stream, output, (RotationAngle)91));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.RotatePage(stream, output, -1, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.RotatePage(stream, output, 0, (RotationAngle)91));
        Assert.Throws<ArgumentException>(() => registry.RotatePage(stream, stream, 0, RotationAngle.Clockwise90));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.RotateAsync(null!, output, RotationAngle.Clockwise90));
        await Assert.ThrowsAsync<ArgumentException>(() => registry.RotateAsync(stream, stream, RotationAngle.Clockwise90));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => registry.RotateAsync(stream, output, (RotationAngle)(-90)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => registry.RotatePageAsync(stream, output, -1, RotationAngle.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => registry.RotatePageAsync(stream, output, 0, (RotationAngle)1));
        await Assert.ThrowsAsync<ArgumentException>(() => registry.RotatePageAsync(stream, stream, 0, RotationAngle.Clockwise90));
        Assert.Equal(0, stream.Position);
        Assert.Null(readOnly.LastResource);

        // The source format has no encoder: nothing is written and the decoded document is released.
        Assert.Throws<NotSupportedException>(() => registry.Rotate(stream, output, RotationAngle.Clockwise90));
        Assert.True(readOnly.LastResource!.Disposed);
        await Assert.ThrowsAsync<NotSupportedException>(() => registry.RotateAsync(new MemoryStream(input), output, RotationAngle.Clockwise90));
        Assert.Equal(0, output.Length);

        // A read-only destination fails before a single byte of the input is read.
        var tracked = new ReadTrackingStream(input);
        var readOnlyOutput = new MemoryStream(new byte[16], writable: false);
        CodecRegistry rotatable = new CodecRegistry().Register(new LazyRawCodec(DocumentFormat.Tiff, "TIFX"));
        Assert.Equal("output", Assert.Throws<ArgumentException>(() => rotatable.Rotate(tracked, readOnlyOutput, RotationAngle.Clockwise90)).ParamName);
        Assert.Throws<ArgumentException>(() => rotatable.RotatePage(tracked, readOnlyOutput, 0, RotationAngle.Clockwise90));
        await Assert.ThrowsAsync<ArgumentException>(() => rotatable.RotateAsync(tracked, readOnlyOutput, RotationAngle.Clockwise90));
        await Assert.ThrowsAsync<ArgumentException>(() => rotatable.RotatePageAsync(tracked, readOnlyOutput, 0, RotationAngle.Clockwise90));
        Assert.Equal(0, tracked.BytesRead);
        Assert.Equal(0, tracked.Position);

        // A page index past the end is found once the document is decoded.
        CodecRegistry writable = new CodecRegistry().Register(new LazyRawCodec(DocumentFormat.Tiff, "TIFX"));
        Assert.Throws<ArgumentOutOfRangeException>(() => writable.RotatePage(new MemoryStream(input), output, 1, RotationAngle.Clockwise90));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writable.RotatePageAsync(new MemoryStream(input), output, 1, RotationAngle.Clockwise90));
    }

    // ---------------------------------------------------------------------------------------------------------

    private static Document Pages(DocumentFormat format, params (int Width, int Height)[] sizes) =>
        new(sizes.Select(s => DocumentPage.FromRaster(LazyRawCodec.PagePixels(s.Width, s.Height))), format);

    private static TrackingStream Track(List<TrackingStream> outputs, int index)
    {
        Assert.Equal(outputs.Count, index);
        var stream = new TrackingStream();
        outputs.Add(stream);
        return stream;
    }

    /// <summary>Asserts that each output holds one page of the given size with the stub's pixels.</summary>
    private static void AssertPages(IReadOnlyList<TrackingStream> outputs, params (int Width, int Height)[] sizes)
    {
        Assert.Equal(sizes.Length, outputs.Count);
        for (int i = 0; i < sizes.Length; i++)
        {
            AssertRaw(new LazyRawCodec(DocumentFormat.Png, "PNGX"), outputs[i].ToArray(), [LazyRawCodec.PagePixels(sizes[i].Width, sizes[i].Height)]);
        }
    }

    private static void AssertRaw(LazyRawCodec codec, byte[] data, RasterImage[] expected)
    {
        Assert.True(data.AsSpan().StartsWith(codec.Magic), "written by the expected codec");
        using Document document = codec.Decode(new MemoryStream(data));
        Assert.Equal(expected.Length, document.PageCount);
        for (int i = 0; i < expected.Length; i++)
        {
            RasterImage page = document.Pages[i].RenderToRaster();
            Assert.Equal((expected[i].Width, expected[i].Height), (page.Width, page.Height));
            Assert.True(expected[i].ReadOnlyData.SequenceEqual(page.ReadOnlyData), $"page {i} pixels");
        }
    }

    /// <summary>
    /// A stub multi-page codec: <c>magic, page count, (width, height, gray pixels)*</c>. Decoded pages are lazy and fail
    /// with <see cref="ObjectDisposedException"/> once the document's backing resource is disposed, like TIFF and PDF.
    /// </summary>
    private sealed class LazyRawCodec(DocumentFormat format, string magic, bool canEncode = true) : IFormatCodec
    {
        public byte[] Magic { get; } = System.Text.Encoding.ASCII.GetBytes(magic);

        public DocumentFormat Format => format;

        public IReadOnlyList<string> FileExtensions { get; } = ["." + magic.ToLowerInvariant()];

        public bool CanEncode => canEncode;

        public int FailOnWidth { get; set; } = -1;

        public Resource? LastResource { get; private set; }

        public List<DocumentFormat> EncodedSourceFormats { get; } = [];

        public List<int> EncodedPageCounts { get; } = [];

        public static RasterImage PagePixels(int width, int height)
        {
            var image = new RasterImage(width, height, PixelFormat.Gray8);
            for (int i = 0; i < width * height; i++)
            {
                image.Data[i] = (byte)((i * 37) + width);
            }

            return image;
        }

        public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith(Magic);

        public byte[] Serialize(params (int Width, int Height)[] sizes) =>
            Write(sizes.Select(s => PagePixels(s.Width, s.Height)).ToList());

        public Document Decode(Stream input, DecodeOptions? options = null)
        {
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            byte[] data = copy.ToArray();
            int pageCount = data[Magic.Length];
            int position = Magic.Length + 1;
            var resource = new Resource();
            var pages = new List<DocumentPage>();
            for (int p = 0; p < pageCount; p++)
            {
                int width = data[position];
                int height = data[position + 1];
                byte[] pixels = data.AsSpan(position + 2, width * height).ToArray();
                position += 2 + (width * height);
                pages.Add(DocumentPage.FromVector(width, height, _ =>
                {
                    ObjectDisposedException.ThrowIf(resource.Disposed, typeof(Document));
                    return new RasterImage(width, height, PixelFormat.Gray8, pixels);
                }));
            }

            LastResource = resource;
            return new Document(pages, Format, resource);
        }

        public void Encode(Document document, Stream output, EncodeOptions? options = null) =>
            output.Write(Render(document));

        public async ValueTask EncodeAsync(Document document, Stream output, EncodeOptions? options = null, CancellationToken cancellationToken = default)
        {
            byte[] data = Render(document);
            await output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }

        private byte[] Render(Document document)
        {
            EncodedSourceFormats.Add(document.SourceFormat);
            EncodedPageCounts.Add(document.PageCount);
            var rasters = new List<RasterImage>();
            foreach (DocumentPage page in document.Pages)
            {
                RasterImage raster = page.RenderToRaster(72);
                if (raster.Width == FailOnWidth)
                {
                    throw new InvalidOperationException("encoding failed");
                }

                rasters.Add(raster);
            }

            return Write(rasters);
        }

        private byte[] Write(List<RasterImage> pages)
        {
            var bytes = new List<byte>(Magic) { (byte)pages.Count };
            foreach (RasterImage page in pages)
            {
                bytes.Add((byte)page.Width);
                bytes.Add((byte)page.Height);
                bytes.AddRange(page.ReadOnlyData.ToArray());
            }

            return [.. bytes];
        }
    }

    private sealed class Resource : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    /// <summary>A memory stream that counts the bytes read from it.</summary>
    private sealed class ReadTrackingStream(byte[] data) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Count(base.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(base.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override int ReadByte()
        {
            int value = base.ReadByte();
            BytesRead += value >= 0 ? 1 : 0;
            return value;
        }

        private int Count(int read)
        {
            BytesRead += read;
            return read;
        }
    }

    /// <summary>A memory stream that counts synchronous writes and how it was disposed.</summary>
    private sealed class TrackingStream : MemoryStream
    {
        private bool _inAsyncWrite;

        public int DisposeCalls { get; private set; }

        public int DisposeAsyncCalls { get; private set; }

        public int SyncWrites { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            SyncWrites += _inAsyncWrite ? 0 : 1;
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            SyncWrites += _inAsyncWrite ? 0 : 1;
            base.Write(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _inAsyncWrite = true; // MemoryStream completes asynchronous writes through its synchronous Write
            try
            {
                await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _inAsyncWrite = false;
            }
        }

        public override async ValueTask DisposeAsync()
        {
            DisposeAsyncCalls++;
            DisposeCalls--; // MemoryStream.DisposeAsync calls Dispose(); count it as asynchronous only
            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCalls++;
            }

            base.Dispose(disposing);
        }
    }
}
