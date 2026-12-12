using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UglyToad.PdfPig.Fonts.AdobeFontMetrics;
using UglyToad.PdfPig.Fonts.Encodings;
using UglyToad.PdfPig.Fonts;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Tokens;

namespace Grepdesk.Core.Viewer;

public readonly record struct PdfColor(byte R, byte G, byte B)
{
    public static PdfColor Parse(string hex)
    {
        var s = hex.TrimStart('#');
        if (s.Length != 6) throw new FormatException($"Not a #RRGGBB color: {hex}");
        return new PdfColor(
            byte.Parse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    public string Hex => $"#{R:X2}{G:X2}{B:X2}";

    internal string Operands => string.Join(' ', PdfSyntax.FormatNumber(R / 255.0), PdfSyntax.FormatNumber(G / 255.0), PdfSyntax.FormatNumber(B / 255.0));

    internal ArrayToken ToArray() => PdfSyntax.Numbers(R / 255.0, G / 255.0, B / 255.0);
}

public enum PdfMarkupKind { Highlight, Underline, StrikeOut }

/// <summary>Four corners of a run of text in user space, named as the text reads.</summary>
public readonly record struct PdfQuad(PdfUserPoint UpperLeft, PdfUserPoint UpperRight, PdfUserPoint LowerLeft, PdfUserPoint LowerRight)
{
    internal IEnumerable<PdfUserPoint> Corners => [UpperLeft, UpperRight, LowerLeft, LowerRight];
}

/// <summary>An annotation the editor adds; its geometry is in the page's user space, so turning the page later keeps it in place.</summary>
public abstract record PdfNewAnnotation(PdfColor Color)
{
    /// <summary>Its box in user space: left, bottom, right, top.</summary>
    public abstract (double Left, double Bottom, double Right, double Top) Bounds { get; }

    internal static (double, double, double, double) BoundsOf(IEnumerable<PdfUserPoint> points, double margin)
    {
        double l = double.MaxValue, b = double.MaxValue, r = double.MinValue, t = double.MinValue;
        foreach (var p in points)
        {
            l = Math.Min(l, p.X); b = Math.Min(b, p.Y);
            r = Math.Max(r, p.X); t = Math.Max(t, p.Y);
        }
        return l > r ? (0, 0, 0, 0) : (l - margin, b - margin, r + margin, t + margin);
    }
}

/// <summary>Highlight, underline or strike-through over selected text; <paramref name="Text"/> is the text it covers, kept as the note.</summary>
public sealed record PdfTextMarkup(PdfMarkupKind Kind, IReadOnlyList<PdfQuad> Quads, PdfColor Color, string? Text = null) : PdfNewAnnotation(Color)
{
    public override (double Left, double Bottom, double Right, double Top) Bounds => BoundsOf(Quads.SelectMany(q => q.Corners), 0);
}

/// <summary>Freehand pen strokes.</summary>
public sealed record PdfInk(IReadOnlyList<IReadOnlyList<PdfUserPoint>> Strokes, double Width, PdfColor Color) : PdfNewAnnotation(Color)
{
    public override (double Left, double Bottom, double Right, double Top) Bounds => BoundsOf(Strokes.SelectMany(s => s), Width / 2 + 1);
}

/// <summary>
/// Typed text in a box (a typewriter FreeText annotation). <paramref name="Rotation"/>
/// is how the page was turned when it was typed, so the text reads upright as shown.
/// </summary>
public sealed record PdfFreeText(double Left, double Bottom, double Right, double Top, string Text, double FontSize, int Rotation, PdfColor Color)
    : PdfNewAnnotation(Color)
{
    public const double Padding = 2;
    public const double LineSpacing = 1.2;

    public override (double Left, double Bottom, double Right, double Top) Bounds => (Left, Bottom, Right, Top);

    /// <summary>The box the text needs, as it reads: one line per line of the text, no wrapping.</summary>
    public static (double Width, double Height) Measure(string text, double fontSize)
    {
        var lines = SplitLines(text);
        var widest = lines.Max(l => HelveticaText.Width(l, fontSize));
        return (Math.Ceiling(widest + 2 * Padding), Math.Ceiling(lines.Count * fontSize * LineSpacing + 2 * Padding));
    }

    internal static List<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Split('\n').ToList();
}

/// <summary>Writes the dictionary and the appearance stream of each kind of new annotation.</summary>
internal static class PdfAppearance
{
    public static (Dictionary<string, IToken> Annotation, StreamToken Appearance) Build(PdfNewAnnotation annotation, string name)
    {
        var (l, b, r, t) = annotation.Bounds;
        var annot = new Dictionary<string, IToken>
        {
            ["Type"] = PdfSyntax.Name("Annot"),
            ["Rect"] = PdfSyntax.Numbers(l, b, r, t),
            ["C"] = annotation.Color.ToArray(),
            ["F"] = PdfSyntax.Number(4), // Print
            ["NM"] = PdfSyntax.Text(name),
            ["M"] = PdfSyntax.Text(DateTime.UtcNow.ToString("'D:'yyyyMMddHHmmss'Z'", CultureInfo.InvariantCulture)),
        };
        var content = new StringBuilder();
        var resources = new Dictionary<string, IToken>();
        IToken? matrix = null;
        double bboxW = r - l, bboxH = t - b;
        var bbox = PdfSyntax.Numbers(l, b, r, t);

        switch (annotation)
        {
            case PdfTextMarkup markup:
                TextMarkup(markup, annot, content, resources);
                break;
            case PdfInk ink:
                Ink(ink, annot, content);
                break;
            case PdfFreeText text:
                if (text.Rotation is 90 or 270) (bboxW, bboxH) = (bboxH, bboxW);
                bbox = PdfSyntax.Numbers(0, 0, bboxW, bboxH);
                if (text.Rotation != 0)
                {
                    var radians = text.Rotation * Math.PI / 180;
                    var (cos, sin) = (Math.Round(Math.Cos(radians)), Math.Round(Math.Sin(radians)));
                    matrix = PdfSyntax.Numbers(cos, sin, -sin, cos, 0, 0);
                }
                FreeText(text, bboxH, annot, content, resources);
                break;
        }

        var form = new Dictionary<string, IToken>
        {
            ["Type"] = PdfSyntax.Name("XObject"),
            ["Subtype"] = PdfSyntax.Name("Form"),
            ["BBox"] = bbox,
            ["Resources"] = PdfSyntax.Dict(resources),
        };
        if (matrix is not null) form["Matrix"] = matrix;
        return (annot, new StreamToken(PdfSyntax.Dict(form), PdfSyntax.Content(content)));
    }

    private static string N(double v) => PdfSyntax.FormatNumber(v);

    private static void TextMarkup(PdfTextMarkup markup, Dictionary<string, IToken> annot, StringBuilder content, Dictionary<string, IToken> resources)
    {
        annot["Subtype"] = PdfSyntax.Name(markup.Kind switch
        {
            PdfMarkupKind.Underline => "Underline",
            PdfMarkupKind.StrikeOut => "StrikeOut",
            _ => "Highlight",
        });
        annot["QuadPoints"] = PdfSyntax.Numbers(markup.Quads
            .SelectMany(q => q.Corners).SelectMany(p => new[] { p.X, p.Y }).ToArray());
        if (!string.IsNullOrWhiteSpace(markup.Text)) annot["Contents"] = PdfSyntax.Text(markup.Text);

        if (markup.Kind == PdfMarkupKind.Highlight)
        {
            // Multiply, like a highlighter pen: the text under it stays black.
            resources["ExtGState"] = PdfSyntax.Dict(("G0", PdfSyntax.Dict(("BM", PdfSyntax.Name("Multiply")))));
            content.Append("/G0 gs ").Append(markup.Color.Operands).Append(" rg\n");
            foreach (var q in markup.Quads)
            {
                content.Append($"{N(q.LowerLeft.X)} {N(q.LowerLeft.Y)} m {N(q.LowerRight.X)} {N(q.LowerRight.Y)} l ");
                content.Append($"{N(q.UpperRight.X)} {N(q.UpperRight.Y)} l {N(q.UpperLeft.X)} {N(q.UpperLeft.Y)} l h f\n");
            }
            return;
        }

        content.Append(markup.Color.Operands).Append(" RG\n");
        foreach (var q in markup.Quads)
        {
            // Along the text's own direction, so text on a turned page is marked the same way.
            var upX = q.UpperLeft.X - q.LowerLeft.X;
            var upY = q.UpperLeft.Y - q.LowerLeft.Y;
            var height = Math.Sqrt(upX * upX + upY * upY);
            var width = Math.Max(0.5, height * 0.07);
            var at = markup.Kind == PdfMarkupKind.Underline ? 0.08 : 0.42;
            content.Append($"{N(width)} w {N(q.LowerLeft.X + upX * at)} {N(q.LowerLeft.Y + upY * at)} m ");
            content.Append($"{N(q.LowerRight.X + upX * at)} {N(q.LowerRight.Y + upY * at)} l S\n");
        }
    }

    private static void Ink(PdfInk ink, Dictionary<string, IToken> annot, StringBuilder content)
    {
        annot["Subtype"] = PdfSyntax.Name("Ink");
        annot["InkList"] = new ArrayToken(ink.Strokes
            .Select(s => (IToken)PdfSyntax.Numbers(s.SelectMany(p => new[] { p.X, p.Y }).ToArray())).ToArray());
        annot["BS"] = PdfSyntax.Dict(("W", PdfSyntax.Number(ink.Width)), ("S", PdfSyntax.Name("S")));

        content.Append($"1 J 1 j {N(ink.Width)} w ").Append(ink.Color.Operands).Append(" RG\n");
        foreach (var stroke in ink.Strokes)
        {
            if (stroke.Count == 0) continue;
            content.Append($"{N(stroke[0].X)} {N(stroke[0].Y)} m");
            // A dot: one point drawn as a zero-length line with round caps.
            foreach (var p in stroke.Count == 1 ? stroke : stroke.Skip(1))
                content.Append($" {N(p.X)} {N(p.Y)} l");
            content.Append(" S\n");
        }
    }

    private static void FreeText(PdfFreeText text, double boxHeight, Dictionary<string, IToken> annot, StringBuilder content, Dictionary<string, IToken> resources)
    {
        annot["Subtype"] = PdfSyntax.Name("FreeText");
        annot["IT"] = PdfSyntax.Name("FreeTextTypewriter");
        annot["Contents"] = PdfSyntax.Text(text.Text);
        annot["DA"] = PdfSyntax.Text($"/Helv {N(text.FontSize)} Tf {text.Color.Operands} rg");
        annot["Q"] = PdfSyntax.Number(0);
        annot["BS"] = PdfSyntax.Dict(("W", PdfSyntax.Number(0)));
        if (text.Rotation != 0) annot["Rotate"] = PdfSyntax.Number(text.Rotation);

        var lines = PdfFreeText.SplitLines(text.Text);
        var font = new HelveticaText(lines);
        resources["Font"] = PdfSyntax.Dict(("Helv", font.FontDictionary()));

        var size = text.FontSize;
        var lineHeight = size * PdfFreeText.LineSpacing;
        // The baseline sits where the line's ascent and descent are centered in its line height.
        var baseline = (lineHeight - (HelveticaText.Ascent - HelveticaText.Descent) * size) / 2 + HelveticaText.Ascent * size;
        content.Append("/Tx BMC q BT ").Append(text.Color.Operands).Append($" rg /Helv {N(size)} Tf\n");
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Length == 0) continue;
            var y = boxHeight - PdfFreeText.Padding - i * lineHeight - baseline;
            content.Append($"1 0 0 1 {N(PdfFreeText.Padding)} {N(y)} Tm ");
            AppendLiteral(content, font.Encode(lines[i]));
            content.Append(" Tj\n");
        }
        content.Append("ET Q EMC\n");
    }

    private static void AppendLiteral(StringBuilder content, byte[] bytes)
    {
        content.Append('(');
        foreach (var b in bytes)
        {
            if (b is (byte)'(' or (byte)')' or (byte)'\\') content.Append('\\').Append((char)b);
            else if (b is < 0x20 or > 0x7E) content.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
            else content.Append((char)b);
        }
        content.Append(')');
    }
}

