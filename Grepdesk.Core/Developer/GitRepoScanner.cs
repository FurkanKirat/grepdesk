using Grepdesk.Core.Browse;

namespace Grepdesk.Core.Developer;

/// <summary>
/// Discovers Git repositories, measures disk &amp; rebuildable artifact usage,
/// safely cleans build artifacts, and provides clean-zip exclusion rules.
/// </summary>
public static class GitRepoScanner
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    private static readonly HashSet<string> ScanSkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".vs", ".vscode", ".idea", "bin", "obj", "target",
        ".venv", "venv", "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache",
        ".next", ".nuxt", ".turbo", ".parcel-cache", ".gradle",
        "Windows", "Program Files", "Program Files (x86)", "ProgramData",
        "$Recycle.Bin", "System Volume Information", "AppData"
    };

    private static readonly HashSet<string> AlwaysArtifactDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache",
        ".next", ".nuxt", ".turbo", ".parcel-cache", ".gradle"
    };

    private static readonly HashSet<string> CleanZipExcludeDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "target", ".venv", "__pycache__",
        ".vs", ".next", ".nuxt", ".gradle", ".dart_tool", ".godot"
    };

    public static IReadOnlyList<GitRepositoryInfo> Scan(
        IReadOnlyList<string> roots,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var results = new List<GitRepositoryInfo>();
        var seenRoots = new HashSet<string>(PathUtil.Comparer);
        var stack = new Stack<string>();

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var normalized = PathUtil.Normalize(root);
            if (Directory.Exists(normalized))
                stack.Push(normalized);
        }

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            onProgress?.Invoke(dir);

            var dotGit = Path.Combine(dir, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                if (seenRoots.Add(dir) && GitMetadataReader.ReadRepository(dir) is { } repo)
                    results.Add(repo);
                continue; // Do not descend into a discovered repository
            }

            IEnumerable<DirectoryInfo> subDirs;
            try
            {
                subDirs = new DirectoryInfo(dir).EnumerateDirectories();
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                ct.ThrowIfCancellationRequested();
                if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && sub.LinkTarget is not null)
                    continue;
                if (ScanSkipDirectories.Contains(sub.Name))
                    continue;

                stack.Push(sub.FullName);
            }
        }

        return results;
    }

    public static (long TotalBytes, List<ArtifactFolder> Artifacts) MeasureRepositorySizes(
        string repoRoot,
        IReadOnlyList<ProjectKind> kinds,
        CancellationToken ct = default)
    {
        long totalBytes = 0;
        var artifacts = new List<ArtifactFolder>();
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return (0, artifacts);

        var kindSet = new HashSet<ProjectKind>(kinds);
        var hasDotNet = kindSet.Contains(ProjectKind.DotNet);
        var hasRustOrJava = kindSet.Contains(ProjectKind.Rust) || kindSet.Contains(ProjectKind.Java);
        var hasPython = kindSet.Contains(ProjectKind.Python);
        var hasJavaOrCpp = kindSet.Contains(ProjectKind.Java) || kindSet.Contains(ProjectKind.Cpp);
        var hasNode = kindSet.Contains(ProjectKind.Node);
        var hasFlutter = kindSet.Contains(ProjectKind.Flutter);
        var hasUnity = kindSet.Contains(ProjectKind.Unity);
        var hasGodot = kindSet.Contains(ProjectKind.Godot);
        var hasUnreal = kindSet.Contains(ProjectKind.Unreal);

        long WalkDir(DirectoryInfo dir, bool insideArtifact)
        {
            ct.ThrowIfCancellationRequested();
            long dirBytes = 0;

            IEnumerable<FileInfo> files;
            try { files = dir.EnumerateFiles(); }
            catch { files = []; }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (IsOnlineOnly(file.Attributes)) continue;
                    dirBytes += file.Length;
                }
                catch { /* locked or disappeared */ }
            }

            IEnumerable<DirectoryInfo> subDirs;
            try { subDirs = dir.EnumerateDirectories(); }
            catch { subDirs = []; }

            var subList = new List<DirectoryInfo>();
            var hasDotNetProjectSibling = false;
            foreach (var sub in subDirs)
            {
                if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && sub.LinkTarget is not null)
                    continue;
                subList.Add(sub);
            }

            if (!insideArtifact && !hasDotNet)
            {
                foreach (var f in files)
                {
                    var ext = Path.GetExtension(f.Name);
                    if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase))
                    {
                        hasDotNetProjectSibling = true;
                        break;
                    }
                }
            }

            foreach (var sub in subList)
            {
                ct.ThrowIfCancellationRequested();
                var isArtifactRoot = !insideArtifact && IsArtifactDirectory(
                    sub.Name,
                    hasDotNet || hasDotNetProjectSibling,
                    hasRustOrJava,
                    hasPython,
                    hasJavaOrCpp,
                    hasNode,
                    hasFlutter,
                    hasUnity,
                    hasGodot,
                    hasUnreal);

                var subBytes = WalkDir(sub, insideArtifact || isArtifactRoot);
                dirBytes += subBytes;

                if (isArtifactRoot && subBytes > 0)
                    artifacts.Add(new ArtifactFolder(sub.FullName, sub.Name, subBytes));
            }

            return dirBytes;
        }

        totalBytes = WalkDir(new DirectoryInfo(repoRoot), insideArtifact: false);
        artifacts.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        return (totalBytes, artifacts);
    }

    public static long CleanArtifacts(
        IReadOnlyList<ArtifactFolder> artifacts,
        CancellationToken ct,
        out int skippedFiles)
    {
        long freedBytes = 0;
        var skipped = 0;

        foreach (var artifact in artifacts)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(artifact.Path)) continue;

            freedBytes += DeleteTreeSafely(new DirectoryInfo(artifact.Path), ct, ref skipped);
        }

        skippedFiles = skipped;
        return freedBytes;
    }

    public static bool ShouldExcludeFromCleanZip(string fullPath)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
        return CleanZipExcludeDirs.Contains(name);
    }

    private static bool IsArtifactDirectory(
        string name,
        bool allowDotNet,
        bool allowRustOrJava,
        bool allowPython,
        bool allowJavaOrCpp,
        bool allowNode,
        bool allowFlutter,
        bool allowUnity,
        bool allowGodot,
        bool allowUnreal)
    {
        if (AlwaysArtifactDirs.Contains(name))
            return true;

        if (allowDotNet && (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("obj", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (allowRustOrJava && name.Equals("target", StringComparison.OrdinalIgnoreCase))
            return true;

        if (allowPython && (name.Equals(".venv", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("venv", StringComparison.OrdinalIgnoreCase)))
            return true;

        if ((allowJavaOrCpp || allowFlutter) && name.Equals("build", StringComparison.OrdinalIgnoreCase))
            return true;

        if (allowNode && name.Equals("dist", StringComparison.OrdinalIgnoreCase))
            return true;

        if (allowFlutter && name.Equals(".dart_tool", StringComparison.OrdinalIgnoreCase))
            return true;

        if (allowUnity && (name.Equals("Library", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("Obj", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (allowGodot && name.Equals(".godot", StringComparison.OrdinalIgnoreCase))
            return true;

        if (allowUnreal && (name.Equals("Intermediate", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Binaries", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Saved", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    private static bool IsOnlineOnly(FileAttributes attributes) =>
        attributes.HasFlag(FileAttributes.Offline) || attributes.HasFlag(RecallOnDataAccess);

    private static long DeleteTreeSafely(DirectoryInfo dir, CancellationToken ct, ref int skipped)
    {
        ct.ThrowIfCancellationRequested();
        long freed = 0;

        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint) && dir.LinkTarget is not null)
        {
            try { dir.Delete(); }
            catch { skipped++; }
            return 0;
        }

        IEnumerable<FileSystemInfo> entries;
        try { entries = dir.EnumerateFileSystemInfos(); }
        catch
        {
            skipped++;
            return 0;
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo subDir)
            {
                freed += DeleteTreeSafely(subDir, ct, ref skipped);
            }
            else if (entry is FileInfo file)
            {
                try
                {
                    var len = file.Length;
                    if (file.IsReadOnly) file.IsReadOnly = false;
                    file.Delete();
                    freed += len;
                }
                catch (OperationCanceledException) { throw; }
                catch { skipped++; }
            }
        }

        try
        {
            if (dir.Attributes.HasFlag(FileAttributes.ReadOnly))
                dir.Attributes &= ~FileAttributes.ReadOnly;
            dir.Delete();
        }
        catch (OperationCanceledException) { throw; }
        catch { skipped++; }

        return freed;
    }
}
