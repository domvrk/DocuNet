using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Core.Internal;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>How <see cref="Document.Dispose"/> treats the backing resource, also when called from several threads.</summary>
public sealed class DocumentDisposeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Plain_Resource_Is_Disposed_Once_And_Every_Call_Waits_For_It()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var document = new Document([], DocumentFormat.Tiff, new Resource(() =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait(Timeout);
        }));

        Task first = StartDispose(document);
        Assert.True(entered.Wait(Timeout));
        Task second = StartDispose(document);
        await Task.Delay(100);
        Assert.False(second.IsCompleted, "Dispose returned while the resource was being released");

        release.Set();
        await Task.WhenAll(first, second).WaitAsync(Timeout);
        document.Dispose();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Coordinated_Resource_Is_Told_Of_A_Dispose_While_Another_Waits_In_It()
    {
        // The first call waits, as for a render, until the second (which that render makes) has returned.
        using var entered = new ManualResetEventSlim();
        using var secondReturned = new ManualResetEventSlim();
        int calls = 0;
        bool waited = false;
        var document = new Document([], DocumentFormat.Tiff, new CoordinatedResource(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.Set();
                waited = secondReturned.Wait(Timeout);
            }
        }));

        Task first = StartDispose(document);
        Assert.True(entered.Wait(Timeout));
        await StartDispose(document).WaitAsync(TimeSpan.FromSeconds(30));
        secondReturned.Set();
        await first.WaitAsync(Timeout);

        Assert.True(waited);
        document.Dispose();
        Assert.Equal(3, calls);
    }

    private static Task StartDispose(Document document) =>
        Task.Factory.StartNew(document.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private sealed class Resource(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class CoordinatedResource(Action onDispose) : ICoordinatedDisposable
    {
        public void Dispose() => onDispose();
    }
}
