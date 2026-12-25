using System.Globalization;
using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>Tests for <see cref="ContentBuffer"/> and the page content <see cref="PdfPageBuilder"/> writes through it.</summary>
public sealed class PdfContentBufferTests
{
    private static readonly RgbaColor Orange = new(255, 128, 1);
    private static readonly RgbaColor HalfOrange = new(255, 128, 1, 128);

    private static string Text(ContentBuffer buffer) => Encoding.Latin1.GetString(buffer.Committed);

    private static string Written(Action<ContentBuffer> append)
    {
        var buffer = new ContentBuffer();
        append(buffer);
        buffer.Commit();
        return Text(buffer);
    }

    private static string Content(Action<PdfPageBuilder> draw)
    {
        var page = new PdfPageBuilder(PdfPageSize.Letter);
        draw(page);
        return Encoding.Latin1.GetString(page.Complete().Content);
    }

    private static void AssertSameAsFormatReal(double value)
    {
        string expected = PdfWriter.FormatReal(value);
        string actual = Written(b => b.Append(value));
        Assert.True(expected == actual, $"{value:R}: expected {expected}, was {actual}");
    }

    // ---- Numbers -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(double.Epsilon, "0")]
    [InlineData(-4e-7, "0")]
    [InlineData(5e-7, "0.000001")]
    [InlineData(-5e-7, "-0.000001")]
    [InlineData(0.1, "0.1")]
    [InlineData(72, "72")]
    [InlineData(-14.4, "-14.4")]
    [InlineData(100.000001, "100.000001")]
    [InlineData(100.0000005, "100.000001")]
    [InlineData(100.0000004, "100")]
    [InlineData(0.9999996, "1")]
    [InlineData(841.8897637795276, "841.889764")]
    [InlineData(999999.999999, "999999.999999")]
    [InlineData(-999999.9999996, "-1000000")]
    [InlineData(1e6, "1000000")]
    [InlineData(123456789.125, "123456789.125")]
    [InlineData(1e20, "100000000000000000000")]
    public void Numbers_Are_Written_Like_FormatReal(double value, string expected)
    {
        Assert.Equal(expected, Written(b => b.Append(value)));
        Assert.Equal(expected, PdfWriter.FormatReal(value));
    }

