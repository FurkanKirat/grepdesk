using System.IO.Compression;
using Grepdesk.Core.Archive;
using Grepdesk.Core.Developer;
using Grepdesk.Core.Jobs;

namespace Grepdesk.Tests;

public class DeveloperGitTests
{
    [Fact]
    public void GitMetadataReader_reads_branch_remote_kinds_and_nested_root()
    {
        using var tmp = new TempDir();
        var repo = tmp.Combine("MyApp");
        var git = Path.Combine(repo, ".git");
        var sub = Path.Combine(repo, "src", "Core");
        Directory.CreateDirectory(git);
        Directory.CreateDirectory(sub);

        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/feature/dev-tools\n");
        File.WriteAllText(Path.Combine(git, "config"), """
            [core]
                repositoryformatversion = 0
            [remote "origin"]
                url = git@github.com:acme/myapp.git
            """);
        File.WriteAllText(Path.Combine(repo, "MyApp.sln"), "");
        File.WriteAllText(Path.Combine(repo, "package.json"), "{}");

        Assert.Equal(Path.GetFullPath(repo), GitMetadataReader.FindRepoRoot(sub));

        var info = GitMetadataReader.ReadRepository(repo);
        Assert.NotNull(info);
        Assert.Equal("MyApp", info!.Name);
        Assert.Equal("feature/dev-tools", info.Branch);
        Assert.False(info.IsDetachedHead);
        Assert.False(info.IsWorktree);
        Assert.Equal("git@github.com:acme/myapp.git", info.RemoteUrl);
        Assert.Equal("https://github.com/acme/myapp", info.WebUrl);
        Assert.Contains(ProjectKind.DotNet, info.ProjectKinds);
        Assert.Contains(ProjectKind.Node, info.ProjectKinds);
    }

    [Fact]
    public void GitMetadataReader_handles_detached_head_and_worktree_git_file()
    {
        using var tmp = new TempDir();
        var mainGit = tmp.Combine("main-repo", ".git", "worktrees", "wt1");
        var wt = tmp.Combine("wt1");
        Directory.CreateDirectory(mainGit);
        Directory.CreateDirectory(wt);

        File.WriteAllText(Path.Combine(mainGit, "HEAD"), "0123456789abcdef0123456789abcdef01234567\n");
        File.WriteAllText(Path.Combine(wt, ".git"), $"gitdir: {mainGit}\n");

        var info = GitMetadataReader.ReadRepository(wt);
        Assert.NotNull(info);
        Assert.True(info!.IsWorktree);
        Assert.True(info.IsDetachedHead);
        Assert.Equal("0123456", info.Branch);
    }

    [Theory]
    [InlineData("git@github.com:user/repo.git", "https://github.com/user/repo")]
    [InlineData("https://gitlab.com/org/proj.git", "https://gitlab.com/org/proj")]
    [InlineData("ssh://git@bitbucket.org/team/tool.git", "https://bitbucket.org/team/tool")]
    [InlineData("file:///local/path", null)]
    [InlineData("", null)]
    public void ToWebUrl_converts_supported_remotes(string remote, string? expected)
    {
        Assert.Equal(expected, GitMetadataReader.ToWebUrl(remote));
    }

    [Fact]
    public void GitRepoScanner_discovers_repos_measures_artifacts_and_cleans_safely()
    {
        using var tmp = new TempDir();
        var workspace = tmp.Combine("Projects");

        var repoA = Path.Combine(workspace, "DotNetApp");
        Directory.CreateDirectory(Path.Combine(repoA, ".git"));
        File.WriteAllText(Path.Combine(repoA, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(repoA, "App.csproj"), "<Project/>");
        Directory.CreateDirectory(Path.Combine(repoA, "bin", "Debug"));
        File.WriteAllBytes(Path.Combine(repoA, "bin", "Debug", "app.dll"), new byte[1024]);
        Directory.CreateDirectory(Path.Combine(repoA, "src"));
        File.WriteAllBytes(Path.Combine(repoA, "src", "Program.cs"), new byte[256]);

        // Ignored folder should not be scanned as a repo root
        var ignored = Path.Combine(workspace, "node_modules", "FakeRepo");
        Directory.CreateDirectory(Path.Combine(ignored, ".git"));

        var repos = GitRepoScanner.Scan([workspace]);
        Assert.Single(repos);
        Assert.Equal("DotNetApp", repos[0].Name);

        var (totalBytes, artifacts) = GitRepoScanner.MeasureRepositorySizes(repoA, repos[0].ProjectKinds);
        Assert.True(totalBytes >= 1280);
        Assert.Single(artifacts);
        Assert.Equal("bin", artifacts[0].Name);
        Assert.Equal(1024, artifacts[0].SizeBytes);

        var freed = GitRepoScanner.CleanArtifacts(artifacts, CancellationToken.None, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(1024, freed);
        Assert.False(Directory.Exists(Path.Combine(repoA, "bin")));
        Assert.True(File.Exists(Path.Combine(repoA, "src", "Program.cs")));
    }

    [Fact]
    public void GitStatusProbe_parses_porcelain_v2_output()
    {
        var output = """
            # branch.oid abcdef123456
            # branch.head main
            # branch.upstream origin/main
            # branch.ab +2 -1
            1 .M N... 100644 100644 100644 abc def src/File.cs
            1 M. N... 100644 100644 100644 abc def README.md
            ? untracked.txt
            """;

        var status = GitStatusProbe.ParsePorcelainV2(output);
        Assert.True(status.IsAvailable);
        Assert.True(status.IsDirty);
        Assert.Equal(2, status.ModifiedCount);
        Assert.Equal(1, status.UntrackedCount);
        Assert.Equal(2, status.AheadCount);
        Assert.Equal(1, status.BehindCount);
    }

    [Fact]
    public async Task ZipCompressor_with_clean_zip_filter_excludes_git_and_artifacts()
    {
        using var tmp = new TempDir();
        var repo = tmp.Combine("SampleRepo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(repo, "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(repo, "node_modules", "pkg", "index.js"), "console.log(1);");
        File.WriteAllText(Path.Combine(repo, "app.js"), "console.log('ok');");

        var zipPath = tmp.Combine("SampleRepo-clean.zip");
        var ctx = new JobContext(new SkipConflicts(), CancellationToken.None);

        await ZipCompressor.CompressAsync([repo], zipPath, CompressionLevel.Optimal, ctx, workerCount: 1, GitRepoScanner.ShouldExcludeFromCleanZip);

        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries.Select(e => e.FullName).ToList();
        Assert.Contains(entries, e => e.EndsWith("app.js", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Contains(".git", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Contains("node_modules", StringComparison.Ordinal));
    }

    private sealed class SkipConflicts : IConflictResolver
    {
        public Task<ConflictChoice> ResolveAsync(ConflictInfo conflict, CancellationToken ct) =>
            Task.FromResult(ConflictChoice.Skip);
    }
}
