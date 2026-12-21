using System.Runtime.InteropServices;
using System.Text;
using Grepdesk.Core.Browse;

namespace Grepdesk.Core;

/// <summary>
/// The entries of a <see cref="FileIndex"/>, packed. A whole-disk scan holds millions
/// of them, so there is no object and no path string per entry: each is a 32-byte
/// struct that knows its own name and the number of its folder, and a path is put
/// together only when someone asks for it.
///
/// An entry's number never changes and a folder always has a lower number than what
/// is in it, so one pass in order sees every folder before its contents, and one in
/// reverse order adds up folder sizes. Removed entries stay behind, marked, until
/// <see cref="Compact"/> makes a new store.
///
/// Writers and path lookups hold <see cref="Gate"/>. Readers that walk all entries don't:
/// memory is only ever added in blocks, never moved, and an entry is filled in before
/// it is counted.
/// </summary>
internal sealed class IndexStore
{
    [Flags]
    public enum EntryFlags : byte { None = 0, Directory = 1, CloudOnly = 2, Removed = 4 }

    public struct Node
    {
        public long Size;
        public long ModifiedUtc; // ticks
        public int Parent;       // -1 for a scanned root, whose name is its whole path
        public uint Name;        // where the name is in the text blocks; it says its own length
        public int Next;         // next entry in the same hash bucket
        public EntryFlags Flags;
        public byte Generation;

        public readonly bool IsDirectory => (Flags & EntryFlags.Directory) != 0;
        public readonly bool IsRemoved => (Flags & EntryFlags.Removed) != 0;
    }

    private const int NodeBits = 16, NodeMask = (1 << NodeBits) - 1;
    private const int TextBits = 20, TextMask = (1 << TextBits) - 1;
    private const int WideName = 0x8000; // the length's top bit: UTF-16 instead of one byte per character

    /// <summary>Big enough for any path or name; every method that needs working space takes one.</summary>
    public const int ScratchLength = 1 << 16;

    private Node[][] _nodes = new Node[16][];
    private byte[][] _text = new byte[16][];
    private int _textBlock = -1, _textUsed = 1 << TextBits;
    private int[] _buckets;
    private int _count;
    private readonly List<int> _roots = [];
    private readonly char[] _scratch = new char[ScratchLength]; // for writers, under the gate

    public readonly Lock Gate = new();

    /// <summary>Set once <see cref="Compact"/> has replaced this store: the new one, and each entry's number there (-1 = removed).</summary>
    public (IndexStore Store, int[] Numbers)? Successor { get; private set; }

    public IndexStore(int expected = 0)
    {
        var size = 1024;
        while (size < expected && size < 1 << 28) size <<= 1;
        _buckets = NewBuckets(size);
    }

    private static int[] NewBuckets(int size)
    {
        var buckets = new int[size];
        Array.Fill(buckets, -1);
        return buckets;
    }

    /// <summary>Entries including removed ones: the numbers to walk are 0 up to this.</summary>
    public int Length => Volatile.Read(ref _count);

    public int Removed { get; private set; }
    public int Live => Length - Removed;

    /// <summary>A folder was removed and its contents aren't marked yet; see <see cref="Sweep"/>.</summary>
    public bool NeedsSweep { get; private set; }

    public ref Node this[int id] => ref Volatile.Read(ref _nodes)[id >> NodeBits][id & NodeMask];

    // ---------------------------------------------------------------- names and paths

    /// <summary>The entry's name; for a root, its whole path. Valid until <paramref name="scratch"/> is used again.</summary>
    public ReadOnlySpan<char> NameOf(int id, Span<char> scratch)
    {
        var at = this[id].Name;
        var block = Volatile.Read(ref _text)[at >> TextBits].AsSpan((int)(at & TextMask));
        var header = MemoryMarshal.Read<ushort>(block);
        var length = header & ~WideName;
        if ((header & WideName) != 0)
            return MemoryMarshal.Cast<byte, char>(block.Slice(2, length * 2));
        Encoding.Latin1.GetChars(block.Slice(2, length), scratch);
        return scratch[..length];
    }

    private uint AddText(ReadOnlySpan<char> name)
    {
        if (name.Length >= WideName) throw new PathTooLongException();
        var wide = name.ContainsAnyExceptInRange('\0', '\u00FF');
        var bytes = 2 + (wide ? name.Length * 2 : name.Length);
        if (_textUsed + bytes > 1 << TextBits)
        {
            if (++_textBlock == 1 << (32 - TextBits)) throw new OutOfMemoryException("The index is full.");
            AddBlock(ref _text, _textBlock, new byte[1 << TextBits]);
            _textUsed = 0;
        }
        var target = _text[_textBlock].AsSpan(_textUsed);
        MemoryMarshal.Write(target, (ushort)(name.Length | (wide ? WideName : 0)));
        if (wide) MemoryMarshal.AsBytes(name).CopyTo(target[2..]);
        else Encoding.Latin1.GetBytes(name, target[2..]);

        var at = ((uint)_textBlock << TextBits) | (uint)_textUsed;
        _textUsed += bytes;
        return at;
    }

