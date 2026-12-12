using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace Grepdesk.Core.Viewer;

public enum PdfEditProblem
{
    /// <summary>Password protected or encrypted: new objects would have to be encrypted too.</summary>
    Encrypted,

    /// <summary>The page tree can't be followed the way readers show it.</summary>
    Damaged,

    TooLarge,
}

public sealed class PdfEditException(PdfEditProblem problem, string message, Exception? inner = null) : Exception(message, inner)
{
    public PdfEditProblem Problem { get; } = problem;
}

/// <summary>Identifies an annotation on a page: one already in a file, or one added in this session.</summary>
public sealed record PdfAnnotationId
{
    internal int Source { get; init; }
    internal IndirectReference? Existing { get; init; }
    internal long Added { get; init; }
}

/// <summary>An annotation the user can remove, with its box as the viewer shows the page.</summary>
public sealed record PdfAnnotationInfo(PdfAnnotationId Id, string Subtype, PdfCharBox Bounds);

/// <summary>What an edit touched: <see cref="Layout"/> when pages moved, came, went or turned; otherwise the pages whose annotations changed.</summary>
public sealed record PdfEditChange(bool Layout, IReadOnlyList<int> Pages);

/// <summary>Pages read from another PDF, ready to be inserted.</summary>
public sealed class PdfInsertSource
{
    internal PdfInsertSource(object source, int pageCount)
    {
        Source = source;
        PageCount = pageCount;
    }

    internal object Source { get; }

    public int PageCount { get; }
}

/// <summary>
/// A PDF being edited: pages turned, deleted, reordered or brought in from
/// other PDFs, and annotations (highlights, pen strokes, typed text) added or
/// removed. Edits are kept as a list of page states with undo and redo, and
/// nothing is written until <see cref="Save"/>.
/// <para>
/// Saving appends an incremental update: the original bytes stay exactly as
/// they were and a new revision after them replaces only the objects that
/// changed, as Acrobat does. Content streams, fonts, forms and signatures
/// are never rewritten (an earlier signature still verifies its revision).
/// Only a file whose cross-reference can't be found is written anew.
/// </para>
/// </summary>
public sealed class PdfEditDocument : IDisposable
{
    /// <summary>The file and the edited copy are both held in memory while editing.</summary>
    public const long MaxBytes = 512L * 1024 * 1024;

    private static readonly HashSet<string> FixedSubtypes = new(StringComparer.Ordinal) { "Widget", "Link", "Popup" };

    private readonly object _gate = new();
    private readonly List<Source> _sources = [];
    private readonly Stack<ImmutableList<PageState>> _undo = new();
    private readonly Stack<ImmutableList<PageState>> _redo = new();
    private volatile ImmutableList<PageState> _pages;
    private volatile ImmutableList<PageState> _saved;
    private long _nextAnnotationId = 1;
    private bool _disposed;

    public event Action<PdfEditChange>? Changed;

    private PdfEditDocument(Source main)
    {
        _sources.Add(main);
        _pages = main.Pages.Select(p => new PageState(0, p.Ref, p.Rotation, [], [])).ToImmutableList();
        _saved = _pages;
    }

    public static PdfEditDocument Open(string path, CancellationToken ct)
    {
        var bytes = ReadLimited(path);
        return new PdfEditDocument(Source.Load(bytes, ct));
    }

    public static PdfEditDocument Open(byte[] bytes, CancellationToken ct) => new(Source.Load(bytes, ct));

    /// <summary>Reads another PDF whose pages <see cref="InsertPages"/> can bring in. Off the UI thread.</summary>
    public static PdfInsertSource ReadInsertSource(string path, CancellationToken ct)
    {
        var source = Source.Load(ReadLimited(path), ct);
        return new PdfInsertSource(source, source.Pages.Count);
    }

    private static byte[] ReadLimited(string path)
    {
        var length = new FileInfo(path).Length;
        if (length > MaxBytes) throw new PdfEditException(PdfEditProblem.TooLarge, "The file is too large to edit.");
        return File.ReadAllBytes(path);
    }

    public int PageCount => _pages.Count;

    public bool IsDirty => !ReferenceEquals(_pages, _saved);

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>The page's box and turn as it will be saved, which is how the preview shows it.</summary>
    public PdfPageGeometry GetGeometry(int page)
    {
        var state = _pages[page];
        var g = SourceOf(state).ByRef[state.Ref].Box;
        return g with { Rotation = state.Rotation };
    }

    // =====================================================================
    // Page edits
    // =====================================================================

