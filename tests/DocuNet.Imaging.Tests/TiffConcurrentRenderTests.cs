using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>Rendering the pages of one TIFF document on several threads, and disposing it meanwhile.</summary>
public sealed class TiffConcurrentRenderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static TheoryData<TiffCompression> Compressions => [.. Enum.GetValues<TiffCompression>()];

    [Theory]
    [MemberData(nameof(Compressions))]
    public void Pages_Rendered_On_Several_Threads_Equal_Those_Rendered_One_By_One(TiffCompression compression)
    {
        byte[] tiff = Encode(compression, pages: 12, width: 211, height: 150);
        byte[][] expected;
        using (Document document = Open(new MemoryStream(tiff)))
        {
            expected = [.. document.Pages.Select(Render)];
        }

        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, tiff);
            foreach (Func<Stream> open in new Func<Stream>[] { () => new MemoryStream(tiff), () => File.OpenRead(path), () => new HookStream(tiff), () => new HookStream(tiff) { Seekable = false } })
            {
                using Stream input = open();
                using Document document = Open(input);
                Parallel.For(0, 60, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
                    Assert.Equal(expected[i % expected.Length], Render(document.Pages[i % expected.Length])));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_Page_Is_Read_While_Another_Is_Being_Rendered()
    {
        // Both threads render their page again and again until a read for one falls between the first and the last read of
        // a render of the other. While one lock covered whole renders that could never happen.
        // Strips of 64 KiB bypass the read-ahead window, so that every render issues the same number of reads.
        byte[] tiff = TiffTestWriter.Write(
            false, StripedGrayPage(width: 512, height: 1024, rowsPerStrip: 128), StripedGrayPage(width: 512, height: 1024, rowsPerStrip: 128));
        int split = tiff.Length / 2;
        bool interleaved = false;
        int lastPage = -1, readsInARow = 0, readsPerRender = 0;
        using var input = new HookStream(tiff);
        using Document document = Open(input);
        input.OnRead = (position, _) =>
        {
            int page = position < split ? 0 : 1;
            if (page != lastPage && lastPage >= 0 && readsPerRender > 0 && readsInARow % readsPerRender != 0)
            {
                Volatile.Write(ref interleaved, true);
            }

            readsInARow = page == lastPage ? readsInARow + 1 : 1;
            lastPage = page;
        };

        Render(document.Pages[0]);
        readsPerRender = readsInARow;
        Assert.True(readsPerRender > 1, "a render of one read cannot be interrupted");
        lastPage = -1;

        using var stop = new CancellationTokenSource(Timeout);
        await Task.WhenAll(document.Pages.Select(page => Task.Factory.StartNew(
            () =>
            {
                while (!Volatile.Read(ref interleaved) && !stop.IsCancellationRequested)
                {
                    Render(page);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));
        Assert.True(interleaved, "one render always finished before the other read anything");
    }

    [Fact]
    public async Task Dispose_Waits_For_Every_Running_Render_And_Later_Renders_Fail()
    {
        byte[] tiff = Encode(TiffCompression.Lzw, pages: 3, width: 1000, height: 500); // more than Open reads
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var input = new HookStream(tiff);
        Document document = Open(input);
        byte[][] expected = RenderAll(tiff);

        input.OnRead = (_, _) =>
        {
            blocked.Set();
            release.Wait(Timeout);
        };
        Task<byte[]>[] renders = [.. document.Pages.Select(page => Start(() => Render(page)))];
        Assert.True(await Start(() => blocked.Wait(Timeout)), "no render reached the stream");
        Task dispose = StartDispose(document);
        await Task.Delay(100);
        Assert.False(dispose.IsCompleted, "Dispose returned while a page was being rendered");

        release.Set();
        await dispose.WaitAsync(Timeout);
        input.OnRead = (_, _) => throw new InvalidOperationException("the input was read after Dispose returned");
        for (int i = 0; i < renders.Length; i++)
        {
            // A render that had not begun when Dispose was called fails; one that had is completed.
            Task<byte[]> render = renders[i];
            await Task.WhenAny(render).WaitAsync(Timeout);
            if (render.IsFaulted)
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() => render);
            }
            else
            {
                Assert.Equal(expected[i], await render);
            }
        }

        Assert.Contains(renders, render => render.IsCompletedSuccessfully);
        Assert.All(document.Pages, page => Assert.Throws<ObjectDisposedException>(() => Render(page)));
    }

    [Fact]
    public async Task Failed_And_Cancelled_Renders_Neither_Disturb_Others_Nor_Hold_Up_Dispose()
    {
        // Strips of 64 KiB bypass the read-ahead window: every render of page 1 reaches the broken part of the stream.
        byte[] tiff = TiffTestWriter.Write(false, [.. Enumerable.Range(1, 4).Select(p => StripedGrayPage(width: 512, height: 256, rowsPerStrip: 128, gray: p))]);
        int page1 = tiff.Length / 4;
        using var input = new HookStream(tiff);
        Document document = Open(input);
        byte[][] expected = [.. document.Pages.Select(Render)];

        input.OnRead = (position, _) =>
        {
            if (position >= page1 && position < 2 * page1)
            {
                throw new IOException("broken disk");
            }
        };
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        Parallel.For(0, 80, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            DocumentPage page = document.Pages[i % 4];
            switch (i % 4)
            {
                case 1:
                    Assert.Equal("broken disk", Assert.Throws<IOException>(() => Render(page)).Message);
                    break;
                case 2:
                    Assert.Throws<OperationCanceledException>(() => page.RenderToRaster(72, cancelled.Token));
                    break;
                default:
                    Assert.Equal(expected[i % 4], Render(page));
                    break;
            }
        });

        input.OnRead = null;
        Assert.Equal(expected[1], Render(document.Pages[1]));
        Assert.Equal(expected[2], Render(document.Pages[2]));
        await StartDispose(document).WaitAsync(Timeout);
    }

    [Fact]
    public async Task An_Input_That_Disposes_The_Document_While_It_Is_Read_Is_Not_Read_Again()
    {
        // Strips of 64 KiB bypass the read-ahead window: the render needs several reads.
        byte[] tiff = TiffTestWriter.Write(false, StripedGrayPage(width: 512, height: 1024, rowsPerStrip: 128));
        using var input = new HookStream(tiff);
        Document document = Open(input);
        int reads = 0;
        input.OnRead = (_, _) =>
        {
            reads++;
            document.Dispose();
            document.Dispose();
        };

        await Assert.ThrowsAsync<ObjectDisposedException>(() => Start(() => Render(document.Pages[0])).WaitAsync(Timeout));
        Assert.Equal(1, reads);
        Assert.Throws<ObjectDisposedException>(() => Render(document.Pages[0]));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task An_Input_That_Disposes_The_Document_During_A_Short_Read_Is_Not_Asked_For_The_Rest()
    {
        byte[] tiff = TiffTestWriter.Write(false, StripedGrayPage(width: 512, height: 1024, rowsPerStrip: 128));
        using var input = new HookStream(tiff);
        Document document = Open(input);
        byte[] expected = Render(document.Pages[0]);
        input.MaxBytesPerRead = 1000;
        Assert.Equal(expected, Render(document.Pages[0]));

        int readsSinceDispose = 0;
        bool disposed = false;
        input.OnRead = (_, count) =>
        {
            if (disposed)
            {
                readsSinceDispose++;
            }
            else if (count == 64 * 1024) // the first part of a strip, after the reads of the strip tables
            {
                document.Dispose();
                disposed = true;
            }
        };
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Start(() => Render(document.Pages[0])).WaitAsync(Timeout));
        Assert.True(disposed, "no strip was read");
        Assert.Equal(0, readsSinceDispose);
    }

    [Fact]
    public async Task Dispose_Waits_For_A_Render_Whose_Input_Already_Disposed_The_Document()
    {
        byte[] tiff = TiffTestWriter.Write(false, StripedGrayPage(width: 512, height: 1024, rowsPerStrip: 128));
        using var disposedByInput = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var input = new HookStream(tiff);
        Document document = Open(input);
        int reads = 0;
        input.OnRead = (_, _) =>
        {
            Interlocked.Increment(ref reads);
            document.Dispose();
            disposedByInput.Set();
            release.Wait(Timeout);
        };

        Task<byte[]> render = Start(() => Render(document.Pages[0]));
        Assert.True(await Start(() => disposedByInput.Wait(Timeout)), "the input could not dispose the document");
        Task dispose = StartDispose(document);
        await Task.Delay(100);
        Assert.False(dispose.IsCompleted, "Dispose returned while the input was being read");

        release.Set();
        await dispose.WaitAsync(Timeout);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => render.WaitAsync(Timeout));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task An_Input_That_Disposes_The_Document_While_Another_Dispose_Waits_Does_Not_Deadlock()
    {
        byte[] tiff = TiffTestWriter.Write(false, StripedGrayPage(width: 512, height: 1024, rowsPerStrip: 128));
        using var reading = new ManualResetEventSlim();
        using var disposeNow = new ManualResetEventSlim();
        using var disposedByInput = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var input = new HookStream(tiff);
        Document document = Open(input);
        int reads = 0;
        input.OnRead = (_, _) =>
        {
            Interlocked.Increment(ref reads);
            reading.Set();
            disposeNow.Wait(Timeout);
            document.Dispose();
            disposedByInput.Set();
            release.Wait(Timeout);
        };

        Task<byte[]> render = Start(() => Render(document.Pages[0]));
        Assert.True(await Start(() => reading.Wait(Timeout)), "the render did not reach the stream");
        Task dispose = StartDispose(document);

        await Task.Delay(100);
        Assert.False(dispose.IsCompleted, "Dispose returned while the input was being read");
        disposeNow.Set();
        Assert.True(await Start(() => disposedByInput.Wait(Timeout)), "the input's Dispose waited for the other one");
        Assert.False(dispose.IsCompleted, "Dispose returned while the input was being read");

        release.Set();
        await dispose.WaitAsync(Timeout);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => render.WaitAsync(Timeout));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task A_Render_Started_By_The_Input_While_Another_Reads_It_Does_Not_Disturb_It()
    {
        // The reads of both renders happen on one thread, one inside the other: only separate buffers keep them apart.
        byte[] tiff = Encode(TiffCompression.Lzw, pages: 2, width: 1000, height: 500); // more than Open reads
        using var input = new HookStream(tiff);
        using Document document = Open(input);
        byte[][] expected = RenderAll(tiff);

        byte[]? inner = null;
        input.OnRead = (position, _) =>
        {
            input.OnRead = null;
            inner = Render(document.Pages[1]);
            input.Position = position;
        };
        Assert.Equal(expected[0], await Start(() => Render(document.Pages[0])).WaitAsync(Timeout));
        Assert.Equal(expected[1], inner);
    }

    [Fact]
    public void Small_Strips_Rendered_On_Several_Threads_Do_Not_Multiply_The_Bytes_Read()
    {
        // 2 KiB strips are read 64 KiB at a time. No thread may make the others read theirs again.
        const int width = 256, height = 2048, pages = 4;
        byte[] tiff = TiffTestWriter.Write(false, [.. Enumerable.Range(0, pages).Select(_ => StripedGrayPage(width, height, rowsPerStrip: 8))]);
        using var input = new HookStream(tiff);
        using Document document = Open(input);
        long bytesRead = 0;
        input.OnRead = (_, count) => bytesRead += count; // reads never overlap
        Parallel.For(0, pages * 4, new ParallelOptions { MaxDegreeOfParallelism = pages }, i => Render(document.Pages[i % pages]));

        Assert.InRange(bytesRead, 1, 4L * pages * width * height * 3 / 2);
    }

    [Fact]
    public void Renders_One_After_The_Other_Reuse_Their_Buffers()
    {
        byte[] tiff = Encode(TiffCompression.Lzw, pages: 2, width: 300, height: 300);
        using Document document = Open(new MemoryStream(tiff));
        long pixels = Render(document.Pages[0]).Length;
        document.Pages[1].RenderToRaster();

        long before = GC.GetAllocatedBytesForCurrentThread();
        document.Pages[0].RenderToRaster();
        document.Pages[1].RenderToRaster();
        long perPage = (GC.GetAllocatedBytesForCurrentThread() - before) / 2;

        // The 64 KiB window, the LZW table and the compressed strip are not allocated again (the two strip tables are).
        Assert.InRange(perPage, pixels, pixels + (24 * 1024));
    }

    /// <summary>Runs <paramref name="action"/> on a thread of its own, so that blocked ones cannot starve the thread pool.</summary>
    private static Task<T> Start<T>(Func<T> action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task StartDispose(Document document) => Start(() =>
    {
        document.Dispose();
        return true;
    });

    /// <summary>Opens synchronously: DecodeAsync would copy a custom stream instead of reading it in place.</summary>
    private static Document Open(Stream input) => new TiffCodec().Decode(input);

    /// <summary>The pages of <paramref name="tiff"/>, rendered from another stream: a document keeps what it has read.</summary>
    private static byte[][] RenderAll(byte[] tiff)
    {
        using Document document = Open(new MemoryStream(tiff));
        return [.. document.Pages.Select(Render)];
    }

    private static byte[] Render(DocumentPage page) => page.RenderToRaster().ReadOnlyData.ToArray();

    /// <summary>Gray pages, or bilevel ones for the fax schemes, each with noise and a gradient of its own.</summary>
    private static byte[] Encode(TiffCompression compression, int pages, int width, int height)
    {
        var random = new Random(17);
        var list = new List<DocumentPage>();
        for (int p = 0; p < pages; p++)
        {
            byte[] pixels = new byte[width * height];
            random.NextBytes(pixels);
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = (byte)((i / 7 * (p + 1)) + (pixels[i] & 3));
            }

            list.Add(DocumentPage.FromRaster(new RasterImage(width, height, PixelFormat.Gray8, pixels)));
        }

        using var document = new Document(list);
        using var output = new MemoryStream();
        new TiffCodec(compression: compression).Encode(document, output);
        return output.ToArray();
    }

    private static TiffTestPage StripedGrayPage(int width, int height, int rowsPerStrip, int gray = 0)
    {
        const ushort Short = 3, Long = 4;
        byte[] strip = new byte[width * rowsPerStrip];
        Array.Fill(strip, (byte)gray);
        return new TiffTestPage { Strips = [.. Enumerable.Repeat(strip, height / rowsPerStrip)] }
            .Field(256, Long, (uint)width)
            .Field(257, Long, (uint)height)
            .Field(258, Short, 8)
            .Field(259, Short, 1)
            .Field(262, Short, 1)
            .Field(278, Long, (uint)rowsPerStrip);
    }

    /// <summary>A stream over an array that reports each read (its position and length) before serving it.</summary>
    private sealed class HookStream(byte[] data) : Stream
    {
        public Action<long, int>? OnRead { get; set; }

        public bool Seekable { get; init; } = true;

        public int MaxBytesPerRead { get; set; } = int.MaxValue;

        public override bool CanRead => true;
        public override bool CanSeek => Seekable;
        public override bool CanWrite => false;
        public override long Length => Seekable ? data.Length : throw new NotSupportedException();
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            OnRead?.Invoke(Position, buffer.Length);
            int n = (int)Math.Clamp(data.Length - Position, 0, Math.Min(buffer.Length, MaxBytesPerRead));
            data.AsSpan((int)Position, n).CopyTo(buffer);
            Position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
