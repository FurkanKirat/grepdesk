using System.Diagnostics;

namespace Grepdesk.Core.Developer;

/// <summary>
/// Lightweight wrapper around <c>git.exe</c> for live repository status and fetch.
/// Parsing is pure and unit-testable without invoking git.
/// </summary>
public static class GitStatusProbe
{
    public static GitStatusSummary ParsePorcelainV2(string output)
    {
        if (string.IsNullOrEmpty(output))
            return new GitStatusSummary(0, 0, 0, 0, IsAvailable: true);

        var modified = 0;
        var untracked = 0;
        var ahead = 0;
        var behind = 0;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = line["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    if (part.StartsWith('+') && int.TryParse(part[1..], out var a))
                        ahead = a;
                    else if (part.StartsWith('-') && int.TryParse(part[1..], out var b))
                        behind = b;
                }
            }
            else if (line[0] is '1' or '2' or 'u')
            {
                modified++;
            }
            else if (line[0] == '?')
            {
                untracked++;
            }
        }

        return new GitStatusSummary(modified, untracked, ahead, behind, IsAvailable: true);
    }

    public static async Task<GitStatusSummary> ReadStatusAsync(
        string repoRoot,
        string? gitExePath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gitExePath) || !Directory.Exists(repoRoot))
            return new GitStatusSummary(0, 0, 0, 0, IsAvailable: false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = gitExePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(repoRoot);
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--porcelain=v2");
            psi.ArgumentList.Add("--branch");

            using var process = Process.Start(psi);
            if (process is null)
                return new GitStatusSummary(0, 0, 0, 0, IsAvailable: false);

            var output = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            return process.ExitCode == 0
                ? ParsePorcelainV2(output)
                : new GitStatusSummary(0, 0, 0, 0, IsAvailable: false);
        }
        catch
        {
            return new GitStatusSummary(0, 0, 0, 0, IsAvailable: false);
        }
    }

    public static async Task<(bool Success, string Output)> FetchAsync(
        string repoRoot,
        string? gitExePath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gitExePath) || !Directory.Exists(repoRoot))
            return (false, "git not available");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = gitExePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(repoRoot);
            psi.ArgumentList.Add("fetch");
            psi.ArgumentList.Add("--prune");

            using var process = Process.Start(psi);
            if (process is null)
                return (false, "failed to start git");

            var stdout = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderr = await process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return (process.ExitCode == 0, combined.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