    /// <param name="quarterTurns">Clockwise quarter turns; negative for counterclockwise.</param>
    public void RotatePages(IReadOnlyCollection<int> pages, int quarterTurns)
    {
        if (pages.Count == 0 || quarterTurns % 4 == 0) return;
        var builder = _pages.ToBuilder();
        foreach (var i in pages.Distinct())
            builder[i] = builder[i] with { Rotation = PdfPageGeometry.NormalizeRotation(builder[i].Rotation + 90 * quarterTurns) };
        Apply(builder.ToImmutable());
    }

    /// <summary>Removes pages; a PDF keeps at least one, so deleting them all is refused.</summary>
    public bool DeletePages(IReadOnlyCollection<int> pages)
    {
        var doomed = pages.Distinct().Where(i => i >= 0 && i < _pages.Count).ToHashSet();
        if (doomed.Count == 0 || doomed.Count >= _pages.Count) return false;
        Apply(_pages.Where((_, i) => !doomed.Contains(i)).ToImmutableList());
        return true;
    }

    /// <summary>Moves one page so that it ends up at <paramref name="to"/>.</summary>
    public void MovePage(int from, int to)
    {
        to = Math.Clamp(to, 0, _pages.Count - 1);
        if (from == to || from < 0 || from >= _pages.Count) return;
        var page = _pages[from];
        Apply(_pages.RemoveAt(from).Insert(to, page));
    }

    /// <summary>Inserts every page of another PDF before page <paramref name="at"/> (the page count appends them).</summary>
    public void InsertPages(PdfInsertSource insert, int at)
    {
        var source = (Source)insert.Source;
        int index;
        lock (_gate)
        {
            // A new entry each time: inserting the same file twice gives two copies, never one page object listed twice.
            _sources.Add(source);
            index = _sources.Count - 1;
        }
        var added = source.Pages.Select(p => new PageState(index, p.Ref, p.Rotation, [], []));
        Apply(_pages.InsertRange(Math.Clamp(at, 0, _pages.Count), added));
    }

    // =====================================================================
    // Annotations
    // =====================================================================

    public PdfAnnotationId AddAnnotation(int page, PdfNewAnnotation annotation)
    {
        var id = _nextAnnotationId++;
        var state = _pages[page];
        Apply(_pages.SetItem(page, state with { Added = state.Added.Add(new AddedAnnotation(id, annotation)) }));
        return new PdfAnnotationId { Added = id };
    }

    /// <summary>Marks text through its selection rectangles, given in the viewer's points on a page shown at <paramref name="displayWidth"/> × <paramref name="displayHeight"/>.</summary>
    public PdfAnnotationId? AddTextMarkup(int page, PdfMarkupKind kind, IReadOnlyList<PdfCharBox> rects,
        double displayWidth, double displayHeight, PdfColor color, string? text)
    {
        var g = GetGeometry(page);
        var quads = rects.Where(r => r.Width > 0 && r.Height > 0).Select(r => new PdfQuad(
            g.FromDisplay(r.Left, r.Top, displayWidth, displayHeight),
            g.FromDisplay(r.Right, r.Top, displayWidth, displayHeight),
            g.FromDisplay(r.Left, r.Bottom, displayWidth, displayHeight),
            g.FromDisplay(r.Right, r.Bottom, displayWidth, displayHeight))).ToList();
        return quads.Count == 0 ? null : AddAnnotation(page, new PdfTextMarkup(kind, quads, color, text));
    }

    /// <summary>Pen strokes, each a list of points in the viewer's points.</summary>
    public PdfAnnotationId? AddInk(int page, IReadOnlyList<IReadOnlyList<(double X, double Y)>> strokes,
        double displayWidth, double displayHeight, double width, PdfColor color)
    {
        var g = GetGeometry(page);
        var converted = strokes.Where(s => s.Count > 0)
            .Select(s => (IReadOnlyList<PdfUserPoint>)s.Select(p => g.FromDisplay(p.X, p.Y, displayWidth, displayHeight)).ToList())
            .ToList();
        return converted.Count == 0 ? null : AddAnnotation(page, new PdfInk(converted, width, color));
    }

