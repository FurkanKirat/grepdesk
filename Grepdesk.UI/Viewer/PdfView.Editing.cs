using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Grepdesk.Core.Viewer;
using Grepdesk.UI.Jobs;

namespace Grepdesk.UI.Viewer;

internal enum PdfTool { Select, Highlight, Underline, StrikeOut, Pen, Text, Eraser }

/// <summary>
/// The PDF editor, on top of the viewer: tools that add highlights, pen
/// strokes and typed text or remove annotations, and page tools (turn,
/// move, delete, insert from another PDF, extract). Every edit goes to the
/// <see cref="PdfEditDocument"/>, which builds the file as it would be saved;
/// the pages shown are drawn from that, so what is on screen is what Save writes.
/// </summary>
internal sealed partial class PdfView
{
    internal static readonly double[] FontSizes = [8, 10, 12, 14, 18, 24, 32];

    private static readonly PdfColor[] HighlightColors =
        [.. new[] { "#FFE14D", "#8CE99A", "#74C0FC", "#F783AC", "#FFA94D" }.Select(PdfColor.Parse)];

    private static readonly PdfColor[] InkColors =
        [.. new[] { "#000000", "#E03131", "#1C7ED6", "#2F9E44", "#F76707", "#9C36B5" }.Select(PdfColor.Parse)];

    /// <summary>Pen width in points.</summary>
    private const double PenWidth = 2;

    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly BoxShadows CurrentPageShadow = BoxShadows.Parse("0 0 0 3 #89b4fa, 0 2 8 0 #66000000");

    private static readonly FilePickerFileType PdfFileType = new(Loc.Get("PdfFileType"))
    {
        Patterns = ["*.pdf"],
        MimeTypes = ["application/pdf"],
        AppleUniformTypeIdentifiers = ["com.adobe.pdf"],
    };

    private readonly PdfEditDocument? _edit;
    private PdfEditToolbar? _toolbar;
    private PdfTool _tool = PdfTool.Select;
    private PdfColor _highlightColor = HighlightColors[0];
    private PdfColor _inkColor = InkColors[0];
    private double _fontSize = 12;

    /// <summary>The page the page tools act on: the one last clicked while it stays in view, otherwise the one in the middle of the view.</summary>
    private int _currentPage;
    private bool _currentPinned;
    private int _outlinedPage = -1;

    /// <summary>Edits not yet drawn, merged; a layout change (pages turned, moved, added, removed) holds back page tools until the pages are redrawn.</summary>
    private PdfEditChange? _pendingChange;
    private bool _rebuilding;
    private bool _layoutPending;

    private List<Point>? _stroke;
    private int _strokePage = -1;
    private TextBox? _typing;
    private int _typingPage;
    private Point _typingAt;
    private (int Page, PdfAnnotationInfo Info)? _hover;
    private readonly Dictionary<int, IReadOnlyList<PdfAnnotationInfo>> _annotations = new();

    /// <summary>Raised when the document changes (undo state, dirty flag) and when edited pages have been redrawn.</summary>
    public event Action? Changed;

    /// <summary>A message for the window's status line; true when it reports success.</summary>
    public event Action<string, bool>? StatusRequested;

    public bool IsEditing => _edit is not null;

    /// <summary>The edited file, so Extract doesn't write over it.</summary>
    public string? FilePath { get; set; }

    public int CurrentPage => _edit is not null ? _currentPage : VisiblePages().First;

    private Control CreateEditing()
    {
        _edit!.Changed += OnDocumentChanged;
        _toolbar = new PdfEditToolbar(this);
        DockPanel.SetDock(_toolbar, Dock.Top);
        UpdateToolbar();
        return _toolbar;
    }

    private void UpdateToolbar()
    {
        if (_toolbar is null || _edit is null) return;
        var highlight = _tool == PdfTool.Highlight;
        _toolbar.Update(new PdfEditToolbarState(_edit.CanUndo, _edit.CanRedo, _tool,
            highlight ? _highlightColor : _inkColor, highlight ? HighlightColors : InkColors, _fontSize, _layoutPending));
    }

    private void Status(string text, bool ok) => StatusRequested?.Invoke(text, ok);

    private bool Ready()
    {
        CommitTyping();
        return _edit is not null && !_layoutPending && !_disposed;
    }

    // =====================================================================
    // Toolbar commands
    // =====================================================================

