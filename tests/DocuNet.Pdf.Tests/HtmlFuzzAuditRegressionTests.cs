using System.Text;
using DocuNet.Pdf.Html;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>Regression tests for the findings of the HTML-to-PDF mutation-fuzzing and crash-safety audit.</summary>
public sealed class HtmlFuzzAuditRegressionTests
{
    /// <summary>The most elements that nest inside <c>body</c> (depth 1) at <see cref="HtmlToPdfOptions.MaxSupportedDomDepth"/>.</summary>
    private const int MaxNestedElements = HtmlToPdfOptions.MaxSupportedDomDepth - 1;

    /// <summary>HTML with an invalid UTF-8 sequence (0xC3 followed by an ASCII byte).</summary>
    private static readonly byte[] InvalidUtf8Html = [.. "<p>caf"u8, 0xC3, 0x28, .. " ok</p>"u8];

    /// <summary>
    /// Nested inline-blocks recurse through InlineLayout and LayoutBlockBox only, past every stack check: at the supported
    /// depth they overflowed a 1 MiB stack (and the default thread stack), killing the process. Now the conversion either
    /// succeeds or reports the exhausted stack as an <see cref="HtmlToPdfException"/>.
    /// </summary>
    [Fact]
    public void Nested_Inline_Blocks_At_The_Supported_Depth_Do_Not_Overflow_A_1_MiB_Stack()
    {
        string html = Nest("<span style=\"display:inline-block;border:1px solid;width:50%\">x", MaxNestedElements);
        var options = new HtmlToPdfOptions { MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth };

        Exception? failure = RunOnThread(1024 * 1024, () =>
        {
            byte[] pdf = HtmlToPdfConverter.Convert(html, options);
            using PdfDocument doc = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
            Assert.True(doc.Pages.Count > 0);
        });

        if (failure is not null)
        {
            HtmlToPdfException ex = Assert.IsType<HtmlToPdfException>(failure);
            Assert.IsType<InsufficientExecutionStackException>(ex.InnerException);
        }
    }

