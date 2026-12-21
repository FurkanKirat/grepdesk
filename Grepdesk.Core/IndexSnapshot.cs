using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Grepdesk.Core;

/// <summary>
/// The file format of a saved name index. Every folder comes before what is in it, and
/// each entry is stored as its folder's number plus its own name. A path is therefore
/// never written twice, which keeps a whole-PC index small enough to load in a moment.
/// </summary>
internal static class IndexSnapshot
{
    private const uint Magic = 0x58494447; // "GDIX"
    private const int Version = 1;

    private const byte End = 0, Folder = 1, File = 2, CloudFile = 3;

    /// <summary>Written to a temp file and swapped in, so a crash midway keeps the previous snapshot.</summary>
    public static void Write(string path, IReadOnlyList<string> roots, DateTime scannedAtUtc, IndexStore store, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp"; // always the same: what an exit midway leaves behind is overwritten next time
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
                WriteBody(writer, roots, scannedAtUtc, store, ct);
            }
            System.IO.File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { System.IO.File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void WriteBody(BinaryWriter writer, IReadOnlyList<string> roots, DateTime scannedAtUtc, IndexStore store, CancellationToken ct)
    {
        writer.Write(scannedAtUtc.Ticks);
        writer.Write7BitEncodedInt(roots.Count);
        foreach (var root in roots) writer.Write(root);
        writer.Write(store.Live); // a hint for the reader: watchers may add or drop entries while this is written

        var count = store.Length;
        var numbers = new int[count]; // each folder's number in the file, from 1; 0 = not written
        var folders = 0;
        var scratch = new char[IndexStore.ScratchLength];
        for (var id = 0; id < count; id++)
        {
            if ((id & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();

            var node = store[id];
            var parent = node.Parent < 0 ? 0 : numbers[node.Parent];
            if (node.IsRemoved || (node.Parent >= 0 && parent == 0)) continue;

            if (node.IsDirectory) numbers[id] = ++folders;
            writer.Write(node.IsDirectory ? Folder : (node.Flags & IndexStore.EntryFlags.CloudOnly) != 0 ? CloudFile : File);
            writer.Write7BitEncodedInt(parent);
            WriteText(writer, store.NameOf(id, scratch));
            writer.Write7BitEncodedInt64(node.Size);
            writer.Write(node.ModifiedUtc);
        }
        writer.Write(End);
    }

    /// <summary>Throws <see cref="InvalidDataException"/> or an I/O error on a damaged file.</summary>
    public static (IndexStore Store, List<string> Roots, DateTime ScannedAtUtc) Read(string path, byte generation, CancellationToken ct)
    {
        using var file = System.IO.File.OpenRead(path);
        using (var header = new BinaryReader(file, Encoding.UTF8, leaveOpen: true))
        {
            if (header.ReadUInt32() != Magic || header.ReadInt32() != Version)
                throw new InvalidDataException("Not an index snapshot of this version.");
        }

        using var packed = new BufferedStream(new BrotliStream(file, CompressionMode.Decompress), 1 << 16);
        using var reader = new BinaryReader(packed, Encoding.UTF8);

        var scannedAt = new DateTime(ReadTicks(reader), DateTimeKind.Utc);
        var rootCount = reader.Read7BitEncodedInt();
        var roots = new List<string>();
        for (var i = 0; i < rootCount; i++) roots.Add(reader.ReadString());
        // Made for the right size at once. Clamped: a damaged number must not reserve gigabytes.
        var store = new IndexStore(Math.Clamp(reader.ReadInt32(), 0, 20_000_000));

        var folders = new List<int>();
        var buffer = new byte[512];
        for (var read = 1; ; read++)
        {
            if ((read & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();

            var kind = reader.ReadByte(); // a truncated file ends here with EndOfStreamException
            if (kind == End) return (store, roots, scannedAt);
            if (kind > CloudFile) throw new InvalidDataException("Unknown entry in the index snapshot.");

            var parent = reader.Read7BitEncodedInt();
            if (parent < 0 || parent > folders.Count) throw new InvalidDataException("Bad parent in the index snapshot.");
            var name = ReadText(reader, ref buffer);
            if (parent > 0 && name.Length > 255) throw new InvalidDataException("Bad name in the index snapshot.");

            var size = reader.Read7BitEncodedInt64();
            var flags = kind switch
            {
                Folder => IndexStore.EntryFlags.Directory,
                CloudFile => IndexStore.EntryFlags.CloudOnly,
                _ => IndexStore.EntryFlags.None,
            };
            var id = store.Append(parent == 0 ? -1 : folders[parent - 1], name, size, ReadTicks(reader), flags, generation);
            if (kind == Folder) folders.Add(id);
        }
    }

    private static long ReadTicks(BinaryReader reader)
    {
        var ticks = reader.ReadInt64();
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            throw new InvalidDataException("Bad date in the index snapshot.");
        return ticks;
    }

    // UTF-16, not UTF-8: NTFS names may hold unpaired surrogates, which UTF-8 would
    // replace. The zero bytes compress away.
    private static void WriteText(BinaryWriter writer, ReadOnlySpan<char> text)
    {
        writer.Write7BitEncodedInt(text.Length);
        writer.Write(MemoryMarshal.AsBytes(text));
    }

    private static ReadOnlySpan<char> ReadText(BinaryReader reader, ref byte[] buffer)
    {
        var length = reader.Read7BitEncodedInt();
        if (length is < 0 or > short.MaxValue) throw new InvalidDataException("Bad name in the index snapshot.");
        var bytes = length * 2;
        if (buffer.Length < bytes) buffer = new byte[bytes];
        reader.BaseStream.ReadExactly(buffer, 0, bytes);
        return MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, bytes));
    }
}
