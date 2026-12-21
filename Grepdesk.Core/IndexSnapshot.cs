using System.IO.Compression;
using System.Text;

namespace Grepdesk.Core;

/// <summary>
/// The file format of a saved name index. Folders come first, shortest path
/// first, each stored as its parent's number plus its own name; files then point
/// at their folder the same way. A path is therefore never written twice, which
/// keeps a whole-PC index small enough to load in a moment.
/// </summary>
internal static class IndexSnapshot
{
    private const uint Magic = 0x58494447; // "GDIX"
    private const int Version = 1;

    private const byte End = 0, Folder = 1, File = 2, CloudFile = 3;

    /// <summary>Written to a temp file and swapped in, so a crash midway keeps the previous snapshot.</summary>
    public static void Write(string path, IReadOnlyList<string> roots, DateTime scannedAtUtc,
        int count, IEnumerable<KeyValuePair<string, IndexEntry>> entries, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = System.IO.File.Create(temp))
            {
                using (var header = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true))
                {
                    header.Write(Magic);
                    header.Write(Version);
                }
                using var packed = new BufferedStream(new BrotliStream(file, CompressionLevel.Fastest), 1 << 16);
                using var writer = new BinaryWriter(packed, Encoding.UTF8);
                WriteBody(writer, roots, scannedAtUtc, count, entries, ct);
            }
            System.IO.File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { System.IO.File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void WriteBody(BinaryWriter writer, IReadOnlyList<string> roots, DateTime scannedAtUtc,
        int count, IEnumerable<KeyValuePair<string, IndexEntry>> entries, CancellationToken ct)
    {
        writer.Write(scannedAtUtc.Ticks);
        writer.Write7BitEncodedInt(roots.Count);
        foreach (var root in roots) writer.Write(root);
        writer.Write(count); // a hint for the reader: watchers may add or drop entries while this is written

        var folders = new List<KeyValuePair<string, IndexEntry>>();
        foreach (var entry in entries)
            if (entry.Value.IsDirectory) folders.Add(entry);
        folders.Sort((a, b) => a.Key.Length.CompareTo(b.Key.Length)); // a parent is always shorter than its children

        var numbers = new Dictionary<string, int>(folders.Count, StringComparer.OrdinalIgnoreCase);
        var lookup = numbers.GetAlternateLookup<ReadOnlySpan<char>>();

        void WriteEntry(byte kind, string path, IndexEntry entry)
        {
            writer.Write(kind);
            var parent = Path.GetDirectoryName(path.AsSpan());
            var name = Path.GetFileName(path.AsSpan());
            if (!parent.IsEmpty && !name.IsEmpty && lookup.TryGetValue(parent, out var number))
            {
                writer.Write7BitEncodedInt(number + 1);
                WriteText(writer, name);
            }
            else
            {
                writer.Write7BitEncodedInt(0); // no known parent: a root, stored in full
                WriteText(writer, path);
            }
            writer.Write7BitEncodedInt64(entry.Size);
            writer.Write(entry.Modified.ToUniversalTime().Ticks);
        }

        var written = 0;
        foreach (var (path, entry) in folders)
        {
            if ((++written & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            WriteEntry(Folder, path, entry);
            numbers.TryAdd(path, numbers.Count);
        }
        foreach (var (path, entry) in entries)
        {
            if ((++written & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (!entry.IsDirectory) WriteEntry(entry.IsCloudOnly ? CloudFile : File, path, entry);
        }
        writer.Write(End);
    }

    /// <summary>
    /// Hands every entry to <paramref name="add"/>, after telling <paramref name="expect"/> about how many will come. Throws <see cref="InvalidDataException"/> or an I/O error on a damaged file.
    /// </summary>
    public static (List<string> Roots, DateTime ScannedAtUtc) Read(string path, Action<int> expect, Action<string, IndexEntry> add, CancellationToken ct)
    {
        using var file = System.IO.File.OpenRead(path);
        using (var header = new BinaryReader(file, Encoding.UTF8, leaveOpen: true))
        {
            if (header.ReadUInt32() != Magic || header.ReadInt32() != Version)
                throw new InvalidDataException("Not an index snapshot of this version.");
        }

        using var packed = new BufferedStream(new BrotliStream(file, CompressionMode.Decompress), 1 << 16);
        using var reader = new BinaryReader(packed, Encoding.UTF8);

        var scannedAt = ReadDate(reader);
        var rootCount = reader.Read7BitEncodedInt();
        var roots = new List<string>();
        for (var i = 0; i < rootCount; i++) roots.Add(reader.ReadString());
        expect(Math.Clamp(reader.ReadInt32(), 0, 20_000_000)); // clamped: a damaged number must not reserve gigabytes

        var folders = new List<string>();
        var buffer = new byte[256];
        for (var read = 1; ; read++)
        {
            if ((read & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();

            var kind = reader.ReadByte(); // a truncated file ends here with EndOfStreamException
            if (kind == End) return (roots, scannedAt);
            if (kind > CloudFile) throw new InvalidDataException("Unknown entry in the index snapshot.");

            var parent = reader.Read7BitEncodedInt();
            var name = ReadText(reader, ref buffer);
            if (parent < 0 || parent > folders.Count) throw new InvalidDataException("Bad parent in the index snapshot.");
            var full = parent == 0 ? name : Path.Join(folders[parent - 1], name);

            var size = reader.Read7BitEncodedInt64();
            var modified = ReadDate(reader).ToLocalTime();
            add(full, new IndexEntry(kind == Folder, size, modified, kind == CloudFile));
            if (kind == Folder) folders.Add(full);
        }
    }

    private static DateTime ReadDate(BinaryReader reader)
    {
        var ticks = reader.ReadInt64();
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            throw new InvalidDataException("Bad date in the index snapshot.");
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    // UTF-16, not UTF-8: NTFS names may hold unpaired surrogates, which UTF-8 would
    // replace. The zero bytes compress away.
    private static void WriteText(BinaryWriter writer, ReadOnlySpan<char> text)
    {
        writer.Write7BitEncodedInt(text.Length);
        writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text));
    }

    private static string ReadText(BinaryReader reader, ref byte[] buffer)
    {
        var length = reader.Read7BitEncodedInt();
        if (length is < 0 or > 1 << 16) throw new InvalidDataException("Bad name in the index snapshot.");
        var bytes = length * 2;
        if (buffer.Length < bytes) buffer = new byte[bytes];
        reader.BaseStream.ReadExactly(buffer, 0, bytes);
        return new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, bytes)));
    }
}
