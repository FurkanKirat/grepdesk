namespace Grepdesk.Core.ContentSearch;

/// <summary>
/// Enumerates searchable files under a root directory while skipping reparse points,
/// honoring <c>.gitignore</c> rules when enabled, and applying optional glob filters.
/// </summary>
public static class ContentFileEnumerator
{
    public static IEnumerable<string> EnumerateSearchableFiles(
        string root,
        ContentSearchOptions? options = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            yield break;

        options ??= new ContentSearchOptions();
        var extensions = new HashSet<string>(ExtractorRegistry.AllSupportedExtensions, StringComparer.OrdinalIgnoreCase);
        var globFilter = FileGlobFilter.Parse(options.FileGlob);
        var pending = new Stack<(string Dir, GitIgnoreStack Ignore)>();
        pending.Push((root, new GitIgnoreStack()));

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, ignore) = pending.Pop();
            var activeIgnore = options.RespectGitIgnore ? ignore.PushDirectory(dir) : ignore;

            IEnumerable<string> files = Array.Empty<string>();
            try { files = Directory.EnumerateFiles(dir).ToList(); }
            catch { /* locked / unauthorized */ }

            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!extensions.Contains(Path.GetExtension(f)))
                    continue;

                var fileName = Path.GetFileName(f);
                if (options.RespectGitIgnore && activeIgnore.IsIgnored(f, fileName, isDirectory: false))
                    continue;

                if (!globFilter.IsEmpty)
                {
                    var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    if (!globFilter.Matches(fileName, rel))
                        continue;
                }

                yield return f;
            }

            IEnumerable<DirectoryInfo> subDirs = Array.Empty<DirectoryInfo>();
            try { subDirs = new DirectoryInfo(dir).EnumerateDirectories().ToList(); }
            catch { /* locked / unauthorized */ }

            foreach (var sub in subDirs)
            {
                if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && sub.LinkTarget is not null)
                    continue;
                if (options.RespectGitIgnore && activeIgnore.IsIgnored(sub.FullName, sub.Name, isDirectory: true))
                    continue;

                pending.Push((sub.FullName, activeIgnore));
            }
        }
    }
}
