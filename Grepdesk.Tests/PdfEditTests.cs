using System.Text;
using Grepdesk.Core.Viewer;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Grepdesk.Tests;

public class PdfEditTests
{
    private static readonly PdfColor Yellow = PdfColor.Parse("#FFE14D");
    private static readonly PdfColor Blue = PdfColor.Parse("#1E66F5");

    /// <summary>A4 pages, each with its label in 24 pt Helvetica near the top left.</summary>
    private static byte[] SamplePdf(params string[] labels)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var label in labels)
            builder.AddPage(PageSize.A4).AddText(label, 24, new PdfPoint(60, 760), font);
        return builder.Build();
    }

    private static string[] PageTexts(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return document.GetPages().Select(p => p.Text).ToArray();
    }

    private static PdfEditDocument Edit(byte[] pdf) => PdfEditDocument.Open(pdf, CancellationToken.None);

    [Fact]
    public void Rotating_a_page_appends_a_revision_and_keeps_the_original_bytes()
    {
        var original = SamplePdf("One", "Two");
        using var edit = Edit(original);
        edit.RotatePages([1], 1);
        Assert.True(edit.IsDirty);

        var saved = edit.Build();
        Assert.True(saved.AsSpan().StartsWith(original), "An incremental update keeps the original bytes in front.");
        using (var document = PdfDocument.Open(saved))
        {
            Assert.Equal(0, document.GetPage(1).Rotation.Value);
            Assert.Equal(90, document.GetPage(2).Rotation.Value);
        }
        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        Assert.True(renderer.PageSizes[0].Height > renderer.PageSizes[0].Width);
        Assert.True(renderer.PageSizes[1].Width > renderer.PageSizes[1].Height);
    }

    [Fact]
    public void Deleting_and_moving_pages_changes_their_order()
    {
        using var edit = Edit(SamplePdf("One", "Two", "Three"));
        Assert.True(edit.DeletePages([0]));
        edit.MovePage(1, 0);

        var saved = edit.Build();
        Assert.Equal(["Three", "Two"], PageTexts(saved));
        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        Assert.Equal(2, renderer.TotalPages);
        Assert.Contains("Three", renderer.GetText(0)!.Text);
    }

    [Fact]
    public void Deleting_every_page_is_refused()
    {
        using var edit = Edit(SamplePdf("One", "Two"));
        Assert.False(edit.DeletePages([0, 1]));
        Assert.False(edit.IsDirty);
    }

    [Fact]
    public void Undo_and_redo_step_through_edits_and_the_dirty_flag_follows()
    {
        using var edit = Edit(SamplePdf("One", "Two"));
        var changes = new List<PdfEditChange>();
        edit.Changed += changes.Add;

        edit.RotatePages([0], 1);
        edit.DeletePages([1]);
        Assert.Equal(1, edit.PageCount);

        edit.Undo();
        Assert.Equal(2, edit.PageCount);
        Assert.Equal(90, edit.GetGeometry(0).Rotation);
        edit.Undo();
        Assert.False(edit.IsDirty);
        Assert.False(edit.CanUndo);

        edit.Redo();
        Assert.True(edit.IsDirty);
        Assert.Equal(90, edit.GetGeometry(0).Rotation);
        Assert.All(changes, c => Assert.True(c.Layout));
    }

    [Fact]
    public void Annotation_edits_report_only_the_page_they_touched()
    {
        using var edit = Edit(SamplePdf("One", "Two"));
        PdfEditChange? change = null;
        edit.Changed += c => change = c;
        edit.AddInk(1, [[(10, 10), (50, 50)]], 595, 842, 2, Blue);
        Assert.NotNull(change);
        Assert.False(change.Layout);
        Assert.Equal([1], change.Pages);
    }

    [Fact]
    public void Highlight_over_selected_text_is_saved_with_its_quad_points_and_drawn()
    {
        var original = SamplePdf("Highlight me");
        using var edit = Edit(original);
        using var before = PdfRenderer.Open(original, CancellationToken.None);
        var text = before.GetText(0)!;
        var size = before.PageSizes[0];
        var rects = text.SelectionRects(0, text.Length);

        Assert.NotNull(edit.AddTextMarkup(0, PdfMarkupKind.Highlight, rects, size.Width, size.Height, Yellow, "Highlight me"));
        var saved = edit.Build();

        using (var document = PdfDocument.Open(saved))
        {
            var page = document.GetPage(1);
            var annotation = Assert.Single(page.GetAnnotations());
            Assert.Equal(AnnotationType.Highlight, annotation.Type);
            Assert.Equal("Highlight me", annotation.Content);
            var quad = Assert.Single(annotation.QuadPoints);
            var letters = page.Letters;
            var left = letters.Min(l => l.GlyphRectangle.Left);
            var right = letters.Max(l => l.GlyphRectangle.Right);
            Assert.InRange(quad.Points[0].X, left - 3, left + 3);
            Assert.InRange(quad.Points[1].X, right - 3, right + 3);
        }

        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        var image = renderer.Render(0, 1)!;
        var box = rects[0];
        var yellow = 0;
        for (var y = (int)box.Top + 1; y < (int)box.Bottom; y++)
        for (var x = (int)box.Left + 1; x < (int)box.Right; x++)
        {
            var (b, g, r, a) = Pixel(image, x, y);
            if (a > 200 && r > 200 && g > 180 && b < 140) yellow++;
        }
        Assert.True(yellow > 50, $"Only {yellow} yellow pixels under the highlight.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Viewer_points_on_a_turned_page_map_to_the_page_coordinates_of_its_text(int quarterTurns)
    {
        var original = SamplePdf("Turned");
        using var turn = Edit(original);
        turn.RotatePages([0], quarterTurns);
        var turned = turn.Build();

        using var renderer = PdfRenderer.Open(turned, CancellationToken.None);
        using var edit = Edit(turned);
        // PdfPig reports letters on a turned page as shown; unturned, they are in the page's own coordinates.
        using var document = PdfDocument.Open(original);
        var size = renderer.PageSizes[0];
        var text = renderer.GetText(0)!;
        var geometry = edit.GetGeometry(0);
        Assert.Equal(90 * quarterTurns, geometry.Rotation);

        var letters = document.GetPage(1).Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();
        var shown = Enumerable.Range(0, text.Length).Where(i => !char.IsWhiteSpace(text.Text[i]) && !text.Boxes[i].IsEmpty).ToList();
        Assert.Equal(letters.Count, shown.Count);
        for (var i = 0; i < letters.Count; i++)
        {
            var box = text.Boxes[shown[i]];
            var user = geometry.FromDisplay(box.CenterX, box.CenterY, size.Width, size.Height);
            var glyph = letters[i].GlyphRectangle;
            Assert.InRange(user.X, glyph.Left - 2, glyph.Right + 2);
            Assert.InRange(user.Y, glyph.Bottom - 2, glyph.Top + 2);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Typed_text_reads_upright_as_the_page_is_shown(int quarterTurns)
    {
        using var turn = Edit(SamplePdf(""));
        turn.RotatePages([0], quarterTurns);
        using var edit = Edit(turn.Build());

        var size = edit.GetGeometry(0);
        var (w, h) = (size.DisplayWidth, size.DisplayHeight);
        // One wide line, then three empty ones: the ink must be wide and at the top of the box.
        var typed = "WWWWWWWWWW\n\n\n";
        Assert.NotNull(edit.AddFreeText(0, 100, 100, typed, 20, Blue, w, h));
        var saved = edit.Build();

        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        var image = renderer.Render(0, 1)!;
        var (boxW, boxH) = PdfFreeText.Measure(typed, 20);
        var ink = InkBounds(image, 90, 90, 100 + boxW + 10, 100 + boxH + 10, (b, g, r) => b > 150 && r < 120);
        Assert.NotNull(ink);
        var (left, top, right, bottom) = ink.Value;
        Assert.True(right - left > 3 * (bottom - top), $"Ink is {right - left}×{bottom - top}: the text isn't upright.");
        Assert.True(top < 100 + boxH / 3, $"Ink starts at {top}: the text is upside down.");
    }

    [Fact]
    public void Typed_turkish_text_is_kept_as_the_note_and_drawn()
    {
        using var edit = Edit(SamplePdf(""));
        var g = edit.GetGeometry(0);
        const string typed = "Merhaba ğüşİıöç";
        edit.AddFreeText(0, 50, 50, typed, 14, Blue, g.DisplayWidth, g.DisplayHeight);
        var saved = edit.Build();

        using (var document = PdfDocument.Open(saved))
        {
            var annotation = Assert.Single(document.GetPage(1).GetAnnotations());
            Assert.Equal(AnnotationType.FreeText, annotation.Type);
            Assert.Equal(typed, annotation.Content);
        }
        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        Assert.NotNull(InkBounds(renderer.Render(0, 1)!, 45, 45, 250, 80, (b, g2, r) => b > 150 && r < 120));
    }

    [Theory]
    [InlineData("ğüşİıöçĞÜŞÖÇ")]
    [InlineData("ȘșȚțĢķ€—")]
    public void Letters_outside_winansi_are_drawn_with_helvetica_glyphs(string text)
    {
        var font = new HelveticaText([text]);
        Assert.DoesNotContain((byte)'?', font.Encode(text));
        Assert.Equal((byte)'?', Assert.Single(font.Encode("☃")));
    }

    [Fact]
    public void Pen_strokes_are_saved_as_ink()
    {
        using var edit = Edit(SamplePdf(""));
        var g = edit.GetGeometry(0);
        edit.AddInk(0, [[(100, 300), (200, 300), (200, 400)]], g.DisplayWidth, g.DisplayHeight, 4, Blue);
        var saved = edit.Build();

        using (var document = PdfDocument.Open(saved))
            Assert.Equal(AnnotationType.Ink, Assert.Single(document.GetPage(1).GetAnnotations()).Type);
        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        var ink = InkBounds(renderer.Render(0, 1)!, 80, 280, 220, 420, (b, g2, r) => b > 150 && r < 120);
        Assert.NotNull(ink);
        Assert.InRange(ink.Value.Left, 95, 105);
        Assert.InRange(ink.Value.Bottom, 395, 405);
    }

    [Fact]
    public void An_annotation_saved_earlier_can_be_removed()
    {
        using var first = Edit(SamplePdf("Note"));
        var g = first.GetGeometry(0);
        first.AddInk(0, [[(100, 100), (150, 150)]], g.DisplayWidth, g.DisplayHeight, 3, Blue);
        var annotated = first.Build();

        using var edit = Edit(annotated);
        var info = Assert.Single(edit.GetAnnotations(0, g.DisplayWidth, g.DisplayHeight));
        Assert.Equal("Ink", info.Subtype);
        Assert.InRange(info.Bounds.Left, 95, 101);
        Assert.True(edit.RemoveAnnotation(0, info.Id));
        Assert.Empty(edit.GetAnnotations(0, g.DisplayWidth, g.DisplayHeight));

        using var document = PdfDocument.Open(edit.Build());
        Assert.Empty(document.GetPage(1).GetAnnotations());
    }

    [Fact]
    public void Pages_inserted_from_another_pdf_are_copied_in()
    {
        var other = Path.Combine(Path.GetTempPath(), $"grepdesk-pdfedit-{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(other, SamplePdf("Other one", "Other two"));
            using var edit = Edit(SamplePdf("One", "Two"));
            var insert = PdfEditDocument.ReadInsertSource(other, CancellationToken.None);
            Assert.Equal(2, insert.PageCount);
            edit.InsertPages(insert, 1);

            var saved = edit.Build();
            Assert.Equal(["One", "Other one", "Other two", "Two"], PageTexts(saved));
            using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
            Assert.Equal(4, renderer.TotalPages);
            Assert.Contains("Other two", renderer.GetText(2)!.Text);
        }
        finally
        {
            File.Delete(other);
        }
    }

    [Fact]
    public void Extracted_pages_make_a_new_file_with_only_those_pages()
    {
        var original = SamplePdf("One", "Two", "Three");
        using var edit = Edit(original);
        edit.RotatePages([2], 1);

        var extracted = edit.ExtractPages([2, 0]);
        Assert.False(extracted.AsSpan().StartsWith(original));
        Assert.Equal(["Three", "One"], PageTexts(extracted));
        using (var document = PdfDocument.Open(extracted))
            Assert.Equal(90, document.GetPage(1).Rotation.Value);
        Assert.DoesNotContain("Two", Encoding.Latin1.GetString(extracted));
        using var renderer = PdfRenderer.Open(extracted, CancellationToken.None);
        Assert.Equal(2, renderer.TotalPages);
    }

    [Fact]
    public void Saving_twice_appends_two_revisions_to_the_file()
    {
        var path = Path.Combine(Path.GetTempPath(), $"grepdesk-pdfedit-{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(path, SamplePdf("One", "Two"));
            using (var edit = PdfEditDocument.Open(path, CancellationToken.None))
            {
                edit.RotatePages([0], 1);
                edit.Save(path);
                Assert.False(edit.IsDirty);
            }
            using (var edit = PdfEditDocument.Open(path, CancellationToken.None))
            {
                Assert.Equal(90, edit.GetGeometry(0).Rotation);
                edit.RotatePages([0], 1);
                edit.DeletePages([1]);
                edit.Save(path);
            }

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(3, CountOf(bytes, "%%EOF"u8));
            using var document = PdfDocument.Open(bytes);
            Assert.Equal(1, document.NumberOfPages);
            Assert.Equal(180, document.GetPage(1).Rotation.Value);
            Assert.False(File.Exists(path + ".grepdesk-save"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_file_with_a_cross_reference_stream_gets_a_stream_revision()
    {
        var original = HandMadePdf(xrefStream: true,
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Contents 4 0 R /Resources << >> >>",
            Stream("0 0 1 rg 10 10 100 100 re f"));
        Assert.Equal((true), PdfEditDocument.FindStartXref(original)?.IsStream);

        using var edit = Edit(original);
        edit.RotatePages([0], 1);
        var saved = edit.Build();

        Assert.True(saved.AsSpan().StartsWith(original));
        Assert.True(PdfEditDocument.FindStartXref(saved)?.IsStream);
        using (var document = PdfDocument.Open(saved))
            Assert.Equal(90, document.GetPage(1).Rotation.Value);
        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        Assert.Equal((200d, 300d), renderer.PageSizes[0]);
    }

    [Fact]
    public void A_nested_page_tree_is_flattened_with_its_inherited_attributes()
    {
        // Pages 4 and 5 inherit their size, turn and resources from node 3.
        var original = HandMadePdf(xrefStream: false,
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 6 0 R] /Count 3 >>",
            "<< /Type /Pages /Parent 2 0 R /Kids [4 0 R 5 0 R] /Count 2 /MediaBox [0 0 400 250] /Rotate 90 /Resources << >> >>",
            "<< /Type /Page /Parent 3 0 R /Contents 7 0 R >>",
            "<< /Type /Page /Parent 3 0 R /Contents 7 0 R >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 7 0 R /Resources << >> >>",
            Stream("1 0 0 rg 10 10 50 50 re f"));

        using var edit = Edit(original);
        Assert.Equal(90, edit.GetGeometry(0).Rotation);
        Assert.Equal(250, edit.GetGeometry(0).DisplayWidth);
        edit.DeletePages([1]);
        edit.MovePage(1, 0);
        var saved = edit.Build();

        using (var document = PdfDocument.Open(saved))
        {
            Assert.Equal(2, document.NumberOfPages);
            Assert.Equal(100, document.GetPage(1).Width);
            Assert.Equal(90, document.GetPage(2).Rotation.Value);
            Assert.Equal(400, document.GetPage(2).MediaBox.Bounds.Width);
        }
        using var renderer = PdfRenderer.Open(saved, CancellationToken.None);
        Assert.Equal((100d, 100d), renderer.PageSizes[0]);
        Assert.Equal((250d, 400d), renderer.PageSizes[1]);
    }

    [Theory]
    [InlineData("1-3, 5", 10, new[] { 0, 1, 2, 4 })]
    [InlineData(" 4 ", 10, new[] { 3 })]
    [InlineData("3-1;2", 10, new[] { 2, 1, 0 })]
    [InlineData("2–4", 10, new[] { 1, 2, 3 })]
    public void Page_ranges_parse_as_typed(string text, int pageCount, int[] expected) =>
        Assert.Equal(expected, PdfEditDocument.ParsePageRanges(text, pageCount));

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("11")]
    [InlineData("1-")]
    [InlineData("a")]
    [InlineData("2-12")]
    public void Malformed_or_out_of_range_page_ranges_are_rejected(string text) =>
        Assert.Null(PdfEditDocument.ParsePageRanges(text, 10));

    [Fact]
    public void Geometry_round_trips_between_viewer_and_page_coordinates()
    {
        foreach (var rotation in new[] { 0, 90, 180, 270 })
        {
            var g = new PdfPageGeometry(10, 20, 310, 420, rotation);
            var p = g.FromDisplayFraction(0.25, 0.75);
            var (fx, fy) = g.ToDisplayFraction(p);
            Assert.Equal(0.25, fx, 6);
            Assert.Equal(0.75, fy, 6);
            Assert.InRange(p.X, 10, 310);
            Assert.InRange(p.Y, 20, 420);
        }
        Assert.Equal(new PdfUserPoint(10, 420), new PdfPageGeometry(10, 20, 310, 420, 0).FromDisplayFraction(0, 0));
        Assert.Equal(new PdfUserPoint(10, 20), new PdfPageGeometry(10, 20, 310, 420, 90).FromDisplayFraction(0, 0));
        Assert.Equal(270, PdfPageGeometry.NormalizeRotation(-90));
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private static (byte B, byte G, byte R, byte A) Pixel(PdfPageImage image, int x, int y)
    {
        var i = (y * image.Width + x) * 4;
        return (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2], image.Pixels[i + 3]);
    }

    /// <summary>The box around pixels in a region (in pixels of a 1 px/pt render) that pass the color test.</summary>
    private static (int Left, int Top, int Right, int Bottom)? InkBounds(PdfPageImage image, double x0, double y0, double x1, double y1,
        Func<byte, byte, byte, bool> isInk)
    {
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        for (var y = Math.Max(0, (int)y0); y < Math.Min(image.Height, (int)y1); y++)
        for (var x = Math.Max(0, (int)x0); x < Math.Min(image.Width, (int)x1); x++)
        {
            var (b, g, r, a) = Pixel(image, x, y);
            if (a < 128 || !isInk(b, g, r)) continue;
            left = Math.Min(left, x); top = Math.Min(top, y);
            right = Math.Max(right, x); bottom = Math.Max(bottom, y);
        }
        return right < 0 ? null : (left, top, right, bottom);
    }

    private static int CountOf(byte[] bytes, ReadOnlySpan<byte> needle)
    {
        var count = 0;
        var span = bytes.AsSpan();
        int at;
        while ((at = span.IndexOf(needle)) >= 0)
        {
            count++;
            span = span[(at + needle.Length)..];
        }
        return count;
    }

    private static string Stream(string content) => $"<< /Length {content.Length} >>\nstream\n{content}\nendstream";

    /// <summary>A PDF from object bodies numbered 1, 2, ..., closed by an xref table or an (uncompressed) xref stream.</summary>
    private static byte[] HandMadePdf(bool xrefStream, params string[] objects)
    {
        var output = new MemoryStream();
        void Write(string text) => output.Write(Encoding.Latin1.GetBytes(text));
        Write("%PDF-1.5\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(output.Position);
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var start = output.Position;
        var size = objects.Length + 1;
        if (!xrefStream)
        {
            Write($"xref\n0 {size}\n0000000000 65535 f\r\n");
            foreach (var offset in offsets) Write($"{offset:D10} 00000 n\r\n");
            Write($"trailer\n<< /Size {size} /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n");
            return output.ToArray();
        }

        offsets.Add(start); // the xref stream lists itself
        var rows = new MemoryStream();
        rows.Write([0, 0, 0, 0, 0, 0xFF, 0xFF]);
        foreach (var offset in offsets)
            rows.Write([1, (byte)(offset >> 24), (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset, 0, 0]);
        var data = rows.ToArray();
        Write($"{size} 0 obj\n<< /Type /XRef /Size {size + 1} /W [1 4 2] /Root 1 0 R /Length {data.Length} >>\nstream\n");
        output.Write(data);
        Write($"\nendstream\nendobj\nstartxref\n{start}\n%%EOF\n");
        return output.ToArray();
    }
}
