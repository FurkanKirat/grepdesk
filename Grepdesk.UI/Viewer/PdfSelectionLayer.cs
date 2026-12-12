using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Grepdesk.Core.Viewer;

namespace Grepdesk.UI.Viewer;

/// <summary>
/// Draws search match highlights and text selection over one PDF page, and
/// in the PDF editor the pen stroke being drawn and the annotation the eraser points at.
/// </summary>
internal sealed class PdfSelectionLayer : Control
{
    private static readonly IBrush Highlight = new SolidColorBrush(Color.FromArgb(0x66, 0x33, 0x8E, 0xF5));
    private static readonly IBrush SearchMatchBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xD4, 0x00));
    private static readonly IBrush ActiveSearchMatchBrush = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0x8C, 0x00));
    private static readonly IPen ActiveSearchMatchPen = new Pen(new SolidColorBrush(Color.FromArgb(0xE0, 0xD9, 0x5F, 0x02)), 1.5);

    private readonly double _pageWidth, _pageHeight;
    private PdfPageText? _text;
    private int _start, _end;
    private IReadOnlyList<PdfSearchMatch>? _searchMatches;
    private int _activeSearchLocalIndex = -1;
    private IReadOnlyList<Point>? _stroke;
    private IBrush? _strokeBrush;
    private double _strokeWidth;
    private PdfCharBox? _hover;

    private static readonly IPen HoverPen = new Pen(new SolidColorBrush(Color.Parse("#f38ba8")), 1.5, new DashStyle([3, 2], 0));
    private static readonly IBrush HoverFill = new SolidColorBrush(Color.FromArgb(0x22, 0xF3, 0x8B, 0xA8));

    /// <param name="pageWidth">Page size in points, which the character boxes use.</param>
    public PdfSelectionLayer(double pageWidth, double pageHeight)
    {
        _pageWidth = pageWidth;
        _pageHeight = pageHeight;
        IsHitTestVisible = false;
    }

    public PdfPageText? Text
    {
        get => _text;
        set
        {
            if (ReferenceEquals(_text, value)) return;
            _text = value;
            if (_start != _end || _searchMatches is { Count: > 0 }) InvalidateVisual();
        }
    }

    /// <summary>Caret positions on this page; equal when nothing here is selected. Clamped to the text when drawn.</summary>
    public void SetRange(int start, int end)
    {
        if (start == _start && end == _end) return;
        _start = start;
        _end = end;
        InvalidateVisual();
    }

    public void SetSearchMatches(IReadOnlyList<PdfSearchMatch>? matches, int activeLocalIndex)
    {
        _searchMatches = matches;
        _activeSearchLocalIndex = activeLocalIndex;
        InvalidateVisual();
    }

    /// <summary>The pen stroke in progress, in points from the page's top left; null when none.</summary>
    public void SetStroke(IReadOnlyList<Point>? points, Color color, double widthPoints)
    {
        _stroke = points;
        _strokeBrush = points is null ? null : new SolidColorBrush(color);
        _strokeWidth = widthPoints;
        InvalidateVisual();
    }

    /// <summary>Outlines the annotation the eraser would remove; null clears it.</summary>
    public void SetHover(PdfCharBox? box)
    {
        if (_hover == box) return;
        _hover = box;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_pageWidth <= 0 || _pageHeight <= 0) return;
        var sx = Bounds.Width / _pageWidth;
        var sy = Bounds.Height / _pageHeight;
        RenderEditing(context, sx, sy);
        if (_text is null) return;

        if (_searchMatches is { Count: > 0 })
        {
            for (var i = 0; i < _searchMatches.Count; i++)
            {
                var match = _searchMatches[i];
                var isActive = i == _activeSearchLocalIndex;
                foreach (var r in _text.SelectionRects(match.Start, match.End))
                {
                    var rect = new Rect(r.Left * sx, r.Top * sy, r.Width * sx, r.Height * sy);
                    if (isActive) context.DrawRectangle(ActiveSearchMatchBrush, ActiveSearchMatchPen, rect);
                    else context.FillRectangle(SearchMatchBrush, rect);
                }
            }
        }

        if (_start != _end)
        {
            foreach (var r in _text.SelectionRects(_start, _end))
                context.FillRectangle(Highlight, new Rect(r.Left * sx, r.Top * sy, r.Width * sx, r.Height * sy));
        }
    }

    private void RenderEditing(DrawingContext context, double sx, double sy)
    {
        if (_hover is { } h)
            context.DrawRectangle(HoverFill, HoverPen, new Rect(h.Left * sx - 2, h.Top * sy - 2, h.Width * sx + 4, h.Height * sy + 4));

        if (_stroke is not { Count: > 0 } stroke || _strokeBrush is null) return;
        var pen = new Pen(_strokeBrush, Math.Max(1, _strokeWidth * sx), lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(stroke[0].X * sx, stroke[0].Y * sy), isFilled: false);
            // A lone point is drawn as a dot by the round caps of a zero-length line.
            foreach (var p in stroke.Count == 1 ? stroke : stroke.Skip(1))
                g.LineTo(new Point(p.X * sx, p.Y * sy));
            g.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, pen, geometry);
    }
}