    internal void SelectTool(PdfTool tool)
    {
        CommitTyping();
        ClearHover();
        _tool = tool;
        _pages.Cursor = null;
        SessionTrail.Note($"pdf edit: tool {tool}");
        // Select first, then pick the marker: the selection is marked at once.
        if (MarkupKind(tool) is { } kind && HasSelection) ApplyMarkup(kind);
        UpdateToolbar();
        _scroll.Focus();
    }

    internal void SetColor(PdfColor color)
    {
        if (_tool == PdfTool.Highlight) _highlightColor = color;
        else _inkColor = color;
        if (_typing is not null) _typing.Foreground = new SolidColorBrush(PdfEditToolbar.ToColor(_inkColor));
        UpdateToolbar();
    }

    internal void SetFontSize(double size)
    {
        _fontSize = size;
        UpdateToolbar();
    }

    internal void Undo()
    {
        CommitTyping();
        if (_edit is not { CanUndo: true }) return;
        _edit.Undo();
        SessionTrail.Note($"pdf edit: undo");
    }

    internal void Redo()
    {
        CommitTyping();
        if (_edit is not { CanRedo: true }) return;
        _edit.Redo();
        SessionTrail.Note($"pdf edit: redo");
    }

    internal void RotateCurrent(int quarterTurns)
    {
        if (!Ready()) return;
        var page = _currentPage;
        PinCurrent(page);
        _edit!.RotatePages([page], quarterTurns);
        SessionTrail.Note($"pdf edit: rotate page {page + 1} by {90 * quarterTurns}");
    }

    internal void MoveCurrent(int delta)
    {
        if (!Ready()) return;
        var from = _currentPage;
        var to = Math.Clamp(from + delta, 0, _edit!.PageCount - 1);
        if (to == from) return;
        PinCurrent(to);
        _edit.MovePage(from, to);
        SessionTrail.Note($"pdf edit: move page {from + 1} to {to + 1}");
    }

    internal void DeleteCurrent()
    {
        if (!Ready()) return;
        var page = _currentPage;
        if (!_edit!.DeletePages([page]))
        {
            Status(Loc.Get("PdfEditLastPage"), ok: false);
            return;
        }
        PinCurrent(Math.Min(page, _edit.PageCount - 1));
        SessionTrail.Note($"pdf edit: delete page {page + 1}");
    }

