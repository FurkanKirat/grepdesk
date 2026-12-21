using System.Buffers.Binary;
using System.Text;

namespace Grepdesk.Core.Browse;

/// <summary>
/// One user's Recycle Bin folder on one drive (<c>C:\$Recycle.Bin\SID</c>). A
/// deleted item is kept as <c>$Rxxxxxx.ext</c>, next to a small <c>$Ixxxxxx.ext</c>
/// file saying where it came from and when.
/// </summary>
public sealed class RecycleBinFolder(string folder)
{
    // Clocks and file systems round differently; the bin's own time may be slightly before ours.
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Puts back the item deleted from <paramref name="originalPath"/> at or after
    /// <paramref name="trashedAtUtc"/>. An older item from the same path is left alone:
    /// it isn't the one the user just deleted. Never overwrites.
    /// </summary>
    public ShellActionResult Restore(string originalPath, DateTime trashedAtUtc)
    {
        try
        {
            if (File.Exists(originalPath) || Directory.Exists(originalPath))
                return ShellActionResult.Failure(ShellActionStatus.OperationFailed, new IOException($"\"{originalPath}\" already exists."));

            if (Find(originalPath, trashedAtUtc - Tolerance) is not { } infoFile)
                return ShellActionResult.Failure(ShellActionStatus.PathNotFound);

            var content = ContentOf(infoFile);
            if (Path.GetDirectoryName(originalPath) is { Length: > 0 } parent)
                Directory.CreateDirectory(parent);

            if (Directory.Exists(content)) Directory.Move(content, originalPath);
            else File.Move(content, originalPath, overwrite: false);

            // The item is back; a leftover record would only be an unreadable entry in the bin.
            try { File.Delete(infoFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return ShellActionResult.Success(null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ShellActionResult.Failure(ShellActionStatus.OperationFailed, ex);
        }
    }

    private string? Find(string originalPath, DateTime notBeforeUtc)
    {
        if (!Directory.Exists(folder)) return null;

        string? best = null;
        var bestTime = DateTime.MinValue;
        foreach (var info in new DirectoryInfo(folder).EnumerateFiles("$I*"))
        {
            // The record is written when the item is deleted, so older ones needn't be read.
            if (info.LastWriteTimeUtc < notBeforeUtc) continue;
            if (ReadRecord(info.FullName) is not var (path, deletedAt)) continue;
            if (deletedAt < notBeforeUtc || deletedAt < bestTime) continue;
            if (!string.Equals(path, originalPath, StringComparison.OrdinalIgnoreCase)) continue;

            var content = ContentOf(info.FullName);
            if (!File.Exists(content) && !Directory.Exists(content)) continue;
            best = info.FullName;
            bestTime = deletedAt;
        }
        return best;
    }

    private static string ContentOf(string infoFile) =>
        Path.Combine(Path.GetDirectoryName(infoFile)!, "$R" + Path.GetFileName(infoFile)[2..]);

    /// <summary>
    /// Version 2 (Windows 10): version, size, deletion time (8 bytes each), path length in
    /// characters (4 bytes), path. Version 1 has no length and a fixed 260-character path.
    /// </summary>
    internal static (string Path, DateTime DeletedAtUtc)? ReadRecord(string infoFile)
    {
        byte[] data;
        try { data = File.ReadAllBytes(infoFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        if (data.Length < 28) return null;
        var version = BinaryPrimitives.ReadInt64LittleEndian(data);
        var start = version switch { 1 => 24, 2 => 28, _ => -1 };
        if (start < 0) return null;

        try
        {
            var deletedAt = DateTime.FromFileTimeUtc(BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(16)));
            var path = Encoding.Unicode.GetString(data.AsSpan(start));
            var end = path.IndexOf('\0');
            return (end < 0 ? path : path[..end], deletedAt);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
