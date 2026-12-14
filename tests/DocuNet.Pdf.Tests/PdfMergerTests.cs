using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Tests;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// <see cref="PdfMerger"/>: lossless page copying (verbatim streams, exact geometry, pixel-identical rendering),
/// per-document deduplication, inherited attribute flattening, streaming and async-only I/O, and error handling.
/// </summary>
public sealed class PdfMergerTests
{
    private static readonly string[] Fixtures =
    [
        "04-multipage-text-and-state.pdf",
        "05-embedded-images.pdf",
        "07-xref-stream-pdf15.pdf",
    ];

    [Fact]
    public void Merge_Preserves_Page_Count_Geometry_Verbatim_Streams_And_Pixels()
    {
        List<byte[]> sources = [.. Fixtures.Select(f => File.ReadAllBytes(TestHelpers.FixturePath(f))), BuilderPdf(), InheritedAttributesPdf()];

        byte[] merged = MergeBytes(sources);

        using PdfDocument result = PdfDocument.Open(merged);
        List<PdfPage> expected = [.. sources.SelectMany(s => PdfDocument.Open(s).Pages)];
        Assert.Equal(expected.Count, result.PageCount);
        Assert.True(expected.Count >= 9, $"expected a substantial merge, got {expected.Count} pages");

        for (int i = 0; i < expected.Count; i++)
        {
            PdfPage source = expected[i];
            PdfPage page = result.Pages[i];
            Assert.Equal(source.MediaBox, page.MediaBox);
            Assert.Equal(source.CropBox, page.CropBox);
            Assert.Equal(source.Rotation, page.Rotation);

            // Vector and text content stays vector: the same content streams, byte for byte, still compressed.
            IReadOnlyList<PdfStream> sourceContents = source.GetContentStreams();
            IReadOnlyList<PdfStream> contents = page.GetContentStreams();
            Assert.Equal(sourceContents.Count, contents.Count);
            for (int c = 0; c < contents.Count; c++)
            {
                Assert.True(sourceContents[c].RawData.Span.SequenceEqual(contents[c].RawData.Span), $"page {i + 1} content stream {c} changed");
                Assert.Equal(sourceContents[c].Dictionary.Get("Filter")?.ToString(), contents[c].Dictionary.Get("Filter", result)?.ToString());
            }

            // No image appears that was not there (nothing is rasterized), and every image is copied verbatim.
            IReadOnlyList<PdfImageXObject> sourceImages = source.GetImageXObjects();
            IReadOnlyList<PdfImageXObject> images = page.GetImageXObjects();
            Assert.Equal(sourceImages.Count, images.Count);
            for (int m = 0; m < images.Count; m++)
            {
                Assert.True(sourceImages[m].Stream.RawData.Span.SequenceEqual(images[m].Stream.RawData.Span), $"page {i + 1} image {m} changed");
            }

            AssertPixelsEqual(source.Render(72), page.Render(72));
        }
    }

    [Fact]
    public void Merge_Raises_Catalog_Version_For_Newer_Inputs()
    {
        byte[] merged = MergeBytes([Fixture("04-multipage-text-and-state.pdf"), Fixture("07-xref-stream-pdf15.pdf")]);

        using PdfDocument result = PdfDocument.Open(merged);
        Assert.Equal("1.4", result.HeaderVersion);
        Assert.True(result.Catalog.TryGetName("Version", out PdfName version, result));
        Assert.Equal("1.5", version.Value);
        Assert.Equal("1.5", result.Version);
    }

    [Fact]
    public void Merge_Of_Version_14_Inputs_Writes_No_Catalog_Version()
    {
        byte[] merged = MergeBytes([Fixture("04-multipage-text-and-state.pdf"), Fixture("05-embedded-images.pdf")]);

        using PdfDocument result = PdfDocument.Open(merged);
        Assert.Equal("1.4", result.Version);
        Assert.False(result.Catalog.ContainsKey("Version"));
    }

    [Fact]
    public void Merge_Of_Documents_Uses_The_Highest_Version_In_The_Header_And_Leaves_Documents_Open()
    {
        using PdfDocument a = PdfDocument.Open(Fixture("04-multipage-text-and-state.pdf"));
        using PdfDocument b = PdfDocument.Open(Fixture("07-xref-stream-pdf15.pdf"));
        using var output = new MemoryStream();

        PdfMerger.Merge([a, b], output);

        using PdfDocument result = PdfDocument.Open(output.ToArray());
        Assert.Equal("1.5", result.HeaderVersion);
        Assert.False(result.Catalog.ContainsKey("Version"));
        Assert.Equal(a.PageCount + b.PageCount, result.PageCount);
        Assert.Equal(3, a.Pages[2].Index + 1); // still usable
    }

    [Fact]
    public void Shared_Resources_Are_Written_Once_Per_Source_Document()
    {
        byte[] text = Fixture("04-multipage-text-and-state.pdf"); // 3 pages sharing 3 font objects
        byte[] builder = BuilderPdf();
        byte[] merged = MergeBytes([text, builder, text]);

        using PdfDocument result = PdfDocument.Open(merged);
        using PdfDocument builderSource = PdfDocument.Open(builder);
        Assert.Equal(3 + 3 + CountObjects(builderSource, IsFont), CountObjects(result, IsFont));
        Assert.Equal(CountObjects(builderSource, IsIccProfile), CountObjects(result, IsIccProfile));
        Assert.Equal(1, CountObjects(builderSource, IsIccProfile)); // three images, one shared profile

        // Pages of the same source refer to the same font objects.
        PdfReference(result.Pages[0].Resources, "Font", "F1", out PdfIndirectReference first);
        PdfReference(result.Pages[2].Resources, "Font", "F1", out PdfIndirectReference third);
        Assert.Equal(first, third);

        // ... but each source document gets its own copy.
        int lastTextPage = result.PageCount - 1;
        PdfReference(result.Pages[lastTextPage].Resources, "Font", "F1", out PdfIndirectReference otherCopy);
        Assert.NotEqual(first, otherCopy);

        // No page tree, catalog or source document structure was dragged along.
        Assert.Equal(1, CountObjects(result, d => d.IsName("Type", "Pages")));
        Assert.Equal(1, CountObjects(result, d => d.IsName("Type", "Catalog")));
        Assert.Equal(result.PageCount, CountObjects(result, d => d.IsName("Type", "Page")));
    }

