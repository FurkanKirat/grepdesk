using Grepdesk.Core.ContentSearch;
using Grepdesk.Core.Diff;

namespace Grepdesk.Tests;

public class DevSearchAndDiffTests
{
    [Fact]
    public void GitIgnoreStack_respects_negation_directory_rules_and_nested_gitignore()
    {
        using var tmp = new TempDir();
        var root = tmp.Path;
        File.WriteAllText(Path.Combine(root, ".gitignore"), """
            # Comment
            *.log
            !important.log
            build/
            /root-only.txt
            **/secret/*.txt
            """);

        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, ".gitignore"), "*.tmp\n");

        var rootStack = new GitIgnoreStack().PushDirectory(root);
        Assert.True(rootStack.IsIgnored(Path.Combine(root, "app.log"), "app.log", isDirectory: false));
        Assert.False(rootStack.IsIgnored(Path.Combine(root, "important.log"), "important.log", isDirectory: false));
        Assert.True(rootStack.IsIgnored(Path.Combine(root, "build"), "build", isDirectory: true));
        Assert.False(rootStack.IsIgnored(Path.Combine(root, "build"), "build", isDirectory: false));
        Assert.True(rootStack.IsIgnored(Path.Combine(root, "root-only.txt"), "root-only.txt", isDirectory: false));
        Assert.False(rootStack.IsIgnored(Path.Combine(sub, "root-only.txt"), "root-only.txt", isDirectory: false));
        Assert.True(rootStack.IsIgnored(Path.Combine(sub, "secret", "key.txt"), "key.txt", isDirectory: false));

        var subStack = rootStack.PushDirectory(sub);
        Assert.True(subStack.IsIgnored(Path.Combine(sub, "temp.tmp"), "temp.tmp", isDirectory: false));
    }

    [Fact]
    public void FileGlobFilter_supports_includes_and_excludes()
    {
        var filter = FileGlobFilter.Parse("*.cs, *.axaml, !*.g.cs");
        Assert.False(filter.IsEmpty);
        Assert.True(filter.Matches("MainWindow.axaml"));
        Assert.True(filter.Matches("Program.cs"));
        Assert.False(filter.Matches("MainWindow.g.cs"));
        Assert.False(filter.Matches("readme.md"));

        var empty = FileGlobFilter.Parse("  ");
        Assert.True(empty.IsEmpty);
        Assert.True(empty.Matches("anything.txt"));
    }

    [Fact]
    public async Task ContentFileEnumerator_and_ContentSearcher_support_gitignore_globs_and_regex()
    {
        using var tmp = new TempDir();
        var root = tmp.Path;
        File.WriteAllText(Path.Combine(root, ".gitignore"), "ignored_dir/\n*.log\n");

        Directory.CreateDirectory(Path.Combine(root, "ignored_dir"));
        File.WriteAllText(Path.Combine(root, "ignored_dir", "secret.cs"), "public class SecretToken123 {}");
        File.WriteAllText(Path.Combine(root, "app.log"), "SecretToken123");
        File.WriteAllText(Path.Combine(root, "Program.cs"), "line1\npublic class Target42 {}\nline3");
        File.WriteAllText(Path.Combine(root, "Program.g.cs"), "public class Target99 {}");

        var options = new ContentSearchOptions(
            UseRegex: true,
            CaseSensitive: true,
            RespectGitIgnore: true,
            FileGlob: "*.cs, !*.g.cs");

        var files = ContentFileEnumerator.EnumerateSearchableFiles(root, options).ToList();
        Assert.Single(files);
        Assert.EndsWith("Program.cs", files[0], StringComparison.OrdinalIgnoreCase);

        var matches = new List<ContentMatch>();
        await foreach (var m in ContentSearcher.SearchAsync(files, @"Target\d+", options))
            matches.Add(m);

        Assert.Single(matches);
        Assert.Equal(2, matches[0].LineNumber);
        Assert.Equal("Target42", matches[0].MatchedText);
    }

    [Fact]
    public void TextDiff_computes_added_removed_modified_and_changes_only()
    {
        var left = "line1\nline2\nold\nline4\nline5\nline6\nline7";
        var right = "line1\nline2\nnew\nline4\nline5\nline6\nline7\nextra";

        var result = TextDiff.Compute(left, right);
        Assert.Equal(1, result.AddedCount);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(1, result.ModifiedCount);
        Assert.Contains(result.Rows, r => r.Kind == DiffLineKind.Modified && r.LeftText == "old" && r.RightText == "new");
        Assert.Contains(result.Rows, r => r.Kind == DiffLineKind.Added && r.RightText == "extra");

        var changesOnly = TextDiff.FilterChangesOnly(result.Rows, contextLines: 1);
        Assert.True(changesOnly.Count < result.Rows.Count);
        Assert.Contains(changesOnly, r => r.IsSeparator);
    }

    [Fact]
    public void TextDiff_detects_binary_files()
    {
        using var tmp = new TempDir();
        var a = tmp.Combine("a.bin");
        var b = tmp.Combine("b.bin");
        File.WriteAllBytes(a, [1, 2, 0, 3, 4]);
        File.WriteAllBytes(b, [1, 2, 0, 5, 6]);

        var result = TextDiff.ComputeFiles(a, b);
        Assert.True(result.IsBinary);
    }

    [Fact]
    public void FolderComparer_detects_same_modified_left_only_right_only_and_ignores_dev_dirs()
    {
        using var tmp = new TempDir();
        var left = tmp.Combine("Left");
        var right = tmp.Combine("Right");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);

        // Identical
        File.WriteAllText(Path.Combine(left, "same.txt"), "hello");
        File.WriteAllText(Path.Combine(right, "same.txt"), "hello");

        // Same size, different bytes -> caught by XXH128 hash
        File.WriteAllText(Path.Combine(left, "mod.txt"), "abcd");
        File.WriteAllText(Path.Combine(right, "mod.txt"), "abce");

        // Left / Right only
        File.WriteAllText(Path.Combine(left, "onlyL.txt"), "L");
        File.WriteAllText(Path.Combine(right, "onlyR.txt"), "R");

        // Ignored .git folder
        Directory.CreateDirectory(Path.Combine(left, ".git"));
        File.WriteAllText(Path.Combine(left, ".git", "HEAD"), "main");

        var summary = FolderComparer.Compare(left, right, verifyHash: true, ignoreBuildAndGit: true);
        Assert.Equal(1, summary.SameCount);
        Assert.Equal(1, summary.ModifiedCount);
        Assert.Equal(1, summary.LeftOnlyCount);
        Assert.Equal(1, summary.RightOnlyCount);
        Assert.DoesNotContain(summary.Entries, e => e.RelativePath.Contains(".git", StringComparison.Ordinal));
    }
}