    /// <summary>Typed text with its top-left corner at (<paramref name="x"/>, <paramref name="y"/>) in the viewer's points, kept on the page.</summary>
    public PdfAnnotationId? AddFreeText(int page, double x, double y, string text, double fontSize, PdfColor color,
        double displayWidth, double displayHeight)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var g = GetGeometry(page);
        // The viewer's points and the page's may differ by PDFium's rounding; measure in the page's.
        var sx = g.DisplayWidth / displayWidth;
        var sy = g.DisplayHeight / displayHeight;
        var (w, h) = PdfFreeText.Measure(text, fontSize);
        var left = Math.Clamp(x * sx, 0, Math.Max(0, g.DisplayWidth - w));
        var top = Math.Clamp(y * sy, 0, Math.Max(0, g.DisplayHeight - h));
        var a = g.FromDisplayFraction(left / g.DisplayWidth, top / g.DisplayHeight);
        var b = g.FromDisplayFraction(Math.Min(1, (left + w) / g.DisplayWidth), Math.Min(1, (top + h) / g.DisplayHeight));
        return AddAnnotation(page, new PdfFreeText(
            Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y),
            text, fontSize, g.Rotation, color));
    }

    /// <summary>The annotations on a page the user may remove (not form fields or links), bottom to top.</summary>
    public IReadOnlyList<PdfAnnotationInfo> GetAnnotations(int page, double displayWidth, double displayHeight)
    {
        var state = _pages[page];
        var g = GetGeometry(page);
        var list = new List<PdfAnnotationInfo>();
        lock (_gate)
        {
            var source = SourceOf(state);
            foreach (var existing in source.ExistingAnnotations(state.Ref))
            {
                if (existing.Ref is not { } reference || state.Removed.Contains(reference) || FixedSubtypes.Contains(existing.Subtype))
                    continue;
                var (l, b, r, t) = existing.Rect;
                list.Add(new PdfAnnotationInfo(new PdfAnnotationId { Source = state.Source, Existing = reference },
                    existing.Subtype, g.ToDisplay(l, b, r, t, displayWidth, displayHeight)));
            }
        }
        foreach (var added in state.Added)
        {
            var (l, b, r, t) = added.Annotation.Bounds;
            var subtype = added.Annotation switch
            {
                PdfTextMarkup m => m.Kind.ToString(),
                PdfInk => "Ink",
                _ => "FreeText",
            };
            list.Add(new PdfAnnotationInfo(new PdfAnnotationId { Added = added.Id }, subtype, g.ToDisplay(l, b, r, t, displayWidth, displayHeight)));
        }
        return list;
    }

    public bool RemoveAnnotation(int page, PdfAnnotationId id)
    {
        var state = _pages[page];
        PageState next;
        if (id.Existing is { } reference)
        {
            if (id.Source != state.Source || state.Removed.Contains(reference)) return false;
            next = state with { Removed = state.Removed.Add(reference) };
        }
        else
        {
            var index = state.Added.FindIndex(a => a.Id == id.Added);
            if (index < 0) return false;
            next = state with { Added = state.Added.RemoveAt(index) };
        }
        Apply(_pages.SetItem(page, next));
        return true;
    }

    // =====================================================================
    // Undo
    // =====================================================================

    public void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_pages);
        Switch(_undo.Pop());
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_pages);
        Switch(_redo.Pop());
    }

    private void Apply(ImmutableList<PageState> next)
    {
        _undo.Push(_pages);
        _redo.Clear();
        Switch(next);
    }

    private void Switch(ImmutableList<PageState> next)
    {
        var before = _pages;
        _pages = next;
        Changed?.Invoke(Diff(before, next));
    }

    private static PdfEditChange Diff(ImmutableList<PageState> before, ImmutableList<PageState> after)
    {
        if (before.Count != after.Count) return new PdfEditChange(true, []);
        var touched = new List<int>();
        for (var i = 0; i < before.Count; i++)
        {
            var (a, b) = (before[i], after[i]);
            if (a.Source != b.Source || a.Ref != b.Ref || a.Rotation != b.Rotation) return new PdfEditChange(true, []);
            if (!ReferenceEquals(a.Added, b.Added) || !ReferenceEquals(a.Removed, b.Removed)) touched.Add(i);
        }
        return new PdfEditChange(false, touched);
    }

    // =====================================================================
    // Saving
    // =====================================================================

    /// <summary>The file as it would be saved now. Safe to call off the UI thread.</summary>
    public byte[] Build(CancellationToken ct = default)
    {
        var pages = _pages;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var main = _sources[0];
            return main.StartXref is not null && main.PagesRoot is not null
                ? new Builder(_sources, pages, incremental: true, keepCatalog: true, ct).Run()
                : new Builder(_sources, pages, incremental: false, keepCatalog: true, ct).Run();
        }
    }

    /// <summary>Writes the edited file next to <paramref name="path"/> and moves it into place, so a failure leaves the old file whole.</summary>
    public void Save(string path, CancellationToken ct = default)
    {
        var pages = _pages;
        var bytes = Build(ct);
        WriteAtomically(path, bytes);
        _saved = pages;
    }

    /// <summary>A new PDF holding only the given pages, in that order, with their edits.</summary>
    public byte[] ExtractPages(IReadOnlyList<int> pages, CancellationToken ct = default)
    {
        var snapshot = _pages;
        // Each page once: a page object can only sit in the page tree once.
        var selected = pages.Distinct().Select(i => snapshot[i]).ToImmutableList();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new Builder(_sources, selected, incremental: false, keepCatalog: false, ct).Run();
        }
    }

    /// <summary>
    /// Page numbers as people type them, "1-3, 5" or "7-5" (counting down), into
    /// zero-based indices in that order, each page once. Null when anything is
    /// malformed or outside 1..<paramref name="pageCount"/>.
    /// </summary>
    public static IReadOnlyList<int>? ParsePageRanges(string text, int pageCount)
    {
        var pages = new List<int>();
        var seen = new HashSet<int>();
        foreach (var raw in text.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = raw.IndexOfAny(['-', '–']);
            int first, last;
            if (dash < 0)
            {
                if (!int.TryParse(raw, out first)) return null;
                last = first;
            }
            else if (!int.TryParse(raw[..dash].Trim(), out first) || !int.TryParse(raw[(dash + 1)..].Trim(), out last))
            {
                return null;
            }
            if (first < 1 || last < 1 || first > pageCount || last > pageCount) return null;
            var step = last >= first ? 1 : -1;
            for (var page = first; ; page += step)
            {
                if (seen.Add(page - 1)) pages.Add(page - 1);
                if (page == last) break;
            }
        }
        return pages.Count > 0 ? pages : null;
    }

    public static void WriteAtomically(string path, byte[] bytes)
    {
        var temp = path + ".grepdesk-save";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var source in _sources) source.Dispose();
        }
    }

    private Source SourceOf(PageState state)
    {
        lock (_gate) return _sources[state.Source];
    }

    // =====================================================================
    // State
    // =====================================================================

    private sealed record PageState(int Source, IndirectReference Ref, int Rotation,
        ImmutableList<AddedAnnotation> Added, ImmutableHashSet<IndirectReference> Removed);

    private sealed record AddedAnnotation(long Id, PdfNewAnnotation Annotation);

    private sealed record ExistingAnnotation(IndirectReference? Ref, string Subtype,
        (double Left, double Bottom, double Right, double Top) Rect, IndirectReference? Popup);

    private sealed class SourcePage
    {
        public required IndirectReference Ref { get; init; }
        public required DictionaryToken Dict { get; init; }
        public required IToken? Resources { get; init; }
        public required IToken MediaBox { get; init; }
        public required IToken? CropBox { get; init; }
        public required int Rotation { get; init; }
        public required IndirectReference? Parent { get; init; }
        public required PdfPageGeometry Box { get; init; }
        public List<ExistingAnnotation>? Annotations { get; set; }
    }

    /// <summary>One PDF the edited pages come from: the file itself (index 0) or one whose pages were inserted.</summary>
    private sealed class Source : IDisposable
    {
        public required byte[] Bytes { get; init; }
        public required PdfDocument Pdf { get; init; }
        public required List<SourcePage> Pages { get; init; }
        public required Dictionary<IndirectReference, SourcePage> ByRef { get; init; }
        public required HashSet<IndirectReference> TreeNodes { get; init; }
        public required IndirectReference? PagesRoot { get; init; }

        /// <summary>Where the last cross-reference section starts, and whether it is a stream; null when it can't be trusted.</summary>
        public required (long Offset, bool IsStream)? StartXref { get; init; }

        public IPdfTokenScanner Scanner => Pdf.Structure.TokenScanner;

        public static Source Load(byte[] bytes, CancellationToken ct)
        {
            PdfDocument pdf;
            try
            {
                pdf = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                var encrypted = e.GetType().Name.Contains("Password", StringComparison.Ordinal) ||
                                e.Message.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                                e.Message.Contains("encrypt", StringComparison.OrdinalIgnoreCase);
                throw new PdfEditException(encrypted ? PdfEditProblem.Encrypted : PdfEditProblem.Damaged, e.Message, e);
            }

            try
            {
                if (pdf.IsEncrypted) throw new PdfEditException(PdfEditProblem.Encrypted, "The PDF is encrypted.");
                var scanner = pdf.Structure.TokenScanner;
                var catalog = pdf.Structure.Catalog.CatalogDictionary;
                if (!catalog.Data.TryGetValue("Pages", out var rootToken))
                    throw new PdfEditException(PdfEditProblem.Damaged, "The PDF has no page tree.");

                var pages = new List<SourcePage>();
                var nodes = new HashSet<IndirectReference>();
                var root = (rootToken as IndirectReferenceToken)?.Data;
                Walk(scanner, rootToken, root, null, new Inherited(null, null, null, 0), pages, nodes, 0, ct);
                if (pages.Count != pdf.NumberOfPages)
                    throw new PdfEditException(PdfEditProblem.Damaged, $"The page tree lists {pages.Count} pages, the reader {pdf.NumberOfPages}.");
                if (pages.Count == 0) throw new PdfEditException(PdfEditProblem.Damaged, "The PDF has no pages.");

                return new Source
                {
                    Bytes = bytes,
                    Pdf = pdf,
                    Pages = pages,
                    ByRef = pages.GroupBy(p => p.Ref).ToDictionary(g => g.Key, g => g.First()),
                    TreeNodes = nodes,
                    PagesRoot = root,
                    StartXref = FindStartXref(bytes),
                };
            }
            catch
            {
                pdf.Dispose();
                throw;
            }
        }

        private sealed record Inherited(IToken? Resources, IToken? MediaBox, IToken? CropBox, int Rotate);

        private static void Walk(IPdfTokenScanner scanner, IToken token, IndirectReference? reference, IndirectReference? parent,
            Inherited inherited, List<SourcePage> pages, HashSet<IndirectReference> nodes, int depth, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > 64) throw new PdfEditException(PdfEditProblem.Damaged, "The page tree is too deep.");
            if (Resolve(scanner, token) is not DictionaryToken dict) return;

            var here = inherited with
            {
                Resources = dict.Data.GetValueOrDefault("Resources") ?? inherited.Resources,
                MediaBox = dict.Data.GetValueOrDefault("MediaBox") ?? inherited.MediaBox,
                CropBox = dict.Data.GetValueOrDefault("CropBox") ?? inherited.CropBox,
                Rotate = dict.Data.TryGetValue("Rotate", out var rotate) && Resolve(scanner, rotate) is NumericToken n ? n.Int : inherited.Rotate,
            };

            var isTree = dict.Data.TryGetValue("Kids", out var kidsToken) &&
                         !(dict.Data.TryGetValue("Type", out var type) && type is NameToken { Data: "Page" });
            if (isTree)
            {
                if (reference is { } r && !nodes.Add(r)) return; // a loop in the tree
                if (Resolve(scanner, kidsToken!) is not ArrayToken kids) return;
                foreach (var kid in kids.Data)
                {
                    if (kid is not IndirectReferenceToken kidRef)
                        throw new PdfEditException(PdfEditProblem.Damaged, "A page isn't an indirect object.");
                    Walk(scanner, kid, kidRef.Data, reference, here, pages, nodes, depth + 1, ct);
                }
                return;
            }

            if (reference is not { } pageRef) throw new PdfEditException(PdfEditProblem.Damaged, "A page isn't an indirect object.");
            var media = Rect(scanner, here.MediaBox);
            if (media is null || media.Value.Right - media.Value.Left <= 0 || media.Value.Top - media.Value.Bottom <= 0)
                media = (0, 0, 612, 792);
            var box = media.Value;
            if (Rect(scanner, here.CropBox) is { } crop && crop.Right > crop.Left && crop.Top > crop.Bottom)
            {
                // PDFium shows the crop box clipped to the media box.
                box = (Math.Max(crop.Left, box.Left), Math.Max(crop.Bottom, box.Bottom),
                       Math.Min(crop.Right, box.Right), Math.Min(crop.Top, box.Top));
                if (box.Right <= box.Left || box.Top <= box.Bottom) box = media.Value;
            }
            var rotation = PdfPageGeometry.NormalizeRotation(here.Rotate);
            pages.Add(new SourcePage
            {
                Ref = pageRef,
                Dict = dict,
                Resources = here.Resources,
                MediaBox = here.MediaBox ?? PdfSyntax.Numbers(0, 0, 612, 792),
                CropBox = here.CropBox,
                Rotation = rotation,
                Parent = parent,
                Box = new PdfPageGeometry(box.Left, box.Bottom, box.Right, box.Top, rotation),
            });
        }

        public List<ExistingAnnotation> ExistingAnnotations(IndirectReference page)
        {
            var sourcePage = ByRef[page];
            if (sourcePage.Annotations is { } known) return known;
            var list = new List<ExistingAnnotation>();
            if (sourcePage.Dict.Data.TryGetValue("Annots", out var annots) && Resolve(Scanner, annots) is ArrayToken array)
            {
                foreach (var item in array.Data)
                {
                    if (Resolve(Scanner, item) is not DictionaryToken annot) continue;
                    var subtype = annot.Data.TryGetValue("Subtype", out var s) && Resolve(Scanner, s) is NameToken name ? name.Data : "";
                    var rect = Rect(Scanner, annot.Data.GetValueOrDefault("Rect")) ?? (0, 0, 0, 0);
                    var popup = annot.Data.GetValueOrDefault("Popup") as IndirectReferenceToken;
                    list.Add(new ExistingAnnotation((item as IndirectReferenceToken)?.Data, subtype, rect, popup?.Data));
                }
            }
            sourcePage.Annotations = list;
            return list;
        }

        public void Dispose() => Pdf.Dispose();
    }

    internal static IToken Resolve(IPdfTokenScanner scanner, IToken token)
    {
        for (var i = 0; i < 32 && token is IndirectReferenceToken r; i++)
        {
            try
            {
                token = scanner.Get(r.Data)?.Data ?? NullToken.Instance;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return NullToken.Instance; // a reference to nothing reads as null
            }
        }
        return token;
    }

    private static (double Left, double Bottom, double Right, double Top)? Rect(IPdfTokenScanner scanner, IToken? token)
    {
        if (token is null || Resolve(scanner, token) is not ArrayToken { Length: 4 } array) return null;
        var v = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (Resolve(scanner, array.Data[i]) is not NumericToken n) return null;
            v[i] = n.Double;
        }
        return (Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3]));
    }

    /// <summary>
    /// The offset after the last "startxref", when it points at an "xref"
    /// table or an xref stream object. Files with junk before the header or
    /// broken offsets read fine (readers repair them) but can't take an
    /// incremental update, so they are written anew.
    /// </summary>
    internal static (long Offset, bool IsStream)? FindStartXref(byte[] bytes)
    {
        var keyword = "startxref"u8;
        var from = Math.Max(0, bytes.Length - 4096);
        var at = bytes.AsSpan(from).LastIndexOf(keyword);
        if (at < 0) return null;
        var i = from + at + keyword.Length;
        while (i < bytes.Length && IsWhite(bytes[i])) i++;
        long offset = 0;
        var digits = 0;
        while (i < bytes.Length && bytes[i] is >= (byte)'0' and <= (byte)'9' && digits < 18)
        {
            offset = offset * 10 + (bytes[i++] - '0');
            digits++;
        }
        if (digits == 0 || offset <= 0 || offset >= bytes.Length) return null;

        var span = bytes.AsSpan((int)offset);
        if (span.StartsWith("xref"u8)) return (offset, false);

        // "12 0 obj" introducing a /Type /XRef stream.
        var j = 0;
        if (!SkipNumber(span, ref j) || !SkipWhite(span, ref j) || !SkipNumber(span, ref j) || !SkipWhite(span, ref j)) return null;
        if (!span[j..].StartsWith("obj"u8)) return null;
        var head = span[..Math.Min(span.Length, 1024)];
        return head.IndexOf("/XRef"u8) >= 0 ? (offset, true) : null;

        static bool IsWhite(byte b) => b is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t' or (byte)'\f' or 0;
        static bool SkipNumber(ReadOnlySpan<byte> s, ref int k)
        {
            var start = k;
            while (k < s.Length && s[k] is >= (byte)'0' and <= (byte)'9') k++;
            return k > start;
        }
        static bool SkipWhite(ReadOnlySpan<byte> s, ref int k)
        {
            var start = k;
            while (k < s.Length && IsWhite(s[k])) k++;
            return k > start;
        }
    }

    // =====================================================================
    // Writing
    // =====================================================================

    /// <summary>
    /// Writes one output file. Every page gets a flat page tree under one
    /// root; inherited attributes are copied down into each page. Objects of
    /// the main file are referenced as they are in an incremental update and
    /// copied (renumbered) otherwise; objects of inserted files are always
    /// copied. A reference to a page that isn't in the output becomes null,
    /// so an extracted page doesn't drag the rest of its file along.
    /// </summary>
    private sealed class Builder
    {
        private readonly IReadOnlyList<Source> _sources;
        private readonly IReadOnlyList<PageState> _pages;
        private readonly bool _incremental, _keepCatalog;
        private readonly CancellationToken _ct;
        private readonly PdfFileWriter _writer;
        private readonly Dictionary<(int, IndirectReference), IndirectReference> _pageTargets = new();
        private readonly Dictionary<(int, IndirectReference), IndirectReference> _copied = new();
        private readonly Queue<(int Source, IndirectReference From, IndirectReference To)> _pending = new();

        public Builder(IReadOnlyList<Source> sources, IReadOnlyList<PageState> pages, bool incremental, bool keepCatalog, CancellationToken ct)
        {
            _sources = sources;
            _pages = pages;
            _incremental = incremental;
            _keepCatalog = keepCatalog;
            _ct = ct;
            var main = sources[0];
            var first = incremental
                ? Math.Max(main.Pdf.Structure.Trailer.Size,
                    main.Pdf.Structure.CrossReferenceTable.ObjectOffsets.Keys.Select(k => k.ObjectNumber).DefaultIfEmpty(0).Max() + 1)
                : 1;
            _writer = new PdfFileWriter(first, incremental ? main.Bytes.Length + 64 * 1024 : 0);
        }

        public byte[] Run()
        {
            var main = _sources[0];
            if (_incremental) _writer.WriteOriginal(main.Bytes);
            else _writer.WriteHeader();

            // Pages that stay in the main file, in order and under a flat root, need no new page tree.
            var sameTree = _incremental && _pages.Count == main.Pages.Count &&
                           _pages.Select((p, i) => p.Source == 0 && p.Ref == main.Pages[i].Ref).All(x => x) &&
                           main.Pages.All(p => p.Parent == main.PagesRoot);

            var root = _incremental ? main.PagesRoot!.Value : _writer.Allocate();
            foreach (var page in _pages)
            {
                var key = (page.Source, page.Ref);
                if (_pageTargets.ContainsKey(key)) continue;
                _pageTargets[key] = _incremental && page.Source == 0 ? page.Ref : _writer.Allocate();
            }

            for (var i = 0; i < _pages.Count; i++)
            {
                _ct.ThrowIfCancellationRequested();
                var page = _pages[i];
                if (sameTree)
                {
                    var original = main.ByRef[page.Ref];
                    if (page.Rotation == original.Rotation && page.Added.IsEmpty && page.Removed.IsEmpty) continue;
                }
                WritePage(page, root);
            }

            if (!sameTree)
            {
                var kids = _pages.Select(p => (IToken)PdfSyntax.Ref(_pageTargets[(p.Source, p.Ref)])).ToArray();
                _writer.WriteObject(root, PdfSyntax.Dict(
                    ("Type", PdfSyntax.Name("Pages")),
                    ("Kids", new ArrayToken(kids)),
                    ("Count", PdfSyntax.Number(kids.Length))));
            }

            var trailer = new Dictionary<string, IToken>();
            var mainTrailer = main.Pdf.Structure.Trailer;
            if (_incremental)
            {
                trailer["Root"] = PdfSyntax.Ref(mainTrailer.Root);
                if (mainTrailer.Info is IndirectReferenceToken info) trailer["Info"] = info;
                else if (mainTrailer.Info is DictionaryToken infoDict && main.StartXref is { IsStream: false }) trailer["Info"] = infoDict;
                trailer["Prev"] = PdfSyntax.Number(main.StartXref!.Value.Offset);
            }
            else
            {
                trailer["Root"] = PdfSyntax.Ref(WriteCatalog(root));
                if (_keepCatalog && mainTrailer.Info is { } info)
                {
                    var mapped = PdfSyntax.Transform(info, r => Map(0, r));
                    if (mapped is IndirectReferenceToken) trailer["Info"] = mapped;
                }
            }
            DrainPending();

            var fresh = (IToken)new HexToken(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).AsSpan());
            var firstId = mainTrailer.Identifier is { Count: > 0 } ids && (_incremental || _keepCatalog) ? (IToken)ids[0] : fresh;
            trailer["ID"] = new ArrayToken([firstId, fresh]);

            if (_incremental && main.StartXref!.Value.IsStream) _writer.FinishWithStream(trailer);
            else _writer.FinishWithTable(trailer, wholeFile: !_incremental);
            return _writer.ToArray();
        }

        private IndirectReference WriteCatalog(IndirectReference pagesRoot)
        {
            var catalogRef = _writer.Allocate();
            var entries = new Dictionary<string, IToken>();
            if (_keepCatalog)
            {
                foreach (var (key, value) in _sources[0].Pdf.Structure.Catalog.CatalogDictionary.Data)
                    if (key != "Pages") entries[key] = PdfSyntax.Transform(value, r => Map(0, r));
            }
            entries["Type"] = PdfSyntax.Name("Catalog");
            entries["Pages"] = PdfSyntax.Ref(pagesRoot);
            _writer.WriteObject(catalogRef, PdfSyntax.Dict(entries));
            return catalogRef;
        }

        private void WritePage(PageState page, IndirectReference root)
        {
            var source = _sources[page.Source];
            var original = source.ByRef[page.Ref];
            var target = _pageTargets[(page.Source, page.Ref)];
            IToken MapHere(IndirectReference r) => Map(page.Source, r);

            var entries = new Dictionary<string, IToken>();
            foreach (var (key, value) in original.Dict.Data)
            {
                // /B lists article beads, which point into threads of the whole document.
                if (key is "Parent" or "Annots" or "Rotate" or "B") continue;
                entries[key] = PdfSyntax.Transform(value, MapHere);
            }
            if (!entries.ContainsKey("Resources") && original.Resources is { } resources)
                entries["Resources"] = PdfSyntax.Transform(resources, MapHere);
            if (!entries.ContainsKey("MediaBox")) entries["MediaBox"] = PdfSyntax.Transform(original.MediaBox, MapHere);
            if (!entries.ContainsKey("CropBox") && original.CropBox is { } crop) entries["CropBox"] = PdfSyntax.Transform(crop, MapHere);
            // Always written: a parent left in place might pass down another turn.
            entries["Rotate"] = PdfSyntax.Number(page.Rotation);
            entries["Parent"] = PdfSyntax.Ref(root);

            var annots = new List<IToken>();
            var existing = source.ExistingAnnotations(page.Ref);
            var removedPopups = existing.Where(e => e.Ref is { } r && page.Removed.Contains(r) && e.Popup is not null)
                .Select(e => e.Popup!.Value).ToHashSet();
            if (original.Dict.Data.TryGetValue("Annots", out var annotsToken) && Resolve(source.Scanner, annotsToken) is ArrayToken array)
            {
                foreach (var item in array.Data)
                {
                    if (item is IndirectReferenceToken r && (page.Removed.Contains(r.Data) || removedPopups.Contains(r.Data))) continue;
                    var mapped = PdfSyntax.Transform(item, MapHere);
                    if (mapped is not NullToken) annots.Add(mapped);
                }
            }
            foreach (var added in page.Added)
            {
                var (annot, appearance) = PdfAppearance.Build(added.Annotation, $"grepdesk-{Guid.NewGuid():N}");
                var appearanceRef = _writer.Allocate();
                var annotRef = _writer.Allocate();
                annot["P"] = PdfSyntax.Ref(target);
                annot["AP"] = PdfSyntax.Dict(("N", PdfSyntax.Ref(appearanceRef)));
                _writer.WriteObject(appearanceRef, appearance);
                _writer.WriteObject(annotRef, PdfSyntax.Dict(annot));
                annots.Add(PdfSyntax.Ref(annotRef));
            }
            if (annots.Count > 0) entries["Annots"] = new ArrayToken(annots);

            entries["Type"] = PdfSyntax.Name("Page");
            _writer.WriteObject(target, PdfSyntax.Dict(entries));
        }

        /// <summary>What a reference from <paramref name="source"/> becomes in the output.</summary>
        private IToken Map(int source, IndirectReference reference)
        {
            var from = _sources[source];
            if (from.ByRef.ContainsKey(reference))
                return _pageTargets.TryGetValue((source, reference), out var page) ? PdfSyntax.Ref(page) : NullToken.Instance;
            if (_incremental && source == 0) return PdfSyntax.Ref(reference);
            if (from.TreeNodes.Contains(reference)) return NullToken.Instance;

            if (!_copied.TryGetValue((source, reference), out var target))
            {
                target = _writer.Allocate();
                _copied[(source, reference)] = target;
                _pending.Enqueue((source, reference, target));
            }
            return PdfSyntax.Ref(target);
        }

        /// <summary>Copies every object reached from what was written, and what those reach in turn.</summary>
        private void DrainPending()
        {
            while (_pending.TryDequeue(out var item))
            {
                _ct.ThrowIfCancellationRequested();
                var scanner = _sources[item.Source].Scanner;
                IToken token;
                try
                {
                    token = scanner.Get(item.From)?.Data ?? NullToken.Instance;
                }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
                {
                    token = NullToken.Instance;
                }
                _writer.WriteObject(item.To, PdfSyntax.Transform(token, r => Map(item.Source, r)));
            }
        }
    }
}
