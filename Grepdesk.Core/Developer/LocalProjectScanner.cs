using Grepdesk.Core.Browse;

namespace Grepdesk.Core.Developer;

/// <summary>
/// Heuristic scanner for non-Git developer projects (Java Maven/Gradle/Eclipse/NetBeans,
/// .NET, Node, Rust, Python, Go, Flutter, PHP, Ruby, C++, Unity, Godot, Unreal).
/// Completely skips directories that contain <c>.git</c> so Git repositories remain
/// cleanly separated in the Repositories tab.
/// </summary>
public static class LocalProjectScanner
{
    private static readonly HashSet<string> SkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "AppData",
        "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "MSOCache",
        "Intel", "AMD", "NVIDIA", "All Users",
        "node_modules", "vendor", "packages", "site-packages", "dist-packages",
        "target", "bin", "obj", "build", "dist", "out", "venv", "__pycache__",
        "third_party", "external", "deps", "Pods",
        "scoop", "chocolatey", "anaconda3", "miniconda3", "miniconda",
        "Library", "Temp", "Logs", "Cache", "Caches"
    };

    public static IReadOnlyList<LocalProjectInfo> Scan(
        IReadOnlyList<string> roots,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var results = new List<LocalProjectInfo>();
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
                continue; // Git repos belong strictly to Repositories tab

            if (TryDetect(dir) is { } project)
            {
                if (seenRoots.Add(project.RootPath))
                    results.Add(project);
                continue; // Stop-on-match to avoid duplicate sub-modules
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
                if (sub.Name.StartsWith('.'))
                    continue;
                if (SkipDirectories.Contains(sub.Name))
                    continue;

                stack.Push(sub.FullName);
            }
        }

        return results;
    }

    public static LocalProjectInfo? TryDetect(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return null;

        List<string> fileNames = [];
        HashSet<string> dirNames = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo)
                    dirNames.Add(entry.Name);
                else
                    fileNames.Add(entry.Name);
            }
        }
        catch
        {
            return null;
        }

        var kinds = new HashSet<ProjectKind>();
        var markers = new List<string>();

        var hasPackageJson = false;
        var hasPythonManifest = false;
        string? pythonMarker = null;
        var hasEclipseProject = false;
        var hasEclipseClasspath = false;
        var hasNodeCodeFile = false;
        var hasNodeConfig = false;
        var hasPythonCodeFile = false;

        foreach (var name in fileNames)
        {
            var ext = Path.GetExtension(name);

            if (name.Equals("pom.xml", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Java);
                markers.Add("pom.xml");
            }
            else if (name.Equals("build.gradle", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("build.gradle.kts", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("settings.gradle", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("settings.gradle.kts", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Java);
                if (!markers.Contains("Gradle")) markers.Add("Gradle");
            }
            else if (name.Equals(".project", StringComparison.OrdinalIgnoreCase))
            {
                hasEclipseProject = true;
            }
            else if (name.Equals(".classpath", StringComparison.OrdinalIgnoreCase))
            {
                hasEclipseClasspath = true;
            }
            else if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.DotNet);
                if (markers.Count < 3) markers.Add(name);
            }
            else if (name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Rust);
                markers.Add("Cargo.toml");
            }
            else if (name.Equals("go.mod", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Go);
                markers.Add("go.mod");
            }
            else if (name.Equals("pubspec.yaml", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Flutter);
                markers.Add("pubspec.yaml");
            }
            else if (name.Equals("composer.json", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Php);
                markers.Add("composer.json");
            }
            else if (name.Equals("Gemfile", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Ruby);
                markers.Add("Gemfile");
            }
            else if (name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Cpp);
                markers.Add("CMakeLists.txt");
            }
            else if (name.Equals("project.godot", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Godot);
                markers.Add("project.godot");
            }
            else if (ext.Equals(".uproject", StringComparison.OrdinalIgnoreCase))
            {
                kinds.Add(ProjectKind.Unreal);
                markers.Add(name);
            }
            else if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase))
            {
                hasPackageJson = true;
            }
            else if (name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("setup.py", StringComparison.OrdinalIgnoreCase))
            {
                hasPythonManifest = true;
                pythonMarker ??= name;
            }
            else if (name.Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("angular.json", StringComparison.OrdinalIgnoreCase) ||
                     name.StartsWith("vite.config.", StringComparison.OrdinalIgnoreCase) ||
                     name.StartsWith("next.config.", StringComparison.OrdinalIgnoreCase))
            {
                hasNodeConfig = true;
            }
            else if (ext.Equals(".js", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".jsx", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".tsx", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".mjs", StringComparison.OrdinalIgnoreCase))
            {
                hasNodeCodeFile = true;
            }
            else if (ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
            {
                hasPythonCodeFile = true;
            }
        }

        if (hasEclipseProject && hasEclipseClasspath)
        {
            kinds.Add(ProjectKind.Java);
            markers.Add("Eclipse");
        }

        if (dirNames.Contains("nbproject") && File.Exists(Path.Combine(dir, "nbproject", "project.xml")))
        {
            kinds.Add(ProjectKind.Java);
            markers.Add("NetBeans");
        }

        if (dirNames.Contains("Assets") &&
            dirNames.Contains("ProjectSettings") &&
            File.Exists(Path.Combine(dir, "ProjectSettings", "ProjectVersion.txt")))
        {
            kinds.Add(ProjectKind.Unity);
            markers.Add("Unity");
        }

        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        if (hasPackageJson &&
            !folderName.Equals("resources", StringComparison.OrdinalIgnoreCase) &&
            !folderName.Equals("app", StringComparison.OrdinalIgnoreCase))
        {
            var hasNodeDir = dirNames.Contains("src") || dirNames.Contains("pages") || dirNames.Contains("app");
            if (hasNodeDir || hasNodeConfig || hasNodeCodeFile)
            {
                kinds.Add(ProjectKind.Node);
                markers.Add("package.json");
            }
        }

        if (hasPythonManifest && (dirNames.Contains("src") || hasPythonCodeFile))
        {
            kinds.Add(ProjectKind.Python);
            if (pythonMarker is not null) markers.Add(pythonMarker);
        }

        if (kinds.Count == 0)
            return null;

        var normalizedRoot = PathUtil.Normalize(dir);
        var nameFinal = string.IsNullOrEmpty(folderName) ? normalizedRoot : folderName;
        var lastActivity = ReadLastActivityUtc(normalizedRoot);

        return new LocalProjectInfo(
            RootPath: normalizedRoot,
            Name: nameFinal,
            MarkerSummary: string.Join(", ", markers.Distinct(StringComparer.OrdinalIgnoreCase).Take(2)),
            LastActivityUtc: lastActivity,
            ProjectKinds: kinds.OrderBy(k => k).ToList());
    }

    private static DateTime ReadLastActivityUtc(string root)
    {
        var latest = DateTime.MinValue;
        try
        {
            latest = Directory.GetLastWriteTimeUtc(root);

            var srcDir = Path.Combine(root, "src");
            if (Directory.Exists(srcDir))
            {
                var srcTs = Directory.GetLastWriteTimeUtc(srcDir);
                if (srcTs > latest) latest = srcTs;
            }

            var count = 0;
            foreach (var file in Directory.EnumerateFiles(root))
            {
                if (++count > 64) break;
                var ts = File.GetLastWriteTimeUtc(file);
                if (ts > latest) latest = ts;
            }
        }
        catch
        {
            // ignore unreadable timestamps
        }

        return latest == DateTime.MinValue ? DateTime.UtcNow : latest;
    }
}
