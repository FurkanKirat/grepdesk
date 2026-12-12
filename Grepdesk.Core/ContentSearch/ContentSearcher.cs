using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Grepdesk.Core.ContentSearch;

public record ContentMatch(string FullPath, string Snippet, int LineNumber = 0, string? MatchedText = null);

public enum SkipReason
{
    TooLarge,
    ExtractionFailed,
    AccessDenied,
    LockedOrInUse,
    PasswordProtected,
    CorruptOrUnsupported,
    NoExtractableText,
}

public record SkippedFile(string FullPath, SkipReason Reason, string? Detail = null, long? FileSizeBytes = null);

internal static class SkipClassifier
{
    private static readonly byte[] Ole2Magic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static SkipReason FromIoException(IOException ex)
    {
        var win32Code = ex.HResult & 0xFFFF;
        if (win32Code is 32 or 33) // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
            return SkipReason.LockedOrInUse;

        var msg = ex.Message;
        if (msg.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("sharing violation", StringComparison.OrdinalIgnoreCase))
            return SkipReason.LockedOrInUse;

        return SkipReason.ExtractionFailed;
    }

    public static bool IsOle2Container(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < Ole2Magic.Length) return false;
            Span<byte> header = stackalloc byte[Ole2Magic.Length];
            return fs.ReadAtLeast(header, Ole2Magic.Length, throwOnEndOfStream: false) == Ole2Magic.Length &&
                   header.SequenceEqual(Ole2Magic);
        }
        catch
        {
            return false;
        }
    }
}

public static class ContentSearcher
{
    public const long MaxFileSizeBytes = 20 * 1024 * 1024; // 20 MB safety cap
    private const int SnippetContextChars = 40;

    // Each file's extraction is largely I/O + one-off CPU work (unzip, regex,
    // decode). Running them one-at-a-time serializes all of that for no
    // reason; a handful of files in flight at once keeps the UI responsive
    // and finishes far faster without saturating disk I/O the way full
    // unbounded parallelism would.
    private static readonly int MaxConcurrency = Math.Clamp(Environment.ProcessorCount, 2, 8);

    /// <summary>
    /// Searches files concurrently (bounded) and streams matches to the caller
    /// as soon as each one is found, so the UI can update incrementally instead
    /// of freezing until the whole folder finishes.
    ///
    /// Files that couldn't actually be searched (too large, or the extractor
    /// failed — corrupt/password-protected/compressed-PDF/etc.) are reported
    /// via <paramref name="onSkipped"/> rather than silently dropped, so the
    /// caller can tell "searched and found nothing" apart from "couldn't read
    /// this one at all". Files with unsupported extensions are expected to
    /// already be filtered out by the caller before this runs.
    /// </summary>
    public static IAsyncEnumerable<ContentMatch> SearchAsync(
        IEnumerable<string> filePaths,
        string query,
        Action<SkippedFile>? onSkipped = null,
        CancellationToken ct = default) =>
        SearchAsync(filePaths, query, new ContentSearchOptions(), onSkipped, onFileScanned: null, ct);

    public static IAsyncEnumerable<ContentMatch> SearchAsync(
        IEnumerable<string> filePaths,
        string query,
        Action<SkippedFile>? onSkipped,
        Action<int>? onFileScanned,
        CancellationToken ct = default) =>
        SearchAsync(filePaths, query, new ContentSearchOptions(), onSkipped, onFileScanned, ct);

    public static bool TryCompileRegex(string pattern, bool caseSensitive, out Regex? regex, out string? error)
    {
        try
        {
            var opts = RegexOptions.CultureInvariant | RegexOptions.Multiline;
            if (!caseSensitive) opts |= RegexOptions.IgnoreCase;
            regex = new Regex(pattern, opts, TimeSpan.FromSeconds(2));
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            regex = null;
            error = ex.Message;
            return false;
        }
    }

    public static async IAsyncEnumerable<ContentMatch> SearchAsync(
        IEnumerable<string> filePaths,
        string query,
        ContentSearchOptions? options,
        Action<SkippedFile>? onSkipped = null,
        Action<int>? onFileScanned = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) yield break;

        options ??= new ContentSearchOptions();
        Regex? compiledRegex = null;
        if (options.UseRegex)
        {
            if (!TryCompileRegex(query, options.CaseSensitive, out compiledRegex, out var error))
                throw new ArgumentException($"Invalid regular expression: {error}", nameof(query));
        }