    [Fact]
    public void Inherited_MediaBox_CropBox_Rotate_And_Resources_Are_Flattened_Onto_Each_Page()
    {
        byte[] source = InheritedAttributesPdf();
        byte[] merged = MergeBytes([Fixture("07-xref-stream-pdf15.pdf"), source]);

        using PdfDocument result = PdfDocument.Open(merged);
        using PdfDocument original = PdfDocument.Open(source);
        Assert.True(result.Catalog.TryGetReference("Pages", out PdfIndirectReference pagesRoot));

        PdfDictionary first = result.Pages[1].Dictionary;
        PdfDictionary second = result.Pages[2].Dictionary;
        foreach (PdfDictionary page in new[] { first, second })
        {
            Assert.True(page.TryGetReference("Parent", out PdfIndirectReference parent));
            Assert.Equal(pagesRoot, parent);
            Assert.True(page.TryGetArray("MediaBox", out PdfArray media, result));
            Assert.True(media.TryGetNumbers(out double[] box));
            Assert.Equal([0, 0, 200, 300], box);
            Assert.True(page.ContainsKey("CropBox"));
            Assert.True(page.TryGetDictionary("Resources", out _, result));
        }

        Assert.True(first.TryGetInt("Rotate", out int rotate));
        Assert.Equal(90, rotate);
        Assert.False(second.ContainsKey("Rotate")); // overridden with 0 by the leaf

        // The inherited resource dictionary is shared (an indirect object), so it is written once.
        Assert.True(first.TryGetReference("Resources", out PdfIndirectReference r1));
        Assert.True(second.TryGetReference("Resources", out PdfIndirectReference r2));
        Assert.Equal(r1, r2);

        // Document-global back-pointers are dropped.
        Assert.False(first.ContainsKey("StructParents"));
        Assert.False(first.ContainsKey("B"));

        for (int i = 0; i < original.PageCount; i++)
        {
            Assert.Equal(original.Pages[i].MediaBox, result.Pages[i + 1].MediaBox);
            Assert.Equal(original.Pages[i].CropBox, result.Pages[i + 1].CropBox);
            AssertPixelsEqual(original.Pages[i].Render(72), result.Pages[i + 1].Render(72));
        }
    }

    [Fact]
    public void Cross_Page_Links_Are_Remapped_And_Stray_Catalog_References_Are_Dropped()
    {
        byte[] merged = MergeBytes([CrossReferencingPdf(), Fixture("07-xref-stream-pdf15.pdf")]);

        using PdfDocument result = PdfDocument.Open(merged);
        Assert.Equal(3, result.PageCount);
        PdfDictionary page1 = result.Pages[0].Dictionary;
        PdfDictionary page2 = result.Pages[1].Dictionary;
        Assert.True(result.Catalog.TryGetDictionary("Pages", out PdfDictionary root, result));
        Assert.True(root.TryGetArray("Kids", out PdfArray kids, result));
        Assert.True(kids.TryGetReference(0, out PdfIndirectReference page1Reference));
        Assert.True(kids.TryGetReference(1, out PdfIndirectReference page2Reference));

        Assert.True(page1.TryGetArray("Annots", out PdfArray annots, result));
        Assert.True(annots.TryGetDictionary(0, out PdfDictionary link, result));
        Assert.True(link.TryGetReference("P", out PdfIndirectReference p));
        Assert.Equal(page1Reference, p);

        // The link's destination points at the other source page, which is carried over: it is kept and remapped to
        // that page's new reference (written after this page), not pulled in as a second copy of the page.
        Assert.True(link.TryGetArray("Dest", out PdfArray dest, result));
        Assert.True(dest.TryGetReference(0, out PdfIndirectReference destTarget));
        Assert.Equal(page2Reference, destTarget);
        Assert.Same(result.Pages[1].Dictionary, result.Resolve(destTarget));
        Assert.True(dest.TryGetName(1, out PdfName fit, result) && fit.Is("Fit"));

        // Likewise a /GoTo action to the other page, and one to the page itself, are kept with remapped targets.
        Assert.True(annots.TryGetDictionary(1, out PdfDictionary goToOther, result));
        Assert.True(goToOther.TryGetDictionary("A", out PdfDictionary otherAction, result));
        Assert.True(otherAction.TryGetArray("D", out PdfArray otherDestination, result));
        Assert.True(otherDestination.TryGetReference(0, out PdfIndirectReference otherTarget));
        Assert.Equal(page2Reference, otherTarget);
        Assert.True(annots.TryGetDictionary(2, out PdfDictionary goToSelf, result));
        Assert.True(goToSelf.TryGetDictionary("A", out PdfDictionary action, result));
        Assert.True(action.TryGetArray("D", out PdfArray selfDestination, result));
        Assert.True(selfDestination.TryGetReference(0, out PdfIndirectReference selfTarget));
        Assert.Equal(page1Reference, selfTarget);

        // A reference from page 2 to page 1 points at page 1's copy; the one to the source catalog is dropped.
        Assert.True(page2.TryGetReference("Neighbour", out PdfIndirectReference neighbour));
        Assert.Equal(page1Reference, neighbour);
        Assert.False(page2.ContainsKey("Root"));
        Assert.Equal(1, CountObjects(result, d => d.IsName("Type", "Catalog")));
        Assert.Equal(1, CountObjects(result, d => d.IsName("Type", "Pages")));
        Assert.Equal(3, CountObjects(result, d => d.IsName("Type", "Page")));
    }

