using Grepdesk.Core;

namespace Grepdesk.Tests;

/// <summary>The packed entries behind the name index, and the light match list on top of them.</summary>
public class IndexStoreTests
{
    private const IndexStore.EntryFlags Dir = IndexStore.EntryFlags.Directory;
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\data" : "/data";

    private static string At(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string PathOf(IndexStore store, int id) => store.PathOf(id, new char[IndexStore.ScratchLength]).ToString();

    private static List<string> Live(IndexStore store)
    {
        if (store.NeedsSweep) store.Sweep();
        return Enumerable.Range(0, store.Length).Where(id => !store[id].IsRemoved).Select(id => PathOf(store, id)).Order(StringComparer.Ordinal).ToList();
    }

    private static int CompareNames(in IndexRow a, in IndexRow b) => a.Name.CompareTo(b.Name, StringComparison.Ordinal);
    private static int ComparePaths(SearchResult a, SearchResult b) => string.CompareOrdinal(a.FullPath, b.FullPath);

    [Fact]
    public void Paths_come_back_as_they_went_in()
    {
        var store = new IndexStore();
        var root = store.Append(-1, Root, 0, 0, Dir, 0);
        string[] names = ["plain.txt", "café.txt", "ığüşöç İ.txt", "日本語.md", "\uD83D\uDE00.png", "bad\uD800half", new string('x', 255), new string('ş', 255)];
        var folder = store.Append(root, "sub", 0, 0, Dir, 0);
        var ids = names.Select(n => store.Append(folder, n, 1, 0, 0, 0)).ToList();

        for (var i = 0; i < names.Length; i++)
        {
            Assert.Equal(At("sub", names[i]), PathOf(store, ids[i]));
            Assert.Equal(ids[i], store.Find(At("sub", names[i])));
        }
        Assert.Equal(root, store.Find(Root));
        Assert.Equal(-1, store.Find(At("sub", "missing")));
        Assert.Equal(-1, store.Find(Root + "2"));
    }

    [Fact]
    public void A_drive_root_keeps_its_separator_and_its_children_get_only_one()
    {
        var drive = OperatingSystem.IsWindows() ? @"C:\" : "/";
        var store = new IndexStore();
        var root = store.Append(-1, drive, 0, 0, Dir, 0);
        var file = store.Append(root, "a.txt", 1, 0, 0, 0);

        Assert.Equal(drive + "a.txt", PathOf(store, file));
        Assert.Equal(file, store.Find(drive + "a.txt"));
        Assert.Equal(root, store.Find(drive));
    }

    [Fact]
    public void Many_entries_are_all_found_after_the_store_has_grown()
    {
        var store = new IndexStore();
        var root = store.Append(-1, Root, 0, 0, Dir, 0);
        for (var i = 0; i < 150_000; i++) store.Append(root, $"file-{i}-with-a-longer-name.txt", i, 0, 0, 0);

        for (var i = 0; i < 150_000; i += 997)
            Assert.Equal(i, store[store.Find(At($"file-{i}-with-a-longer-name.txt"))].Size);
    }

    [Fact]
    public void A_folder_made_again_after_its_deletion_does_not_bring_back_its_old_contents()
    {
        var store = new IndexStore();
        var root = store.Append(-1, Root, 0, 0, Dir, 0);
        var folder = store.Put(root, "f", 0, 0, Dir, 0);
        store.Put(folder, "old.txt", 10, 0, 0, 0);
        store.AddUpFolders();

        store.Remove(folder);
        Assert.Equal(0, store[root].Size);
        store.Put(root, "f", 0, 0, Dir, 0);

        Assert.Equal([Root, At("f")], Live(store));
        Assert.Equal(2, store.Live);
        Assert.Equal(0, store[folder].Size);
    }

    [Fact]
    public void Renaming_a_folder_takes_its_contents_along_and_replaces_the_target()
    {
        var store = new IndexStore();
        var root = store.Append(-1, Root, 0, 0, Dir, 0);
        var a = store.Put(root, "a", 0, 0, Dir, 0);
        store.Put(a, "in-a.txt", 1, 0, 0, 0);
        var b = store.Put(root, "b", 0, 0, Dir, 0);
        store.Put(b, "in-b.txt", 1, 0, 0, 0);

        store.Rename(a, "b");

        Assert.Equal([Root, At("b"), At("b", "in-a.txt")], Live(store));
        Assert.Equal(a, store.Find(At("b")));
        Assert.Equal(-1, store.Find(At("a")));
    }

    [Fact]
    public void Compacting_keeps_what_is_left_and_matches_follow_to_the_new_numbers()
    {
        var store = new IndexStore();
        var root = store.Append(-1, Root, 0, 0, Dir, 0);
        var gone = store.Put(root, "gone", 0, 0, Dir, 0);
        store.Put(gone, "x.txt", 5, 0, 0, 0);
        var keep = store.Put(root, "keep", 0, 0, Dir, 0);
        var a = store.Put(keep, "a.txt", 7, 0, 0, 0);
        var b = store.Put(keep, "b.txt", 8, 0, 0, 0);
        store.AddUpFolders();
        var matches = new IndexMatches(store, [a, b]);

        store.Remove(gone);
        var compact = store.Compact();
        compact.Remove(compact.Find(At("keep", "b.txt")));
        matches.DropRemoved();

        Assert.Equal([Root, At("keep"), At("keep", "a.txt")], Live(compact));
        Assert.Equal(7, compact[compact.Find(Root)].Size);
        Assert.Equal(1, matches.Count);
        Assert.Equal(At("keep", "a.txt"), matches.Take(10, CompareNames, ComparePaths).Single().FullPath);
    }

    [Fact]
    public async Task Matches_are_filtered_and_paged_in_order_without_gaps_or_repeats()
    {
        using var tmp = new TempDir();
        for (var i = 0; i < 30; i++) tmp.WriteFile($"d{i % 3}/same.txt", "x");
        for (var i = 0; i < 40; i++) tmp.WriteFile($"many/n{i:D2}.txt", new string('x', i));
        using var index = new FileIndex();
        await index.BuildIndexAsync([tmp.Path], watch: false);

        var matches = index.Find(".txt", null, (in IndexRow r) => !r.IsDirectory && r.Size != 5);
        Assert.Equal(42, matches.Count);

        static int BySize(in IndexRow a, in IndexRow b) => a.Size.CompareTo(b.Size);
        static int Sort(SearchResult a, SearchResult b) =>
            a.Size != b.Size ? a.Size.CompareTo(b.Size) : StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath);
        var all = matches.Take(100, BySize, Sort).Select(r => r.FullPath).ToList();
        Assert.Equal(42, all.Distinct().Count());
        for (var page = 1; page < 42; page += 5)
            Assert.Equal(all.Take(page), matches.Take(page, BySize, Sort).Select(r => r.FullPath));

        Assert.Equal(39, index.Find("", tmp.Combine("many"), (in IndexRow r) => r.Size != 5).Count);
    }

