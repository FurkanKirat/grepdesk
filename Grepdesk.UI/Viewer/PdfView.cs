using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Grepdesk.Core.Ocr;
using Grepdesk.Core.Viewer;

namespace Grepdesk.UI.Viewer;

/// <summary>
/// PDF pages one under the other, fitted to the window's width until the user
/// zooms. Every page gets a placeholder of its size up front, but only the
/// pages on screen (and their neighbours) are drawn and kept in memory.
/// Given a <see cref="PdfEditDocument"/>, it is the PDF editor too (see PdfView.Editing.cs).
/// </summary>
internal sealed partial class PdfView : DockPanel, ISearchableViewerBody
{
    private const double PointsToDips = 96.0 / 72.0;
    private const double PageGap = 12, SideMargin = 24;
    private const double MinZoom = 0.1, MaxZoom = 8, Step = 1.25;

    /// <summary>Pages further than this from the visible ones give their bitmap back.</summary>
    private const int KeepAround = 4;

    /// <summary>
    /// All kept bitmaps together stay under this many pixels (~256 MB). A
    /// maximized window on a large, high-DPI screen draws each page several
    /// times bigger, and keeping 4 neighbours each way at that size runs a
    /// small machine out of memory; then fewer neighbours are kept.
    /// </summary>
    private const double KeptPixelsBudget = 64_000_000;

    /// <summary>Caps one page's bitmap (~64 MB) at high zoom on a big page.</summary>
    private const double MaxPagePixels = 16_000_000;

    private static LocalizationService Loc => LocalizationService.Instance;

    /// <summary>Replaced in the editor whenever an edit changes what the pages look like.</summary>
    private PdfRenderer _renderer;
    private readonly IOcrEngine? _ocr;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _pages = new() { Spacing = PageGap, Margin = new Thickness(SideMargin, PageGap) };
    private Image[] _images = [];
    private double[] _renderedZoom = [];
    private readonly TextBlock _pageText;
    private readonly TextBlock _ocrStatusText;
    private readonly TextBlock _zoomText;

    private bool _fit = true;
    private double _zoom = 1;
    private double _notedZoom;
    private bool _disposed;

