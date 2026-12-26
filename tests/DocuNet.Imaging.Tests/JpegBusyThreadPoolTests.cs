using System.Runtime.CompilerServices;
using DocuNet.Core.Codecs;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Runs alone, because it leaves the thread pool without a free thread.</summary>
[CollectionDefinition(nameof(JpegBusyThreadPoolTests), DisableParallelization = true)]
public sealed class JpegBusyThreadPoolCollection;

/// <summary>Decoding large images while the thread pool does not get to the work queued on it.</summary>
[Collection(nameof(JpegBusyThreadPoolTests))]
public sealed class JpegBusyThreadPoolTests
{
    private const int Width = 2400;
    private const int Height = 2000;
    private const int Decodes = 40;

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(20, false, false)]
    [InlineData(0, true, false)]
    [InlineData(0, false, true)]
    [InlineData(20, false, true)]
    [InlineData(0, true, true)]
    public void Finished_Images_Are_Not_Kept_In_Memory(int restartInterval, bool progressive, bool dedicatedThread)
    {
        var options = new JpegEncoderOptions { RestartInterval = restartInterval, Progressive = progressive };
        byte[] jpeg = Encode(new JpegCodec(encoderOptions: options), Smooth(Width, Height, PixelFormat.Rgb24));
        byte[] expected = DecodeSingle(new JpegCodec(), jpeg).ReadOnlyData.ToArray();

        WithBusyThreadPool(dedicatedThread, () =>
        {
            Decode(jpeg, expected); // fills the array pool
            long pending = ThreadPool.PendingWorkItemCount;
            long memory = GC.GetTotalMemory(forceFullCollection: true);
            WeakReference[] inputs = [.. Enumerable.Range(0, Decodes).Select(_ => Decode(jpeg, expected))];

            long growth = GC.GetTotalMemory(forceFullCollection: true) - memory;
            Assert.DoesNotContain(inputs, i => i.IsAlive);
            Assert.True(growth < Width * Height, $"{growth} bytes are still in use, as much as a sample plane or more.");

            // The requests for help are limited for the whole process, not for each image.
            long queued = ThreadPool.PendingWorkItemCount - pending;
            Assert.True(queued <= Environment.ProcessorCount + 8, $"{queued} work items pile up.");
        });
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 20, false)]
    [InlineData(false, 0, true)]
    [InlineData(true, 0, false)]
    [InlineData(true, 20, false)]
    [InlineData(true, 0, true)]
    public void A_Thread_Outside_The_Pool_Does_Not_Wait_For_It(bool gray, int restartInterval, bool progressive)
    {
        var options = new JpegEncoderOptions { RestartInterval = restartInterval, Progressive = progressive };
        RasterImage image = Smooth(Width, Height, gray ? PixelFormat.Gray8 : PixelFormat.Rgb24);
        byte[] jpeg = Encode(new JpegCodec(encoderOptions: options), image);
        byte[] expected = DecodeSingle(new JpegCodec(), jpeg).ReadOnlyData.ToArray();

        WithBusyThreadPool(dedicatedThread: true, () =>
        {
            Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            Decode(jpeg, expected);
            JpegLargeImageTests.AssertCancelsWhileRunning(token => JpegDecoder.Decode(jpeg, ImageDecodeLimits.Default, token));
        });
    }

    /// <summary>Decodes a copy of the file, and returns a reference to that copy which does not keep it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Decode(byte[] jpeg, byte[] expected)
    {
        byte[] input = [.. jpeg];
        RasterImage image = JpegDecoder.Decode(input, ImageDecodeLimits.Default, CancellationToken.None);
        Assert.True(expected.AsSpan().SequenceEqual(image.ReadOnlyData));
        return new WeakReference(input);
    }

    /// <summary>
    /// Runs a test while all threads of the pool are blocked: on one of them, or on a thread outside the pool, where a loop of
    /// <see cref="Parallel"/> would wait for one of them.
    /// </summary>
    private static void WithBusyThreadPool(bool dedicatedThread, Action test)
    {
        ThreadPool.GetMinThreads(out int minThreads, out int minIoThreads);
        ThreadPool.GetMaxThreads(out int maxThreads, out int maxIoThreads);
        int threads = Math.Max(minThreads, Environment.ProcessorCount) + 2; // the test runner may occupy some
        using var release = new ManualResetEventSlim();
        using var blocked = new CountdownEvent(threads - 1);
        using var exited = new CountdownEvent(threads - 1);
        using var done = new ManualResetEventSlim();
        Exception? failure = null;
        bool finished;
        void Run()
        {
            try
            {
                bool poolIsFree = false;
                ThreadPool.UnsafeQueueUserWorkItem(_ => Volatile.Write(ref poolIsFree, true), null);
                test();
                Assert.False(Volatile.Read(ref poolIsFree), "The thread pool was not busy.");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        try
        {
            Assert.True(ThreadPool.SetMaxThreads(threads, maxIoThreads));
            Assert.True(ThreadPool.SetMinThreads(threads, minIoThreads));
            ThreadPool.UnsafeQueueUserWorkItem(
                _ =>
                {
                    try
                    {
                        for (int i = 1; i < threads; i++)
                        {
                            ThreadPool.UnsafeQueueUserWorkItem(
                                _ =>
                                {
                                    try
                                    {
                                        blocked.Signal();
                                        release.Wait();
                                    }
                                    finally
                                    {
                                        exited.Signal();
                                    }
                                },
                                null);
                        }

                        blocked.Wait(TimeSpan.FromSeconds(1)); // not all of them start when the test runner occupies a thread
                        if (dedicatedThread)
                        {
                            var thread = new Thread(Run) { IsBackground = true };
                            thread.Start();
                            thread.Join(); // which blocks this thread of the pool too
                        }
                        else
                        {
                            Run();
                        }
                    }
                    finally
                    {
                        done.Set();
                    }
                },
                null);
            finished = done.Wait(TimeSpan.FromMinutes(1));
        }
        finally
        {
            release.Set();
            ThreadPool.SetMinThreads(minThreads, minIoThreads);
            ThreadPool.SetMaxThreads(maxThreads, maxIoThreads);
        }

        done.Wait();
        exited.Wait();
        Assert.True(finished, "The decoder waits for the thread pool.");
        Assert.True(failure is null, failure?.ToString());
    }
}
