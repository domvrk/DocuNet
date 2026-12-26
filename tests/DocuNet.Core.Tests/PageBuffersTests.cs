using System.Runtime.CompilerServices;
using DocuNet.Core.Documents;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>When <see cref="PageBuffers"/> hands out a buffer again, and when it must not.</summary>
public sealed class PageBuffersTests
{
    private const int Size = 100_000;

    [Fact]
    public void A_Returned_Buffer_Is_Used_Again_For_The_Same_Length()
    {
        PageBuffers buffers = Opened();
        byte[] first = AllocateAndReturn(buffers, Size);

        using PageBuffers.Loan loan = buffers.Lend();
        Assert.NotSame(first, PageBuffers.Allocate(Size + 1));
        Assert.Same(first, PageBuffers.Allocate(Size));
        Assert.NotSame(first, PageBuffers.Allocate(Size));
    }

    [Fact]
    public void Without_A_Loan_Buffers_Belong_To_The_Caller()
    {
        PageBuffers buffers = Opened();
        byte[] free = AllocateAndReturn(buffers, Size);

        byte[] own = PageBuffers.Allocate(Size);
        PageBuffers.Release(own);

        Assert.NotSame(free, own);
        Assert.Equal(Size, buffers.FreeBytes);
    }

    [Fact]
    public void A_Loan_Is_For_One_Thread()
    {
        PageBuffers buffers = Opened();
        byte[] free = AllocateAndReturn(buffers, Size);
        using PageBuffers.Loan loan = buffers.Lend();

        byte[]? other = null;
        var thread = new Thread(() => other = PageBuffers.Allocate(Size));
        thread.Start();
        thread.Join();

        Assert.NotSame(free, other);
        Assert.Same(free, PageBuffers.Allocate(Size));
    }

    [Fact]
    public void Buffers_Not_Returned_Are_Not_Used_Again()
    {
        PageBuffers buffers = Opened();
        using (buffers.Lend())
        {
            PageBuffers.Allocate(Size);
        }

        Assert.Equal(0, buffers.FreeBytes);
    }

    [Fact]
    public void A_Buffer_Released_Early_Is_Free_For_The_Same_Page_And_Returned_Once()
    {
        PageBuffers buffers = Opened();
        using PageBuffers.Loan loan = buffers.Lend();
        byte[] buffer = PageBuffers.Allocate(Size);
        PageBuffers.Release(buffer);
        PageBuffers.Release(buffer);
        Assert.Equal(Size, buffers.FreeBytes);

        Assert.Same(buffer, PageBuffers.Allocate(Size));
        loan.Return();
        Assert.Equal(Size, buffers.FreeBytes);
    }

    [Fact]
    public void Small_Buffers_Are_Not_Kept()
    {
        PageBuffers buffers = Opened();
        AllocateAndReturn(buffers, 1000);
        Assert.Equal(0, buffers.FreeBytes);
    }

    [Fact]
    public void Free_And_Lent_Buffers_Stay_Within_The_Limit()
    {
        PageBuffers buffers = Opened(maxBytes: 3 * Size);
        AllocateAndReturn(buffers, Size, Size, Size, Size);
        Assert.Equal(3 * Size, buffers.FreeBytes);

        // Another size: the buffers that were not needed for the longest time go.
        using PageBuffers.Loan loan = buffers.Lend();
        PageBuffers.Allocate(Size + 1);
        Assert.Equal(Size, buffers.FreeBytes);
    }

    [Fact]
    public void One_Buffer_Is_Kept_Whatever_Its_Size()
    {
        PageBuffers buffers = Opened(maxBytes: 1);
        AllocateAndReturn(buffers, Size, Size);
        Assert.Equal(Size, buffers.FreeBytes);
    }

    [Fact]
    public void After_The_Last_User_The_Buffers_Can_Be_Collected()
    {
        PageBuffers buffers = Opened();
        buffers.Open();
        WeakReference buffer = AllocateWeakly(buffers);
        buffers.Close();
        Assert.Equal(Size, buffers.FreeBytes);

        buffers.Close();

        Assert.Equal(0, buffers.FreeBytes);
        GC.GetTotalMemory(forceFullCollection: true);
        Assert.False(buffer.IsAlive);
        AllocateAndReturn(buffers, Size); // a page that ends after the last user leaves nothing
        Assert.Equal(0, buffers.FreeBytes);
    }

    [Fact]
    public void The_Next_User_Gets_The_Buffers_That_Were_Not_Collected()
    {
        // A garbage collection between the two users takes the buffers, so this may need another try.
        PageBuffers buffers = new(long.MaxValue);
        Assert.Contains(Enumerable.Range(0, 100), _ =>
        {
            buffers.Open();
            AllocateAndReturn(buffers, Size);
            buffers.Close();
            buffers.Open();
            long free = buffers.FreeBytes;
            buffers.Close();
            return free == Size;
        });
    }

    private static PageBuffers Opened(long maxBytes = long.MaxValue)
    {
        var buffers = new PageBuffers(maxBytes);
        buffers.Open();
        return buffers;
    }

    /// <summary>Borrows buffers of these lengths at once and gives them back. Returns the first.</summary>
    private static byte[] AllocateAndReturn(PageBuffers buffers, params int[] lengths)
    {
        using PageBuffers.Loan loan = buffers.Lend();
        byte[][] borrowed = [.. lengths.Select(PageBuffers.Allocate)];
        loan.Return();
        return borrowed[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AllocateWeakly(PageBuffers buffers) => new(AllocateAndReturn(buffers, Size));
}