        var channel = Channel.CreateUnbounded<ContentMatch>();
        using var semaphore = new SemaphoreSlim(MaxConcurrency);
        var scanned = 0;

        var producer = Task.Run(async () =>
        {
            var inFlight = new List<Task>();

            try
            {
                foreach (var path in filePaths)
                {
                    ct.ThrowIfCancellationRequested();
                    await semaphore.WaitAsync(ct);

                    inFlight.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var result = await SearchSingleFileAsync(path, query, options, compiledRegex, ct);
                            if (result.Match is not null)
                                await channel.Writer.WriteAsync(result.Match, ct);
                            else if (result.Skipped is { } skipped)
                                onSkipped?.Invoke(skipped);
                        }
                        catch (OperationCanceledException) { /* expected on cancel */ }
                        catch (Exception ex)
                        {
                            onSkipped?.Invoke(new SkippedFile(path, SkipReason.ExtractionFailed, ex.Message));
                        }
                        finally
                        {
                            onFileScanned?.Invoke(Interlocked.Increment(ref scanned));
                            semaphore.Release();
                        }
                    }, ct));
                }

                await Task.WhenAll(inFlight);
            }
            catch (OperationCanceledException) { /* expected on cancel */ }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, ct);

        await foreach (var match in channel.Reader.ReadAllAsync(ct))
            yield return match;

        await producer; // surface any unexpected producer-level exception
    }

    private static async Task<(ContentMatch? Match, SkippedFile? Skipped)> SearchSingleFileAsync(
        string path, string query, ContentSearchOptions options, Regex? compiledRegex, CancellationToken ct)
    {
        var ext = Path.GetExtension(path);
        if (!ExtractorRegistry.TryGetExtractor(ext, out var extractor))
            return (null, null); // unsupported extension — caller already filters these, not a "skip"

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists) return (null, null);
            if (info.Length > MaxFileSizeBytes)
                return (null, new SkippedFile(path, SkipReason.TooLarge, FileSizeBytes: info.Length));
        }
        catch (UnauthorizedAccessException ex)
        {
            return (null, new SkippedFile(path, SkipReason.AccessDenied, ex.Message));
        }
        catch (IOException ex)
        {
            return (null, new SkippedFile(path, SkipClassifier.FromIoException(ex), ex.Message));
        }

        var extracted = await extractor.ExtractDetailedAsync(path, ct);
        if (!extracted.IsSuccess)
            return (null, new SkippedFile(path, extracted.FailureReason ?? SkipReason.ExtractionFailed, extracted.Detail));

        var content = extracted.Text!;
        int idx;
        int matchLen;
        string matchedText;

        if (compiledRegex is not null)
        {
            try
            {
                var m = compiledRegex.Match(content);
                if (!m.Success) return (null, null);
                idx = m.Index;
                matchLen = m.Length;
                matchedText = m.Value;
            }
            catch (RegexMatchTimeoutException)
            {
                return (null, new SkippedFile(path, SkipReason.ExtractionFailed, "Regex match timed out"));
            }
        }
        else
        {
            var cmp = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            idx = content.IndexOf(query, cmp);
            if (idx < 0) return (null, null); // read fine, just no match — not a skip
            matchLen = query.Length;
            matchedText = content.Substring(idx, matchLen);
        }

        var lineNumber = CountLinesUpTo(content, idx);
        return (new ContentMatch(path, BuildSnippet(content, idx, matchLen), lineNumber, matchedText), null);
    }

    private static int CountLinesUpTo(string content, int index)
    {
        var line = 1;
        var limit = Math.Min(index, content.Length);
        for (var i = 0; i < limit; i++)
        {
            if (content[i] == '\n') line++;
        }
        return line;
    }

    private static string BuildSnippet(string content, int matchIndex, int matchLength)
    {
        var start = Math.Max(0, matchIndex - SnippetContextChars);
        var end = Math.Min(content.Length, matchIndex + matchLength + SnippetContextChars);
        var snippet = content[start..end].Replace('\n', ' ').Replace('\r', ' ').Trim();
        return (start > 0 ? "…" : "") + snippet + (end < content.Length ? "…" : "");
    }
}


