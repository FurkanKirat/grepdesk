using Grepdesk.Core;

namespace Grepdesk.Tests;

public class IndexSnapshotTests
{
    private static async Task<FileIndex> Scan(string root)
    {
        var index = new FileIndex();
        await index.BuildIndexAsync([root], watch: false);
        return index;
    }

    private static List<SearchResult> All(FileIndex index) =>
        index.Search("").OrderBy(r => r.FullPath, StringComparer.Ordinal).ToList();

    [Fact]
    public async Task A_loaded_snapshot_holds_what_was_saved()
    {
        using var data = new TempDir();
        using var store = new TempDir();
        data.WriteFile("Şarkılar/çay ☕.txt", "hello", new DateTime(2024, 2, 3, 4, 5, 6));
        data.WriteFile("a/b/c/deep.bin", new string('x', 5000));
        Directory.CreateDirectory(data.Combine("empty"));
        using var original = await Scan(data.Path);
        var file = store.Combine("sub", "names.gdidx");

        await original.SaveSnapshotAsync(file);
        using var loaded = new FileIndex();

        Assert.True(await loaded.LoadSnapshotAsync(file));
        Assert.True(loaded.IsStale);
        Assert.False(loaded.IsIndexing);
        Assert.Equal(original.Roots, loaded.Roots);
        Assert.Equal(original.ScannedAtUtc, loaded.ScannedAtUtc);
        Assert.Equal(All(original), All(loaded));
        Assert.Equal([file], Directory.GetFiles(store.Combine("sub"))); // no temp file left behind
    }

    [Fact]
    public async Task A_damaged_or_missing_snapshot_is_ignored()
    {
        using var data = new TempDir();
        using var store = new TempDir();
        for (var i = 0; i < 200; i++) data.WriteFile($"f{i}.txt", "x");
        using var original = await Scan(data.Path);
        var file = store.Combine("names.gdidx");
        await original.SaveSnapshotAsync(file);
        var bytes = File.ReadAllBytes(file);

        using var index = new FileIndex();
        Assert.False(await index.LoadSnapshotAsync(store.Combine("none.gdidx")));
        foreach (var length in new[] { 0, 3, 8, bytes.Length / 2 })
        {
            File.WriteAllBytes(file, bytes[..length]);
            Assert.False(await index.LoadSnapshotAsync(file));
            Assert.Equal(0, index.Count);
            Assert.False(index.IsStale);
        }
        File.WriteAllText(file, "this is not an index, but it is long enough to look at");
        Assert.False(await index.LoadSnapshotAsync(file));
    }

    [Fact]
    public async Task Refreshing_picks_up_what_changed_while_the_app_was_closed()
    {
        using var data = new TempDir();
        using var store = new TempDir();
        data.WriteFile("keep/same.txt", "1");
        var grows = data.WriteFile("keep/grows.txt", "1");
        data.WriteFile("gone/a.txt", "1");
        var file = store.Combine("names.gdidx");
        using (var original = await Scan(data.Path))
            await original.SaveSnapshotAsync(file);

        Directory.Delete(data.Combine("gone"), recursive: true);
        File.WriteAllText(grows, new string('x', 100));
        data.WriteFile("new/b.txt", "12345");

        using var index = new FileIndex();
        await index.LoadSnapshotAsync(file);
        Assert.True(await index.RefreshAsync());

        Assert.False(index.IsStale);
        using var fresh = await Scan(data.Path);
        Assert.Equal(All(fresh).Select(r => (r.FullPath, r.Size)), All(index).Select(r => (r.FullPath, r.Size)));
    }

    [Fact]
    public async Task Refreshing_keeps_the_entries_when_the_folder_is_not_there()
    {
        using var store = new TempDir();
        var data = new TempDir();
        data.WriteFile("a.txt", "1");
        var file = store.Combine("names.gdidx");
        using (var original = await Scan(data.Path))
            await original.SaveSnapshotAsync(file);
        data.Dispose(); // an unplugged drive

        using var index = new FileIndex();
        await index.LoadSnapshotAsync(file);

        Assert.False(await index.RefreshAsync());
        Assert.True(index.IsStale);
        Assert.Single(index.Search("a.txt"));
    }

    [Fact]
    public async Task A_new_scan_replaces_a_running_refresh()
    {
        using var data = new TempDir();
        using var other = new TempDir();
        using var store = new TempDir();
        for (var i = 0; i < 300; i++) data.WriteFile($"d{i}/f.txt", "x");
        other.WriteFile("only.txt", "x");
        var file = store.Combine("names.gdidx");
        using (var original = await Scan(data.Path))
            await original.SaveSnapshotAsync(file);

        using var index = new FileIndex();
        await index.LoadSnapshotAsync(file);
        var refresh = index.RefreshAsync();
        await index.BuildIndexAsync([other.Path], watch: false);
        await refresh;

        Assert.False(index.IsStale);
        Assert.Equal([other.Path, other.Combine("only.txt")], All(index).Select(r => r.FullPath));
    }
}
