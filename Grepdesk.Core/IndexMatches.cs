namespace Grepdesk.Core;

/// <summary>What sorting and filtering need to know about an entry, without making strings for it.</summary>
public readonly ref struct IndexRow
{
    public ReadOnlySpan<char> Name { get; private init; }
    public bool IsDirectory { get; private init; }
    public long Size { get; private init; }
    public DateTime ModifiedUtc { get; private init; }

    internal static IndexRow Of(IndexStore store, int id, Span<char> scratch)
    {
        ref var node = ref store[id];
        return new IndexRow
        {
            Name = FileIndex.FileNameOf(store, id, scratch),
            IsDirectory = node.IsDirectory,
            Size = node.Size,
            ModifiedUtc = new DateTime(node.ModifiedUtc, DateTimeKind.Utc),
        };
    }
}

public delegate bool IndexRowFilter(in IndexRow row);

public delegate int IndexRowComparison(in IndexRow a, in IndexRow b);

/// <summary>
/// Everything a search found, kept as entry numbers (four bytes each): an empty
/// query matches the whole disk, but only a page of it is ever shown.
/// </summary>
public sealed class IndexMatches
{
    public static readonly IndexMatches None = new(new IndexStore(), []);

    private sealed record State(IndexStore Store, int[] Ids);
    private volatile State _state; // read by workers while the window drops deleted matches

    internal IndexMatches(IndexStore store, int[] ids) => _state = new State(store, ids);

    public int Count => _state.Ids.Length;

    /// <summary>
    /// The first <paramref name="count"/> matches in order, without sorting them all: a
    /// bounded heap keeps this fast even when millions match. Matches deleted since are left out.
    /// </summary>
    /// <param name="compare">Picks the matches; equal ones are ordered by path, so paging never repeats or skips any.</param>
    /// <param name="sort">The same order for the finished results.</param>
    public List<SearchResult> Take(int count, IndexRowComparison compare, Comparison<SearchResult> sort, CancellationToken ct = default)
    {
        var (store, ids) = _state;
        char[] scratchA = new char[IndexStore.ScratchLength], scratchB = new char[IndexStore.ScratchLength];

        IEnumerable<int> picked = ids;
        if (ids.Length > count)
        {
            // Max-heap of the best so far: the root is the worst kept one.
            var heap = new PriorityQueue<int, int>(count, Comparer<int>.Create((a, b) => Compare(b, a)));
            for (var i = 0; i < ids.Length; i++)
            {
                if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                var id = ids[i];
                if (store[id].IsRemoved) continue;
                if (heap.Count < count) heap.Enqueue(id, id);
                else if (Compare(id, heap.Peek()) < 0) heap.EnqueueDequeue(id, id);
            }
            picked = heap.UnorderedItems.Select(x => x.Element);
        }

        // Sorted as finished results: those can't change halfway through, as entries can.
        var results = new List<SearchResult>(Math.Min(count, ids.Length));
        foreach (var id in picked)
            if (!store[id].IsRemoved) results.Add(store.ResultOf(id, scratchA));
        results.Sort(sort);
        return results;

        int Compare(int a, int b)
        {
            var order = compare(IndexRow.Of(store, a, scratchA), IndexRow.Of(store, b, scratchB));
            return order != 0 ? order
                : store.PathOf(a, scratchA).CompareTo(store.PathOf(b, scratchB), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Leaves out what was deleted since the search.</summary>
    public void DropRemoved()
    {
        var (store, ids) = _state;
        // The store may have been compacted meanwhile: deletions are then only known to the new one.
        while (store.Successor is { } next)
        {
            ids = Array.FindAll(Array.ConvertAll(ids, id => next.Numbers[id]), id => id >= 0);
            store = next.Store;
        }
        _state = new State(store, Array.FindAll(ids, id => !store[id].IsRemoved));
    }
}
