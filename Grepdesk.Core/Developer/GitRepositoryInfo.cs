namespace Grepdesk.Core.Developer;

public enum ProjectKind
{
    Unknown,
    DotNet,
    Node,
    Rust,
    Python,
    Go,
    Java,
    Cpp,
    Php,
    Ruby,
    Flutter,
    Unity,
    Godot,
    Unreal,
}

public sealed record ArtifactFolder(string Path, string Name, long SizeBytes);

public sealed record LocalProjectInfo(
    string RootPath,
    string Name,
    string MarkerSummary,
    DateTime LastActivityUtc,
    IReadOnlyList<ProjectKind> ProjectKinds,
    long TotalSizeBytes = -1,
    long ArtifactSizeBytes = 0,
    IReadOnlyList<ArtifactFolder>? Artifacts = null);

public sealed record GitStatusSummary(
    int ModifiedCount,
    int UntrackedCount,
    int AheadCount,
    int BehindCount,
    bool IsAvailable)
{
    public bool IsDirty => ModifiedCount > 0 || UntrackedCount > 0;
}

public sealed record GitRepositoryInfo(
    string RootPath,
    string Name,
    string Branch,
    bool IsDetachedHead,
    bool IsWorktree,
    string? RemoteUrl,
    string? WebUrl,
    DateTime LastActivityUtc,
    IReadOnlyList<ProjectKind> ProjectKinds,
    long TotalSizeBytes = -1,
    long ArtifactSizeBytes = 0,
    IReadOnlyList<ArtifactFolder>? Artifacts = null,
    GitStatusSummary? Status = null);
