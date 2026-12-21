using System.Text;
using Grepdesk.Core;
using Grepdesk.Core.Browse;
using Grepdesk.Core.Jobs;
using Grepdesk.Core.Transfer;
using Grepdesk.Windows;

namespace Grepdesk.Tests;

public class UndoMoveAndTrashTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    /// <summary>Puts a file in a pretend Recycle Bin the way Windows does.</summary>
    private static void PutInBin(TempDir bin, string id, string originalPath, string content, DateTime deletedAtUtc, long version = 2)
    {
        File.WriteAllText(bin.Combine("$R" + id), content);
        using var writer = new BinaryWriter(File.Create(bin.Combine("$I" + id)));
        writer.Write(version);
        writer.Write((long)content.Length);
        writer.Write(deletedAtUtc.ToFileTimeUtc());
        if (version == 2) writer.Write(originalPath.Length + 1);
        writer.Write(Encoding.Unicode.GetBytes(version == 2 ? originalPath + "\0" : originalPath.PadRight(260, '\0')));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void The_newest_matching_item_is_restored_and_its_record_removed(long version)
    {
        using var bin = new TempDir();
        using var home = new TempDir();
        var target = home.Combine("gone folder", "ş.txt");
        PutInBin(bin, "AAAAAA.txt", target, "first", Now, version);
        PutInBin(bin, "BBBBBB.txt", target, "second", Now.AddSeconds(1), version);
        PutInBin(bin, "CCCCCC.txt", home.Combine("other.txt"), "other", Now.AddSeconds(2), version);

        Assert.True(new RecycleBinFolder(bin.Path).Restore(target, Now).IsSuccess);

        Assert.Equal("second", File.ReadAllText(target));
        Assert.Equal(["$IAAAAAA.txt", "$ICCCCCC.txt", "$RAAAAAA.txt", "$RCCCCCC.txt"],
            Directory.GetFiles(bin.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_item_deleted_earlier_from_the_same_path_is_not_restored()
    {
        using var bin = new TempDir();
        using var home = new TempDir();
        PutInBin(bin, "AAAAAA.txt", home.Combine("a.txt"), "old", Now.AddHours(-1));

        var result = new RecycleBinFolder(bin.Path).Restore(home.Combine("a.txt"), Now);

        Assert.Equal(ShellActionStatus.PathNotFound, result.Status);
        Assert.False(File.Exists(home.Combine("a.txt")));
    }

    [Fact]
    public void Restoring_never_overwrites()
    {
        using var bin = new TempDir();
        using var home = new TempDir();
        var target = home.WriteFile("a.txt", "new");
        PutInBin(bin, "AAAAAA.txt", target, "old", Now);

        Assert.False(new RecycleBinFolder(bin.Path).Restore(target, Now).IsSuccess);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.True(File.Exists(bin.Combine("$RAAAAAA.txt")));
    }

    [Fact]
    public void Damaged_records_are_skipped()
    {
        using var bin = new TempDir();
        using var home = new TempDir();
        bin.WriteFile("$IBAD.txt", "short");
        bin.WriteFile("$IBAD2.txt", new string('z', 600));
        PutInBin(bin, "AAAAAA.txt", home.Combine("a.txt"), "x", Now);

        Assert.True(new RecycleBinFolder(bin.Path).Restore(home.Combine("a.txt"), Now).IsSuccess);
    }

    [WindowsFact]
    public void Undoing_a_delete_brings_back_files_and_folders_from_the_real_recycle_bin()
    {
        using var home = new TempDir();
        var file = home.WriteFile("note.txt", "hello");
        var folder = home.Combine("folder");
        home.WriteFile("folder/inner.txt", "inner");
        var shell = new WindowsShell();
        var at = DateTime.UtcNow;
        Assert.True(shell.MoveToTrash(file).IsSuccess);
        Assert.True(shell.MoveToTrash(folder).IsSuccess);
        var history = new UndoHistory();
        history.Push(new TrashedAction([file, folder], at, shell));

        var result = history.Undo();

        Assert.Equal(UndoOutcome.Done, result.Outcome);
        Assert.Equal([file, folder], result.Restored);
        Assert.Equal("hello", File.ReadAllText(file));
        Assert.Equal("inner", File.ReadAllText(Path.Combine(folder, "inner.txt")));
    }

    private static async Task<IReadOnlyList<MovedItem>> Move(TempDir tmp, ConflictChoice choice, params string[] sources)
    {
        var engine = new TransferEngine(new StreamFileCopier());
        await engine.RunAsync(sources, tmp.Combine("dst"), move: true, new JobContext(new FixedResolver(choice), default), workerCount: 2);
        return engine.MovedItems;
    }

    [Fact]
    public async Task Undoing_a_move_puts_everything_back()
    {
        using var tmp = new TempDir();
        var file = tmp.WriteFile("src/a.txt", "a");
        tmp.WriteFile("src/dir/b.txt", "b");
        Directory.CreateDirectory(tmp.Combine("dst"));
        var moved = await Move(tmp, ConflictChoice.Skip, file, tmp.Combine("src", "dir"));
        Assert.Equal(2, moved.Count);
        Directory.Delete(tmp.Combine("src")); // emptied by the move; undo recreates it
        var history = new UndoHistory();
        history.Push(new MovedAction(moved));

        var result = history.Undo();

        Assert.Equal(UndoOutcome.Done, result.Outcome);
        Assert.Equal("a", File.ReadAllText(file));
        Assert.Equal("b", File.ReadAllText(tmp.Combine("src", "dir", "b.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(tmp.Combine("dst")));
    }

    [Theory]
    [InlineData(ConflictChoice.Skip)]
    [InlineData(ConflictChoice.KeepBoth)]
    [InlineData(ConflictChoice.Overwrite)]
    public async Task A_move_onto_something_that_was_there_cannot_be_undone(ConflictChoice choice)
    {
        using var tmp = new TempDir();
        var file = tmp.WriteFile("src/a.txt", "new content");
        tmp.WriteFile("src/dir/b.txt", "b");
        tmp.WriteFile("dst/a.txt", "old");
        tmp.WriteFile("dst/dir/c.txt", "c");

        Assert.Empty(await Move(tmp, choice, file, tmp.Combine("src", "dir")));
    }

    [Fact]
    public async Task Two_items_with_one_name_cannot_be_undone()
    {
        using var tmp = new TempDir();
        var one = tmp.WriteFile("x/a.txt", "one");
        var two = tmp.WriteFile("y/a.txt", "two, longer");
        Directory.CreateDirectory(tmp.Combine("dst"));

        Assert.Empty(await Move(tmp, ConflictChoice.KeepBoth, one, two));
    }

    [Fact]
    public void A_move_is_not_undone_over_a_file_that_took_the_old_place()
    {
        using var tmp = new TempDir();
        var a = new MovedItem(tmp.WriteFile("src/a.txt", "newer"), tmp.WriteFile("dst/a.txt", "moved"));
        var b = new MovedItem(tmp.Combine("src", "b.txt"), tmp.WriteFile("dst/b.txt", "b"));
        var history = new UndoHistory();
        history.Push(new MovedAction([a, b]));

        var result = history.Undo();

        Assert.Equal((UndoOutcome.Blocked, UndoBlock.NameTaken), (result.Outcome, result.Block));
        Assert.Equal([b.Source], result.Restored); // the rest still goes back
        Assert.Equal("newer", File.ReadAllText(a.Source));
        Assert.Equal("moved", File.ReadAllText(a.Destination));
    }

    [WindowsFact] // elsewhere every path has the same root
    public async Task A_move_from_another_drive_is_handed_back_as_a_transfer()
    {
        using var other = OtherDrive.CreateTempDir();
        if (other is null) return;
        using var tmp = new TempDir();
        Directory.CreateDirectory(tmp.Combine("dst"));
        var moved = await Move(tmp, ConflictChoice.Skip, other.WriteFile("a.txt", "a"));
        var history = new UndoHistory();
        history.Push(new MovedAction(moved));

        var result = history.Undo();

        Assert.Equal(moved, result.NeedsTransfer);
        Assert.Empty(result.Restored);
        Assert.True(File.Exists(tmp.Combine("dst", "a.txt")));
    }
}