    [Fact]
    public async Task Watcher_follows_a_renamed_folder_and_folder_sizes_stay_right()
    {
        using var tmp = new TempDir();
        tmp.WriteFile("before/one.bin", new string('x', 100));
        using var index = new FileIndex();
        await index.BuildIndexAsync([tmp.Path]);

        Directory.Move(tmp.Combine("before"), tmp.Combine("after"));
        tmp.WriteFile("after/two.bin", new string('x', 50));

        await Until(() => index.Search("one.bin") is [var r] && r.FullPath == tmp.Combine("after", "one.bin")
                          && index.Search("after") is [{ Size: 150 }]);
        Assert.Empty(index.Search("before"));

        Directory.Delete(tmp.Combine("after"), recursive: true);
        await Until(() => index.Search("") is [{ Size: 0 }]); // only the root is left
    }

    [Fact]
    public async Task Missed_changes_make_the_index_stale_until_the_disk_is_read_again()
    {
        using var tmp = new TempDir();
        tmp.WriteFile("a.txt", "x");
        using var index = new FileIndex();
        await index.BuildIndexAsync([tmp.Path], watch: false);

        index.OnChangesMissed();
        tmp.WriteFile("missed.txt", "x");
        Assert.True(index.IsStale);

        Assert.True(await index.RefreshAsync());
        Assert.False(index.IsStale);
        Assert.Single(index.Search("missed.txt"));
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), "the watcher didn't get there in 5 s");
    }
}