    private static void AddBlock<T>(ref T[][] blocks, int index, T[] block)
    {
        if (index == blocks.Length)
        {
            // A longer list of the same blocks: readers with the old list still see every entry they know of.
            var longer = new T[blocks.Length * 2][];
            blocks.CopyTo(longer, 0);
            longer[index] = block;
            Volatile.Write(ref blocks, longer);
        }
        else Volatile.Write(ref blocks[index], block);
    }

    /// <summary>The full path, written at the end of <paramref name="scratch"/> (<see cref="ScratchLength"/> characters).</summary>
    public ReadOnlySpan<char> PathOf(int id, Span<char> scratch)
    {
        Span<char> buffer = stackalloc char[256];
        var start = scratch.Length;
        while (true)
        {
            var parent = this[id].Parent;
            var isRoot = parent < 0;
            // Only a root can be longer than a file name, and then it is the last piece.
            var name = NameOf(id, isRoot ? scratch[..start] : buffer);
            if (isRoot && start < scratch.Length && Path.EndsInDirectorySeparator(name)) name = name[..^1]; // "C:\"
            if (name.Length + 1 > start) throw new PathTooLongException();
            start -= name.Length;
            name.CopyTo(scratch[start..]);
            if (isRoot) return scratch[start..];
            scratch[--start] = Path.DirectorySeparatorChar;
            id = parent;
        }
    }

    public IndexEntry EntryOf(int id)
    {
        ref var n = ref this[id];
        return new IndexEntry(n.IsDirectory, n.Size, new DateTime(n.ModifiedUtc, DateTimeKind.Utc).ToLocalTime(),
            (n.Flags & EntryFlags.CloudOnly) != 0);
    }

    public SearchResult ResultOf(int id, Span<char> scratch)
    {
        var e = EntryOf(id);
        return new SearchResult(PathOf(id, scratch).ToString(), e.IsDirectory, e.Size, e.Modified);
    }

    // ---------------------------------------------------------------- lookups (under the gate)

    private int BucketOf(int parent, ReadOnlySpan<char> name) =>
        (int)((uint)(string.GetHashCode(name, PathUtil.Comparison) ^ (parent * -1640531535)) & (uint)(_buckets.Length - 1));

    /// <summary>The entry of that name in a folder, removed or not; -1 if there never was one.</summary>
    public int Child(int parent, ReadOnlySpan<char> name)
    {
        for (var id = _buckets[BucketOf(parent, name)]; id >= 0; id = this[id].Next)
            if (this[id].Parent == parent && NameOf(id, _scratch).Equals(name, PathUtil.Comparison))
                return id;
        return -1;
    }

    /// <summary>The entry at a full path, or -1.</summary>
    public int Find(ReadOnlySpan<char> path)
    {
        var id = RootOf(path, out var rest);
        while (id >= 0 && !this[id].IsRemoved)
        {
            if (rest.IsEmpty) return id;
            var end = rest.IndexOf(Path.DirectorySeparatorChar);
            id = Child(id, end < 0 ? rest : rest[..end]);
            rest = end < 0 ? default : rest[(end + 1)..];
        }
        return -1;
    }

    /// <summary>The root a path is under (or is), and the part of the path below it.</summary>
    private int RootOf(ReadOnlySpan<char> path, out ReadOnlySpan<char> rest)
    {
        foreach (var root in _roots)
        {
            var name = NameOf(root, _scratch);
            rest = default;
            if (path.Equals(name, PathUtil.Comparison)) return root;
            if (!path.StartsWith(name, PathUtil.Comparison)) continue;
            if (Path.EndsInDirectorySeparator(name)) rest = path[name.Length..];
            else if (path[name.Length] == Path.DirectorySeparatorChar) rest = path[(name.Length + 1)..];
            else continue;
            return root;
        }
        rest = default;
        return -1;
    }

    public bool IsUnderRoot(ReadOnlySpan<char> path) => RootOf(path, out _) >= 0;

    // ---------------------------------------------------------------- changes (under the gate)

    /// <summary>Adds an entry that is known not to be there yet.</summary>
    public int Append(int parent, ReadOnlySpan<char> name, long size, long modifiedUtc, EntryFlags flags, byte generation)
    {
        var id = _count;
        if (id == _buckets.Length) GrowBuckets();
        if ((id & NodeMask) == 0) AddBlock(ref _nodes, id >> NodeBits, new Node[1 << NodeBits]);

        var bucket = BucketOf(parent, name);
        this[id] = new Node
        {
            Size = size, ModifiedUtc = modifiedUtc, Parent = parent, Name = AddText(name),
            Next = _buckets[bucket], Flags = flags, Generation = generation,
        };
        _buckets[bucket] = id;
        if (parent < 0) _roots.Add(id);
        Volatile.Write(ref _count, id + 1);
        return id;
    }