/// <summary>
/// Text in the standard Helvetica font, which every PDF reader has: WinAnsi
/// codes where they exist, and a /Differences entry for other letters the
/// font has (ğ, ş, ı, İ and the like). Anything else is shown as "?".
/// </summary>
internal sealed class HelveticaText
{
    public const double Ascent = 0.718, Descent = -0.207;

    private static readonly AdobeFontMetrics Metrics = Standard14.GetAdobeFontMetrics(Standard14Font.Helvetica);

    /// <summary>Codes WinAnsi leaves empty, then control codes no text uses: room for letters outside WinAnsi.</summary>
    private static readonly int[] SpareCodes = [0x81, 0x8D, 0x8F, 0x90, 0x9D, .. Enumerable.Range(1, 31)];

    /// <summary>The glyph list's older names for letters the font calls by their newer ones (İ is "Idot" there, "Idotaccent" here).</summary>
    private static readonly Dictionary<string, string> LegacyNames = new(StringComparer.Ordinal)
    {
        ["Idot"] = "Idotaccent",
        ["Tcedilla"] = "Tcommaaccent", ["tcedilla"] = "tcommaaccent",
        ["Gcedilla"] = "Gcommaaccent", ["gcedilla"] = "gcommaaccent",
        ["Kcedilla"] = "Kcommaaccent", ["kcedilla"] = "kcommaaccent",
        ["Lcedilla"] = "Lcommaaccent", ["lcedilla"] = "lcommaaccent",
        ["Ncedilla"] = "Ncommaaccent", ["ncedilla"] = "ncommaaccent",
        ["Rcedilla"] = "Rcommaaccent", ["rcedilla"] = "rcommaaccent",
    };

