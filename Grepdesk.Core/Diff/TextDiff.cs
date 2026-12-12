namespace Grepdesk.Core.Diff;

public enum DiffLineKind
{
    Unchanged,
    Added,
    Removed,
    Modified,
}

public sealed record DiffRow(
    int? LeftLineNumber,
    string? LeftText,
    int? RightLineNumber,
    string? RightText,
    DiffLineKind Kind,
    bool IsSeparator = false);

public sealed record TextDiffResult(
    IReadOnlyList<DiffRow> Rows,
    int AddedCount,
    int RemovedCount,
    int ModifiedCount,
    bool Truncated,
    bool IsBinary = false,
    string? ErrorMessage = null);

public static class TextDiff
{
    private const int MaxDpCells = 4_000_000;

    public static TextDiffResult Compute(string leftText, string rightText, int maxLines = 15_000)
    {
        var leftAll = SplitLines(leftText);
        var rightAll = SplitLines(rightText);

        var truncated = false;
        if (leftAll.Length > maxLines)
        {
            leftAll = leftAll[..maxLines];
            truncated = true;
        }
        if (rightAll.Length > maxLines)
        {
            rightAll = rightAll[..maxLines];
            truncated = true;
        }

        // Common prefix
        var prefix = 0;
        var minLen = Math.Min(leftAll.Length, rightAll.Length);
        while (prefix < minLen && string.Equals(leftAll[prefix], rightAll[prefix], StringComparison.Ordinal))
            prefix++;

        // Common suffix
        var suffix = 0;
        while (suffix < minLen - prefix &&
               string.Equals(leftAll[leftAll.Length - 1 - suffix], rightAll[rightAll.Length - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var rows = new List<DiffRow>(Math.Max(leftAll.Length, rightAll.Length));
        for (var i = 0; i < prefix; i++)
            rows.Add(new DiffRow(i + 1, leftAll[i], i + 1, rightAll[i], DiffLineKind.Unchanged));

        var leftMidLen = leftAll.Length - prefix - suffix;
        var rightMidLen = rightAll.Length - prefix - suffix;

        var added = 0;
        var removed = 0;
        var modified = 0;

        if (leftMidLen > 0 || rightMidLen > 0)
        {
            if ((long)leftMidLen * rightMidLen <= MaxDpCells)
            {
                ComputeLcsMiddle(
                    leftAll, prefix, leftMidLen,
                    rightAll, prefix, rightMidLen,
                    rows, ref added, ref removed, ref modified);
            }
            else
            {
                // Fallback for huge diffs: pair lines directly
                var pairCount = Math.Min(leftMidLen, rightMidLen);
                for (var i = 0; i < pairCount; i++)
                {
                    rows.Add(new DiffRow(prefix + i + 1, leftAll[prefix + i], prefix + i + 1, rightAll[prefix + i], DiffLineKind.Modified));
                    modified++;
                }
                for (var i = pairCount; i < leftMidLen; i++)
                {
                    rows.Add(new DiffRow(prefix + i + 1, leftAll[prefix + i], null, null, DiffLineKind.Removed));
                    removed++;
                }
                for (var i = pairCount; i < rightMidLen; i++)
                {
                    rows.Add(new DiffRow(null, null, prefix + i + 1, rightAll[prefix + i], DiffLineKind.Added));
                    added++;
                }
            }
        }

        for (var i = 0; i < suffix; i++)
        {
            var lIdx = leftAll.Length - suffix + i;
            var rIdx = rightAll.Length - suffix + i;
            rows.Add(new DiffRow(lIdx + 1, leftAll[lIdx], rIdx + 1, rightAll[rIdx], DiffLineKind.Unchanged));
        }

        return new TextDiffResult(rows, added, removed, modified, truncated);
    }

    public static IReadOnlyList<DiffRow> FilterChangesOnly(IReadOnlyList<DiffRow> rows, int contextLines = 3)
    {
        if (rows.Count == 0) return [];

        var keep = new bool[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind == DiffLineKind.Unchanged) continue;
            var start = Math.Max(0, i - contextLines);
            var end = Math.Min(rows.Count - 1, i + contextLines);
            for (var j = start; j <= end; j++)
                keep[j] = true;
        }

        var filtered = new List<DiffRow>();
        var inGap = false;
        for (var i = 0; i < rows.Count; i++)
        {
            if (keep[i])
            {
                if (inGap && filtered.Count > 0)
                    filtered.Add(new DiffRow(null, "···", null, "···", DiffLineKind.Unchanged, IsSeparator: true));
                filtered.Add(rows[i]);
                inGap = false;
            }
            else
            {
                inGap = true;
            }
        }

        return filtered;
    }

    public static TextDiffResult ComputeFiles(string leftPath, string rightPath, long maxBytes = 5 * 1024 * 1024)
    {
        try
        {
            if (!File.Exists(leftPath))
                return new TextDiffResult([], 0, 0, 0, false, ErrorMessage: $"Missing file: {leftPath}");
            if (!File.Exists(rightPath))
                return new TextDiffResult([], 0, 0, 0, false, ErrorMessage: $"Missing file: {rightPath}");

            if (LooksBinary(leftPath) || LooksBinary(rightPath))
                return new TextDiffResult([], 0, 0, 0, false, IsBinary: true);

            var leftText = ReadTextCapped(leftPath, maxBytes, out var leftTrunc);
            var rightText = ReadTextCapped(rightPath, maxBytes, out var rightTrunc);
            var result = Compute(leftText, rightText);
            return leftTrunc || rightTrunc ? result with { Truncated = true } : result;
        }
        catch (Exception ex)
        {
            return new TextDiffResult([], 0, 0, 0, false, ErrorMessage: ex.Message);
        }
    }

    private static void ComputeLcsMiddle(
        string[] leftAll, int leftOffset, int m,
        string[] rightAll, int rightOffset, int n,
        List<DiffRow> rows,
        ref int added, ref int removed, ref int modified)
    {
        var dp = new int[m + 1, n + 1];
        for (var i = m - 1; i >= 0; i--)
        {
            for (var j = n - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(leftAll[leftOffset + i], rightAll[rightOffset + j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var ops = new List<(DiffLineKind Kind, int? L, int? R)>();
        var x = 0;
        var y = 0;
        while (x < m && y < n)
        {
            if (string.Equals(leftAll[leftOffset + x], rightAll[rightOffset + y], StringComparison.Ordinal))
            {
                ops.Add((DiffLineKind.Unchanged, leftOffset + x, rightOffset + y));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                ops.Add((DiffLineKind.Removed, leftOffset + x, null));
                x++;
            }
            else
            {
                ops.Add((DiffLineKind.Added, null, rightOffset + y));
                y++;
            }
        }
        while (x < m)
        {
            ops.Add((DiffLineKind.Removed, leftOffset + x, null));
            x++;
        }
        while (y < n)
        {
            ops.Add((DiffLineKind.Added, null, rightOffset + y));
            y++;
        }

        // Pair consecutive Removed + Added runs into Modified rows for side-by-side readability
        var idx = 0;
        while (idx < ops.Count)
        {
            if (ops[idx].Kind == DiffLineKind.Unchanged)
            {
                var l = ops[idx].L!.Value;
                var r = ops[idx].R!.Value;
                rows.Add(new DiffRow(l + 1, leftAll[l], r + 1, rightAll[r], DiffLineKind.Unchanged));
                idx++;
                continue;
            }

            var remStart = idx;
            while (idx < ops.Count && ops[idx].Kind == DiffLineKind.Removed) idx++;
            var addStart = idx;
            while (idx < ops.Count && ops[idx].Kind == DiffLineKind.Added) idx++;

            var remCount = addStart - remStart;
            var addCount = idx - addStart;
            var paired = Math.Min(remCount, addCount);

            for (var p = 0; p < paired; p++)
            {
                var l = ops[remStart + p].L!.Value;
                var r = ops[addStart + p].R!.Value;
                rows.Add(new DiffRow(l + 1, leftAll[l], r + 1, rightAll[r], DiffLineKind.Modified));
                modified++;
            }
            for (var p = paired; p < remCount; p++)
            {
                var l = ops[remStart + p].L!.Value;
                rows.Add(new DiffRow(l + 1, leftAll[l], null, null, DiffLineKind.Removed));
                removed++;
            }
            for (var p = paired; p < addCount; p++)
            {
                var r = ops[addStart + p].R!.Value;
                rows.Add(new DiffRow(null, null, r + 1, rightAll[r], DiffLineKind.Added));
                added++;
            }
        }
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        return text.Replace("\r\n", "\n").Split('\n');
    }

    private static bool LooksBinary(string path)
    {
        Span<byte> buf = stackalloc byte[8192];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var read = fs.Read(buf);
        return buf[..read].Contains((byte)0);
    }

    private static string ReadTextCapped(string path, long maxBytes, out bool truncated)
    {
        var info = new FileInfo(path);
        truncated = info.Length > maxBytes;
        if (!truncated)
            return File.ReadAllText(path);

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, detectEncodingFromByteOrderMarks: true);
        var chars = new char[Math.Min((int)(maxBytes / 2), 1_000_000)];
        var read = reader.ReadBlock(chars, 0, chars.Length);
        return new string(chars, 0, read);
    }
}
