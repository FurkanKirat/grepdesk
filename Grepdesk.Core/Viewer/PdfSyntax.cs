using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace Grepdesk.Core.Viewer;

/// <summary>
/// Writes PDF objects as bytes: PdfPig's tokens, with references renumbered
/// on the way when objects move between files.
/// </summary>
internal static class PdfSyntax
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static NameToken Name(string name) => NameToken.Create(name);

    public static NumericToken Number(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-9 && Math.Abs(value) < 1e15
            ? new NumericToken((long)Math.Round(value))
            : new NumericToken(value);

    public static ArrayToken Numbers(params double[] values) => new(values.Select(v => (IToken)Number(v)).ToArray());

    public static IndirectReferenceToken Ref(IndirectReference reference) => new(reference);

    public static DictionaryToken Dict(params (string Key, IToken Value)[] entries)
    {
        var data = new Dictionary<NameToken, IToken>(entries.Length);
        foreach (var (key, value) in entries) data[Name(key)] = value;
        return new DictionaryToken(data);
    }

    public static DictionaryToken Dict(Dictionary<string, IToken> entries)
    {
        var data = new Dictionary<NameToken, IToken>(entries.Count);
        foreach (var (key, value) in entries) data[Name(key)] = value;
        return new DictionaryToken(data);
    }

    /// <summary>A text string: PDFDocEncoding for plain ASCII, UTF-16BE with its byte order mark otherwise.</summary>
    public static StringToken Text(string text)
    {
        foreach (var c in text)
            if (c is < ' ' or > '~')
                return new StringToken(text, StringToken.Encoding.Utf16BE);
        return new StringToken(text, StringToken.Encoding.Iso88591);
    }

    /// <summary>Copies a token, replacing every reference with what <paramref name="map"/> gives for it.</summary>
    public static IToken Transform(IToken token, Func<IndirectReference, IToken> map) => token switch
    {
        IndirectReferenceToken r => map(r.Data),
        ArrayToken a => new ArrayToken(a.Data.Select(t => Transform(t, map)).ToArray()),
        DictionaryToken d => TransformDict(d, map),
        StreamToken s => new StreamToken(TransformDict(s.StreamDictionary, map), s.Data),
        _ => token,
    };

    private static DictionaryToken TransformDict(DictionaryToken d, Func<IndirectReference, IToken> map)
    {
        var data = new Dictionary<NameToken, IToken>(d.Data.Count);
        foreach (var (key, value) in d.Data) data[Name(key)] = Transform(value, map);
        return new DictionaryToken(data);
    }

    // =====================================================================
    // Serialization
    // =====================================================================

    public static void Write(Stream output, IToken token)
    {
        switch (token)
        {
            case NullToken:
                Ascii(output, "null");
                break;
            case BooleanToken b:
                Ascii(output, b.Data ? "true" : "false");
                break;
            case NumericToken n:
                Ascii(output, n.HasDecimalPlaces ? FormatNumber(n.Double) : n.Long.ToString(Invariant));
                break;
            case NameToken name:
                WriteName(output, name.Data);
                break;
            case StringToken s:
                WriteString(output, s);
                break;
            case HexToken h:
                output.WriteByte((byte)'<');
                Ascii(output, Convert.ToHexString(h.Bytes));
                output.WriteByte((byte)'>');
                break;
            case IndirectReferenceToken r:
                Ascii(output, $"{r.Data.ObjectNumber} {r.Data.Generation} R");
                break;
            case ArrayToken a:
                output.WriteByte((byte)'[');
                for (var i = 0; i < a.Data.Count; i++)
                {
                    if (i > 0) output.WriteByte((byte)' ');
                    Write(output, a.Data[i]);
                }
                output.WriteByte((byte)']');
                break;
            case DictionaryToken d:
                WriteDict(output, d, lengthOverride: null);
                break;
            case StreamToken s:
                var data = s.Data.Span;
                WriteDict(output, s.StreamDictionary, data.Length);
                Ascii(output, "\nstream\n");
                output.Write(data);
                Ascii(output, "\nendstream");
                break;
            default:
                // Operators and comments never appear inside an object.
                Ascii(output, "null");
                break;
        }
    }

    private static void WriteDict(Stream output, DictionaryToken d, long? lengthOverride)
    {
        Ascii(output, "<<");
        foreach (var (key, value) in d.Data)
        {
            if (lengthOverride is not null && key == "Length") continue;
            WriteName(output, key);
            output.WriteByte((byte)' ');
            Write(output, value);
        }
        if (lengthOverride is { } length) Ascii(output, $"/Length {length}");
        Ascii(output, ">>");
    }

    public static string FormatNumber(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "0";
        if (Math.Abs(value - Math.Round(value)) < 1e-9 && Math.Abs(value) < 1e15)
            return ((long)Math.Round(value)).ToString(Invariant);
        var text = value.ToString("0.#####", Invariant);
        return text == "-0" ? "0" : text;
    }

    private static void WriteName(Stream output, string name)
    {
        output.WriteByte((byte)'/');
        // PdfPig reads a name's bytes as UTF-8 when they are valid UTF-8 (as PDF 2.0 asks), as Windows-1252
        // otherwise; which one it was is lost, so non-ASCII names (rare outside UTF-8) are written as UTF-8.
        var bytes = Encoding.UTF8.GetBytes(name);
        foreach (var b in bytes)
        {
            if (b is > 0x20 and < 0x7F and not ((byte)'#' or (byte)'/' or (byte)'%' or (byte)'(' or (byte)')'
                or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}'))
                output.WriteByte(b);
            else
                Ascii(output, $"#{b:X2}");
        }
    }

    private static void WriteString(Stream output, StringToken s)
    {
        var bytes = s.EncodedWith is StringToken.Encoding.Utf16BE or StringToken.Encoding.Utf16
            ? [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(s.Data)]
            : s.GetBytes();
        output.WriteByte((byte)'(');
        foreach (var b in bytes)
        {
            switch (b)
            {
                case (byte)'(' or (byte)')' or (byte)'\\':
                    output.WriteByte((byte)'\\');
                    output.WriteByte(b);
                    break;
                case < 0x20 or > 0x7E:
                    Ascii(output, "\\" + Convert.ToString(b, 8).PadLeft(3, '0'));
                    break;
                default:
                    output.WriteByte(b);
                    break;
            }
        }
        output.WriteByte((byte)')');
    }

    public static void Ascii(Stream output, string text)
    {
        Span<byte> buffer = text.Length <= 256 ? stackalloc byte[text.Length] : new byte[text.Length];
        for (var i = 0; i < text.Length; i++) buffer[i] = (byte)text[i];
        output.Write(buffer);
    }

    /// <summary>Bytes of a content stream written as text (operators and numbers only).</summary>
    public static byte[] Content(StringBuilder content) => Encoding.ASCII.GetBytes(content.ToString());
}

/// <summary>
/// Appends objects to a PDF and closes it with a cross-reference section:
/// either a new revision after the original bytes (an incremental update,
/// which leaves everything already there untouched), or a whole new file.
/// </summary>
internal sealed class PdfFileWriter
{
    private readonly MemoryStream _out;
    private readonly SortedDictionary<long, (long Offset, int Generation)> _offsets = new();
    private long _next;

    public PdfFileWriter(long firstFreeNumber, int capacity = 0)
    {
        _out = new MemoryStream(capacity);
        _next = Math.Max(1, firstFreeNumber);
    }

    public long NextNumber => _next;

    public Stream Output => _out;

    public IndirectReference Allocate() => new(_next++, 0);

    public void WriteHeader()
    {
        PdfSyntax.Ascii(_out, "%PDF-1.7\n%");
        _out.Write([0xE2, 0xE3, 0xCF, 0xD3]);
        PdfSyntax.Ascii(_out, "\n");
    }

    /// <summary>The original file, kept byte for byte; the new revision follows it.</summary>
    public void WriteOriginal(ReadOnlySpan<byte> original)
    {
        _out.Write(original);
        if (original.Length > 0 && original[^1] is not ((byte)'\n' or (byte)'\r')) _out.WriteByte((byte)'\n');
    }

    public void WriteObject(IndirectReference reference, IToken token)
    {
        _offsets[reference.ObjectNumber] = (_out.Position, reference.Generation);
        PdfSyntax.Ascii(_out, $"{reference.ObjectNumber} {reference.Generation} obj\n");
        PdfSyntax.Write(_out, token);
        PdfSyntax.Ascii(_out, "\nendobj\n");
    }

    /// <summary>A classic "xref" table and trailer. A whole file lists object 0 as the head of the free list.</summary>
    public void FinishWithTable(Dictionary<string, IToken> trailer, bool wholeFile)
    {
        var start = _out.Position;
        PdfSyntax.Ascii(_out, "xref\n");
        if (wholeFile)
        {
            // Every number from 0 up is written, so one subsection covers them all.
            PdfSyntax.Ascii(_out, $"0 {_next}\n0000000000 65535 f\r\n");
            for (long n = 1; n < _next; n++)
            {
                if (_offsets.TryGetValue(n, out var entry))
                    PdfSyntax.Ascii(_out, $"{entry.Offset:D10} {entry.Generation:D5} n\r\n");
                else
                    PdfSyntax.Ascii(_out, "0000000000 00001 f\r\n");
            }
        }
        else
        {
            foreach (var (first, run) in Runs())
            {
                PdfSyntax.Ascii(_out, $"{first} {run.Count}\n");
                foreach (var (offset, generation) in run)
                    PdfSyntax.Ascii(_out, $"{offset:D10} {generation:D5} n\r\n");
            }
        }

        trailer["Size"] = PdfSyntax.Number(_next);
        PdfSyntax.Ascii(_out, "trailer\n");
        PdfSyntax.Write(_out, PdfSyntax.Dict(trailer));
        PdfSyntax.Ascii(_out, $"\nstartxref\n{start}\n%%EOF\n");
    }

    /// <summary>A cross-reference stream (PDF 1.5), for revisions of files that use one.</summary>
    public void FinishWithStream(Dictionary<string, IToken> trailer)
    {
        var self = Allocate();
        var start = _out.Position;
        _offsets[self.ObjectNumber] = (start, 0);

        var rows = new MemoryStream();
        var index = new List<IToken>();
        foreach (var (first, run) in Runs())
        {
            index.Add(PdfSyntax.Number(first));
            index.Add(PdfSyntax.Number(run.Count));
            foreach (var (offset, generation) in run)
            {
                // Type 1 (in use), a 4-byte offset, a 2-byte generation: /W [1 4 2].
                rows.WriteByte(1);
                rows.WriteByte((byte)(offset >> 24));
                rows.WriteByte((byte)(offset >> 16));
                rows.WriteByte((byte)(offset >> 8));
                rows.WriteByte((byte)offset);
                rows.WriteByte((byte)(generation >> 8));
                rows.WriteByte((byte)generation);
            }
        }

        trailer["Type"] = PdfSyntax.Name("XRef");
        trailer["Size"] = PdfSyntax.Number(_next);
        trailer["W"] = PdfSyntax.Numbers(1, 4, 2);
        trailer["Index"] = new ArrayToken(index);
        var stream = new StreamToken(PdfSyntax.Dict(trailer), rows.ToArray());

        PdfSyntax.Ascii(_out, $"{self.ObjectNumber} 0 obj\n");
        PdfSyntax.Write(_out, stream);
        PdfSyntax.Ascii(_out, $"\nendobj\nstartxref\n{start}\n%%EOF\n");
    }

    public byte[] ToArray() => _out.ToArray();

    /// <summary>The written objects in runs of consecutive numbers, as xref subsections list them.</summary>
    private IEnumerable<(long First, List<(long Offset, int Generation)> Run)> Runs()
    {
        long first = -1, last = -1;
        var run = new List<(long, int)>();
        foreach (var (number, entry) in _offsets)
        {
            if (run.Count > 0 && number != last + 1)
            {
                yield return (first, run);
                run = [];
            }
            if (run.Count == 0) first = number;
            run.Add(entry);
            last = number;
        }
        if (run.Count > 0) yield return (first, run);
    }
}