    /// <summary>Romanian Ș ș Ț ț, missing from the glyph list, drawn with the font's comma-accented letters.</summary>
    private static readonly Dictionary<int, string> CommaBelow = new()
    {
        [0x218] = "Scommaaccent", [0x219] = "scommaaccent", [0x21A] = "Tcommaaccent", [0x21B] = "tcommaaccent",
    };

    private readonly Dictionary<string, int> _codes = new(StringComparer.Ordinal);
    private readonly SortedDictionary<int, string> _differences = new();

    public HelveticaText(IEnumerable<string> lines)
    {
        var spare = 0;
        foreach (var line in lines)
        {
            foreach (var glyph in Glyphs(line))
            {
                if (_codes.ContainsKey(glyph)) continue;
                if (WinAnsiEncoding.Instance.NameToCodeMap.TryGetValue(glyph, out var code))
                {
                    _codes[glyph] = code;
                }
                else if (spare < SpareCodes.Length)
                {
                    _codes[glyph] = SpareCodes[spare];
                    _differences[SpareCodes[spare++]] = glyph;
                }
            }
        }
    }

    public byte[] Encode(string line) =>
        Glyphs(line).Select(g => (byte)(_codes.TryGetValue(g, out var c) ? c : '?')).ToArray();

    public DictionaryToken FontDictionary()
    {
        var entries = new List<(string, IToken)>
        {
            ("Type", PdfSyntax.Name("Font")),
            ("Subtype", PdfSyntax.Name("Type1")),
            ("BaseFont", PdfSyntax.Name("Helvetica")),
        };
        if (_differences.Count == 0)
        {
            entries.Add(("Encoding", PdfSyntax.Name("WinAnsiEncoding")));
        }
        else
        {
            var differences = new List<IToken>();
            foreach (var (code, glyph) in _differences)
            {
                differences.Add(PdfSyntax.Number(code));
                differences.Add(PdfSyntax.Name(glyph));
            }
            entries.Add(("Encoding", PdfSyntax.Dict(
                ("Type", PdfSyntax.Name("Encoding")),
                ("BaseEncoding", PdfSyntax.Name("WinAnsiEncoding")),
                ("Differences", new ArrayToken(differences)))));
        }
        return PdfSyntax.Dict(entries.ToArray());
    }

    public static double Width(string text, double size)
    {
        double total = 0;
        foreach (var glyph in Glyphs(text))
            total += Metrics.CharacterMetrics.TryGetValue(glyph, out var m) ? m.Width.X : 556;
        return total * size / 1000;
    }

    /// <summary>The Helvetica glyph each character is drawn with; "question" for characters it hasn't.</summary>
    private static IEnumerable<string> Glyphs(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var codePoint = char.IsSurrogatePair(text, i) ? char.ConvertToUtf32(text[i], text[++i]) : text[i];
            var name = codePoint == ' ' ? "space" : GlyphList.AdobeGlyphList.UnicodeCodePointToName(codePoint);
            if (name is not null && !Metrics.CharacterMetrics.ContainsKey(name) && LegacyNames.TryGetValue(name, out var font))
                name = font;
            else if (name is null or ".notdef" && CommaBelow.TryGetValue(codePoint, out var comma))
                name = comma;
            yield return name is not null && Metrics.CharacterMetrics.ContainsKey(name) ? name : "question";
        }
    }
}
