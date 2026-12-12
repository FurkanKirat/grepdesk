using Grepdesk.Core.Developer;

namespace Grepdesk.Tests;

public class LocalProjectScannerTests
{
    [Fact]
    public void Scan_detects_java_maven_gradle_eclipse_and_netbeans_projects()
    {
        using var tmp = new TempDir();
        var root = tmp.Path;

        var maven = Path.Combine(root, "OldMavenApp");
        Directory.CreateDirectory(maven);
        File.WriteAllText(Path.Combine(maven, "pom.xml"), "<project/>");

        var gradle = Path.Combine(root, "OldGradleApp");
        Directory.CreateDirectory(gradle);
        File.WriteAllText(Path.Combine(gradle, "build.gradle"), "plugins {}");

        var eclipse = Path.Combine(root, "LegacyEclipse");
        Directory.CreateDirectory(eclipse);
        File.WriteAllText(Path.Combine(eclipse, ".project"), "<projectDescription/>");
        File.WriteAllText(Path.Combine(eclipse, ".classpath"), "<classpath/>");

        var netbeans = Path.Combine(root, "LegacyNetBeans");
        Directory.CreateDirectory(Path.Combine(netbeans, "nbproject"));
        File.WriteAllText(Path.Combine(netbeans, "nbproject", "project.xml"), "<project/>");

        var found = LocalProjectScanner.Scan([root]);
        Assert.Equal(4, found.Count);
        Assert.All(found, p => Assert.Contains(ProjectKind.Java, p.ProjectKinds));
        Assert.Contains(found, p => p.Name == "OldMavenApp" && p.MarkerSummary.Contains("pom.xml"));
        Assert.Contains(found, p => p.Name == "OldGradleApp" && p.MarkerSummary.Contains("Gradle"));
        Assert.Contains(found, p => p.Name == "LegacyEclipse" && p.MarkerSummary.Contains("Eclipse"));
        Assert.Contains(found, p => p.Name == "LegacyNetBeans" && p.MarkerSummary.Contains("NetBeans"));
    }

    [Fact]
    public void Scan_skips_git_repos_and_stops_descending_into_matched_solution()
    {
        using var tmp = new TempDir();
        var root = tmp.Path;

        // Git repo should be ignored completely
        var gitRepo = Path.Combine(root, "InGit");
        Directory.CreateDirectory(Path.Combine(gitRepo, ".git"));
        File.WriteAllText(Path.Combine(gitRepo, "pom.xml"), "<project/>");

        // Multi-project .NET solution should appear once, not once per .csproj
        var slnDir = Path.Combine(root, "LegacySolution");
        var subProj = Path.Combine(slnDir, "SubLib");
        Directory.CreateDirectory(subProj);
        File.WriteAllText(Path.Combine(slnDir, "Legacy.sln"), "");
        File.WriteAllText(Path.Combine(subProj, "SubLib.csproj"), "<Project/>");

        var found = LocalProjectScanner.Scan([root]);
        Assert.Single(found);
        Assert.Equal("LegacySolution", found[0].Name);
        Assert.Contains(ProjectKind.DotNet, found[0].ProjectKinds);
    }

    [Fact]
    public void Scan_corroborates_node_and_skips_dot_cache_directories()
    {
        using var tmp = new TempDir();
        var root = tmp.Path;

        // Bare package.json without code or src/ should be ignored
        var bareNode = Path.Combine(root, "SomeAppResources");
        Directory.CreateDirectory(bareNode);
        File.WriteAllText(Path.Combine(bareNode, "package.json"), "{}");

        // Real Node project with index.js
        var realNode = Path.Combine(root, "RealNodeApp");
        Directory.CreateDirectory(realNode);
        File.WriteAllText(Path.Combine(realNode, "package.json"), "{}");
        File.WriteAllText(Path.Combine(realNode, "index.js"), "console.log(1);");

        // Cache dot-folder should be skipped
        var m2 = Path.Combine(root, ".m2", "repository", "demo");
        Directory.CreateDirectory(m2);
        File.WriteAllText(Path.Combine(m2, "pom.xml"), "<project/>");

        var found = LocalProjectScanner.Scan([root]);
        Assert.Single(found);
        Assert.Equal("RealNodeApp", found[0].Name);
        Assert.Contains(ProjectKind.Node, found[0].ProjectKinds);
    }

    [Fact]
    public void MeasureRepositorySizes_detects_flutter_and_unity_artifacts()
    {
        using var tmp = new TempDir();

        var flutter = tmp.Combine("FlutterApp");
        Directory.CreateDirectory(Path.Combine(flutter, ".dart_tool"));
        File.WriteAllBytes(Path.Combine(flutter, ".dart_tool", "cache.bin"), new byte[512]);
        File.WriteAllText(Path.Combine(flutter, "pubspec.yaml"), "name: app");

        var (_, flutterArtifacts) = GitRepoScanner.MeasureRepositorySizes(flutter, [ProjectKind.Flutter]);
        Assert.Single(flutterArtifacts);
        Assert.Equal(".dart_tool", flutterArtifacts[0].Name);

        var unity = tmp.Combine("UnityGame");
        Directory.CreateDirectory(Path.Combine(unity, "Assets"));
        Directory.CreateDirectory(Path.Combine(unity, "ProjectSettings"));
        File.WriteAllText(Path.Combine(unity, "ProjectSettings", "ProjectVersion.txt"), "2022.3");
        Directory.CreateDirectory(Path.Combine(unity, "Library"));
        File.WriteAllBytes(Path.Combine(unity, "Library", "shader.db"), new byte[1024]);

        var (_, unityArtifacts) = GitRepoScanner.MeasureRepositorySizes(unity, [ProjectKind.Unity]);
        Assert.Single(unityArtifacts);
        Assert.Equal("Library", unityArtifacts[0].Name);
    }
}
