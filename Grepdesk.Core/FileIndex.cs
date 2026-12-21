using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grepdesk.Core.Browse;

namespace Grepdesk.Core;

public readonly record struct IndexProgress(int IndexedFiles, double Fraction);

public class FileIndex : IDisposable
{
    // Replaced as a whole by a new scan, a loaded snapshot or a clean-up (Compact). Those
    // take the old one's gate, so a watcher can't write to a store that is being left behind.
    private volatile IndexStore _store = new();
    private static readonly TimeSpan CatchUpDelay = TimeSpan.FromSeconds(30), CatchUpInterval = TimeSpan.FromMinutes(10);
    private readonly CancellationTokenSource _disposed = new();
    private int _catchUpPlanned;
    private int _missed; // how often events were dropped

    private bool _scanning; // workers hold entry numbers: the store must not be compacted now
    private readonly List<FileSystemWatcher> _watchers = [];
    private long _isIndexing = 0;
    private volatile bool _isStale;

    // Which scan last saw an entry. A refresh bumps it, and whatever still carries
    // an older number at the end is no longer on disk.
    private volatile byte _generation;
    private CancellationTokenSource? _refreshCts;
    private Task _refresh = Task.CompletedTask;

    public bool IsIndexing => Interlocked.Read(ref _isIndexing) == 1;

    /// <summary>
    /// True while the entries come from a saved snapshot that hasn't been checked against
    /// the disk yet. Good enough to search; not to decide what to delete.
    /// </summary>
    public bool IsStale => _isStale;

    /// <summary>When the entries were last read from disk as a whole (UTC).</summary>
    public DateTime ScannedAtUtc { get; private set; }

    public int Count => Swept().Live;

    /// <summary>The folders (or drive roots) the last scan started from, normalized.</summary>
    public IReadOnlyList<string> Roots { get; private set; } = [];

    internal IEnumerable<KeyValuePair<string, IndexEntry>> Entries
    {
        get
        {
            var store = Swept();
            var scratch = new char[IndexStore.ScratchLength];
            var count = store.Length;
            for (var id = 0; id < count; id++)
                if (!store[id].IsRemoved)
                    yield return new(store.PathOf(id, scratch).ToString(), store.EntryOf(id));
        }
    }

    /// <summary>The store, with the contents of deleted folders marked as deleted too.</summary>
    private IndexStore Swept()
    {
        var store = _store;
        if (store.NeedsSweep)
            lock (store.Gate)
                if (store.NeedsSweep) store.Sweep();
        return store;
    }

    private void Replace(IndexStore store)
    {
        lock (_store.Gate) _store = store;
    }

    /// <summary>Runs a change on the current store, under its gate.</summary>
    private void Change(Action<IndexStore> change)
    {
        while (true)
        {
            var store = _store;
            lock (store.Gate)
            {
                if (store != _store) continue; // replaced while waiting
                change(store);
                return;
            }
        }
    }

    public event Action<int>? ProgressChanged;   // indexed count
    public event Action<IndexProgress>? ScanProgressChanged;
    public event Action? IndexingComplete;

    // Drives to skip — these cause hangs or are irrelevant
    private static readonly HashSet<string> SkippedDriveTypes =
    [
        "CDRom", "Network" // can add more if needed
    ];

