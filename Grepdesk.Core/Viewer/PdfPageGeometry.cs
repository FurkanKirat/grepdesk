using System;

namespace Grepdesk.Core.Viewer;

/// <summary>A point in a PDF page's own coordinates (user space): points, origin at the bottom left, before /Rotate turns the page.</summary>
public readonly record struct PdfUserPoint(double X, double Y);

/// <summary>
/// Where a page sits in its own coordinates and how it is turned, the way
/// PDFium shows it: the crop box (clipped to the media box) turned clockwise
/// by <see cref="Rotation"/>. Maps between the viewer's points (from the top
/// left of the page as shown) and user space, where annotations live.
/// </summary>
public readonly record struct PdfPageGeometry(double Left, double Bottom, double Right, double Top, int Rotation)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;

    /// <summary>Turned a quarter, the page shows its height across.</summary>
    public bool SwapsAxes => Rotation is 90 or 270;

    public double DisplayWidth => SwapsAxes ? Height : Width;
    public double DisplayHeight => SwapsAxes ? Width : Height;

    /// <param name="fx">0 at the left edge of the page as shown, 1 at its right edge.</param>
    /// <param name="fy">0 at the top edge of the page as shown, 1 at its bottom edge.</param>
    public PdfUserPoint FromDisplayFraction(double fx, double fy)
    {
        var dx = fx * DisplayWidth;
        var dy = fy * DisplayHeight;
        return Rotation switch
        {
            90 => new PdfUserPoint(Left + dy, Bottom + dx),
            180 => new PdfUserPoint(Right - dx, Bottom + dy),
            270 => new PdfUserPoint(Right - dy, Top - dx),
            _ => new PdfUserPoint(Left + dx, Top - dy),
        };
    }

    /// <summary>The inverse of <see cref="FromDisplayFraction"/>.</summary>
    public (double Fx, double Fy) ToDisplayFraction(PdfUserPoint p)
    {
        double dx, dy;
        switch (Rotation)
        {
            case 90: dx = p.Y - Bottom; dy = p.X - Left; break;
            case 180: dx = Right - p.X; dy = p.Y - Bottom; break;
            case 270: dx = Top - p.Y; dy = Right - p.X; break;
            default: dx = p.X - Left; dy = Top - p.Y; break;
        }
        var w = DisplayWidth;
        var h = DisplayHeight;
        return (w > 0 ? dx / w : 0, h > 0 ? dy / h : 0);
    }

    /// <summary>A point given in the viewer's points on a page shown <paramref name="displayWidth"/> × <paramref name="displayHeight"/> wide.</summary>
    public PdfUserPoint FromDisplay(double x, double y, double displayWidth, double displayHeight) =>
        FromDisplayFraction(displayWidth > 0 ? x / displayWidth : 0, displayHeight > 0 ? y / displayHeight : 0);

    /// <summary>A rectangle in user space as the viewer shows it: the box around its four turned corners.</summary>
    public PdfCharBox ToDisplay(double left, double bottom, double right, double top, double displayWidth, double displayHeight)
    {
        var (ax, ay) = ToDisplayFraction(new PdfUserPoint(left, bottom));
        var (bx, by) = ToDisplayFraction(new PdfUserPoint(right, top));
        return new PdfCharBox(
            Math.Min(ax, bx) * displayWidth, Math.Min(ay, by) * displayHeight,
            Math.Max(ax, bx) * displayWidth, Math.Max(ay, by) * displayHeight);
    }

    public static int NormalizeRotation(int degrees)
    {
        var quarter = degrees / 90 % 4;
        return (quarter < 0 ? quarter + 4 : quarter) * 90;
    }
}