    private void GrowBuckets()
    {
        _buckets = NewBuckets(_buckets.Length * 2);
        for (var id = 0; id < _count; id++)
        {
            ref var n = ref this[id];
            var bucket = BucketOf(n.Parent, NameOf(id, _scratch));
            n.Next = _buckets[bucket];
            _buckets[bucket] = id;
        }
    }

    /// <summary>Adds or updates an entry. A folder keeps the size it had: that is added up separately.</summary>
    public int Put(int parent, ReadOnlySpan<char> name, long size, long modifiedUtc, EntryFlags flags, byte generation)
    {
        var id = Child(parent, name);
        if (id < 0) return Append(parent, name, size, modifiedUtc, flags, generation);

        ref var n = ref this[id];
        if (n.IsRemoved)
        {
            // Whatever is still unmarked below it belongs to the folder that was deleted.
            if (NeedsSweep) Sweep();
            Removed--;
            n.Size = size;
        }
        else if ((flags & EntryFlags.Directory) == 0 || !n.IsDirectory) n.Size = size;
        n.ModifiedUtc = modifiedUtc;
        n.Generation = generation;
        n.Flags = flags;
        return id;
    }

    /// <summary>Adds to the totals of every folder above an entry.</summary>
    public void AddToFolders(int id, long bytes)
    {
        if (bytes == 0) return;
        for (var up = this[id].Parent; up >= 0; up = this[up].Parent)
            this[up].Size = Math.Max(0, this[up].Size + bytes);
    }

    /// <summary>What an entry adds to its folders' totals: online-only cloud files take no space on the disk.</summary>
    public static long BytesOnDisk(in Node n) => (n.Flags & EntryFlags.CloudOnly) != 0 ? 0 : n.Size;

    /// <summary>Marks one entry. For a folder, what is in it follows with the next <see cref="Sweep"/>.</summary>
    public void Remove(int id)
    {
        ref var n = ref this[id];
        if (n.IsRemoved) return;
        AddToFolders(id, -BytesOnDisk(n));
        n.Flags |= EntryFlags.Removed;
        Removed++;
        if (n.IsDirectory) NeedsSweep = true;
    }

    /// <summary>Marks everything inside removed folders, and inside <paramref name="emptied"/>, which stay themselves.</summary>
    public void Sweep(HashSet<int>? emptied = null)
    {
        NeedsSweep = false;
        for (var id = 0; id < _count; id++)
        {
            ref var n = ref this[id];
            if (n.IsRemoved || n.Parent < 0) continue;
            if (!this[n.Parent].IsRemoved && emptied?.Contains(n.Parent) != true) continue;
            n.Flags |= EntryFlags.Removed;
            Removed++;
        }
    }

    /// <summary>Marks what the scan with this number didn't come across.</summary>
    public void RemoveOlderThan(byte generation)
    {
        for (var id = 0; id < _count; id++)
        {
            ref var n = ref this[id];
            if (n.IsRemoved || n.Generation == generation) continue;
            n.Flags |= EntryFlags.Removed;
            Removed++;
        }
        Sweep();
    }

    /// <summary>Gives an entry another name in the same folder; what is in it comes along.</summary>
    public void Rename(int id, ReadOnlySpan<char> name)
    {
        ref var n = ref this[id];
        var existing = Child(n.Parent, name);
        if (existing >= 0 && existing != id)
        {
            // It is replaced. If it was removed before, its number must not answer to this name again either.
            Remove(existing);
            if (NeedsSweep) Sweep();
            Unlink(existing);
        }
        Unlink(id);
        n.Name = AddText(name);
        var bucket = BucketOf(n.Parent, name);
        n.Next = _buckets[bucket];
        _buckets[bucket] = id;
    }

    private void Unlink(int id)
    {
        ref var next = ref _buckets[BucketOf(this[id].Parent, NameOf(id, _scratch))];
        while (next >= 0 && next != id) next = ref this[next].Next;
        if (next == id) next = this[id].Next;
    }

    /// <summary>Gives every folder the total size of the files beneath it.</summary>
    public void AddUpFolders()
    {
        var totals = new long[_count];
        for (var id = _count - 1; id >= 0; id--)
        {
            ref var n = ref this[id];
            if (n.IsRemoved) continue;
            if (n.IsDirectory) n.Size = totals[id];
            if (n.Parent >= 0) totals[n.Parent] += BytesOnDisk(n);
        }
    }

    /// <summary>A copy without the removed entries and the names no longer used.</summary>
    public IndexStore Compact()
    {
        if (NeedsSweep) Sweep();
        var copy = new IndexStore(Live);
        var numbers = new int[_count];
        for (var id = 0; id < _count; id++)
        {
            ref var n = ref this[id];
            if (n.IsRemoved)
            {
                numbers[id] = -1;
                continue;
            }
            numbers[id] = copy.Append(n.Parent < 0 ? -1 : numbers[n.Parent], NameOf(id, _scratch), n.Size, n.ModifiedUtc, n.Flags, n.Generation);
        }
        Successor = (copy, numbers);
        return copy;
    }
}