    /// <summary>Pages to draw, most wanted first, at this zoom and screen scaling; updated on every scroll.</summary>
    private List<int> _wanted = [];
    private double _wantedZoom, _wantedScaling = 1;
    private bool _rendering;
    private bool _ocrLoopRunning;
    private int _ocrActiveCount;
    private readonly ConcurrentDictionary<int, PdfPageText> _ocrCache = new();
    private readonly ConcurrentDictionary<int, byte> _ocrDone = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);

    /// <summary>Each page's characters, loaded with its bitmap and dropped with it once far away.</summary>
    private PdfPageText?[] _texts = [];
    private PdfSelectionLayer[] _layers = [];

    /// <summary>Page to bring into view once the next layout is done (after zooming or a page edit).</summary>
    private int? _pendingScrollPage;

    /// <summary>Where the selection started and where it reaches now, as (page, caret position).</summary>
    private (int Page, int Caret) _anchor, _focus;
    private bool _dragging;

    private readonly string? _initialHighlight;
    private List<PdfSearchMatch>? _initialMatches;
    private List<PdfSearchMatch> _searchMatches = [];
    private Dictionary<int, (int FirstGlobal, List<PdfSearchMatch> Matches)> _matchesByPage = new();
    private int _activeSearchIndex = -1;
    private int? _pendingScrollToMatch;
    private bool _interactiveSearchActive;
    private CancellationTokenSource? _initialSearchCts;

    private bool HasSelection => _anchor != _focus;

    public string? InitialSearchQuery => _initialHighlight;

    /// <param name="edit">Makes the view the PDF editor for this document, which it then owns.</param>
    /// <param name="startPage">Page to scroll to once the view is laid out.</param>
    public PdfView(PdfRenderer renderer, string? highlight = null, IOcrEngine? ocr = null,
        PdfEditDocument? edit = null, int startPage = 0)
    {
        _renderer = renderer;
        _ocr = ocr;
        _edit = edit;
        _initialHighlight = string.IsNullOrEmpty(highlight) ? null : highlight;
        BuildPages();
        var count = renderer.PageSizes.Count;
        if (startPage > 0 && startPage < count)
        {
            _pendingScrollPage = startPage;
            _currentPage = startPage;
        }

        // Transparent, so a drag can also start in the margins and the gaps between pages.
        _pages.Background = Brushes.Transparent;
        _pages.PointerPressed += OnPagesPressed;
        _pages.PointerMoved += OnPagesMoved;
        _pages.PointerReleased += (_, e) =>
        {
            var wasDragging = _dragging;
            _dragging = false;
            if (_edit is not null) OnEditReleased(e, wasDragging);
        };
        _pages.PointerCaptureLost += (_, _) =>
        {
            _dragging = false;
            if (_edit is not null) CommitStroke();
        };
        _pages.ContextMenu = BuildContextMenu();
        AddHandler(KeyDownEvent, OnSelectionKey);

        _scroll = new ScrollViewer
        {
            Content = _pages,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = true,
        };
        _scroll.ScrollChanged += (_, _) => OnScrolled();
        _scroll.SizeChanged += (_, e) => { if (_fit && e.WidthChanged) ApplyZoom(); };
        _scroll.AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);

        _pageText = ViewerBar.Label();
        _ocrStatusText = new TextBlock
        {
            FontSize = 12,
            Foreground = Brush.Parse("#89b4fa"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            IsVisible = false,
        };
        _zoomText = ViewerBar.Label("", 52);
        var zoomOut = ViewerBar.Button("−", Loc.Get("ViewerZoomOut"));
        var zoomIn = ViewerBar.Button("+", Loc.Get("ViewerZoomIn"));
        var fit = ViewerBar.Button(Loc.Get("ViewerZoomFitWidth"));
        zoomOut.Click += (_, _) => SetZoom(_zoom / Step);
        zoomIn.Click += (_, _) => SetZoom(_zoom * Step);
        fit.Click += (_, _) => { _fit = true; ApplyZoom(); };

        var info = renderer.TotalPages > count
            ? ViewerBar.Label(Loc.Get("ViewerPdfFirstPages", count, renderer.TotalPages))
            : _pageText;
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { info, _ocrStatusText },
        };
        var zoom = ViewerBar.Row(zoomOut, _zoomText, zoomIn, fit);
        zoom.HorizontalAlignment = HorizontalAlignment.Right;
        var bar = new DockPanel { Children = { left, zoom } };
        SetDock(left, Dock.Left);

        Children.Add(ViewerBar.Create(bar));
        if (edit is not null) Children.Add(CreateEditing());
        Children.Add(_scroll);

        if (_initialHighlight is not null)
            _ = RunInitialHighlightAsync(scrollToFirst: true);
    }

    public void FocusContent() => _scroll.Focus();

    /// <summary>One placeholder per page, sized by <see cref="ApplyZoom"/>; bitmaps come as pages scroll into view.</summary>
    private void BuildPages()
    {
        var sizes = _renderer.PageSizes;
        var count = sizes.Count;
        _images = new Image[count];
        _renderedZoom = new double[count];
        _texts = new PdfPageText?[count];
        _layers = new PdfSelectionLayer[count];
        _wanted = [];
        _pages.Children.Clear();

        for (var i = 0; i < count; i++)
        {
            _images[i] = new Image { Stretch = Stretch.Fill };
            RenderOptions.SetBitmapInterpolationMode(_images[i], BitmapInterpolationMode.HighQuality);
            _layers[i] = new PdfSelectionLayer(sizes[i].Width, sizes[i].Height);
            _pages.Children.Add(new Border
            {
                Background = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                BoxShadow = PageShadow,
                Child = new Panel { Children = { _images[i], _layers[i] } },
            });
        }
    }

    private static readonly BoxShadows PageShadow = BoxShadows.Parse("0 2 8 0 #66000000");

    private void SetZoom(double zoom)
    {
        _fit = false;
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        var sizes = _renderer.PageSizes;
        if (sizes.Count == 0) return;
        CommitTyping(); // a text box placed at the old zoom would land elsewhere

        if (_fit)
        {
            var available = _scroll.Bounds.Width - 2 * SideMargin - 16; // room for the scroll bar
            var widest = sizes.Max(s => s.Width);
            if (available <= 0 || widest <= 0) return;
            _zoom = Math.Clamp(available / (widest * PointsToDips), MinZoom, MaxZoom);
        }

        // Keep the same spot of the document in view across the change.
        var oldHeight = _pages.Bounds.Height;
        var anchor = oldHeight > 0 ? _scroll.Offset.Y / oldHeight : 0;

        for (var i = 0; i < sizes.Count; i++)
        {
            var page = (Border)_pages.Children[i];
            page.Width = sizes[i].Width * PointsToDips * _zoom;
            page.Height = sizes[i].Height * PointsToDips * _zoom;
        }
        _zoomText.Text = $"{_zoom * 100:0}%";
        if (Math.Abs(_zoom - _notedZoom) > _notedZoom * 0.01)
        {
            _notedZoom = _zoom;
            SessionTrail.Note($"pdf: zoom {_zoom * 100:0}%{(_fit ? " (fit)" : "")}, view {_scroll.Bounds.Width:0}×{_scroll.Bounds.Height:0}");
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_pendingScrollToMatch is { } pending && pending >= 0 && pending < _searchMatches.Count)
            {
                _pendingScrollToMatch = null;
                ScrollToMatch(pending);
                return;
            }
            if (_pendingScrollPage is { } page && page >= 0 && page < _pages.Children.Count && _pages.Children[page].Bounds.Height > 0)
            {
                _pendingScrollPage = null;
                _scroll.Offset = _scroll.Offset.WithY(Math.Max(0, _pages.Children[page].Bounds.Y + _pages.Margin.Top - PageGap));
                OnScrolled();
                return;
            }
            if (oldHeight > 0) _scroll.Offset = _scroll.Offset.WithY(anchor * _pages.Bounds.Height);
            OnScrolled();
        }, DispatcherPriority.Loaded);
    }

    private (int First, int Last) VisiblePages()
    {
        var top = _scroll.Offset.Y;
        var bottom = top + _scroll.Viewport.Height;
        int first = -1, last = -1;
        for (var i = 0; i < _images.Length; i++)
        {
            var bounds = _pages.Children[i].Bounds;
            var pageTop = bounds.Y + _pages.Margin.Top;
            if (pageTop + bounds.Height < top) continue;
            if (pageTop > bottom) break;
            if (first < 0) first = i;
            last = i;
        }
        return first < 0 ? (0, 0) : (first, last);
    }

    private void OnScrolled()
    {
        if (_disposed || _images.Length == 0) return;
        var (first, last) = VisiblePages();
        if (_edit is not null) TrackCurrentPage(first, last);
        _pageText.Text = Loc.Get("ViewerPage", (_edit is not null ? _currentPage : first) + 1, _images.Length);
        var renderScaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var around = PagesAround(first, last, renderScaling);

        // Drop what scrolled far away, then draw what's on screen first, its neighbours next.
        for (var i = 0; i < _images.Length; i++)
        {
            if (i >= first - around && i <= last + around) continue;
            Release(i);
            if (_texts[i] is null) continue;
            _texts[i] = null;
            _layers[i].Text = null;
        }

        var ahead = Math.Min(2, around);
        _wanted = Enumerable.Range(first, last - first + 1)
            .Concat(Enumerable.Range(last + 1, ahead)).Concat(Enumerable.Range(first - ahead, ahead).Reverse())
            .Where(i => i >= 0 && i < _images.Length)
            .ToList();
        _wantedZoom = _zoom;
        _wantedScaling = renderScaling;
        if (!_rendering) _ = RenderAsync();
        UpdateOcrStatus(first);
    }

    /// <summary>How many pages each side of the visible ones keep their bitmap within <see cref="KeptPixelsBudget"/>.</summary>
    private int PagesAround(int first, int last, double renderScaling)
    {
        var (width, height) = _renderer.PageSizes[first];
        var scale = _zoom * PointsToDips * renderScaling;
        var pagePixels = Math.Clamp(width * height * scale * scale, 1, MaxPagePixels);
        var spare = KeptPixelsBudget / pagePixels - (last - first + 1);
        return (int)Math.Clamp(spare / 2, 0, KeepAround);
    }

    /// <summary>
    /// Draws the wanted pages one at a time, re-reading what is wanted after
    /// each: scrolling only changes the list, so a page is drawn once however
    /// many scroll events ask for it, and pages scrolled past are skipped.
    /// </summary>
    private async Task RenderAsync()
    {
        _rendering = true;
        try
        {
            while (!_disposed && NextWanted() is { } index)
            {
                var renderer = _renderer;
                var zoom = _wantedZoom;
                var (width, height) = renderer.PageSizes[index];
                var scale = zoom * PointsToDips * _wantedScaling;
                scale = Math.Min(scale, Math.Sqrt(MaxPagePixels / Math.Max(1, width * height)));

                SessionTrail.Note($"pdf: page {index + 1} at {scale:0.##} px/pt, {width * scale:0}×{height * scale:0} px");
                Bitmap? bitmap;
                PdfPageText? text;
                var needText = _texts[index] is null;
                try
                {
                    (bitmap, text) = await Task.Run(() =>
                        (ToBitmap(renderer.Render(index, scale)), needText ? LoadFastText(renderer, index) : null));
                }
                catch (Exception e)
                {
                    // A page PDFium can't draw (or that doesn't fit in memory) stays blank
                    // until the zoom changes, instead of being retried on every scroll.
                    ErrorLog.Write(e, $"pdf render, page {index + 1} at {scale:0.##} px/pt");
                    SessionTrail.Note($"pdf: page {index + 1} failed: {e.GetType().Name}");
                    if (!ReferenceEquals(renderer, _renderer)) continue;
                    _renderedZoom[index] = zoom;
                    if (e is OutOfMemoryException) return;
                    continue;
                }

                // Zoomed, scrolled away or edited meanwhile: drawn for nothing.
                if (_disposed || !ReferenceEquals(renderer, _renderer) || zoom != _wantedZoom || !_wanted.Contains(index))
                {
                    bitmap?.Dispose();
                    continue;
                }
                Release(index);
                _images[index].Source = bitmap;
                _renderedZoom[index] = zoom;
                OnPageDrawn(index);
                if (text is not null && _texts[index] is null)
                {
                    _texts[index] = text;
                    _layers[index].Text = text;
                }
                if (_texts[index] is { } currentText && !OcrPdfText.HasMeaningfulText(currentText) &&
                    _ocr is { IsAvailable: true } && !_ocrDone.ContainsKey(index))
                {
                    EnsureOcrLoop();
                }
                UpdateOcrStatus();
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    private int? NextWanted()
    {
        foreach (var i in _wanted)
            if (Math.Abs(_renderedZoom[i] - _wantedZoom) > 1e-9) return i;
        return null;
    }

    private static Bitmap? ToBitmap(PdfPageImage? page)
    {
        if (page is null) return null;
        var handle = GCHandle.Alloc(page.Pixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Unpremul, handle.AddrOfPinnedObject(),
                new PixelSize(page.Width, page.Height), new Vector(96, 96), page.Width * 4);
        }
        finally
        {
            handle.Free();
        }
    }

    private void Release(int index)
    {
        if (_images[index].Source is not Bitmap old) return;
        _images[index].Source = null;
        _renderedZoom[index] = 0;
        old.Dispose();
    }

    // =====================================================================
    // Text selection: drag over the page to highlight, Ctrl+C to copy
    // =====================================================================

    /// <summary>Reads a page's fast text (cached OCR or native PDFium characters).</summary>
    private PdfPageText? LoadFastText(PdfRenderer renderer, int index)
    {
        if (ReferenceEquals(renderer, _renderer) && _ocrCache.TryGetValue(index, out var cached))
            return cached;
        return LoadNativeText(renderer, index);
    }

    private static PdfPageText? LoadNativeText(PdfRenderer renderer, int index)
    {
        try
        {
            return renderer.GetText(index);
        }
        catch (Exception e)
        {
            ErrorLog.Write(e, $"pdf text, page {index + 1}");
            return PdfPageText.Empty;
        }
    }

    private PdfPageText? GetPageTextForOperation(PdfRenderer renderer, int index, CancellationToken ct)
    {
        if (!ReferenceEquals(renderer, _renderer)) return LoadNativeText(renderer, index);
        if (_ocrCache.TryGetValue(index, out var cached))
            return cached;

        var native = LoadNativeText(renderer, index);
        if (native is null || OcrPdfText.HasMeaningfulText(native))
            return native;

        if (_ocr is not { IsAvailable: true } || _ocrDone.ContainsKey(index))
            return native;

        Interlocked.Increment(ref _ocrActiveCount);
        Dispatcher.UIThread.Post(() => UpdateOcrStatus());
        try
        {
            var recognized = OcrPageAsync(renderer, index, ct).GetAwaiter().GetResult();
            if (OcrPdfText.HasMeaningfulText(recognized))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || !ReferenceEquals(renderer, _renderer)) return;
                    if (_texts[index] is not null && !OcrPdfText.HasMeaningfulText(_texts[index]))
                    {
                        _texts[index] = recognized;
                        _layers[index].Text = recognized;
                    }
                    UpdateOcrStatus();
                });
            }
            return recognized;
        }
        finally
        {
            Interlocked.Decrement(ref _ocrActiveCount);
            Dispatcher.UIThread.Post(() => UpdateOcrStatus());
        }
    }

    private void EnsureOcrLoop()
    {
        if (_ocrLoopRunning || _disposed || _ocr is not { IsAvailable: true }) return;
        _ = RunOcrLoopAsync();
    }

    private int? NextWantedForOcr()
    {
        foreach (var i in _wanted)
        {
            if (!_ocrDone.ContainsKey(i) && _texts[i] is { } t && !OcrPdfText.HasMeaningfulText(t))
                return i;
        }
        return null;
    }

    private async Task RunOcrLoopAsync()
    {
        _ocrLoopRunning = true;
        try
        {
            while (!_disposed && NextWantedForOcr() is { } index)
            {
                var renderer = _renderer;
                Interlocked.Increment(ref _ocrActiveCount);
                UpdateOcrStatus();
                PdfPageText recognized;
                try
                {
                    recognized = await OcrPageAsync(renderer, index, _disposeCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                finally
                {
                    Interlocked.Decrement(ref _ocrActiveCount);
                    UpdateOcrStatus();
                }

                if (_disposed) break;
                if (!ReferenceEquals(renderer, _renderer)) continue;
                if (OcrPdfText.HasMeaningfulText(recognized) && _texts[index] is not null)
                {
                    _texts[index] = recognized;
                    _layers[index].Text = recognized;
                }
                UpdateOcrStatus();
            }
        }
        finally
        {
            _ocrLoopRunning = false;
        }
    }

    private async Task<PdfPageText> OcrPageAsync(PdfRenderer renderer, int index, CancellationToken ct)
    {
        // Results are cached by page number, which only holds for the pages this renderer shows.
        bool Current() => ReferenceEquals(renderer, _renderer);
        if (Current() && _ocrCache.TryGetValue(index, out var cached))
            return cached;
        if ((Current() && _ocrDone.ContainsKey(index)) || _ocr is not { IsAvailable: true })
            return PdfPageText.Empty;

        try
        {
            var (pageWidth, pageHeight) = renderer.PageSizes[index];
            var scale = OcrPdfText.OcrScaleForPage(pageWidth, pageHeight, _ocr.MaxImageDimension);

            var rendered = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return renderer.Render(index, scale);
            }, ct);

            if (rendered is null)
            {
                if (Current()) _ocrDone[index] = 1;
                return PdfPageText.Empty;
            }

            var ocrImage = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return OcrPdfText.CompositeOnWhite(rendered.Pixels, rendered.Width, rendered.Height);
            }, ct);

            var result = await _ocr.RecognizeAsync(ocrImage, ct);
            var pageText = OcrPdfText.ToPdfPageText(result, ocrImage.Width, ocrImage.Height, pageWidth, pageHeight);

            if (Current())
            {
                _ocrCache[index] = pageText;
                _ocrDone[index] = 1;
            }
            SessionTrail.Note($"pdf: ocr page {index + 1} ({pageText.Length} chars)");
            return pageText;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            ErrorLog.Write(e, $"pdf ocr, page {index + 1}");
            if (Current()) _ocrDone[index] = 1;
            return PdfPageText.Empty;
        }
    }

    private void UpdateOcrStatus(int? visibleFirst = null)
    {
        if (_disposed) return;

        if (Volatile.Read(ref _ocrActiveCount) > 0)
        {
            _ocrStatusText.Text = Loc.Get("ViewerPdfOcrRunning");
            _ocrStatusText.Foreground = Brush.Parse("#89b4fa");
            ToolTip.SetTip(_ocrStatusText, null);
            _ocrStatusText.IsVisible = true;
            return;
        }

        var page = visibleFirst ?? VisiblePages().First;
        if (_ocrCache.TryGetValue(page, out var text) && OcrPdfText.HasMeaningfulText(text))
        {
            _ocrStatusText.Text = Loc.Get("ViewerPdfOcrBadge");
            _ocrStatusText.Foreground = Brush.Parse("#a6e3a1");
            ToolTip.SetTip(_ocrStatusText, Loc.Get("ViewerPdfOcrTip"));
            _ocrStatusText.IsVisible = true;
            return;
        }

        _ocrStatusText.IsVisible = false;
    }

    /// <summary>
    /// The page under a point of <see cref="_pages"/> and the point on it in
    /// points. Outside every page, the nearest one when <paramref name="nearest"/>.
    /// </summary>
    private (int Page, double X, double Y)? PageAt(Point p, bool nearest)
    {
        int found = -1;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < _images.Length; i++)
        {
            var b = _pages.Children[i].Bounds;
            if (b.Width <= 0 || b.Height <= 0) continue;
            if (b.Contains(p)) { found = i; break; }
            if (!nearest) continue;
            var dy = p.Y < b.Top ? b.Top - p.Y : p.Y > b.Bottom ? p.Y - b.Bottom : 0;
            if (dy < bestDistance) { bestDistance = dy; found = i; }
            else if (p.Y < b.Top) break; // the pages below are only further away
        }
        if (found < 0) return null;
        var bounds = _pages.Children[found].Bounds;
        var (width, height) = _renderer.PageSizes[found];
        return (found, (p.X - bounds.X) / bounds.Width * width, (p.Y - bounds.Y) / bounds.Height * height);
    }

    private void OnPagesPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_pages);
        if (!point.Properties.IsLeftButtonPressed) return; // a right click keeps the selection for the menu
        if (_edit is not null && OnEditPressed(e, point.Position)) return;
        _scroll.Focus();

        if (PageAt(point.Position, nearest: false) is not { } hit || _texts[hit.Page] is not { } text)
        {
            SetSelection((0, 0), (0, 0));
            return;
        }

        if (e.ClickCount == 2)
        {
            var (start, end) = text.WordAt(text.CharAt(hit.X, hit.Y));
            SetSelection((hit.Page, start), (hit.Page, end));
        }
        else if (e.ClickCount >= 3)
        {
            SetSelection((hit.Page, 0), (hit.Page, text.Length));
        }
        else
        {
            var caret = (hit.Page, text.CaretAt(hit.X, hit.Y));
            SetSelection(e.KeyModifiers.HasFlag(KeyModifiers.Shift) && HasSelection ? _anchor : caret, caret);
            _dragging = true;
            e.Pointer.Capture(_pages);
        }
        e.Handled = true;
    }

    private void OnPagesMoved(object? sender, PointerEventArgs e)
    {
        var position = e.GetPosition(_pages);
        if (_edit is not null && OnEditMoved(e, position)) return;
        if (!_dragging)
        {
            var overText = PageAt(position, nearest: false) is { } over &&
                           _texts[over.Page]?.IsOverText(over.X, over.Y) == true;
            var cursor = overText ? TextCursor : null;
            if (_pages.Cursor != cursor) _pages.Cursor = cursor;
            return;
        }

        // Dragging past the top or bottom edge scrolls, faster the further out.
        var inView = e.GetPosition(_scroll);
        if (inView.Y < 0) _scroll.Offset = _scroll.Offset.WithY(Math.Max(0, _scroll.Offset.Y + inView.Y / 2));
        else if (inView.Y > _scroll.Viewport.Height)
            _scroll.Offset = _scroll.Offset.WithY(_scroll.Offset.Y + (inView.Y - _scroll.Viewport.Height) / 2);

        if (PageAt(position, nearest: true) is not { } hit || _texts[hit.Page] is not { } text) return;
        SetSelection(_anchor, (hit.Page, text.CaretAt(hit.X, hit.Y)));
    }

    private void SetSelection((int Page, int Caret) anchor, (int Page, int Caret) focus)
    {
        _anchor = anchor;
        _focus = focus;
        var (start, end) = Ordered();
        for (var i = 0; i < _layers.Length; i++)
        {
            if (!HasSelection || i < start.Page || i > end.Page) _layers[i].SetRange(0, 0);
            else _layers[i].SetRange(i == start.Page ? start.Caret : 0, i == end.Page ? end.Caret : int.MaxValue);
        }
    }

    private ((int Page, int Caret) Start, (int Page, int Caret) End) Ordered() =>
        _anchor.Page < _focus.Page || (_anchor.Page == _focus.Page && _anchor.Caret <= _focus.Caret)
            ? (_anchor, _focus)
            : (_focus, _anchor);

    private void SelectAll()
    {
        if (_layers.Length == 0) return;
        SetSelection((0, 0), (_layers.Length - 1, int.MaxValue));
    }

    private async Task CopyAsync()
    {
        if (!HasSelection) return;
        var (start, end) = Ordered();
        var known = _texts[start.Page..(end.Page + 1)];
        var renderer = _renderer;
        try
        {
            // Pages scrolled far away gave their text back; read them again off the UI thread.
            var copied = await Task.Run(() =>
            {
                var sb = new System.Text.StringBuilder();
                for (var page = start.Page; page <= end.Page; page++)
                {
                    var text = known[page - start.Page];
                    if (text is null || (!OcrPdfText.HasMeaningfulText(text) && _ocr is { IsAvailable: true } && !_ocrDone.ContainsKey(page)))
                        text = GetPageTextForOperation(renderer, page, _disposeCts.Token);
                    if (text is null) break; // closed meanwhile
                    if (page > start.Page && sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
                    text.AppendText(sb, page == start.Page ? start.Caret : 0, page == end.Page ? end.Caret : int.MaxValue);
                }
                return sb.ToString();
            });
            if (_disposed || copied.Length == 0) return;
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(copied);
            SessionTrail.Note($"pdf: copied {copied.Length:N0} chars from pages {start.Page + 1}-{end.Page + 1}");
        }
        catch (Exception e)
        {
            ErrorLog.Write(e, "pdf copy");
        }
    }

    private void OnSelectionKey(object? sender, KeyEventArgs e)
    {
        if (_edit is not null && OnEditKey(e)) return;
        var cmdMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != cmdMod) return;
        switch (e.Key)
        {
            case Key.C or Key.Insert when HasSelection:
                _ = CopyAsync();
                e.Handled = true;
                break;
            case Key.A:
                SelectAll();
                e.Handled = true;
                break;
        }
    }

    private ContextMenu BuildContextMenu()
    {
        var cmdMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var copy = new MenuItem { Header = Loc.Get("PdfCopy"), InputGesture = new KeyGesture(Key.C, cmdMod) };
        var selectAll = new MenuItem { Header = Loc.Get("PdfSelectAll"), InputGesture = new KeyGesture(Key.A, cmdMod) };
        copy.Click += (_, _) => _ = CopyAsync();
        selectAll.Click += (_, _) => SelectAll();
        var menu = new ContextMenu { Items = { copy, selectAll } };
        if (_edit is not null) AddEditMenuItems(menu);
        menu.Opening += (_, _) =>
        {
            copy.IsEnabled = HasSelection;
            if (_edit is not null) UpdateEditMenuItems(menu);
        };
        return menu;
    }

    // =====================================================================
    // In-document search
    // =====================================================================

    private async Task RunInitialHighlightAsync(bool scrollToFirst)
    {
        if (_initialHighlight is null) return;
        if (!CodeEditorSearch.PreparedSearch.TryCreate(_initialHighlight, matchCase: false, wholeWord: false, useRegex: false, out var prepared) || prepared is null)
            return;

        _initialSearchCts?.Cancel();
        _initialSearchCts?.Dispose();
        var cts = _initialSearchCts = new CancellationTokenSource();
        var ct = cts.Token;

        var known = (PdfPageText?[])_texts.Clone();
        var pageCount = _images.Length;
        var renderer = _renderer;
        List<PdfSearchMatch> matches;
        try
        {
            matches = await Task.Run(() =>
                DocumentSearch.SearchPdf(pageCount, i => known[i] is { } t && OcrPdfText.HasMeaningfulText(t) ? t : GetPageTextForOperation(renderer, i, ct), prepared, CodeEditorSearch.DefaultMaxMatches, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            ErrorLog.Write(e, "pdf initial highlight");
            return;
        }

        if (_disposed || ct.IsCancellationRequested || _interactiveSearchActive || !ReferenceEquals(renderer, _renderer))
            return;

        _initialMatches = matches;
        if (matches.Count > 0)
            ApplySearchMatches(matches, activeIndex: 0, scrollToActive: scrollToFirst);
    }

    public async Task<ViewerSearchResult> SearchAsync(string query, ViewerSearchOptions options, bool jumpToMatch, CancellationToken ct)
    {
        _initialSearchCts?.Cancel();
        _interactiveSearchActive = true;

        if (!CodeEditorSearch.PreparedSearch.TryCreate(query, options.MatchCase, options.WholeWord, options.UseRegex, out var prepared) || prepared is null)
        {
            ApplySearchMatches([], -1, scrollToActive: false);
            return new ViewerSearchResult(ValidRegex: false, MatchCount: 0, ActiveIndex: -1);
        }

        if (prepared.IsEmpty)
        {
            ApplySearchMatches([], -1, scrollToActive: false);
            return new ViewerSearchResult(ValidRegex: true, MatchCount: 0, ActiveIndex: -1);
        }

        var known = (PdfPageText?[])_texts.Clone();
        var pageCount = _images.Length;
        var renderer = _renderer;
        var matches = await Task.Run(() =>
            DocumentSearch.SearchPdf(pageCount, i => known[i] is { } t && OcrPdfText.HasMeaningfulText(t) ? t : GetPageTextForOperation(renderer, i, ct), prepared, CodeEditorSearch.DefaultMaxMatches, ct), ct);

        ct.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(renderer, _renderer))
            return new ViewerSearchResult(ValidRegex: true, MatchCount: 0, ActiveIndex: -1);

        int activeIndex;
        if (matches.Count == 0)
            activeIndex = -1;
        else if (jumpToMatch)
        {
            var firstVisible = VisiblePages().First;
            activeIndex = DocumentSearch.FindFirstAtOrAfter(matches, m => m.PageIndex >= firstVisible);
        }
        else
            activeIndex = _activeSearchIndex >= 0 && _activeSearchIndex < matches.Count ? _activeSearchIndex : 0;

        ApplySearchMatches(matches, activeIndex, scrollToActive: jumpToMatch && activeIndex >= 0);
        return new ViewerSearchResult(ValidRegex: true, MatchCount: matches.Count, ActiveIndex: activeIndex);
    }

    public int StepMatch(bool backward)
    {
        var oldPage = _activeSearchIndex >= 0 && _activeSearchIndex < _searchMatches.Count
            ? _searchMatches[_activeSearchIndex].PageIndex
            : -1;
        var next = DocumentSearch.StepIndex(_activeSearchIndex, _searchMatches.Count, backward);
        if (next < 0) return -1;

        _activeSearchIndex = next;
        var newPage = _searchMatches[next].PageIndex;
        if (oldPage >= 0 && oldPage != newPage) UpdateLayerHighlights(oldPage);
        UpdateLayerHighlights(newPage);
        ScrollToMatch(next);
        return next;
    }

    public void ClearSearch()
    {
        _interactiveSearchActive = false;
        _pendingScrollToMatch = null;
        if (_initialMatches is { Count: > 0 } cached)
        {
            ApplySearchMatches(cached, activeIndex: 0, scrollToActive: false);
            return;
        }
        ApplySearchMatches([], -1, scrollToActive: false);
        if (_initialHighlight is not null)
            _ = RunInitialHighlightAsync(scrollToFirst: false);
    }

    private void ApplySearchMatches(List<PdfSearchMatch> matches, int activeIndex, bool scrollToActive)
    {
        var previouslyHighlighted = _matchesByPage.Keys.ToList();
        var nextByPage = new Dictionary<int, (int FirstGlobal, List<PdfSearchMatch> Matches)>();

        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (!nextByPage.TryGetValue(m.PageIndex, out var entry))
            {
                entry = (i, new List<PdfSearchMatch>());
                nextByPage[m.PageIndex] = entry;
            }
            entry.Matches.Add(m);
        }

        _searchMatches = matches;
        _matchesByPage = nextByPage;
        _activeSearchIndex = activeIndex;

        foreach (var page in previouslyHighlighted)
        {
            if (!_matchesByPage.ContainsKey(page) && page >= 0 && page < _layers.Length)
                _layers[page].SetSearchMatches(null, -1);
        }
        foreach (var page in _matchesByPage.Keys)
            UpdateLayerHighlights(page);

        if (scrollToActive && activeIndex >= 0 && activeIndex < _searchMatches.Count)
            ScrollToMatch(activeIndex);
    }

    private void UpdateLayerHighlights(int page)
    {
        if (page < 0 || page >= _layers.Length) return;
        if (!_matchesByPage.TryGetValue(page, out var entry))
        {
            _layers[page].SetSearchMatches(null, -1);
            return;
        }

        var local = _activeSearchIndex >= entry.FirstGlobal && _activeSearchIndex < entry.FirstGlobal + entry.Matches.Count
            ? _activeSearchIndex - entry.FirstGlobal
            : -1;
        _layers[page].SetSearchMatches(entry.Matches, local);
    }

    private void ScrollToMatch(int index)
    {
        if (_disposed || index < 0 || index >= _searchMatches.Count) return;
        var match = _searchMatches[index];
        if (match.PageIndex < 0 || match.PageIndex >= _pages.Children.Count) return;

        var pageControl = _pages.Children[match.PageIndex];
        if (_pages.Bounds.Height <= 0 || pageControl.Bounds.Height <= 0)
        {
            _pendingScrollToMatch = index;
            return;
        }

        var pageTop = pageControl.Bounds.Y + _pages.Margin.Top;
        var (_, pageHeight) = _renderer.PageSizes[match.PageIndex];
        var scaleY = pageHeight > 0 ? pageControl.Bounds.Height / pageHeight : 1;
        var targetY = pageTop + match.TopPoints * scaleY;

        var viewH = _scroll.Viewport.Height;
        var extentH = Math.Max(_pages.Bounds.Height, _scroll.Extent.Height);
        var maxY = Math.Max(0, extentH - viewH);
        var y = viewH > 0 ? Math.Clamp(targetY - viewH / 3, 0, maxY) : Math.Max(0, targetY - 40);
        _scroll.Offset = _scroll.Offset.WithY(y);
        OnScrolled();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        SetZoom(e.Delta.Y > 0 ? _zoom * Step : _zoom / Step);
        e.Handled = true;
    }

    public bool HandleKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add: SetZoom(_zoom * Step); return true;
            case Key.OemMinus or Key.Subtract: SetZoom(_zoom / Step); return true;
            case Key.D0 or Key.NumPad0: _fit = true; ApplyZoom(); return true;
            case Key.Home: _scroll.ScrollToHome(); return true;
            case Key.End: _scroll.ScrollToEnd(); return true;
            default: return false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _initialSearchCts?.Cancel();
        _initialSearchCts?.Dispose();
        for (var i = 0; i < _images.Length; i++) Release(i);
        _renderer.Dispose();
        _edit?.Dispose();
    }
}
