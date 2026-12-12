using System.Text;
using System.Text.RegularExpressions;

namespace Grepdesk.Core.ContentSearch;

/// <summary>
/// Parses and evaluates <c>.gitignore</c> rules (comments, <c>!</c> negation,
/// trailing <c>/</c> directory-only, leading/internal <c>/</c> anchoring,
/// <c>*</c>, <c>?</c>, and <c>**</c>).
/// </summary>
public sealed class GitIgnoreRule
{
    private readonly Regex _regex;
    private readonly bool _hasSlash;

    public bool IsNegated { get; }
    public bool DirectoryOnly { get; }
    public string BaseDirectory { get; }

    private GitIgnoreRule(string baseDirectory, bool isNegated, bool directoryOnly, bool hasSlash, Regex regex)
    {
        BaseDirectory = baseDirectory;
        IsNegated = isNegated;
        DirectoryOnly = directoryOnly;
        _hasSlash = hasSlash;
        _regex = regex;
    }

    public static GitIgnoreRule? TryParse(string rawLine, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
            return null;

        var line = rawLine.TrimEnd('\r', '\n');
        // Trim unescaped trailing spaces
        while (line.EndsWith(' ') && !line.EndsWith(@"\ ", StringComparison.Ordinal))
            line = line[..^1];

        if (line.Length == 0 || line[0] == '#')
            return null;

        var isNegated = false;
        if (line[0] == '!')
        {
            isNegated = true;
            line = line[1..];
            if (line.Length == 0) return null;
        }

        if (line.StartsWith(@"\#", StringComparison.Ordinal) || line.StartsWith(@"\!", StringComparison.Ordinal))
            line = line[1..];

        line = line.Replace('\\', '/');

        var dirOnly = line.EndsWith('/');
        if (dirOnly)
            line = line.TrimEnd('/');

        if (line.Length == 0)
            return null;

        var anchored = line.StartsWith('/');
        if (anchored)
            line = line.TrimStart('/');

        if (line.Length == 0)
            return null;

        var hasSlash = anchored || line.Contains('/');
        var pattern = GlobToRegex(line, anchored: hasSlash);
        var comparison = OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None;
        var regex = new Regex(pattern, comparison | RegexOptions.CultureInvariant);

        return new GitIgnoreRule(baseDirectory, isNegated, dirOnly, hasSlash, regex);
    }

    public bool Matches(string relativeUnixPath, string name, bool isDirectory)
    {
        if (DirectoryOnly && !isDirectory)
            return false;

        var target = _hasSlash ? relativeUnixPath : name;
        return _regex.IsMatch(target);
    }

    private static string GlobToRegex(string glob, bool anchored)
    {
        var sb = new StringBuilder();
        sb.Append(anchored ? '^' : "(?:^|/)");

        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    var hasTrailingSlash = i + 2 < glob.Length && glob[i + 2] == '/';
                    if (hasTrailingSlash)
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return sb.ToString();
    }
}

/// <summary>
/// Hierarchical stack of <c>.gitignore</c> rules for directory-tree traversal.
/// </summary>
public sealed class GitIgnoreStack
{
    private static readonly HashSet<string> DefaultExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", "target", "__pycache__"
    };

    private readonly List<GitIgnoreRule> _rules;

    public GitIgnoreStack() => _rules = [];

    private GitIgnoreStack(List<GitIgnoreRule> rules) => _rules = rules;

    public GitIgnoreStack PushDirectory(string directoryPath)
    {
        var gitIgnorePath = Path.Combine(directoryPath, ".gitignore");
        if (!File.Exists(gitIgnorePath))
            return this;

        var combined = new List<GitIgnoreRule>(_rules);
        try
        {
            foreach (var line in File.ReadLines(gitIgnorePath))
            {
                if (GitIgnoreRule.TryParse(line, directoryPath) is { } rule)
                    combined.Add(rule);
            }
        }
        catch
        {
            // Ignore unreadable .gitignore
        }

        return new GitIgnoreStack(combined);
    }

    public bool IsIgnored(string fullPath, string name, bool isDirectory)
    {
        if (isDirectory && name.Equals(".git", StringComparison.OrdinalIgnoreCase))
            return true;

        var ignored = false;
        var matchedRule = false;

        foreach (var rule in _rules)
        {
            var rel = Path.GetRelativePath(rule.BaseDirectory, fullPath).Replace('\\', '/');
            if (rel.StartsWith("..", StringComparison.Ordinal))
                continue;

            if (rule.Matches(rel, name, isDirectory))
            {
                ignored = !rule.IsNegated;
                matchedRule = true;
            }
        }

        if (matchedRule)
            return ignored;

        return isDirectory && DefaultExcludedDirs.Contains(name);
    }
}