    /// <summary>
    /// Nesting deeper than the stack of the calling thread can lay out used to surface as an undocumented
    /// <see cref="InsufficientExecutionStackException"/> (from the block, table and intrinsic-width stack checks); it is
    /// now an <see cref="HtmlToPdfException"/> that names the remedy, with the stack exception as its inner exception.
    /// </summary>
    [Theory]
    [InlineData("<div>")]
    [InlineData("<span>")]
    [InlineData("<span style=\"display:inline-block\">")]
    [InlineData("<span style=\"display:inline-block;width:50%\">x")]
    [InlineData("<div style=\"display:table-cell\">")]
    public void Nesting_Too_Deep_For_The_Thread_Stack_Either_Succeeds_Or_Throws_HtmlToPdfException(string open)
    {
        string html = Nest(open, MaxNestedElements);
        var options = new HtmlToPdfOptions { MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth };

        byte[]? pdf = null;
        Exception? failure = RunOnThread(256 * 1024, () => pdf = HtmlToPdfConverter.Convert(html, options));

        if (failure is null)
        {
            Assert.NotNull(pdf);
            using PdfDocument doc = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
            Assert.True(doc.PageCount >= 1);
            return;
        }

        HtmlToPdfException ex = Assert.IsType<HtmlToPdfException>(failure);
        Assert.IsType<InsufficientExecutionStackException>(ex.InnerException);
        Assert.Contains("MaxDomDepth", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exhausting_A_Tiny_Thread_Stack_Wraps_InsufficientExecutionStackException_As_HtmlToPdfException()
    {
        string html = Nest("<span style=\"display:inline-block;width:50%\">x", MaxNestedElements);
        var options = new HtmlToPdfOptions { MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth };

        Exception? failure = RunOnThread(128 * 1024, () => HtmlToPdfConverter.Convert(html, options));

        HtmlToPdfException ex = Assert.IsType<HtmlToPdfException>(failure);
        Assert.IsType<InsufficientExecutionStackException>(ex.InnerException);
        Assert.Contains("MaxDomDepth", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>The stack checks fire only when the stack is really short: with room to spare, the default depth converts every construct.</summary>
    [Fact]
    public void The_Default_Depth_Limit_Converts_Every_Nesting_Pattern_Given_Enough_Stack()
    {
        var options = new HtmlToPdfOptions();
        var failures = new List<string>();
        Exception? failure = RunOnThread(8 * 1024 * 1024, () =>
        {
            foreach ((string label, string html) in HtmlFuzz.DeepNestingDocuments(seed: 1, maxDomDepth: options.MaxDomDepth))
            {
                try
                {
                    using PdfDocument doc = PdfDocument.Open(HtmlToPdfConverter.Convert(html, options), PdfOpenOptions.Strict);
                }
                catch (HtmlToPdfException ex)
                {
                    failures.Add($"{label}: {ex.Message}");
                }
            }
        });

        Assert.Null(failure);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// An explicit encoding created to throw on invalid bytes (such as <c>new UTF8Encoding(false, true)</c>) made
    /// stream conversion fail with a <see cref="DecoderFallbackException"/>, an <see cref="ArgumentException"/>. Invalid
    /// bytes now decode to U+FFFD, as they do with detected encodings, and the caller's encoding is left unchanged.
    /// </summary>
    [Fact]
    public void A_Strict_Explicit_Encoding_Decodes_Invalid_Bytes_To_Replacement_Characters()
    {
        var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        Encoding strictAscii = Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0x61, 0xFF, 0x62], strictUtf8));
        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0xEF, 0xBB, 0xBF, 0x61, 0xC3, 0x62], new UTF8Encoding(true, throwOnInvalidBytes: true)));
        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0x61, 0x00, 0x00, 0xD8, 0x62, 0x00], new UnicodeEncoding(false, false, throwOnInvalidBytes: true)));
        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0x61, 0x80, 0x62], strictAscii));
        Assert.IsType<DecoderExceptionFallback>(strictUtf8.DecoderFallback);
        Assert.IsType<DecoderExceptionFallback>(strictAscii.DecoderFallback);
    }

    [Fact]
    public void Converting_Invalid_Bytes_With_A_Strict_Encoding_Produces_A_Pdf()
    {
        using var input = new MemoryStream(InvalidUtf8Html);
        using var output = new MemoryStream();

        HtmlToPdfConverter.Convert(input, output, encoding: new UTF8Encoding(false, throwOnInvalidBytes: true));

        using PdfDocument doc = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        Assert.Single(doc.Pages);
    }

    [Fact]
    public async Task Converting_Invalid_Bytes_With_A_Strict_Encoding_Asynchronously_Produces_A_Pdf()
    {
        using AsyncOnlyStream input = AsyncOnlyStream.ForReading(InvalidUtf8Html);
        using var output = new MemoryStream();

        await HtmlToPdfConverter.ConvertAsync(input, output, encoding: new UTF8Encoding(false, throwOnInvalidBytes: true));

        using PdfDocument doc = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        Assert.Single(doc.Pages);
    }

    /// <summary><c>&lt;font size="+2147483647"&gt;</c> wrapped around in <c>3 + size</c> and became the smallest size instead of the largest.</summary>
    [Theory]
    [InlineData("+2147483647", "xxx-large")]
    [InlineData("-2147483648", "x-small")]
    [InlineData("2147483647", "xxx-large")]
    [InlineData("+1", "large")]
    [InlineData("-9", "x-small")]
    public void Font_Size_Attribute_Clamps_Without_Overflow(string size, string expected)
    {
        var font = new HtmlElement("font");
        font.SetAttributeIfAbsent("size", size);

        CssDeclaration hint = Assert.Single(PresentationalHints.Collect(font), d => d.Property == "font-size");

        Assert.Equal(expected, hint.Value);
    }

    private static string Nest(string open, int count)
    {
        var builder = new StringBuilder(open.Length * count);
        for (int i = 0; i < count; i++)
        {
            builder.Append(open);
        }

        return builder.ToString();
    }

    /// <summary>Runs <paramref name="action"/> on a new thread with the given stack size and returns the exception it threw, if any.</summary>
    private static Exception? RunOnThread(int stackSize, Action action)
    {
        Exception? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            },
            stackSize);
        thread.Start();
        thread.Join();
        return failure;
    }
}
