using System.Buffers;
using System.IO.Hashing;
using Grepdesk.Core.Browse;

namespace Grepdesk.Core.Diff;

public enum FolderDiffKind
{
    Same,
    Modified,
    LeftOnly,
    RightOnly,
}

public sealed record FolderDiffEntry(
    string RelativePath,
    string? LeftFullPath,
    string? RightFullPath,
    long? LeftSize,
    long? RightSize,
    DateTime? LeftModifiedUtc,
    DateTime? RightModifiedUtc,
    FolderDiffKind Kind);

public sealed record FolderDiffSummary(
    IReadOnlyList<FolderDiffEntry> Entries,
    int SameCount,
    int ModifiedCount,
    int LeftOnlyCount,
    int RightOnlyCount);

public static class FolderComparer
{
    private static readonly HashSet<string> IgnoredDevDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "target", ".venv", "__pycache__", ".vs"
    };

    private sealed record FileSnap(string FullPath, long Size, DateTime ModifiedUtc);

    public static FolderDiffSummary Compare(
        string leftRoot,
        string rightRoot,
        bool verifyHash = true,
        bool ignoreBuildAndGit = true,
        CancellationToken ct = default)
    {
        var leftFiles = IndexFolder(leftRoot, ignoreBuildAndGit, ct);
        var rightFiles = IndexFolder(rightRoot, ignoreBuildAndGit, ct);

        var allKeys = new HashSet<string>(leftFiles.Keys, PathUtil.Comparer);
        allKeys.UnionWith(rightFiles.Keys);

        var entries = new List<FolderDiffEntry>(allKeys.Count);
        var same = 0;
        var modified = 0;
        var leftOnly = 0;
        var rightOnly = 0;

        foreach (var rel in allKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var hasLeft = leftFiles.TryGetValue(rel, out var left);
            var hasRight = rightFiles.TryGetValue(rel, out var right);

            if (hasLeft && !hasRight)
            {
                entries.Add(new FolderDiffEntry(rel, left!.FullPath, null, left.Size, null, left.ModifiedUtc, null, FolderDiffKind.LeftOnly));
                leftOnly++;
            }
            else if (!hasLeft && hasRight)
            {
                entries.Add(new FolderDiffEntry(rel, null, right!.FullPath, null, right.Size, null, right.ModifiedUtc, FolderDiffKind.RightOnly));
                rightOnly++;
            }
            else if (hasLeft && hasRight)
            {
                var isDifferent = left!.Size != right!.Size;
                if (!isDifferent && verifyHash)
                    isDifferent = !FilesHaveIdenticalHash(left.FullPath, right.FullPath, ct);

                var kind = isDifferent ? FolderDiffKind.Modified : FolderDiffKind.Same;
                if (isDifferent) modified++;
                else same++;

                entries.Add(new FolderDiffEntry(rel, left.FullPath, right.FullPath, left.Size, right.Size, left.ModifiedUtc, right.ModifiedUtc, kind));
            }
        }

        return new FolderDiffSummary(entries, same, modified, leftOnly, rightOnly);
    }

    private static Dictionary<string, FileSnap> IndexFolder(string root, bool ignoreBuildAndGit, CancellationToken ct)
    {
        var map = new Dictionary<string, FileSnap>(PathUtil.Comparer);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return map;

        var normalizedRoot = Path.GetFullPath(root);
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(normalizedRoot));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            IEnumerable<FileInfo> files;
            try { files = dir.EnumerateFiles(); }
            catch { continue; }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var rel = Path.GetRelativePath(normalizedRoot, file.FullName).Replace('\\', '/');
                    map[rel] = new FileSnap(file.FullName, file.Length, file.LastWriteTimeUtc);
                }
                catch { /* vanished or inaccessible */ }
            }

            IEnumerable<DirectoryInfo> subDirs;
            try { subDirs = dir.EnumerateDirectories(); }
            catch { continue; }

            foreach (var sub in subDirs)
            {
                if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && sub.LinkTarget is not null)
                    continue;
                if (ignoreBuildAndGit && IgnoredDevDirs.Contains(sub.Name))
                    continue;

                stack.Push(sub);
            }
        }

        return map;
    }

    private static bool FilesHaveIdenticalHash(string leftPath, string rightPath, CancellationToken ct)
    {
        try
        {
            var leftHash = ComputeXxHash128(leftPath, ct);
            var rightHash = ComputeXxHash128(rightPath, ct);
            return leftHash.AsSpan().SequenceEqual(rightHash);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return false;
        }
    }

    private static byte[] ComputeXxHash128(string path, CancellationToken ct)
    {
        var hasher = new XxHash128();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hasher.Append(buffer.AsSpan(0, read));
            }
            return hasher.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