    internal async Task InsertPdfAsync()
    {
        if (!Ready() || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Get("PdfInsertPickerTitle"),
            AllowMultiple = false,
            FileTypeFilter = [PdfFileType],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;

        try
        {
            var source = await Task.Run(() => PdfEditDocument.ReadInsertSource(path, CancellationToken.None));
            if (_disposed || _edit is null) return;
            var at = Math.Min(_currentPage + 1, _edit.PageCount);
            PinCurrent(at);
            _edit.InsertPages(source, at);
            SessionTrail.Note($"pdf edit: inserted {source.PageCount} pages at {at + 1}");
        }
        catch (PdfEditException e)
        {
            Status(Loc.Get("PdfInsertFailed", ProblemText(e)), ok: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status(Loc.Get("PdfInsertFailed", e.Message), ok: false);
        }
    }

    internal async Task ExtractPagesAsync()
    {
        if (!Ready() || TopLevel.GetTopLevel(this) is not Window owner) return;
        var edit = _edit!;
        var choice = await PdfPageRangeDialog.ShowAsync(owner, edit.PageCount, (_currentPage + 1).ToString(System.Globalization.CultureInfo.CurrentCulture));
        if (choice is not { } range || _disposed) return;

        var name = Path.GetFileNameWithoutExtension(FilePath) ?? "document";
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Get("PdfExtractPickerTitle"),
            SuggestedFileName = Loc.Get("PdfExtractFileName", name, range.Text) + ".pdf",
            DefaultExtension = "pdf",
            FileTypeChoices = [PdfFileType],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is not { } target || _disposed) return;
        if (FilePath is not null && string.Equals(Path.GetFullPath(target), Path.GetFullPath(FilePath), StringComparison.OrdinalIgnoreCase))
        {
            Status(Loc.Get("PdfExtractSameFile"), ok: false);
            return;
        }

        try
        {
            await Task.Run(() => PdfEditDocument.WriteAtomically(target, edit.ExtractPages(range.Pages)));
            SessionTrail.Note($"pdf edit: extracted {range.Pages.Count} pages");
            Status(Loc.Get("PdfExtracted", range.Pages.Count, Path.GetFileName(target)), ok: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PdfEditException or ObjectDisposedException)
        {
            ErrorLog.Write(e, "pdf extract");
            Status(Loc.Get("PdfExtractFailed", e.Message), ok: false);
        }
    }

    internal static string ProblemText(PdfEditException e) => e.Problem switch
    {
        PdfEditProblem.Encrypted => Loc.Get("PdfEditEncrypted"),
        PdfEditProblem.TooLarge => Loc.Get("PdfEditTooLarge", Format.Size(PdfEditDocument.MaxBytes)),
        _ => Loc.Get("PdfEditDamaged", e.Message),
    };

    // =====================================================================
    // Keeping the pages in step with the document
    // =====================================================================

    private void OnDocumentChanged(PdfEditChange change)
    {
        _annotations.Clear();
        ClearHover();
        _pendingChange = _pendingChange is null ? change : Merge(_pendingChange, change);
        if (change.Layout) _layoutPending = true;
        UpdateToolbar();
        Changed?.Invoke();
        if (!_rebuilding) _ = RebuildAsync();
    }

    private static PdfEditChange Merge(PdfEditChange a, PdfEditChange b) =>
        a.Layout || b.Layout ? new PdfEditChange(true, []) : new PdfEditChange(false, a.Pages.Union(b.Pages).ToList());

    /// <summary>Builds the file as it would be saved and shows it; edits made meanwhile are drawn in the next round.</summary>
    private async Task RebuildAsync()
    {
        _rebuilding = true;
        try
        {
            while (!_disposed && _pendingChange is { } change && _edit is { } edit)
            {
                _pendingChange = null;
                PdfRenderer renderer;
                try
                {
                    renderer = await Task.Run(() => PdfRenderer.Open(edit.Build(), CancellationToken.None));
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    if (_disposed) return;
                    ErrorLog.Write(e, "pdf edit preview");
                    Status(Loc.Get("PdfPreviewFailed", e.Message), ok: false);
                    // What is on screen is the state before that edit: go back to it.
                    if (_pendingChange is null && edit.CanUndo) edit.Undo();
                    continue;
                }

                if (_disposed)
                {
                    renderer.Dispose();
                    return;
                }
                ReplaceRenderer(renderer, change);
            }
        }
        finally
        {
            _rebuilding = false;
            if (_pendingChange is null)
            {
                _layoutPending = false;
                UpdateToolbar();
            }
        }
    }

    /// <summary>
    /// Shows a newly built file. When only annotations changed, the pages they
    /// are on are drawn again and keep their old bitmap until then; otherwise
    /// every page is laid out anew and the view returns to the current page.
    /// </summary>
    private void ReplaceRenderer(PdfRenderer renderer, PdfEditChange change)
    {
        var old = _renderer;
        var sizes = renderer.PageSizes;
        var sameLayout = !change.Layout && sizes.Count == _images.Length && sizes.SequenceEqual(old.PageSizes);
        if (sameLayout)
        {
            _renderer = renderer;
            foreach (var page in change.Pages)
                if (page >= 0 && page < _renderedZoom.Length) _renderedZoom[page] = 0;
        }
        else
        {
            CommitTyping();
            SetSelection((0, 0), (0, 0));
            ApplySearchMatches([], -1, scrollToActive: false);
            _initialMatches = null;
            _pendingScrollToMatch = null;
            var keep = Math.Clamp(_pendingScrollPage ?? _currentPage, 0, Math.Max(0, sizes.Count - 1));
            for (var i = 0; i < _images.Length; i++) Release(i);
            _ocrCache.Clear();
            _ocrDone.Clear();
            _renderer = renderer;
            BuildPages();
            _outlinedPage = -1;
            _currentPage = keep;
            _pendingScrollPage = keep;
            ApplyZoom();
            Changed?.Invoke(); // the Find bar searches the new pages
        }
        // Waits for a page the old renderer may still be drawing, off the UI thread.
        _ = Task.Run(old.Dispose);
        OnScrolled();
    }

    // =====================================================================
    // Current page
    // =====================================================================

    private void PinCurrent(int page)
    {
        _currentPage = page;
        _currentPinned = true;
        _pendingScrollPage = page;
    }

    private void TrackCurrentPage(int first, int last)
    {
        var page = _currentPinned && _currentPage >= first && _currentPage <= last ? _currentPage : PageAtViewportCenter(first, last);
        SetCurrentPage(page, pinned: _currentPinned && page == _currentPage);
    }

    private int PageAtViewportCenter(int first, int last)
    {
        var center = _scroll.Offset.Y + _scroll.Viewport.Height / 2;
        for (var i = first; i <= last && i < _pages.Children.Count; i++)
        {
            var bounds = _pages.Children[i].Bounds;
            if (bounds.Y + _pages.Margin.Top + bounds.Height + PageGap >= center) return i;
        }
        return Math.Clamp(last, 0, Math.Max(0, _pages.Children.Count - 1));
    }

    private void SetCurrentPage(int page, bool pinned)
    {
        if (page < 0 || page >= _pages.Children.Count) return;
        _currentPage = page;
        _currentPinned = pinned;
        if (_outlinedPage != page)
        {
            if (_outlinedPage >= 0 && _outlinedPage < _pages.Children.Count)
                ((Border)_pages.Children[_outlinedPage]).BoxShadow = PageShadow;
            ((Border)_pages.Children[page]).BoxShadow = CurrentPageShadow;
            _outlinedPage = page;
        }
        _pageText.Text = Loc.Get("ViewerPage", page + 1, _images.Length);
    }

    // =====================================================================
    // Pointer
    // =====================================================================

    private static PdfMarkupKind? MarkupKind(PdfTool tool) => tool switch
    {
        PdfTool.Highlight => PdfMarkupKind.Highlight,
        PdfTool.Underline => PdfMarkupKind.Underline,
        PdfTool.StrikeOut => PdfMarkupKind.StrikeOut,
        _ => null,
    };

    /// <returns>True when the editor took the press; false leaves it to text selection.</returns>
    private bool OnEditPressed(PointerPressedEventArgs e, Point position)
    {
        var hit = PageAt(position, nearest: false);
        if (hit is { } h) SetCurrentPage(h.Page, pinned: true);

        if (_typing is not null)
        {
            CommitTyping();
            // A click away from the box ends typing; it doesn't open another box at once.
            if (_tool == PdfTool.Text)
            {
                e.Handled = true;
                return true;
            }
        }
        if (_tool is PdfTool.Select || MarkupKind(_tool) is not null) return false;

        e.Handled = true;
        _scroll.Focus();
        if (_layoutPending || hit is not { } p) return true;
        switch (_tool)
        {
            case PdfTool.Pen:
                _stroke = [new Point(p.X, p.Y)];
                _strokePage = p.Page;
                e.Pointer.Capture(_pages);
                _layers[p.Page].SetStroke(_stroke, PdfEditToolbar.ToColor(_inkColor), PenWidth);
                break;
            case PdfTool.Text:
                BeginTyping(p.Page, p.X, p.Y);
                break;
            case PdfTool.Eraser:
                EraseAt(p.Page, p.X, p.Y);
                break;
        }
        return true;
    }

    private bool OnEditMoved(PointerEventArgs e, Point position)
    {
        if (_stroke is not null && _strokePage >= 0 && _strokePage < _layers.Length)
        {
            var bounds = _pages.Children[_strokePage].Bounds;
            var (width, height) = _renderer.PageSizes[_strokePage];
            var point = new Point(
                Math.Clamp((position.X - bounds.X) / bounds.Width * width, 0, width),
                Math.Clamp((position.Y - bounds.Y) / bounds.Height * height, 0, height));
            var last = _stroke[^1];
            if (Math.Abs(point.X - last.X) + Math.Abs(point.Y - last.Y) >= 0.75)
            {
                _stroke.Add(point);
                _layers[_strokePage].SetStroke(_stroke, PdfEditToolbar.ToColor(_inkColor), PenWidth);
            }
            return true;
        }

        switch (_tool)
        {
            case PdfTool.Pen:
                SetCursor(PageAt(position, nearest: false) is not null ? CrossCursor : null);
                return true;
            case PdfTool.Text:
                SetCursor(PageAt(position, nearest: false) is not null ? TextCursor : null);
                return true;
            case PdfTool.Eraser:
                var hit = PageAt(position, nearest: false);
                var over = hit is { } p ? AnnotationAt(p.Page, p.X, p.Y) : null;
                SetHover(over is null ? null : (hit!.Value.Page, over));
                SetCursor(over is not null ? HandCursor : null);
                return true;
            default:
                return false;
        }
    }

    private void OnEditReleased(PointerReleasedEventArgs e, bool wasDragging)
    {
        if (_stroke is not null)
        {
            CommitStroke();
            return;
        }
        if (MarkupKind(_tool) is { } kind && HasSelection) ApplyMarkup(kind);
    }

    private void SetCursor(Cursor? cursor)
    {
        if (_pages.Cursor != cursor) _pages.Cursor = cursor;
    }

    private void CommitStroke()
    {
        var stroke = _stroke;
        var page = _strokePage;
        _stroke = null;
        _strokePage = -1;
        if (stroke is null || page < 0 || page >= _layers.Length) return;
        if (_layoutPending || _edit is null)
        {
            _layers[page].SetStroke(null, default, 0);
            return;
        }
        // The stroke stays drawn on the layer until the page comes back with it (see RenderAsync).
        var (width, height) = _renderer.PageSizes[page];
        _edit.AddInk(page, [stroke.Select(p => (p.X, p.Y)).ToList()], width, height, PenWidth, _inkColor);
    }

    /// <summary>Called when a page's new bitmap is up: the pen stroke drawn over it is part of the page now.</summary>
    private void OnPageDrawn(int index)
    {
        if (_edit is not null && index != _strokePage) _layers[index].SetStroke(null, default, 0);
    }

    private void ApplyMarkup(PdfMarkupKind kind)
    {
        if (_edit is null || _layoutPending || !HasSelection) return;
        var (start, end) = Ordered();
        var color = kind == PdfMarkupKind.Highlight ? _highlightColor : _inkColor;
        var marked = 0;
        for (var page = start.Page; page <= end.Page && page < _texts.Length; page++)
        {
            var text = _texts[page] ?? LoadFastText(_renderer, page);
            if (text is null) continue;
            var from = Math.Min(page == start.Page ? start.Caret : 0, text.Length);
            var to = Math.Min(page == end.Page ? end.Caret : text.Length, text.Length);
            if (to <= from) continue;
            var rects = text.SelectionRects(from, to);
            if (rects.Count == 0) continue;
            var (width, height) = _renderer.PageSizes[page];
            if (_edit.AddTextMarkup(page, kind, rects, width, height, color, text.GetText(from, to).Trim()) is not null) marked++;
        }
        SetSelection((0, 0), (0, 0));
        if (marked > 0) SessionTrail.Note($"pdf edit: {kind} on {marked} page(s)");
    }

    // =====================================================================
    // Typing text
    // =====================================================================

    private void BeginTyping(int page, double x, double y)
    {
        CommitTyping();
        var border = (Border)_pages.Children[page];
        if (border.Child is not Panel panel) return;
        var scale = border.Bounds.Width / _renderer.PageSizes[page].Width; // dips per point
        var ink = new SolidColorBrush(PdfEditToolbar.ToColor(_inkColor));
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            MinWidth = 40 * scale,
            MinHeight = 0,
            FontSize = _fontSize * scale,
            FontFamily = new FontFamily("Helvetica, Arial, Liberation Sans, sans-serif"),
            Foreground = ink,
            CaretBrush = ink,
            Background = Brushes.White,
            BorderBrush = Brush.Parse("#89b4fa"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(Math.Max(0, PdfFreeText.Padding * scale - 1)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(x * scale, y * scale, 0, 0),
        };
        // The theme repaints a focused or hovered box dark; on a page it stays like paper.
        foreach (var key in new[] { "TextControlBackgroundFocused", "TextControlBackgroundPointerOver", "TextControlBackground" })
            box.Resources[key] = Brushes.White;
        foreach (var key in new[] { "TextControlForegroundFocused", "TextControlForegroundPointerOver", "TextControlForeground" })
            box.Resources[key] = ink;
        box.Resources["TextControlBorderBrushFocused"] = Brush.Parse("#89b4fa");

        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CancelTyping();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                CommitTyping();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        box.LostFocus += (_, _) => CommitTyping();

        _typing = box;
        _typingPage = page;
        _typingAt = new Point(x, y);
        panel.Children.Add(box);
        // Once laid out, and after the click that opened it has finished moving the focus.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_typing, box)) box.Focus();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Adds what was typed as a text annotation; an empty box just goes away.</summary>
    private void CommitTyping()
    {
        if (_typing is not { } box) return;
        _typing = null;
        var text = (box.Text ?? "").TrimEnd();
        (box.Parent as Panel)?.Children.Remove(box);
        _scroll.Focus();
        if (string.IsNullOrWhiteSpace(text) || _edit is null || _disposed || _typingPage >= _images.Length) return;
        var (width, height) = _renderer.PageSizes[_typingPage];
        if (_edit.AddFreeText(_typingPage, _typingAt.X, _typingAt.Y, text, _fontSize, _inkColor, width, height) is not null)
            SessionTrail.Note($"pdf edit: text on page {_typingPage + 1}");
    }

    private void CancelTyping()
    {
        if (_typing is not { } box) return;
        _typing = null;
        (box.Parent as Panel)?.Children.Remove(box);
        _scroll.Focus();
    }

    // =====================================================================
    // Eraser
    // =====================================================================

    private IReadOnlyList<PdfAnnotationInfo> AnnotationsOn(int page)
    {
        if (_annotations.TryGetValue(page, out var known)) return known;
        var (width, height) = _renderer.PageSizes[page];
        IReadOnlyList<PdfAnnotationInfo> list;
        try
        {
            list = _edit?.GetAnnotations(page, width, height) ?? [];
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ErrorLog.Write(e, "pdf edit annotations");
            list = [];
        }
        _annotations[page] = list;
        return list;
    }

    /// <summary>The topmost annotation under a point, with a little slack for thin ones.</summary>
    private PdfAnnotationInfo? AnnotationAt(int page, double x, double y)
    {
        if (_layoutPending) return null;
        var list = AnnotationsOn(page);
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var b = list[i].Bounds;
            if (x >= b.Left - 3 && x <= b.Right + 3 && y >= b.Top - 3 && y <= b.Bottom + 3) return list[i];
        }
        return null;
    }

    private void EraseAt(int page, double x, double y)
    {
        if (_edit is null || AnnotationAt(page, x, y) is not { } hit) return;
        ClearHover();
        if (_edit.RemoveAnnotation(page, hit.Id))
            SessionTrail.Note($"pdf edit: removed {hit.Subtype} on page {page + 1}");
    }

    private void SetHover((int Page, PdfAnnotationInfo Info)? hover)
    {
        if (hover?.Page == _hover?.Page && ReferenceEquals(hover?.Info, _hover?.Info)) return;
        ClearHover();
        _hover = hover;
        if (hover is { } h && h.Page < _layers.Length) _layers[h.Page].SetHover(h.Info.Bounds);
    }

    private void ClearHover()
    {
        if (_hover is { } old && old.Page < _layers.Length) _layers[old.Page].SetHover(null);
        _hover = null;
    }

    // =====================================================================
    // Keys and menu
    // =====================================================================

    private bool OnEditKey(KeyEventArgs e)
    {
        var cmd = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers == cmd && e.Key == Key.Z)
        {
            Undo();
            e.Handled = true;
            return true;
        }
        if ((e.KeyModifiers == cmd && e.Key == Key.Y) || (e.KeyModifiers == (cmd | KeyModifiers.Shift) && e.Key == Key.Z))
        {
            Redo();
            e.Handled = true;
            return true;
        }
        // Esc puts the tool down before it would close the viewer.
        if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Escape && _tool != PdfTool.Select)
        {
            SelectTool(PdfTool.Select);
            e.Handled = true;
            return true;
        }
        return false;
    }

    private const string EditMenuTag = "pdf-edit";

    private void AddEditMenuItems(ContextMenu menu)
    {
        menu.Items.Add(new Separator { Tag = EditMenuTag });
        foreach (var (kind, key) in new[] { (PdfMarkupKind.Highlight, "PdfHighlight"), (PdfMarkupKind.Underline, "PdfUnderline"), (PdfMarkupKind.StrikeOut, "PdfStrikeOut") })
        {
            var item = new MenuItem { Header = Loc.Get(key), Tag = EditMenuTag };
            item.Click += (_, _) => ApplyMarkup(kind);
            menu.Items.Add(item);
        }
    }

    private void UpdateEditMenuItems(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
            if (Equals(item.Tag, EditMenuTag)) item.IsEnabled = HasSelection && !_layoutPending;
    }
}