    public async Task BuildIndexAsync(IEnumerable<string>? roots = null, CancellationToken ct = default, bool watch = true)
    {
        if (Interlocked.Exchange(ref _isIndexing, 1) == 1) return;

        await StopRefreshAsync();

        StopWatchers();
        Replace(new IndexStore());
        _isStale = false;

        try
        {
            // Normalized ("C:\a\" -> "C:\a") so a root matches its children's
            // parent path when folder sizes are rolled up.
            var rootList = (roots?.ToList() ?? DriveInfo.GetDrives()
                .Where(d => d.IsReady && !SkippedDriveTypes.Contains(d.DriveType.ToString()))
                .Select(d => d.RootDirectory.FullName)
                .ToList())
                .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)))
                .ToList();

            Roots = rootList;
            var expectedBytes = ComputeExpectedBytes(rootList);
            await Task.Run(() =>
            {
                ParallelIndex(rootList, expectedBytes, ct);
                ct.ThrowIfCancellationRequested();
                ScanProgressChanged?.Invoke(new IndexProgress(Count, 0.99));
                Change(store => store.AddUpFolders());
            }, ct);

            if (!ct.IsCancellationRequested)
            {
                ScannedAtUtc = DateTime.UtcNow;
                if (watch)
                    StartWatchers(rootList);
                ScanProgressChanged?.Invoke(new IndexProgress(Count, 1.0));
                IndexingComplete?.Invoke();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isIndexing, 0);
        }
    }

    /// <summary>Saves the index so the next start can search right away. Safe while the watchers keep changing it.</summary>
    public Task SaveSnapshotAsync(string path, CancellationToken ct = default)
    {
        var roots = Roots;
        var scannedAt = ScannedAtUtc;
        return Task.Run(() => IndexSnapshot.Write(path, roots, scannedAt, Swept(), ct), ct);
    }

    /// <summary>
    /// Fills an empty index from a saved snapshot. False when there is none, it is
    /// damaged, or a scan got there first; the index is then left empty (or to that scan).
    /// The entries are <see cref="IsStale"/> until <see cref="RefreshAsync"/> has run.
    /// </summary>
    public async Task<bool> LoadSnapshotAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path) || Interlocked.Exchange(ref _isIndexing, 1) == 1) return false;
        try
        {
            if (Count > 0) return false;
            try
            {
                var generation = _generation;
                var (store, roots, scannedAt) = await Task.Run(() => IndexSnapshot.Read(path, generation, ct), ct);
                Replace(store);
                (Roots, ScannedAtUtc) = (roots, scannedAt);
                _isStale = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException
                                           or UnauthorizedAccessException or OperationCanceledException)
            {
                return false;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isIndexing, 0);
        }
    }

    /// <summary>
    /// Scans the same roots again while the current entries stay searchable: new and
    /// changed items are updated in place and, at the end, those no longer found are
    /// dropped. Returns false if it was cancelled or replaced by a new scan.
    /// </summary>
    public async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        if (IsIndexing || !_refresh.IsCompleted || Roots.Count == 0) return false;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _refreshCts = cts;
        var roots = Roots.ToList();
        var done = Task.Run(() => Refresh(roots, cts.Token));
        _refresh = done;
        try
        {
            return await done;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, cts)) _refreshCts = null;
            cts.Dispose();
        }
    }

    private bool Refresh(List<string> roots, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Watch first: a change made while the scan is past that folder is then not missed.
        StopWatchers();
        var missed = Volatile.Read(ref _missed);
        var generation = unchecked(++_generation);
        StartWatchers(roots);
        if (ct.IsCancellationRequested) StopWatchers(); // disposed meanwhile
        ct.ThrowIfCancellationRequested();

        // A drive that isn't there now (unplugged) must not wipe its entries.
        var reachable = roots.Where(Directory.Exists).ToList();
        if (reachable.Count < roots.Count) return false;

        // Background work next to whatever the user is doing: half the cores at most.
        ParallelIndex(roots, 0, ct, Math.Max(2, Environment.ProcessorCount / 2), report: false);
        ct.ThrowIfCancellationRequested();

        Change(store =>
        {
            store.RemoveOlderThan(generation);
            store.AddUpFolders();
            CompactIfWorthIt(store);
        });
        ScannedAtUtc = DateTime.UtcNow;
        _isStale = Volatile.Read(ref _missed) != missed; // again, while scanning: another round follows
        return true;
    }

    private async Task StopRefreshAsync()
    {
        try { _refreshCts?.Cancel(); }
        catch (ObjectDisposedException) { } // it finished just now
        try { await _refresh; }
        catch (Exception) { } // reported to whoever started it
    }

    private static long ComputeExpectedBytes(List<string> roots)
    {
        if (roots.Count == 0) return 0;
        long total = 0;
        foreach (var root in roots)
        {
            var pathRoot = Path.GetPathRoot(root);
            if (pathRoot is null) return 0;
            var normalizedRoot = Path.TrimEndingDirectorySeparator(pathRoot);
            if (!string.Equals(root, pathRoot, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(root, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return 0;

            try
            {
                var drive = new DriveInfo(root);
                if (!drive.IsReady) continue;
                total += Math.Max(0, drive.TotalSize - drive.AvailableFreeSpace);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return total;
    }

    /// <summary>
    /// Drops what removed entries still take up once that is a good part of the store. A
    /// Grepdesk in the tray sees temporary files come and go for weeks.
    /// </summary>
    private void CompactIfWorthIt(IndexStore store)
    {
        if (!_scanning && store.Removed > Math.Max(50_000, store.Live / 4)) _store = store.Compact();
    }

    /// <summary>The roots that aren't inside another one: those are scanned with it.</summary>
    private static List<string> Outermost(List<string> roots) =>
        roots.Where((r, i) => !roots.Where((other, j) => j != i && PathUtil.IsSameOrInside(r, other)
                                                         && (j < i || !PathUtil.IsSameOrInside(other, r))).Any()).ToList();

    private void ParallelIndex(List<string> roots, long expectedBytes, CancellationToken ct, int? workers = null, bool report = true)
    {
        Change(_ => _scanning = true);
        try { ScanAll(Outermost(roots), expectedBytes, ct, workers, report); }
        finally { Change(_ => _scanning = false); }
    }

    /// <summary>One listed item; its name is in the worker's buffer.</summary>
    private readonly record struct Listed(int NameStart, int NameLength, long Size, long ModifiedUtc, IndexStore.EntryFlags Flags, bool Walk);

    // What DirectoryInfo.EnumerateFileSystemInfos() uses: hidden and system items included, errors thrown.
    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, MatchType = MatchType.Win32 };

    private void ScanAll(List<string> roots, long expectedBytes, CancellationToken ct, int? workers, bool report)
    {
        const long TotalWeight = 1_000_000_000_000L;
        var queue = new ConcurrentQueue<(int Id, string Dir, long Weight)>();
        var generation = _generation;
        var store = _store; // stays the same one while _scanning is set
        if (roots.Count > 0)
        {
            var perRoot = TotalWeight / roots.Count;
            var remainder = TotalWeight - perRoot * roots.Count;
            for (var i = 0; i < roots.Count; i++)
            {
                var modified = Directory.GetLastWriteTimeUtc(roots[i]).Ticks;
                int id;
                lock (store.Gate) id = store.Put(-1, roots[i], 0, modified, IndexStore.EntryFlags.Directory, generation);
                queue.Enqueue((id, roots[i], perRoot + (i == 0 ? remainder : 0)));
            }
        }

        var threads = workers ?? Math.Max(2, Environment.ProcessorCount - 1);
        long reported = 0;
        long completedWeight = 0;
        long scannedBytes = 0;
        long lastReportTick = 0;
        long maxFractionBits = 0;

        // Folders queued or still being listed. The scan is over only when this
        // reaches zero: an empty queue alone just means every worker is busy
        // listing a big folder whose subfolders haven't been queued yet.
        long pending = roots.Count;

        double ClampMonotonic(double value)
        {
            while (true)
            {
                var curBits = Volatile.Read(ref maxFractionBits);
                var cur = BitConverter.Int64BitsToDouble(curBits);
                if (value <= cur) return cur;
                var newBits = BitConverter.DoubleToInt64Bits(value);
                if (Interlocked.CompareExchange(ref maxFractionBits, newBits, curBits) == curBits)
                    return value;
            }
        }

        void MaybeReport(long count, bool force = false)
        {
            if (!report) return;
            var now = Environment.TickCount64;
            var prev = Volatile.Read(ref lastReportTick);
            if (!force && now - prev < 120) return;
            if (Interlocked.CompareExchange(ref lastReportTick, now, prev) != prev && !force) return;

            var treeFrac = Math.Clamp((double)Volatile.Read(ref completedWeight) / TotalWeight, 0.0, 1.0);
            var raw = expectedBytes > 0
                ? 0.65 * Math.Min(1.0, (double)Volatile.Read(ref scannedBytes) / expectedBytes) + 0.35 * treeFrac
                : treeFrac;
            var fraction = ClampMonotonic(Math.Clamp(raw * 0.95, 0.0, 0.95));
            ProgressChanged?.Invoke((int)count);
            ScanProgressChanged?.Invoke(new IndexProgress((int)count, fraction));
        }

        // NoBuffering: each worker takes one folder at a time, so no folder sits
        // in a worker's private buffer while the queue looks finished.
        var source = Partitioner.Create(PartitionQueue(queue, () => Interlocked.Read(ref pending) == 0, ct),
            EnumerablePartitionerOptions.NoBuffering);

        Parallel.ForEach(
            source,
            new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct },
            item =>
            {
                var (folder, dir, weight) = item;
                List<(int Id, string Path)>? subDirs = null;
                long dirBytes = 0;
                // Per folder, but only names: no object or path string for each item.
                var names = new ArrayBufferWriter<char>(1024);
                var items = new List<Listed>();
                try
                {
                    // One enumeration gives both files and subfolders, and the
                    // OS returns size and timestamps with each entry for free.
                    foreach (var listed in new FileSystemEnumerable<Listed>(dir, (ref FileSystemEntry e) => List(ref e, names), Everything))
                    {
                        items.Add(listed);
                        if ((listed.Flags & IndexStore.EntryFlags.Directory) != 0) continue;

                        if ((listed.Flags & IndexStore.EntryFlags.CloudOnly) == 0)
                            dirBytes += listed.Size;

                        var count = Interlocked.Increment(ref reported);
                        if ((count & 0x3FF) == 0)
                            MaybeReport(count);
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }

                try
                {
                    lock (store.Gate)
                    {
                        foreach (var i in items)
                        {
                            var name = names.WrittenSpan.Slice(i.NameStart, i.NameLength);
                            var id = store.Put(folder, name, i.Size, i.ModifiedUtc, i.Flags, generation);
                            if (i.Walk) (subDirs ??= []).Add((id, Path.Join(dir, name)));
                        }
                    }
                }
                finally
                {
                    if (subDirs is { Count: > 0 })
                    {
                        var childWeight = weight / (subDirs.Count + 1);
                        var selfWeight = weight - childWeight * subDirs.Count;
                        foreach (var (id, path) in subDirs)
                        {
                            Interlocked.Increment(ref pending);
                            queue.Enqueue((id, path, childWeight));
                        }
                        Interlocked.Add(ref completedWeight, selfWeight);
                    }
                    else
                    {
                        Interlocked.Add(ref completedWeight, weight);
                    }

                    if (dirBytes > 0)
                        Interlocked.Add(ref scannedBytes, dirBytes);

                    Interlocked.Decrement(ref pending);
                    MaybeReport(Volatile.Read(ref reported));
                }
            });
    }

    private static Listed List(ref FileSystemEntry e, ArrayBufferWriter<char> names)
    {
        var start = names.WrittenCount;
        names.Write(e.FileName);
        var modified = e.LastWriteTimeUtc.UtcTicks;
        if (!e.IsDirectory)
        {
            var cloud = IndexEntry.IsOnlineOnly(e.Attributes);
            return new Listed(start, e.FileName.Length, e.Length, modified, cloud ? IndexStore.EntryFlags.CloudOnly : 0, Walk: false);
        }

        // Junctions and symlinks point at folders that are indexed anyway (or loop back
        // up the tree): list the link, don't walk it, so nothing is found or counted twice.
        var isLink = e.Attributes.HasFlag(FileAttributes.ReparsePoint) && new DirectoryInfo(e.ToFullPath()).LinkTarget is not null;
        return new Listed(start, e.FileName.Length, 0, modified, IndexStore.EntryFlags.Directory, Walk: !isLink);
    }

    /// <summary>Direct children (files and folders) of an indexed folder.</summary>
    public List<SearchResult> ChildrenOf(string folder, CancellationToken ct = default)
    {
        var store = Swept();
        int parent;
        lock (store.Gate) parent = store.Find(PathUtil.Normalize(folder));

        var children = new List<SearchResult>();
        if (parent < 0) return children;
        var scratch = new char[IndexStore.ScratchLength];
        var count = store.Length;
        for (var id = parent + 1; id < count; id++)
        {
            if ((id & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            ref var node = ref store[id];
            if (node.Parent == parent && !node.IsRemoved) children.Add(store.ResultOf(id, scratch));
        }
        return children;
    }

    /// <summary>The name to match and sort by. A root's is the end of its path, or all of it for a drive ("C:\").</summary>
    internal static ReadOnlySpan<char> FileNameOf(IndexStore store, int id, Span<char> scratch)
    {
        var name = store.NameOf(id, scratch);
        if (store[id].Parent >= 0) return name;
        var last = Path.GetFileName(name);
        return last.IsEmpty ? name : last;
    }

    /// <summary>Drops a path (and, for a folder, everything under it) after it was deleted from Grepdesk.</summary>
    public void Remove(string path) => RemoveMany([path], []);

    /// <summary>
    /// Drops many deleted paths: each is looked up by name, then one pass over the index
    /// marks what was inside them, whatever their number.
    /// </summary>
    /// <param name="removed">Gone entirely: the path and everything under it.</param>
    /// <param name="emptied">Folders that still exist but whose contents are gone.</param>
    public void RemoveMany(IEnumerable<string> removed, IEnumerable<string> emptied, CancellationToken ct = default)
    {
        var gone = removed.Select(PathUtil.Normalize).ToList();
        var cleared = emptied.Select(PathUtil.Normalize).ToList();
        ct.ThrowIfCancellationRequested();

        Change(store =>
        {
            foreach (var path in gone)
                if (store.Find(path) is >= 0 and var id) store.Remove(id);

            HashSet<int>? empty = null;
            foreach (var path in cleared)
            {
                if (store.Find(path) is not (>= 0 and var id) || !store[id].IsDirectory) continue;
                store.AddToFolders(id, -store[id].Size);
                store[id].Size = 0;
                (empty ??= []).Add(id);
            }
            if (empty is not null || store.NeedsSweep) store.Sweep(empty);
            CompactIfWorthIt(store);
        });
    }

    // Yields folders from the queue until it is empty and no folder is still being listed.
    private static IEnumerable<(int Id, string Dir, long Weight)> PartitionQueue(ConcurrentQueue<(int Id, string Dir, long Weight)> queue, Func<bool> finished, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (queue.TryDequeue(out var item))
                yield return item;
            else if (finished())
                yield break;
            else
                Thread.Sleep(1);
        }
    }

    /// <summary>
    /// Every indexed entry whose name contains the query, or every entry when
    /// the query is empty (browse mode: "largest files in this folder").
    /// Not capped: the caller sorts the full set before deciding how much to display.
    /// </summary>
    public List<SearchResult> Search(string query, CancellationToken ct = default) => Results(FindIn(null, query, null, ct));

    /// <summary>
    /// Like <see cref="Search"/>, but keeps only the entries' numbers, for a list that shows a page at a time.
    /// </summary>
    /// <param name="under">Only what is inside this folder; null for everything.</param>
    /// <param name="filter">Asked for each entry whose name matches.</param>
    public IndexMatches Find(string query, string? under = null, IndexRowFilter? filter = null, CancellationToken ct = default)
    {
        var (store, ids) = FindIn(under, query, filter, ct);
        return new IndexMatches(store, ids.ToArray());
    }

    private static List<SearchResult> Results((IndexStore Store, List<int> Ids) found)
    {
        var scratch = new char[IndexStore.ScratchLength];
        return found.Ids.ConvertAll(id => found.Store.ResultOf(id, scratch));
    }

    private (IndexStore Store, List<int> Ids) FindIn(string? folder, string query, IndexRowFilter? filter, CancellationToken ct)
    {
        var store = Swept();
        var ids = new List<int>();
        var count = store.Length;

        var first = 0;
        System.Collections.BitArray? inside = null;
        if (folder is not null)
        {
            int top;
            lock (store.Gate) top = store.Find(PathUtil.Normalize(folder));
            if (top < 0) return (store, ids);
            // A folder comes before what is in it, so one pass can carry this down the tree.
            inside = new System.Collections.BitArray(count) { [top] = true };
            first = top + 1;
        }

        var matchAll = string.IsNullOrWhiteSpace(query);
        var scratch = new char[IndexStore.ScratchLength];
        for (var id = first; id < count; id++)
        {
            if ((id & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();

            ref var node = ref store[id];
            if (node.IsRemoved) continue;
            if (inside is not null)
            {
                if (node.Parent < 0 || !inside[node.Parent]) continue;
                if (node.IsDirectory) inside[id] = true;
            }
            if (!matchAll && !FileNameOf(store, id, scratch).Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (filter is null || filter(IndexRow.Of(store, id, scratch))) ids.Add(id);
        }
        return (store, ids);
    }

    /// <summary>True if the current index has finished scanning and covers <paramref name="folder"/>.</summary>
    public bool CoversFolder(string folder)
    {
        if (Count == 0 || IsIndexing || string.IsNullOrWhiteSpace(folder)) return false;
        return Roots.Any(root => PathUtil.IsSameOrInside(folder, root));
    }

    /// <summary>
    /// Searches only entries strictly under <paramref name="folder"/> in the already-built index.
    /// </summary>
    public List<SearchResult> SearchUnder(string folder, string query, CancellationToken ct = default) =>
        Results(FindIn(folder, query, null, ct));

    /// <summary>
    /// All indexed file (not directory) paths that live under any of the given root
    /// folders. Used by content search, which needs a candidate file list rather
    /// than a name match.
    /// </summary>
    public IEnumerable<string> GetIndexedFilesUnder(IEnumerable<string> roots)
    {
        var rootList = roots.ToList();
        foreach (var (path, entry) in Entries)
        {
            if (entry.IsDirectory) continue; // skip directory entries
            if (rootList.Any(r => path.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
                yield return path;
        }
    }

    // FileSystemWatcher — keep index live after initial scan
    private void StartWatchers(List<string> roots)
    {
        foreach (var root in roots)
        {
            try
            {
                var w = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024, // the most that works everywhere; the default 8 KB overflows easily
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                                 | NotifyFilters.Size | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true
                };

                w.Created += (_, e) => TryAdd(e.FullPath);
                w.Changed += (_, e) => TryAdd(e.FullPath, onlyIfKnown: true);
                w.Deleted += (_, e) => Change(store =>
                {
                    // A deleted tree raises one event per folder. What was inside is marked once,
                    // the next time someone looks, not with a pass over the index for each of them.
                    if (store.Find(e.FullPath) is >= 0 and var id) store.Remove(id);
                    CompactIfWorthIt(store);
                });
                w.Renamed += (_, e) =>
                {
                    Change(store =>
                    {
                        if (e.OldFullPath is not null && store.Find(e.OldFullPath) is >= 0 and var id)
                            store.Rename(id, Path.GetFileName(e.FullPath.AsSpan()));
                    });
                    TryAdd(e.FullPath);
                };

                w.Error += (_, _) => OnChangesMissed();

                lock (_watchers) _watchers.Add(w);
            }
            catch { }
        }
    }

    // So much changed at once that the OS dropped events, or the watcher broke off. What was
    // missed is unknown, so the index is stale until the disk has been read again. Not at
    // once, and not over and over: a big build or an unpacking archive is likely still going on.
    internal void OnChangesMissed()
    {
        Interlocked.Increment(ref _missed);
        _isStale = true;
        if (Interlocked.Exchange(ref _catchUpPlanned, 1) == 1) return;
        var token = _disposed.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var sinceScan = DateTime.UtcNow - ScannedAtUtc;
                var wait = sinceScan < CatchUpInterval ? CatchUpInterval - sinceScan : TimeSpan.Zero;
                await Task.Delay(wait > CatchUpDelay ? wait : CatchUpDelay, token);
                Interlocked.Exchange(ref _catchUpPlanned, 0); // events missed from here on need another round
                if (_isStale) await RefreshAsync(token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // stays stale
            finally { Interlocked.Exchange(ref _catchUpPlanned, 0); }
        });
    }

    private void TryAdd(string path, bool onlyIfKnown = false)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!info.Exists) return;

            var entry = IndexEntry.From(info);
            Change(store =>
            {
                var known = store.Find(path);
                if (onlyIfKnown && known < 0) return;
                var before = known < 0 ? 0 : IndexStore.BytesOnDisk(store[known]);

                var flags = (entry.IsDirectory ? IndexStore.EntryFlags.Directory : 0) | (entry.IsCloudOnly ? IndexStore.EntryFlags.CloudOnly : 0);
                var modified = info.LastWriteTimeUtc.Ticks;
                int id;
                if (known >= 0 && store[known].Parent < 0)
                    id = store.Put(-1, path, 0, modified, flags, _generation);
                else
                {
                    var parent = FolderFor(store, Path.GetDirectoryName(path));
                    if (parent < 0) return;
                    id = store.Put(parent, Path.GetFileName(path.AsSpan()), entry.Size, modified, flags, _generation);
                }
                store.AddToFolders(id, IndexStore.BytesOnDisk(store[id]) - before);
            });
        }
        catch { /* vanished or inaccessible between the event and now */ }
    }

    /// <summary>The entry of a folder, added first if the event for its creation hasn't come yet. -1 outside the roots.</summary>
    private int FolderFor(IndexStore store, string? path)
    {
        if (path is null || !store.IsUnderRoot(path)) return -1;
        if (store.Find(path) is >= 0 and var id) return id;
        var parent = FolderFor(store, Path.GetDirectoryName(path));
        return parent < 0 ? -1
            : store.Put(parent, Path.GetFileName(path.AsSpan()), 0, Directory.GetLastWriteTimeUtc(path).Ticks, IndexStore.EntryFlags.Directory, _generation);
    }

    private void StopWatchers()
    {
        lock (_watchers)
        {
            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
        }
    }

    public void Dispose()
    {
        _disposed.Cancel();
        try { _refreshCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        StopWatchers();
    }
}

/// <summary>An entry's metadata as handed out; how it is kept is <see cref="IndexStore"/>'s business.</summary>
internal readonly record struct IndexEntry(bool IsDirectory, long Size, DateTime Modified, bool IsCloudOnly = false)
{
    // Not in the FileAttributes enum: set on OneDrive/iCloud placeholders whose
    // contents live only online. Their Length is the logical size, but they
    // take no space on the disk until opened.
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    public static IndexEntry From(FileSystemInfo info)
    {
        if (info is not FileInfo file)
            return new IndexEntry(true, 0, info.LastWriteTime);

        return new IndexEntry(false, file.Length, file.LastWriteTime, IsOnlineOnly(file.Attributes));
    }

    public static bool IsOnlineOnly(FileAttributes attributes) => (attributes & (RecallOnDataAccess | FileAttributes.Offline)) != 0;
}

/// <param name="Size">File length in bytes; for directories, the total of everything beneath it.</param>
/// <param name="Name">File name if already known (from the index); derived from the path otherwise.</param>
public record SearchResult(string FullPath, bool IsDirectory, long Size, DateTime Modified, string? Name = null)
{
    // Stored, not computed: sorting compares names many times per result.
    public string FileName { get; } = Name ?? (Path.GetFileName(FullPath) is { Length: > 0 } n ? n : FullPath);
    public string Directory => Path.GetDirectoryName(FullPath) ?? FullPath;

    /// <summary>Reads the metadata from disk, for paths that did not come from the index.</summary>
    public static SearchResult FromDisk(string path)
    {
        var file = new FileInfo(path);
        if (file.Exists)
            return new SearchResult(path, false, file.Length, file.LastWriteTime);

        var dir = new DirectoryInfo(path);
        return new SearchResult(path, dir.Exists, 0, dir.Exists ? dir.LastWriteTime : default);
    }
}
