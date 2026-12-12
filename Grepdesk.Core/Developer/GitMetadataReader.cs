using Grepdesk.Core.Browse;

namespace Grepdesk.Core.Developer;

/// <summary>
/// Pure-filesystem reader for Git metadata (<c>.git</c>, <c>HEAD</c>, <c>config</c>)
/// and top-level project language markers. Does not spawn <c>git.exe</c>.
/// </summary>
public static class GitMetadataReader
{
    private const int MaxWalkDepth = 64;

    /// <summary>
    /// Walks upward from <paramref name="path"/> to find the containing Git repository root,
    /// supporting both <c>.git</c> directories and worktree <c>.git</c> files.
    /// </summary>
    public static string? FindRepoRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        string? current;
        try
        {
            var full = Path.GetFullPath(path);
            current = File.Exists(full) ? Path.GetDirectoryName(full) : full;
        }
        catch
        {
            return null;
        }

        for (var depth = 0; !string.IsNullOrEmpty(current) && depth < MaxWalkDepth; depth++)
        {
            var dotGit = Path.Combine(current, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
                return PathUtil.Normalize(current);

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, PathUtil.Comparison))
                break;
            current = parent;
        }

        return null;
    }

    /// <summary>
    /// Resolves the actual git metadata directory for <paramref name="repoRoot"/>.
    /// </summary>
    public static string? ResolveGitDir(string repoRoot, out bool isWorktree)
    {
        isWorktree = false;
        if (string.IsNullOrWhiteSpace(repoRoot)) return null;

        var dotGit = Path.Combine(repoRoot, ".git");
        if (Directory.Exists(dotGit))
            return dotGit;

        if (!File.Exists(dotGit))
            return null;

        try
        {
            foreach (var rawLine in File.ReadLines(dotGit))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    continue;

                var target = line["gitdir:".Length..].Trim();
                if (string.IsNullOrEmpty(target))
                    return null;

                var resolved = Path.IsPathRooted(target)
                    ? Path.GetFullPath(target)
                    : Path.GetFullPath(Path.Combine(repoRoot, target));
                if (Directory.Exists(resolved))
                {
                    isWorktree = true;
                    return resolved;
                }
                return null;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public static (string Branch, bool IsDetached) ReadBranch(string gitDir)
    {
        var headPath = Path.Combine(gitDir, "HEAD");
        try
        {
            if (!File.Exists(headPath))
                return ("(unknown)", false);

            var content = File.ReadAllText(headPath).Trim();
            if (content.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
            {
                var refTarget = content["ref:".Length..].Trim();
                const string headsPrefix = "refs/heads/";
                if (refTarget.StartsWith(headsPrefix, StringComparison.Ordinal))
                    return (refTarget[headsPrefix.Length..], false);

                var slash = refTarget.LastIndexOf('/');
                return (slash >= 0 && slash + 1 < refTarget.Length ? refTarget[(slash + 1)..] : refTarget, false);
            }

            if (content.Length >= 7)
                return (content[..7], true);

            return string.IsNullOrEmpty(content) ? ("(unknown)", false) : (content, true);
        }
        catch
        {
            return ("(unknown)", false);
        }
    }

    public static string? ReadOriginRemoteUrl(string gitDir)
    {
        var configPath = Path.Combine(gitDir, "config");
        if (!File.Exists(configPath))
        {
            var commonDir = TryReadCommonDir(gitDir);
            if (commonDir is not null)
                configPath = Path.Combine(commonDir, "config");
        }

        if (!File.Exists(configPath))
            return null;

        try
        {
            var inOrigin = false;
            foreach (var rawLine in File.ReadLines(configPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                    continue;

                if (line[0] == '[' && line[^1] == ']')
                {
                    inOrigin = string.Equals(line, "[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inOrigin)
                    continue;

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line[..eq].Trim();
                if (string.Equals(key, "url", StringComparison.OrdinalIgnoreCase))
                {
                    var value = line[(eq + 1)..].Trim();
                    return string.IsNullOrEmpty(value) ? null : value;
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public static string? ToWebUrl(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
            return null;

        var url = remoteUrl.Trim();
        string? candidate = null;

        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            candidate = url;
        }
        else if (url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var sshUri) && !string.IsNullOrEmpty(sshUri.Host))
                candidate = $"https://{sshUri.Host}{sshUri.AbsolutePath}";
        }
        else if (url.Contains('@') && url.Contains(':'))
        {
            // SCP-like syntax: git@github.com:owner/repo.git
            var at = url.IndexOf('@');
            var colon = url.IndexOf(':', at + 1);
            if (at >= 0 && colon > at + 1 && colon + 1 < url.Length)
            {
                var host = url[(at + 1)..colon];
                var path = url[(colon + 1)..].TrimStart('/');
                if (!string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(path))
                    candidate = $"https://{host}/{path}";
            }
        }

        if (candidate is null)
            return null;

        if (candidate.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            candidate = candidate[..^4];
        candidate = candidate.TrimEnd('/');

        return Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
            ? parsed.AbsoluteUri.TrimEnd('/')
            : null;
    }

    public static IReadOnlyList<ProjectKind> DetectProjectKinds(string repoRoot)
    {
        var kinds = new HashSet<ProjectKind>();
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(repoRoot))
            {
                var name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name)) continue;

                var ext = Path.GetExtension(name);
                if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase))
                {
                    kinds.Add(ProjectKind.DotNet);
                }
                else if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Node);
                else if (name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Rust);
                else if (name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("setup.py", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Python);
                else if (name.Equals("go.mod", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Go);
                else if (name.Equals("pom.xml", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("build.gradle", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("build.gradle.kts", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Java);
                else if (name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Cpp);
                else if (name.Equals("composer.json", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Php);
                else if (name.Equals("Gemfile", StringComparison.OrdinalIgnoreCase))
                    kinds.Add(ProjectKind.Ruby);
            }
        }
        catch
        {
            // inaccessible directory
        }

        if (kinds.Count == 0)
            return [ProjectKind.Unknown];

        return kinds.OrderBy(k => k).ToList();
    }

    public static DateTime ReadLastActivityUtc(string repoRoot, string gitDir)
    {
        var latest = DateTime.MinValue;
        ReadOnlySpan<string> candidates =
        [
            Path.Combine(gitDir, "logs", "HEAD"),
            Path.Combine(gitDir, "index"),
            Path.Combine(gitDir, "HEAD"),
            repoRoot
        ];

        foreach (var candidate in candidates)
        {
            try
            {
                DateTime ts;
                if (File.Exists(candidate))
                    ts = File.GetLastWriteTimeUtc(candidate);
                else if (Directory.Exists(candidate))
                    ts = Directory.GetLastWriteTimeUtc(candidate);
                else
                    continue;

                if (ts > latest)
                    latest = ts;
            }
            catch
            {
                // ignore unreadable timestamps
            }
        }

        return latest == DateTime.MinValue ? DateTime.UtcNow : latest;
    }

    public static GitRepositoryInfo? ReadRepository(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return null;

        var normalizedRoot = PathUtil.Normalize(repoRoot);
        var gitDir = ResolveGitDir(normalizedRoot, out var isWorktree);
        if (gitDir is null)
            return null;

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(normalizedRoot));
        if (string.IsNullOrEmpty(name))
            name = normalizedRoot;

        var (branch, isDetached) = ReadBranch(gitDir);
        var remoteUrl = ReadOriginRemoteUrl(gitDir);
        var webUrl = ToWebUrl(remoteUrl);
        var lastActivity = ReadLastActivityUtc(normalizedRoot, gitDir);
        var kinds = DetectProjectKinds(normalizedRoot);

        return new GitRepositoryInfo(
            RootPath: normalizedRoot,
            Name: name,
            Branch: branch,
            IsDetachedHead: isDetached,
            IsWorktree: isWorktree,
            RemoteUrl: remoteUrl,
            WebUrl: webUrl,
            LastActivityUtc: lastActivity,
            ProjectKinds: kinds);
    }

    private static string? TryReadCommonDir(string gitDir)
    {
        var commonFile = Path.Combine(gitDir, "commondir");
        if (!File.Exists(commonFile))
            return null;

        try
        {
            var rel = File.ReadAllText(commonFile).Trim();
            if (string.IsNullOrEmpty(rel)) return null;
            var full = Path.IsPathRooted(rel) ? Path.GetFullPath(rel) : Path.GetFullPath(Path.Combine(gitDir, rel));
            return Directory.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }
}