    [Fact]
    public void Ordinary_Coordinates_Are_Written_Like_FormatReal()
    {
        AssertSameAsFormatReal(-0.0);
        for (int i = -20_000; i <= 80_000; i++)
        {
            AssertSameAsFormatReal(i / 100.0);
            AssertSameAsFormatReal(792 - (i * 0.013));
        }

        var random = new Random(1);
        for (int i = 0; i < 100_000; i++)
        {
            AssertSameAsFormatReal((random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-7, 14)));
        }
    }

    [Fact]
    public void Numbers_Near_A_Rounding_Tie_Are_Written_Like_FormatReal()
    {
        var random = new Random(2);
        for (int i = 0; i < 100_000; i++)
        {
            double units = Math.Floor(random.NextDouble() * Math.Pow(10, random.Next(1, 13)));

            // FormatReal rounds to 15 significant digits first, so values just below a tie can still round up.
            double value = (units + 0.5 + ((random.NextDouble() - 0.5) * 0.003)) / 1e6;
            AssertSameAsFormatReal(value);
            double tie = (units + 0.5) / 1e6;
            AssertSameAsFormatReal(tie);
            AssertSameAsFormatReal(-Math.BitIncrement(tie));
            AssertSameAsFormatReal(Math.BitDecrement(tie));
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    public void Numbers_That_Cannot_Be_Written_Throw_Like_FormatReal(double value)
    {
        var expected = Assert.Throws<ArgumentOutOfRangeException>(() => PdfWriter.FormatReal(value));
        var actual = Assert.Throws<ArgumentOutOfRangeException>(() => new ContentBuffer().Append(value));
        Assert.Equal((expected.ParamName, expected.Message, expected.ActualValue), (actual.ParamName, actual.Message, actual.ActualValue));
    }

    // ---- Buffer ------------------------------------------------------------------------------------------------

    [Fact]
    public void Pending_Bytes_Are_Dropped_By_Discard_And_Kept_By_Commit_While_The_Buffer_Grows()
    {
        var buffer = new ContentBuffer();
        Assert.True(buffer.Committed.IsEmpty);
        var expected = new StringBuilder();
        for (int i = 0; i < 2_000; i++)
        {
            buffer.AppendLine($"pending {i} {Orange}");
            buffer.DiscardPending();
            buffer.AppendLine($"{i} kept");
            Assert.Equal(expected.Length, buffer.Committed.Length);
            buffer.Commit();
            expected.Append(i).Append(" kept\n");
        }

        // More than the next doubling at once.
        string large = new('x', 1_000_000);
        buffer.Append(large);
        buffer.Commit();
        Assert.Equal(expected.Append(large).ToString(), Text(buffer));
    }

    [Fact]
    public void Literal_Strings_Escape_Delimiters_Controls_And_Non_Ascii_Bytes()
    {
        byte[] raw = [(byte)'a', (byte)'(', (byte)'b', (byte)')', (byte)'c', (byte)'\\', (byte)'d', (byte)'\n', (byte)'\r', (byte)'\t', 1, 0xFF];
        Assert.Equal(@"(a\(b\)c\\d\n\r\t\001\377)", Written(b => b.AppendLiteralString(raw)));
        Assert.Equal("()", Written(b => b.AppendLiteralString([])));

        for (int value = 0; value < 256; value++)
        {
            string expected = value switch
            {
                '(' or ')' or '\\' => $@"\{(char)value}",
                '\n' => @"\n",
                '\r' => @"\r",
                '\t' => @"\t",
                >= 0x20 and <= 0x7E => ((char)value).ToString(),
                _ => $@"\{value >> 6}{(value >> 3) & 7}{value & 7}",
            };
            Assert.Equal($"(a{expected}{expected}b)", Written(b => b.AppendLiteralString([(byte)'a', (byte)value, (byte)value, (byte)'b'])));
        }
    }

    // ---- Page content ------------------------------------------------------------------------------------------

    [Fact]
    public void Every_Drawing_Method_Writes_The_Expected_Operators()
    {
        PdfDocumentBuilder.ImageEntry image = PdfDocumentBuilder.EncodeImage(new RasterImage(1, 1, PixelFormat.Gray8), null);
        string content = Content(p =>
        {
            p.DrawText("a(b)\\\nCaf\u00E9 \uD83D\uDE00 \uD800", 72, 700.25, 9.5, PdfStandardFont.TimesBold, HalfOrange);
            p.DrawText(string.Empty, 1, 1);
            p.DrawParagraph("one two", 10, 500, 20, 10);
            p.DrawLine(-1.5, 0, 1e7, 2, 0.75, HalfOrange);
            p.DrawRectangle(1, 2, 3, 4);
            p.DrawRectangle(1, 2, 3, 4, Orange, HalfOrange, 0);
            p.DrawImageEntry(image, 5, 6, 7, 8);
            p.DrawImageEntry(image, 5, 6, 7, 8.125);
            p.DrawEllipse(10, 20, 2, Orange, filled: true);
            p.DrawEllipse(10, 20, 2, HalfOrange, filled: false);
        });

        Assert.Equal(
            """
            q
            /GSf80 gs
            1 0.501961 0.003922 rg
            BT /F6 9.5 Tf 11.4 TL 72 700.25 Td
            (a\(b\)\\) Tj
            T*
            (Caf\351 ? ?) Tj
            ET
            Q
            q
            0 0 0 rg
            BT /F1 10 Tf 12.5 TL 10 490 Td
            (one) Tj
            T*
            (two) Tj
            ET
            Q
            q
            /GSs80 gs
            0.75 w 1 0.501961 0.003922 RG
            -1.5 0 m 10000000 2 l S
            Q
            q
            1 w 0 0 0 RG
            1 2 3 4 re S
            Q
            q
            /GSs80 gs
            1 0.501961 0.003922 rg
            0 w 1 0.501961 0.003922 RG
            1 2 3 4 re B
            Q
            q 7 0 0 8 5 6 cm /Im1 Do Q
            q 7 0 0 8.125 5 6 cm /Im1 Do Q
            q
            1 0.501961 0.003922 rg
            12 20 m
            12 21.104569 11.104569 22 10 22 c
            8.895431 22 8 21.104569 8 20 c
            8 18.895431 8.895431 18 10 18 c
            11.104569 18 12 18.895431 12 20 c
            f
            Q
            q
            /GSs80 gs
            0.6 w 1 0.501961 0.003922 RG
            11.7 20 m
            11.7 20.938884 10.938884 21.7 10 21.7 c
            9.061116 21.7 8.3 20.938884 8.3 20 c
            8.3 19.061116 9.061116 18.3 10 18.3 c
            10.938884 18.3 11.7 19.061116 11.7 20 c
            s
            Q

            """.ReplaceLineEndings("\n"),
            content);
    }

    [Fact]
    public void Content_Does_Not_Depend_On_The_Current_Culture()
    {
        static void Draw(PdfPageBuilder p) => p
            .DrawText("1.5", 1234.5, -0.25, 9.75, color: HalfOrange)
            .DrawLine(1234567.5, 0.5, -1234.125, 2.000001, 0.5)
            .DrawRectangle(0.1, 0.2, 1000.5, 0.4, Orange)
            .DrawEllipse(10.5, 20.5, 2.25, Orange, filled: false);

        string expected = Content(Draw);
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            foreach (string name in new[] { "de-DE", "sv-SE", "ar-SA", "fa-IR" })
            {
                CultureInfo.CurrentCulture = new CultureInfo(name);
                Assert.Equal(expected, Content(Draw));
            }

            // Also with separators and signs that no real culture has.
            var odd = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            odd.NumberFormat.NegativeSign = "minus";
            odd.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = odd;
            Assert.Equal(expected, Content(Draw));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void A_Call_That_Throws_While_Writing_Operators_Leaves_No_Trace()
    {
        // double.MaxValue is a finite coordinate, so it is only rejected when the operand is written.
        const double TooLarge = double.MaxValue;
        PdfDocumentBuilder.ImageEntry image = PdfDocumentBuilder.EncodeImage(new RasterImage(1, 1, PixelFormat.Gray8), null);
        Action<PdfPageBuilder>[] failing =
        [
            p => p.DrawText("late", 1, TooLarge, 10, PdfStandardFont.Courier, HalfOrange),
            p => p.DrawParagraph("late", TooLarge, 500, 100, 10, PdfStandardFont.Symbol, HalfOrange),
            p => p.DrawLine(1, 2, 3, TooLarge, 1, HalfOrange),
            p => p.DrawRectangle(1, 2, 3, TooLarge, HalfOrange, HalfOrange),
            p => p.DrawRectangle(1, 2, 3, 4, HalfOrange, HalfOrange, TooLarge),
            p => p.DrawImageEntry(image, 1, TooLarge, 3, 4),
            p => p.DrawEllipse(1, TooLarge, 2, HalfOrange, filled: true),
            p => p.DrawEllipse(TooLarge, 1, double.MaxValue / 2, HalfOrange, filled: false),
        ];

        foreach (Action<PdfPageBuilder> fail in failing)
        {
            var page = new PdfPageBuilder(PdfPageSize.Letter);
            Assert.Throws<ArgumentOutOfRangeException>(() => fail(page));
            page.DrawText("before", 1, 2);
            Assert.Throws<ArgumentOutOfRangeException>(() => fail(page));
            Assert.Throws<ArgumentOutOfRangeException>(() => fail(page));
            page.DrawText(string.Empty, 1, 2);
            page.DrawRectangle(1, 2, 3, 4);
            Assert.Throws<ArgumentOutOfRangeException>(() => fail(page));

            PdfDocumentBuilder.DrawnPage drawn = page.Complete();
            Assert.Equal(Content(p => p.DrawText("before", 1, 2).DrawRectangle(1, 2, 3, 4)), Encoding.Latin1.GetString(drawn.Content));
            Assert.Equal([PdfStandardFont.Helvetica], drawn.Fonts);
            Assert.Empty(drawn.ExtGStates);
            Assert.Empty(drawn.Images);
        }
    }

    // ---- Text --------------------------------------------------------------------------------------------------

    [Fact]
    public void Encoding_And_Measuring_Agree_For_Every_Character_And_Font()
    {
        foreach (PdfStandardFont font in Enum.GetValues<PdfStandardFont>())
        {
            for (int value = 0; value <= 0x2200; value++)
            {
                char c = (char)value;

                // Alone, and between printable ASCII, which is encoded without looking at each character.
                byte[] alone = PdfStandardFontMetrics.Encode(font, c.ToString());
                Assert.InRange(alone.Length, 0, 1);
                Assert.Equal([(byte)'a', .. alone, (byte)'~'], PdfStandardFontMetrics.Encode(font, $"a{c}~"));
                double width = PdfStandardFontMetrics.GetCharWidth(font, 'a') + PdfStandardFontMetrics.GetCharWidth(font, c) + PdfStandardFontMetrics.GetCharWidth(font, '~');
                Assert.Equal(width, PdfStandardFontMetrics.MeasureText($"a{c}~", 1000, font));
            }

            Assert.Equal(" !~"u8.ToArray(), PdfStandardFontMetrics.Encode(font, " !~"));
            Assert.Equal("a?b?c?"u8.ToArray(), PdfStandardFontMetrics.Encode(font, "a\uD83D\uDE00b\uD83Dc\uDE00"));
            Assert.Empty(PdfStandardFontMetrics.Encode(font, string.Empty));
            Assert.Equal(0, PdfStandardFontMetrics.MeasureText(string.Empty, 12, font));
        }
    }

    // ---- Allocations -------------------------------------------------------------------------------------------

    [Fact]
    public void Measuring_Text_Does_Not_Allocate()
    {
        string text = string.Concat(Enumerable.Repeat("plain (text) caf\u00E9 \u20AC\t", 1_000));
        _ = PdfStandardFontMetrics.MeasureText(text, 12);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            _ = PdfStandardFontMetrics.MeasureText(text, 12);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000);
    }

    [Fact]
    public void Drawing_Shapes_Allocates_Little_More_Than_The_Content()
    {
        const int Shapes = 10_000;
        var page = new PdfPageBuilder(PdfPageSize.Letter);
        page.DrawRectangle(1, 2, 3, 4, Orange).DrawLine(1, 2, 3, 4);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Shapes; i++)
        {
            page.DrawRectangle(i * 0.01, i * 0.07, 3.5, 4.25, Orange).DrawLine(i * 0.01, 2, 3, i * 0.07);
        }

        // Doubling the buffer allocates at most four times the content.
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        int length = page.Complete().Content.Length;
        Assert.InRange(allocated, 0, (length * 4L) + 10_000);
    }
}