    [Fact]
    public void Links_To_Pages_That_Are_Not_Carried_Over_Are_Still_Dropped()
    {
        // Page 1 links to an orphan /Type /Page object that is not in the page tree (so it is not merged), with a /Dest
        // and with a /GoTo action, next to a link to page 1 itself.
        using var source = new MemoryStream();
        var writer = new PdfWriter(source);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference root = writer.Allocate();
        PdfIndirectReference page1 = writer.Allocate();
        PdfIndirectReference orphan = writer.WriteObject(D(("Type", N("Page")), ("MediaBox", A(I(0), I(0), I(50), I(50)))));
        PdfIndirectReference toOrphan = writer.WriteObject(D(
            ("Type", N("Annot")), ("Subtype", N("Link")), ("Rect", A(I(0), I(0), I(10), I(10))), ("Dest", A(orphan, N("Fit")))));
        PdfIndirectReference goToOrphan = writer.WriteObject(D(
            ("Type", N("Annot")), ("Subtype", N("Link")), ("Rect", A(I(10), I(10), I(20), I(20))),
            ("A", D(("S", N("GoTo")), ("D", A(orphan, N("Fit")))))));
        PdfIndirectReference toSelf = writer.WriteObject(D(
            ("Type", N("Annot")), ("Subtype", N("Link")), ("Rect", A(I(20), I(20), I(30), I(30))), ("Dest", A(page1, N("Fit")))));
        writer.WriteObject(page1, D(
            ("Type", N("Page")), ("Parent", root), ("MediaBox", A(I(0), I(0), I(100), I(100))),
            ("Annots", A(toOrphan, goToOrphan, toSelf)), ("Orphan", orphan)));
        writer.WriteObject(root, D(("Type", N("Pages")), ("Kids", A(page1)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", root)));
        writer.Finish(catalog);

        using PdfDocument result = PdfDocument.Open(MergeBytes([source.ToArray()]));
        Assert.Equal(1, result.PageCount);
        PdfDictionary page = result.Pages[0].Dictionary;
        Assert.True(page.TryGetArray("Annots", out PdfArray annots, result));
        Assert.True(annots.TryGetDictionary(0, out PdfDictionary first, result));
        Assert.False(first.ContainsKey("Dest")); // dropped as a whole, not left as [null /Fit]
        Assert.True(annots.TryGetDictionary(1, out PdfDictionary second, result));
        Assert.False(second.ContainsKey("A"));
        Assert.True(annots.TryGetDictionary(2, out PdfDictionary third, result));
        Assert.True(third.TryGetArray("Dest", out PdfArray selfDest, result));
        Assert.True(selfDest.TryGetReference(0, out PdfIndirectReference selfTarget));
        Assert.Same(page, result.Resolve(selfTarget));

        // The orphan page itself is never copied.
        Assert.False(page.ContainsKey("Orphan"));
        Assert.Equal(1, CountObjects(result, d => d.IsName("Type", "Page")));
    }

    [Fact]
    public void Next_And_Additional_Actions_To_Pages_That_Are_Not_Carried_Over_Are_Dropped()
    {
        using var source = new MemoryStream();
        var writer = new PdfWriter(source);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference root = writer.Allocate();
        PdfIndirectReference page1 = writer.Allocate();
        PdfIndirectReference orphan = writer.WriteObject(D(("Type", N("Page")), ("MediaBox", A(I(0), I(0), I(50), I(50)))));
        PdfDictionary ToOrphan() => D(("S", N("GoTo")), ("D", A(orphan, N("Fit"))));
        PdfDictionary ToSelf() => D(("S", N("GoTo")), ("D", A(page1, N("Fit"))));
        PdfDictionary Uri() => D(("S", N("URI")), ("URI", new PdfString("https://example.com"u8.ToArray())));
        PdfDictionary WithNext(PdfDictionary action, PdfObject next) => D([.. action.Select(e => (e.Key, e.Value)), ("Next", next)]);
        PdfIndirectReference Link(params (string Key, PdfObject Value)[] entries) =>
            writer.WriteObject(D([("Type", N("Annot")), ("Subtype", N("Link")), ("Rect", A(I(0), I(0), I(10), I(10))), .. entries]));

        PdfIndirectReference[] links =
        [
            Link(("A", WithNext(ToSelf(), ToOrphan()))),                                          // 0: single /Next, dropped
            Link(("A", WithNext(Uri(), ToSelf()))),                                               // 1: single /Next, kept
            Link(("A", WithNext(ToSelf(), A(ToOrphan(), ToSelf(), writer.WriteObject(ToOrphan()), Uri())))), // 2: array, partly dropped
            Link(("A", WithNext(ToSelf(), A(ToOrphan(), writer.WriteObject(ToOrphan()))))),           // 3: array, all dropped
            Link(("A", WithNext(ToSelf(), writer.WriteObject(A(ToSelf(), Uri()))))),                 // 4: indirect array, all kept
            Link(("AA", D(("E", ToOrphan()), ("X", ToSelf()), ("D", writer.WriteObject(ToOrphan()))))), // 5: /AA, partly dropped
            Link(("AA", D(("E", ToOrphan())))),                                                    // 6: /AA, all dropped
            Link(("AA", writer.WriteObject(D(("E", ToSelf()), ("X", Uri()))))),                    // 7: indirect /AA, all kept
        ];
        writer.WriteObject(page1, D(
            ("Type", N("Page")), ("Parent", root), ("MediaBox", A(I(0), I(0), I(100), I(100))),
            ("Annots", A([.. links])), ("AA", D(("O", ToOrphan()), ("C", WithNext(ToSelf(), ToOrphan()))))));
        writer.WriteObject(root, D(("Type", N("Pages")), ("Kids", A(page1)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", root)));
        writer.Finish(catalog);

        using PdfDocument result = PdfDocument.Open(MergeBytes([source.ToArray()]));
        PdfDictionary page = result.Pages[0].Dictionary;
        Assert.True(page.TryGetArray("Annots", out PdfArray annots, result));
        PdfDictionary Annot(int i) => Assert.IsType<PdfDictionary>(result.Resolve(annots[i]));
        PdfDictionary Action(int i) => Assert.IsType<PdfDictionary>(result.Resolve(Annot(i).Get("A", result)!));
        void AssertGoToSelf(PdfObject action)
        {
            PdfDictionary goTo = Assert.IsType<PdfDictionary>(result.Resolve(action));
            Assert.True(goTo.IsName("S", "GoTo", result));
            Assert.True(goTo.TryGetArray("D", out PdfArray destination, result));
            Assert.True(destination.TryGetReference(0, out PdfIndirectReference target));
            Assert.Same(page, result.Resolve(target));
        }

        void AssertUri(PdfObject action) => Assert.True(Assert.IsType<PdfDictionary>(result.Resolve(action)).IsName("S", "URI", result));

        // /Next: a single dropped action is omitted, a kept one is copied.
        AssertGoToSelf(Action(0));
        Assert.False(Action(0).ContainsKey("Next"));
        AssertUri(Action(1));
        AssertGoToSelf(Action(1).Get("Next", result)!);

        // /Next arrays keep only the actions whose target is carried over, and disappear when none is.
        Assert.True(Action(2).TryGetArray("Next", out PdfArray partial, result));
        Assert.Equal(2, partial.Count);
        AssertGoToSelf(partial[0]);
        AssertUri(partial[1]);
        Assert.False(Action(3).ContainsKey("Next"));
        Assert.True(Action(4).TryGetArray("Next", out PdfArray kept, result));
        Assert.Equal(2, kept.Count);
        AssertGoToSelf(kept[0]);
        AssertUri(kept[1]);

        // /AA keeps only the triggers whose action is carried over, and disappears when none is.
        Assert.True(Annot(5).TryGetDictionary("AA", out PdfDictionary partialTriggers, result));
        Assert.Equal(new[] { "X" }, partialTriggers.Keys);
        AssertGoToSelf(partialTriggers.Get("X", result)!);
        Assert.False(Annot(6).ContainsKey("AA"));
        Assert.True(Annot(7).TryGetDictionary("AA", out PdfDictionary keptTriggers, result));
        Assert.Equal(new[] { "E", "X" }, keptTriggers.Keys.Order());
        AssertGoToSelf(keptTriggers.Get("E", result)!);

        // The page's own /AA, including a kept trigger whose /Next is dropped.
        Assert.True(page.TryGetDictionary("AA", out PdfDictionary pageTriggers, result));
        Assert.Equal(new[] { "C" }, pageTriggers.Keys);
        AssertGoToSelf(pageTriggers.Get("C", result)!);
        Assert.False(Assert.IsType<PdfDictionary>(result.Resolve(pageTriggers.Get("C", result)!)).ContainsKey("Next"));
        Assert.Equal(1, CountObjects(result, d => d.IsName("Type", "Page")));
    }

    [Fact]
    public void Cyclic_Object_References_Are_Copied_Once_And_Keep_Their_Cycle()
    {
        byte[] merged = MergeBytes([CyclicPdf(), Fixture("07-xref-stream-pdf15.pdf")]);

        using PdfDocument result = PdfDocument.Open(merged);
        PdfDictionary page = result.Pages[0].Dictionary;
        Assert.True(page.TryGetReference("Loop", out PdfIndirectReference a));
        var first = result.Resolve<PdfDictionary>(a)!;
        Assert.True(first.TryGetReference("Next", out PdfIndirectReference b));
        var second = result.Resolve<PdfDictionary>(b)!;
        Assert.True(second.TryGetReference("Next", out PdfIndirectReference back));
        Assert.Equal(a, back);
        Assert.True(second.TryGetReference("Self", out PdfIndirectReference self));
        Assert.Equal(b, self);
        Assert.Equal(2, CountObjects(result, d => d.ContainsKey("Next")));
    }

    [Fact]
    public async Task Long_Reference_Chains_Do_Not_Count_Against_The_Nesting_Limit()
    {
        // A /Next chain far longer than MaxCloneDepth: each hop is an indirect reference, copied iteratively.
        const int Length = 5000;
        Assert.True(Length > PdfMerger.MaxCloneDepth);
        byte[] chained = SinglePagePdf((writer, entries) =>
        {
            PdfObject next = PdfNull.Instance;
            for (int i = 0; i < Length; i++)
            {
                next = writer.WriteObject(D(("Index", I(Length - 1 - i)), ("Next", next)));
            }

            entries.Add(("Chain", next));
        });

        byte[] merged = MergeBytes([chained]);
        using var asyncOutput = new MemoryStream();
        await PdfMerger.MergeAsync([new MemoryStream(chained)], asyncOutput);
        Assert.Equal(merged, asyncOutput.ToArray());

        using PdfDocument result = PdfDocument.Open(merged);
        Assert.True(result.Pages[0].Dictionary.TryGetReference("Chain", out PdfIndirectReference node));
        int count = 0;
        while (true)
        {
            var dictionary = result.Resolve<PdfDictionary>(node)!;
            Assert.True(dictionary.TryGetInt("Index", out int index));
            Assert.Equal(count, index);
            count++;
            if (!dictionary.TryGetReference("Next", out node))
            {
                break;
            }
        }

        Assert.Equal(Length, count);
    }

    [Fact]
    public void Deeply_Nested_Direct_Objects_Are_Rejected_Without_Overflowing_The_Stack()
    {
        // Direct arrays nested deeper than MaxCloneDepth (but within the parser's own limit) inside one object.
        byte[] deep = SinglePagePdf((writer, entries) =>
        {
            PdfObject nested = I(0);
            for (int i = 0; i < PdfMerger.MaxCloneDepth + 20; i++)
            {
                nested = A(nested);
            }

            entries.Add(("Deep", writer.WriteObject(D(("Value", nested)))));
        });

        using var output = new MemoryStream();
        Assert.Throws<PdfParseException>(() => PdfMerger.Merge([new MemoryStream(deep)], output));
    }

    [Fact]
    public async Task MergeAsync_With_Async_Only_Inputs_And_Output_Matches_Merge()
    {
        byte[][] sources = [Fixture("04-multipage-text-and-state.pdf"), Fixture("05-embedded-images.pdf"), Fixture("07-xref-stream-pdf15.pdf")];
        byte[] expected = MergeBytes(sources);

        AsyncOnlyStream[] inputs = [.. sources.Select(s => AsyncOnlyStream.ForReading(s))];
        var seekable = AsyncOnlyStream.ForSeekableReading(BuilderPdf());
        using var output = AsyncOnlyStream.ForWriting();

        await PdfMerger.MergeAsync([.. inputs, seekable], output);

        Assert.Equal(0, seekable.SyncReadAttempts);
        Assert.True(output.AsyncFlushes > 0);
        byte[] actual = output.ToArray();
        using PdfDocument result = PdfDocument.Open(actual);
        Assert.Equal(PdfDocument.Open(expected).PageCount + PdfDocument.Open(BuilderPdf()).PageCount, result.PageCount);

        // Without the extra input, async and sync output are byte-identical.
        using var output2 = AsyncOnlyStream.ForWriting();
        await PdfMerger.MergeAsync(sources.Select(s => (Stream)AsyncOnlyStream.ForReading(s)), output2);
        Assert.Equal(expected, output2.ToArray());
    }

    [Fact]
    public async Task MergeAsync_Of_Documents_Writes_Async_Only_Output()
    {
        using PdfDocument a = PdfDocument.Open(Fixture("04-multipage-text-and-state.pdf"));
        using PdfDocument b = PdfDocument.Open(BuilderPdf());
        using var output = AsyncOnlyStream.ForWriting();

        await PdfMerger.MergeAsync([a, b], output, new PdfMergeOptions { Title = "Merged Ü" });

        using PdfDocument result = PdfDocument.Open(output.ToArray());
        Assert.Equal(a.PageCount + b.PageCount, result.PageCount);
        Assert.True(result.Trailer.TryGetDictionary("Info", out PdfDictionary info, result));
        Assert.True(info.TryGetString("Title", out PdfString title, result));
        Assert.Equal("Merged Ü", title.GetText());
        Assert.True(info.TryGetString("Producer", out PdfString producer, result));
        Assert.Equal("DocuNet", producer.GetText());
    }

    [Fact]
    public async Task MergeAsync_Honours_Cancellation()
    {
        byte[] source = Fixture("05-embedded-images.pdf");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PdfMerger.MergeAsync([AsyncOnlyStream.ForReading(source)], AsyncOnlyStream.ForWriting(), cancellationToken: cancelled.Token));

        // Cancelled part-way through writing.
        using var midway = new CancellationTokenSource();
        using var output = AsyncOnlyStream.ForWriting(midway, cancelAfterBytes: 500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PdfMerger.MergeAsync(
            [AsyncOnlyStream.ForReading(source), AsyncOnlyStream.ForReading(source), AsyncOnlyStream.ForReading(source)],
            output,
            cancellationToken: midway.Token));
    }

    [Fact]
    public async Task Large_Inputs_Spill_One_At_A_Time_And_Every_Spill_File_Is_Deleted()
    {
        byte[] large = LargeImagePdf();
        Assert.True(large.Length > PdfStreamBackend.SpillThresholdBytes, $"the test PDF ({large.Length} bytes) must exceed the spill threshold");

        var created = new List<string>();
        var stillPresentWhenNextOpened = new List<string>();
        PdfStreamBackend.TestTempFileCreated.Value = path =>
        {
            stillPresentWhenNextOpened.AddRange(created.Where(File.Exists));
            created.Add(path);
        };
        try
        {
            using var output = AsyncOnlyStream.ForWriting();
            await PdfMerger.MergeAsync(
                [AsyncOnlyStream.ForReading(large), AsyncOnlyStream.ForReading(Fixture("04-multipage-text-and-state.pdf")), AsyncOnlyStream.ForReading(large)],
                output);

            Assert.Equal(2, created.Count);
            Assert.Empty(stillPresentWhenNextOpened); // the first input was released before the next was opened
            Assert.All(created, path => Assert.False(File.Exists(path), $"spill file {path} was not deleted"));

            using PdfDocument result = PdfDocument.Open(output.ToArray());
            Assert.Equal(5, result.PageCount);
            using PdfDocument original = PdfDocument.Open(large);
            Assert.True(original.Pages[0].GetImageXObjects()[0].Stream.RawData.Span.SequenceEqual(result.Pages[0].GetImageXObjects()[0].Stream.RawData.Span));

            // A cancelled merge cleans up too.
            created.Clear();
            using var cts = new CancellationTokenSource();
            using var cancelling = AsyncOnlyStream.ForWriting(cts, cancelAfterBytes: 1_000_000);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PdfMerger.MergeAsync(
                [AsyncOnlyStream.ForReading(large), AsyncOnlyStream.ForReading(large)], cancelling, cancellationToken: cts.Token));

            Assert.NotEmpty(created);
            Assert.All(created, path => Assert.False(File.Exists(path), $"spill file {path} was not deleted"));
        }
        finally
        {
            PdfStreamBackend.TestTempFileCreated.Value = null;
        }
    }

    [Fact]
    public void Synchronous_Merge_Of_Large_Non_Seekable_Inputs_Deletes_Every_Spill_File()
    {
        byte[] large = LargeImagePdf();
        var created = new List<string>();
        var stillPresentWhenNextOpened = new List<string>();
        PdfStreamBackend.TestTempFileCreated.Value = path =>
        {
            stillPresentWhenNextOpened.AddRange(created.Where(File.Exists));
            created.Add(path);
        };
        try
        {
            using var output = new MemoryStream();
            PdfMerger.Merge([new NonSeekableStream(large), new NonSeekableStream(large)], output);

            Assert.Equal(2, created.Count);
            Assert.Empty(stillPresentWhenNextOpened);
            Assert.All(created, path => Assert.False(File.Exists(path), $"spill file {path} was not deleted"));
            Assert.Equal(2, PdfDocument.Open(output.ToArray()).PageCount);
        }
        finally
        {
            PdfStreamBackend.TestTempFileCreated.Value = null;
        }
    }

    [Fact]
    public void Invalid_Arguments_Are_Rejected()
    {
        byte[] pdf = Fixture("07-xref-stream-pdf15.pdf");
        using var output = new MemoryStream();

        Assert.Throws<ArgumentNullException>(() => PdfMerger.Merge((IEnumerable<Stream>)null!, output));
        Assert.Throws<ArgumentNullException>(() => PdfMerger.Merge([new MemoryStream(pdf)], null!));
        Assert.Throws<ArgumentNullException>(() => PdfMerger.Merge((IEnumerable<PdfDocument>)null!, output));
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge(Array.Empty<Stream>(), output));
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge(Array.Empty<PdfDocument>(), output));
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge([(Stream)null!, new MemoryStream(pdf)], output));
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge([PdfDocument.Open(pdf), null!], output));
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge([output, new MemoryStream(pdf)], output));
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge([new MemoryStream(pdf)], new MemoryStream([], writable: false)));
        Assert.Equal(0, output.Length); // all rejected before anything was written

        // Inputs are enumerated lazily, so an invalid stream later in the sequence is found part-way through.
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge([new MemoryStream(pdf), null!], new MemoryStream()));
        using var partial = new MemoryStream();
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge([new MemoryStream(pdf), partial], partial));

        // Inputs without pages open no output: a merge of only page-less inputs writes nothing at all.
        Assert.Contains("contain no pages", Assert.Throws<ArgumentException>(() => PdfMerger.Merge([PdfDocument.Open(EmptyPdf())], output)).Message, StringComparison.Ordinal);
        Assert.Equal(0, output.Length);
        using var emptyOutput = new MemoryStream();
        Assert.Equal(
            "The input PDFs contain no pages. (Parameter 'inputs')",
            Assert.Throws<ArgumentException>(() => PdfMerger.Merge([new MemoryStream(EmptyPdf()), new MemoryStream(EmptyPdf())], emptyOutput)).Message);
        Assert.Equal(0, emptyOutput.Length);

        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfMergeOptions { MaxPages = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfMergeOptions { MaxInputBytes = -1 });
    }

    [Fact]
    public async Task Async_Invalid_Arguments_Are_Rejected()
    {
        byte[] pdf = Fixture("07-xref-stream-pdf15.pdf");
        using var output = AsyncOnlyStream.ForWriting();
        var input = AsyncOnlyStream.ForReading(pdf);

        await Assert.ThrowsAsync<ArgumentNullException>(() => PdfMerger.MergeAsync((IEnumerable<Stream>)null!, output));
        await Assert.ThrowsAsync<ArgumentException>(() => PdfMerger.MergeAsync(Array.Empty<Stream>(), output));
        await Assert.ThrowsAsync<ArgumentException>(() => PdfMerger.MergeAsync([input, output], output));
        await Assert.ThrowsAsync<ArgumentException>(() => PdfMerger.MergeAsync([(Stream)null!], output));
    }

    [Fact]
    public async Task MaxPages_Is_Enforced_Across_All_Async_Inputs()
    {
        byte[] text = Fixture("04-multipage-text-and-state.pdf");
        ImageCodecException ex = await Assert.ThrowsAsync<ImageCodecException>(() => PdfMerger.MergeAsync(
            [AsyncOnlyStream.ForReading(text), AsyncOnlyStream.ForReading(text)], AsyncOnlyStream.ForWriting(), new PdfMergeOptions { MaxPages = 5 }));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void MaxPages_Is_Enforced_Across_All_Inputs()
    {
        byte[] text = Fixture("04-multipage-text-and-state.pdf"); // 3 pages
        var options = new PdfMergeOptions { MaxPages = 5 };

        ImageCodecException ex = Assert.Throws<ImageCodecException>(() =>
            PdfMerger.Merge([new MemoryStream(text), new MemoryStream(text)], new MemoryStream(), options));
        Assert.True(ex.IsLimitExceeded);

        ex = Assert.Throws<ImageCodecException>(() => PdfMerger.Merge([PdfDocument.Open(text), PdfDocument.Open(text)], new MemoryStream(), options));
        Assert.True(ex.IsLimitExceeded);

        // Exactly at the limit is fine.
        using var output = new MemoryStream();
        PdfMerger.Merge([new MemoryStream(text), new MemoryStream(Fixture("07-xref-stream-pdf15.pdf"))], output, new PdfMergeOptions { MaxPages = 4 });
        Assert.Equal(4, PdfDocument.Open(output.ToArray()).PageCount);
    }

    [Fact]
    public void MaxInputBytes_Is_Enforced_Per_Input()
    {
        byte[] text = Fixture("04-multipage-text-and-state.pdf");
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() =>
            PdfMerger.Merge([new MemoryStream(text)], new MemoryStream(), new PdfMergeOptions { MaxInputBytes = 100 }));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void Inputs_Are_Enumerated_Lazily_So_Iterators_May_Dispose_Each_Stream_When_Advanced()
    {
        byte[][] sources = [Fixture("04-multipage-text-and-state.pdf"), Fixture("07-xref-stream-pdf15.pdf"), BuilderPdf()];
        byte[] expected = MergeBytes(sources);

        var opened = new List<Stream>();
        using var output = new MemoryStream();
        PdfMerger.Merge(OpenEach(sources, opened, s => new MemoryStream(s)), output);
        Assert.Equal(expected, output.ToArray());
        Assert.Equal(3, opened.Count);
        Assert.All(opened, s => Assert.False(s.CanRead)); // each was disposed by the iterator once it was advanced

        // An empty iterator is rejected without writing anything.
        using var empty = new MemoryStream();
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge(OpenEach([], opened, s => new MemoryStream(s)), empty));
        Assert.Equal(0, empty.Length);
    }

    [Fact]
    public async Task MergeAsync_Enumerates_Inputs_Lazily_And_Checks_Cancellation_Before_Advancing()
    {
        byte[][] sources = [Fixture("04-multipage-text-and-state.pdf"), Fixture("07-xref-stream-pdf15.pdf"), BuilderPdf()];
        byte[] expected = MergeBytes(sources);

        var opened = new List<Stream>();
        using var asyncOutput = AsyncOnlyStream.ForWriting();
        await PdfMerger.MergeAsync(OpenEach(sources, opened, s => AsyncOnlyStream.ForReading(s)), asyncOutput);
        Assert.Equal(expected, asyncOutput.ToArray());
        Assert.Equal(3, opened.Count);

        // Cancellation is checked before the sequence is advanced: a cancelled merge never asks for an input.
        opened.Clear();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PdfMerger.MergeAsync(OpenEach(sources, opened, s => new MemoryStream(s)), AsyncOnlyStream.ForWriting(), cancellationToken: cancelled.Token));
        Assert.Empty(opened);

        // An empty iterator is rejected without writing anything.
        using var empty = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => PdfMerger.MergeAsync(OpenEach([], opened, s => new MemoryStream(s)), empty));
        Assert.Equal(0, empty.Length);
    }

    [Fact]
    public void Stale_Generation_Reference_Does_Not_Resolve_To_The_Copied_Live_Object()
    {
        // Object 5 is at generation 1. The page reaches it first through the live "5 1 R", then through a stale "5 0 R".
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Live 5 1 R /Stale 5 0 R /StaleArray [5 0 R 5 1 R] >>");
        pdf.Object(5, 1, "<< /Secret (live) >>");
        pdf.XrefTable(6, "/Root 1 0 R");

        using var output = new MemoryStream();
        PdfMerger.Merge([new MemoryStream(pdf.ToArray())], output, new PdfMergeOptions { OpenOptions = PdfOpenOptions.Strict });

        using PdfDocument result = PdfDocument.Open(output.ToArray());
        PdfDictionary page = result.Pages[0].Dictionary;
        Assert.True(page.TryGetReference("Live", out PdfIndirectReference live));
        Assert.True(result.Resolve<PdfDictionary>(live)!.TryGetString("Secret", out _));
        Assert.False(page.ContainsKey("Stale"));
        Assert.True(page.TryGetArray("StaleArray", out PdfArray array, result));
        Assert.IsType<PdfNull>(array[0]);
        Assert.Equal(live, array[1]);
        Assert.Equal(1, CountObjects(result, d => d.ContainsKey("Secret")));
    }

    [Fact]
    public void Fractional_Page_Boxes_And_Resource_Numbers_Keep_Full_Precision()
    {
        double[] mediaBox = [0, 0.5, 612.123456789, 792.987654321];
        double[] cropBox = [1.0 / 3.0, 0.1 + 0.2, 600.000000001, 700.25];
        const double alpha = 0.123456789012;
        byte[] source = SinglePagePdf((writer, entries) =>
        {
            entries.RemoveAll(e => e.Key == "MediaBox");
            entries.Add(("MediaBox", A([.. mediaBox.Select(v => (PdfObject)new PdfReal(v))])));
            entries.Add(("CropBox", A([.. cropBox.Select(v => (PdfObject)new PdfReal(v))])));
            entries.Add(("Resources", D(("ExtGState", D(("G1", D(("ca", new PdfReal(alpha)))))))));
        });

        byte[] merged = MergeBytes([source]);

        using PdfDocument result = PdfDocument.Open(merged);
        PdfDictionary page = result.Pages[0].Dictionary;
        Assert.True(page.TryGetArray("MediaBox", out PdfArray media, result));
        Assert.True(media.TryGetNumbers(out double[] mediaValues));
        Assert.Equal(mediaBox, mediaValues);
        Assert.True(page.TryGetArray("CropBox", out PdfArray crop, result));
        Assert.True(crop.TryGetNumbers(out double[] cropValues));
        Assert.Equal(cropBox, cropValues);
        Assert.True(result.Pages[0].Resources.TryGetDictionary("ExtGState", out PdfDictionary states, result));
        Assert.True(states.TryGetDictionary("G1", out PdfDictionary state, result));
        Assert.True(state.TryGetNumber("ca", out double ca));
        Assert.Equal(alpha, ca);
    }

    [Fact]
    public void Hidden_Optional_Content_Stays_Hidden_In_The_Merged_Output()
    {
        byte[] layered = OptionalContentPdf("/BaseState /ON /OFF [6 0 R]");
        byte[] merged = MergeBytes([Fixture("07-xref-stream-pdf15.pdf"), layered, layered]);

        using PdfDocument result = PdfDocument.Open(merged);
        Assert.True(result.Catalog.TryGetDictionary("OCProperties", out PdfDictionary properties, result));
        Assert.True(properties.TryGetArray("OCGs", out PdfArray groups, result));
        Assert.True(properties.TryGetDictionary("D", out PdfDictionary config, result));
        Assert.True(config.TryGetArray("OFF", out PdfArray off, result));
        Assert.False(config.TryGetName("BaseState", out PdfName baseState, result) && !baseState.Is("ON"));

        // Each copy of the layered input has its own visible and hidden group; the unused third group is not copied.
        Assert.Equal(4, groups.Count);
        Assert.Equal(2, off.Count);
        foreach (int pageIndex in new[] { 1, 2 })
        {
            Assert.True(result.Pages[pageIndex].Resources.TryGetDictionary("Properties", out PdfDictionary layers, result));
            Assert.True(layers.TryGetReference("Visible", out PdfIndirectReference visible));
            Assert.True(layers.TryGetReference("Hidden", out PdfIndirectReference hidden));
            Assert.Contains(visible, groups);
            Assert.Contains(hidden, groups);
            Assert.Contains(hidden, off); // still hidden by default
            Assert.DoesNotContain(visible, off);
        }

        // Without layers, no /OCProperties is written.
        using PdfDocument plain = PdfDocument.Open(MergeBytes([Fixture("07-xref-stream-pdf15.pdf")]));
        Assert.False(plain.Catalog.ContainsKey("OCProperties"));
    }

    [Theory]
    [InlineData("/BaseState /OFF")]
    [InlineData("/BaseState /Unchanged")]
    [InlineData("/AS [<< /Event /View /Category [/View] /OCGs [6 0 R] >>]")]
    public void Unsupported_Optional_Content_Configurations_Are_Rejected(string configuration)
    {
        byte[] layered = OptionalContentPdf(configuration);
        using var output = new MemoryStream();
        Assert.Throws<NotSupportedException>(() => PdfMerger.Merge([new MemoryStream(layered)], output));
        Assert.Throws<NotSupportedException>(() => PdfMerger.Merge([PdfDocument.Open(layered)], new MemoryStream()));
    }

    [Fact]
    public async Task Any_Declared_Encrypt_Entry_Is_Rejected_Even_If_It_Does_Not_Resolve()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>");
        pdf.XrefTable(4, "/Root 1 0 R /Encrypt 99 0 R");
        byte[] bytes = pdf.ToArray();

        // The first input is opened and validated before the writer exists: a rejected first input writes nothing,
        // not even the %PDF- header.
        using var output = new MemoryStream();
        Assert.Throws<NotSupportedException>(() => PdfMerger.Merge([new MemoryStream(bytes)], output));
        Assert.Equal(0, output.Length);
        using var asyncOutput = new MemoryStream();
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfMerger.MergeAsync([new MemoryStream(bytes)], asyncOutput));
        Assert.Equal(0, asyncOutput.Length);

        // Encrypted documents cannot even be opened, so they never reach the merger.
        Assert.Throws<NotSupportedException>(() => PdfDocument.Open(bytes));
    }

    [Fact]
    public void A_Rejected_First_Input_Writes_Nothing()
    {
        byte[] valid = Fixture("07-xref-stream-pdf15.pdf");
        byte[] notPdf = TestHelpers.Latin1("this is not a PDF file at all");
        byte[] layered = OptionalContentPdf("/BaseState /OFF");

        using var garbage = new MemoryStream();
        Assert.Throws<PdfParseException>(() => PdfMerger.Merge([new MemoryStream(notPdf), new MemoryStream(valid)], garbage));
        Assert.Equal(0, garbage.Length);

        using var unsupported = new MemoryStream();
        Assert.Throws<NotSupportedException>(() => PdfMerger.Merge([new MemoryStream(layered), new MemoryStream(valid)], unsupported));
        Assert.Equal(0, unsupported.Length);

        using var tooLarge = new MemoryStream();
        Assert.Throws<ImageCodecException>(() => PdfMerger.Merge([new MemoryStream(valid)], tooLarge, new PdfMergeOptions { MaxInputBytes = 10 }));
        Assert.Equal(0, tooLarge.Length);
    }

    [Theory]
    [InlineData("1.0", true)]
    [InlineData("1.4", true)]
    [InlineData("1.7", true)]
    [InlineData("2.0", true)]
    [InlineData("1.", false)]
    [InlineData(".5", false)]
    [InlineData("1.8", false)]
    [InlineData("1.10", false)]
    [InlineData("2.1", false)]
    [InlineData("1..5", false)]
    [InlineData("", false)]
    public void Only_Well_Formed_Pdf_Versions_Are_Carried_Over(string version, bool valid) =>
        Assert.Equal(valid, PdfMerger.IsValidVersion(version));

    [Fact]
    public void Malformed_Catalog_Version_Is_Not_Written()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R /Version /9. >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>");
        pdf.XrefTable(4, "/Root 1 0 R");
        byte[] bytes = pdf.ToArray();

        using PdfDocument result = PdfDocument.Open(MergeBytes([bytes]));
        Assert.False(result.Catalog.ContainsKey("Version"));
        using var output = new MemoryStream();
        PdfMerger.Merge([PdfDocument.Open(bytes)], output);
        Assert.Equal("1.4", PdfDocument.Open(output.ToArray()).HeaderVersion);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Merge_Copies_Overlong_Numbers_As_Finite_Reals()
    {
        // Regression: a 400-digit number parsed as infinity, which PdfDocument.Open accepted but PdfMerger.Merge then
        // failed to write with an ArgumentOutOfRangeException. It must now open, merge and read back as a finite real.
        byte[] source = OverlongNumberPdf();
        using (PdfDocument opened = PdfDocument.Open(source))
        {
            PdfArray numbers = Assert.IsType<PdfArray>(opened.Pages[0].Dictionary.Get("Numbers", opened));
            Assert.All(numbers, n => Assert.True(n.TryGetNumber(out double v) && double.IsFinite(v)));
        }

        byte[] merged = MergeBytes([source, source]);

        using PdfDocument result = PdfDocument.Open(merged);
        Assert.Equal(2, result.PageCount);
        foreach (PdfPage page in result.Pages)
        {
            PdfArray numbers = Assert.IsType<PdfArray>(page.Dictionary.Get("Numbers", result));
            Assert.Equal((double)float.MaxValue, Assert.IsType<PdfReal>(numbers[0]).Value);
            Assert.Equal(-(double)float.MaxValue, Assert.IsType<PdfReal>(numbers[1]).Value);
        }
    }

    /// <summary>
    /// A one-page PDF whose page has <c>/Numbers [9…9 -9…9]</c> with 400-digit numbers. The numbers replace same-length
    /// string placeholders after writing, so the cross-reference offsets stay valid.
    /// </summary>
    private static byte[] OverlongNumberPdf()
    {
        string placeholder = new('X', 399); // written as "(XXX…)": 401 bytes
        byte[] pdf = RenderTestHelpers.PagePdf("", pageEntries: ("Numbers", A(new PdfString(Encoding.Latin1.GetBytes(placeholder)), new PdfString(Encoding.Latin1.GetBytes(placeholder.ToLowerInvariant())))));
        string text = Encoding.Latin1.GetString(pdf);
        Assert.Contains($"({placeholder})", text, StringComparison.Ordinal);
        text = text.Replace($"({placeholder})", " " + new string('9', 400), StringComparison.Ordinal)
                   .Replace($"({placeholder.ToLowerInvariant()})", "-" + new string('9', 400), StringComparison.Ordinal);
        return Encoding.Latin1.GetBytes(text);
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(TestHelpers.FixturePath(name));

    private static byte[] MergeBytes(IEnumerable<byte[]> sources)
    {
        using var output = new MemoryStream();
        PdfMerger.Merge(sources.Select(s => (Stream)new MemoryStream(s)), output);
        return output.ToArray();
    }

    /// <summary>An iterator that opens each source in a <c>using</c> block, as a caller streaming from files would.</summary>
    private static IEnumerable<Stream> OpenEach(byte[][] sources, List<Stream> opened, Func<byte[], Stream> open)
    {
        foreach (byte[] source in sources)
        {
            using Stream stream = open(source);
            opened.Add(stream);
            yield return stream;
        }
    }

    /// <summary>
    /// One page with two optional content groups in its <c>/Properties</c> (6 0 R "Hidden", 7 0 R "Visible") and an
    /// unused third (8 0 R); <paramref name="configuration"/> is the body of the default configuration <c>/D</c>.
    /// </summary>
    private static byte[] OptionalContentPdf(string configuration)
    {
        byte[] content = TestHelpers.Latin1("/OC /Hidden BDC 1 0 0 rg 0 0 50 50 re f EMC /OC /Visible BDC 0 0 1 rg 50 50 50 50 re f EMC");
        var pdf = new PdfTestBuilder("1.5");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [6 0 R 7 0 R 8 0 R] /D << " + configuration + " >> >> >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R /Resources << /Properties << /Hidden 6 0 R /Visible 7 0 R >> >> >>");
        pdf.Stream(4, "", content);
        pdf.Object(6, "<< /Type /OCG /Name (Hidden) >>");
        pdf.Object(7, "<< /Type /OCG /Name (Visible) >>");
        pdf.Object(8, "<< /Type /OCG /Name (Unused) >>");
        pdf.XrefTable(9, "/Root 1 0 R");
        return pdf.ToArray();
    }

    private static bool IsFont(PdfDictionary d) => d.IsName("Type", "Font");

    private static bool IsIccProfile(PdfDictionary d) => d.ContainsKey("N") && d.ContainsKey("Alternate");

    private static int CountObjects(PdfDocument document, Func<PdfDictionary, bool> predicate) =>
        document.CrossReferenceTable.Entries.Keys.Count(n => document.GetObject(n) switch
        {
            PdfDictionary d => predicate(d),
            PdfStream s => predicate(s.Dictionary),
            _ => false,
        });

    private static void PdfReference(PdfDictionary resources, string category, string name, out PdfIndirectReference reference)
    {
        Assert.True(resources.TryGetDictionary(category, out PdfDictionary dictionary));
        Assert.True(dictionary.TryGetReference(name, out reference));
    }

    /// <summary>A PdfDocumentBuilder PDF: text pages, vector drawing, and three ICC-tagged image pages sharing one profile.</summary>
    private static byte[] BuilderPdf()
    {
        byte[] p3 = IccTestProfiles.DisplayP3();
        var builder = new PdfDocumentBuilder { Title = "Builder" };
        builder.AddTextPage("Merged text page");
        builder.AddPage(page => page
            .DrawText("Vector", 72, 700, fontSize: 24, font: PdfStandardFont.TimesBold)
            .DrawLine(72, 650, 300, 650, lineWidth: 3)
            .DrawRectangle(72, 500, 120, 80, fillColor: new RgbaColor(200, 30, 30)), PdfPageSize.A5);
        for (int i = 0; i < 3; i++)
        {
            builder.AddImagePage(Pattern(10 + i, 8, PixelFormat.Rgb24).WithIccProfile(p3));
        }

        return builder.ToArray();
    }

    /// <summary>A large (over the 4 MiB spill threshold), incompressible one-image PDF.</summary>
    private static byte[] LargeImagePdf()
    {
        var image = new RasterImage(1300, 1200, PixelFormat.Rgb24);
        new Random(42).NextBytes(image.Data);
        return new PdfDocumentBuilder().AddImagePage(image, new PdfImageEncodingOptions { UsePngPredictor = false }).ToArray();
    }

    /// <summary>
    /// Two pages that inherit <c>/MediaBox</c>, <c>/Rotate</c> and an indirect <c>/Resources</c> from the root
    /// <c>/Pages</c> node and <c>/CropBox</c> from an intermediate node; the second overrides <c>/Rotate 0</c>.
    /// </summary>
    private static byte[] InheritedAttributesPdf()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference root = writer.Allocate();
        PdfIndirectReference middle = writer.Allocate();
        PdfIndirectReference font = writer.WriteObject(RenderTestHelpers.StandardFont("Helvetica"));
        PdfIndirectReference resources = writer.WriteObject(D(("Font", D(("F1", font)))));
        PdfIndirectReference content1 = writer.WriteObject(new PdfStream(PdfDictionary.Empty, TestHelpers.Latin1("0 0 1 rg 20 20 100 50 re f BT /F1 18 Tf 20 200 Td (Inherited) Tj ET")));
        PdfIndirectReference content2 = writer.WriteObject(new PdfStream(
            D(("Filter", N("FlateDecode"))),
            TestHelpers.ZlibCompress(TestHelpers.Latin1("1 0 0 rg 50 50 m 150 250 l 10 w S BT /F1 12 Tf 30 30 Td (Two) Tj ET"))));
        PdfIndirectReference page1 = writer.WriteObject(D(
            ("Type", N("Page")), ("Parent", middle), ("Contents", content1), ("StructParents", I(0)), ("B", A())));
        PdfIndirectReference page2 = writer.WriteObject(D(("Type", N("Page")), ("Parent", middle), ("Contents", content2), ("Rotate", I(0))));
        writer.WriteObject(middle, D(
            ("Type", N("Pages")), ("Parent", root), ("Kids", A(page1, page2)), ("Count", I(2)), ("CropBox", A(I(5), I(5), I(195), I(295)))));
        writer.WriteObject(root, D(
            ("Type", N("Pages")), ("Kids", A(middle)), ("Count", I(2)),
            ("MediaBox", A(I(0), I(0), I(200), I(300))), ("Rotate", I(90)), ("Resources", resources)));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", root)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    /// <summary>
    /// Two pages: page 1 has a link annotation whose <c>/P</c> is page 1 and whose <c>/Dest</c> is page 2, a link with a
    /// <c>/GoTo</c> action to page 2 and one with a <c>/GoTo</c> action to page 1; page 2 has stray references to page 1
    /// and to the catalog.
    /// </summary>
    private static byte[] CrossReferencingPdf()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference root = writer.Allocate();
        PdfIndirectReference page1 = writer.Allocate();
        PdfIndirectReference page2 = writer.Allocate();
        PdfIndirectReference link = writer.WriteObject(D(
            ("Type", N("Annot")), ("Subtype", N("Link")), ("Rect", A(I(10), I(10), I(50), I(50))), ("P", page1), ("Dest", A(page2, N("Fit")))));
        PdfIndirectReference goToOther = writer.WriteObject(D(
            ("Type", N("Annot")), ("Subtype", N("Link")), ("Rect", A(I(50), I(50), I(60), I(60))),
            ("A", writer.WriteObject(D(("S", N("GoTo")), ("D", A(page2, N("Fit"))))))));
        PdfIndirectReference goToSelf = writer.WriteObject(D(
            ("Type", N("Annot")), ("Subtype", N("Link")), ("Rect", A(I(60), I(60), I(70), I(70))),
            ("A", D(("S", N("GoTo")), ("D", A(page1, N("XYZ"), PdfNull.Instance, PdfNull.Instance, PdfNull.Instance))))));
        PdfIndirectReference content = writer.WriteObject(new PdfStream(PdfDictionary.Empty, TestHelpers.Latin1("0 g 10 10 40 40 re f")));
        writer.WriteObject(page1, D(
            ("Type", N("Page")), ("Parent", root), ("MediaBox", A(I(0), I(0), I(100), I(100))), ("Contents", content),
            ("Annots", A(link, goToOther, goToSelf))));
        writer.WriteObject(page2, D(
            ("Type", N("Page")), ("Parent", root), ("MediaBox", A(I(0), I(0), I(100), I(100))), ("Contents", content),
            ("Neighbour", page1), ("Root", catalog)));
        writer.WriteObject(root, D(("Type", N("Pages")), ("Kids", A(page1, page2)), ("Count", I(2))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", root)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    /// <summary>A page whose <c>/Loop</c> entry starts a reference cycle (A → B → A, B → B).</summary>
    private static byte[] CyclicPdf() => SinglePagePdf((writer, entries) =>
    {
        PdfIndirectReference a = writer.Allocate();
        PdfIndirectReference b = writer.Allocate();
        writer.WriteObject(a, D(("Next", b)));
        writer.WriteObject(b, D(("Next", a), ("Self", b)));
        entries.Add(("Loop", a));
    });

    private static byte[] SinglePagePdf(Action<PdfWriter, List<(string Key, PdfObject Value)>> extra)
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference root = writer.Allocate();
        var entries = new List<(string Key, PdfObject Value)> { ("Type", N("Page")), ("Parent", root), ("MediaBox", A(I(0), I(0), I(100), I(100))) };
        extra(writer, entries);
        PdfIndirectReference page = writer.WriteObject(D([.. entries]));
        writer.WriteObject(root, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", root)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    private static byte[] EmptyPdf()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference root = writer.WriteObject(D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
        PdfIndirectReference catalog = writer.WriteObject(D(("Type", N("Catalog")), ("Pages", root)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    /// <summary>A synchronous, non-seekable read-only stream (forces the streaming backend to copy, and spill).</summary>
    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
