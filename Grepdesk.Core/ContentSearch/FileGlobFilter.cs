using System.Text;
using System.Text.RegularExpressions;

namespace Grepdesk.Core.ContentSearch;

/// <summary>
/// Matches file names/relative paths against comma/semicolon-separated glob patterns
/// (e.g. <c>*.cs, *.axaml, !*.g.cs</c>).
/// </summary>
public sealed class FileGlobFilter
{
    private readonly List<Regex> _includes = [];
    private readonly List<Regex> _excludes = [];

    public bool IsEmpty => _includes.Count == 0 && _excludes.Count == 0;

    private FileGlobFilter(List<Regex> includes, List<Regex> excludes)
    {
        _includes = includes;
        _excludes = excludes;
    }

    public static FileGlobFilter Parse(string? patternList)
    {
        var includes = new List<Regex>();
        var excludes = new List<Regex>();

        if (string.IsNullOrWhiteSpace(patternList))
            return new FileGlobFilter(includes, excludes);

        foreach (var rawToken in patternList.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = rawToken;
            var isExclude = false;
            if (token.StartsWith('!'))
            {
                isExclude = true;
                token = token[1..].Trim();
            }

            if (string.IsNullOrEmpty(token)) continue;
            var regex = CompileGlob(token.Replace('\\', '/'));
            if (isExclude) excludes.Add(regex);
            else includes.Add(regex);
        }

        return new FileGlobFilter(includes, excludes);
    }

    public bool Matches(string fileName, string? relativeUnixPath = null)
    {
        foreach (var ex in _excludes)
        {
            if (ex.IsMatch(fileName) || (relativeUnixPath is not null && ex.IsMatch(relativeUnixPath)))
                return false;
        }

        if (_includes.Count == 0)
            return true;

        foreach (var inc in _includes)
        {
            if (inc.IsMatch(fileName) || (relativeUnixPath is not null && inc.IsMatch(relativeUnixPath)))
                return true;
        }

        return false;
    }

    private static Regex CompileGlob(string glob)
    {
        var sb = new StringBuilder("^");
        foreach (var c in glob)
        {
            sb.Append(c switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(c.ToString())
            });
        }
        sb.Append('$');
        var options = OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None;
        return new Regex(sb.ToString(), options | RegexOptions.CultureInvariant);
    }
}
