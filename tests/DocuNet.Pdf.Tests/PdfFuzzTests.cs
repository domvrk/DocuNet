using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Deterministic, seed-reproducible mutation and generative fuzz tests for the PDF lexer,
/// object parser, cross-reference reader, stream filter pipeline, and document loader.
/// Any unexpected crash (NullReferenceException, IndexOutOfRangeException, OverflowException,
/// ArgumentOutOfRangeException, etc.) fails the test immediately.
/// </summary>
public sealed class PdfFuzzTests
{
    private const int Seed = 20261212;
    private static readonly PdfFilterPipeline FuzzPipeline = new(
    [
        new FlateDecodeFilter(),
        new AsciiHexDecodeFilter(),
        new Ascii85DecodeFilter(),
        new LzwDecodeFilter(),
        new RunLengthDecodeFilter(),
    ])
    {
        MaxDecodedStreamBytes = 64 * 1024,
    };

    [Fact]
    public void Fuzz_Mutated_Fixture_Pdfs_Never_Throw_Unexpected_Exceptions()
    {
        var rng = new Random(Seed);
        string[] fixtures =
        [
            "01-minimal-uncompressed.pdf",
            "02-flate-compressed-stream.pdf",
            "03-chained-stream-filters.pdf",
            "04-multipage-text-and-state.pdf",
            "05-embedded-images.pdf",
            "06-incremental-update.pdf",
            "07-xref-stream-pdf15.pdf",
        ];

        foreach (string name in fixtures)
        {
            byte[] baseline = File.ReadAllBytes(FixturePath(name));

            // 60 random mutations per fixture = 420 mutated PDFs
            for (int iteration = 0; iteration < 60; iteration++)
            {
                byte[] mutated = MutateBytes(baseline, rng);
                ExercisePdfDocument(mutated, $"{name}#{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Random_Pdf_Header_And_Token_Soup_Never_Crashes_Parser()
    {
        var rng = new Random(Seed + 1);
        byte[][] tokens =
        [
            Latin1("%PDF-1.5\n"),
            Latin1("<< "),
            Latin1(" >> "),
            Latin1("[ "),
            Latin1(" ] "),
            Latin1("(hello \\(nested\\) \\123) "),
            Latin1("<4A6F> "),
            Latin1("/Type "),
            Latin1("/Filter "),
            Latin1("/FlateDecode "),
            Latin1("/XRef "),
            Latin1("/ObjStm "),
            Latin1("/Length "),
            Latin1("0 "),
            Latin1("-1 "),
            Latin1("9999999999 "),
            Latin1("1 0 obj\n"),
            Latin1("\nendobj\n"),
            Latin1("stream\n"),
            Latin1("\nendstream\n"),
            Latin1("1 0 R "),
            Latin1("xref\n0 2\n0000000000 65535 f \n0000000010 00000 n \n"),
            Latin1("trailer\n"),
            Latin1("startxref\n10\n%%EOF\n"),
            Latin1("% comment line\n"),
        ];

        for (int iteration = 0; iteration < 300; iteration++)
        {
            using var ms = new MemoryStream();
            ms.Write(Latin1("%PDF-1.5\n"));
            int count = rng.Next(4, 30);
            for (int t = 0; t < count; t++)
            {
                byte[] chunk = tokens[rng.Next(tokens.Length)];
                ms.Write(chunk);
            }

            byte[] input = ms.ToArray();
            ExerciseLexerAndObjectParser(input, $"soup#{iteration}");
            ExercisePdfDocument(input, $"soup#{iteration}");
        }
    }

    [Fact]
    public void Fuzz_All_Stream_Filters_Respect_Budget_And_Never_Crash()
    {
        var rng = new Random(Seed + 2);
        IPdfStreamFilter[] filters =
        [
            new FlateDecodeFilter(),
            new LzwDecodeFilter(),
            new AsciiHexDecodeFilter(),
            new Ascii85DecodeFilter(),
            new RunLengthDecodeFilter(),
        ];

        PdfFilterContext lenient = new(maxDecodedBytes: 16 * 1024, strict: false);
        PdfFilterContext strict = new(maxDecodedBytes: 16 * 1024, strict: true);

        foreach (IPdfStreamFilter filter in filters)
        {
            for (int iteration = 0; iteration < 150; iteration++)
            {
                byte[] input = new byte[rng.Next(0, 256)];
                rng.NextBytes(input);

                foreach (PdfFilterContext ctx in new[] { lenient, strict })
                {
                    try
                    {
                        byte[] decoded = filter.Decode(input, null, ctx);
                        Assert.True(decoded.Length <= ctx.MaxDecodedBytes, $"{filter.Name} exceeded budget on iter {iteration}");
                    }
                    catch (PdfFilterException)
                    {
                        // Expected on malformed random inputs.
                    }
                }
            }
        }
    }

    [Fact]
    public void Fuzz_Predictor_With_Random_Parameters_And_Data_Never_Crashes()
    {
        var rng = new Random(Seed + 3);
        int[] predictors = [1, 2, 10, 11, 12, 13, 14, 15, 99, -1];
        int[] bpcs = [1, 2, 4, 8, 16, 3, 0];

        for (int iteration = 0; iteration < 200; iteration++)
        {
            byte[] input = new byte[rng.Next(0, 256)];
            rng.NextBytes(input);

            int predictor = predictors[rng.Next(predictors.Length)];
            int colors = rng.Next(-1, 10);
            int bpc = bpcs[rng.Next(bpcs.Length)];
            int columns = rng.Next(-1, 128);

            var parms = new PdfDictionary(new Dictionary<string, PdfObject>
            {
                ["Predictor"] = new PdfInteger(predictor),
                ["Colors"] = new PdfInteger(colors),
                ["BitsPerComponent"] = new PdfInteger(bpc),
                ["Columns"] = new PdfInteger(columns),
            });

            try
            {
                byte[] decoded = PdfPredictor.Decode(input, parms);
                Assert.NotNull(decoded);
            }
            catch (PdfFilterException)
            {
                // Expected on invalid parameters or truncated rows.
            }
        }
    }

    private static void ExerciseLexerAndObjectParser(byte[] input, string label)
    {
        try
        {
            var lexer = new PdfLexer(input);
            for (int i = 0; i < 200; i++)
            {
                PdfToken token = lexer.NextToken();
                if (token.Kind == PdfTokenKind.EndOfInput)
                {
                    break;
                }
            }

            var parser = new PdfObjectParser(input);
            for (int i = 0; i < 50; i++)
            {
                if (parser.ParseObject() is null)
                {
                    break;
                }
            }
        }
        catch (PdfParseException)
        {
            // Expected on malformed input.
        }
        catch (Exception ex)
        {
            Assert.Fail($"Unexpected {ex.GetType().Name} on {label}: {ex.Message}");
        }
    }

    private static void ExercisePdfDocument(byte[] input, string label)
    {
        try
        {
            PdfDocument doc = PdfDocument.Open(input, new PdfOpenOptions { Filters = FuzzPipeline });
            foreach (PdfPage page in doc.Pages)
            {
                _ = page.MediaBox;
                _ = page.CropBox;
                _ = page.Rotation;
                _ = page.GetDecodedContentBytes();
                foreach (PdfImageXObject image in page.GetImageXObjects())
                {
                    _ = image.Decode();
                }
            }
        }
        catch (Exception ex) when (ex is PdfParseException or PdfFilterException)
        {
            // Expected on mutated/malformed PDFs.
        }
        catch (Exception ex)
        {
            Assert.Fail($"Unexpected {ex.GetType().Name} on {label}: {ex.Message}");
        }
    }

    private static byte[] MutateBytes(byte[] source, Random rng)
    {
        int strategy = rng.Next(4);
        switch (strategy)
        {
            case 0: // Truncate at random position
            {
                int newLen = rng.Next(0, source.Length);
                return source[..newLen];
            }
            case 1: // Flip 1..8 random bytes
            {
                byte[] copy = [.. source];
                int flips = rng.Next(1, 9);
                for (int i = 0; i < flips; i++)
                {
                    copy[rng.Next(copy.Length)] = (byte)rng.Next(256);
                }

                return copy;
            }
            case 2: // Delete a random slice
            {
                int start = rng.Next(source.Length);
                int removeLen = rng.Next(1, Math.Min(64, source.Length - start) + 1);
                byte[] result = new byte[source.Length - removeLen];
                source.AsSpan(0, start).CopyTo(result);
                source.AsSpan(start + removeLen).CopyTo(result.AsSpan(start));
                return result;
            }
            default: // Insert random bytes at random offset
            {
                int insertPos = rng.Next(source.Length + 1);
                int insertLen = rng.Next(1, 32);
                byte[] result = new byte[source.Length + insertLen];
                source.AsSpan(0, insertPos).CopyTo(result);
                rng.NextBytes(result.AsSpan(insertPos, insertLen));
                source.AsSpan(insertPos).CopyTo(result.AsSpan(insertPos + insertLen));
                return result;
            }
        }
    }
}
