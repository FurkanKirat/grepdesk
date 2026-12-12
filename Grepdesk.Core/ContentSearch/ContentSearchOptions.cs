namespace Grepdesk.Core.ContentSearch;

public sealed record ContentSearchOptions(
    bool UseRegex = false,
    bool CaseSensitive = false,
    bool RespectGitIgnore = true,
    string? FileGlob = null);
