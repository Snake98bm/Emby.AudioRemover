using Emby.AudioRemover.Core;
using Emby.AudioRemover.ScheduledTasks;
using MediaBrowser.Model.Logging;
using Xunit;

namespace Emby.AudioRemover.Tests;

// 1.0.2 (from SubRemover 1.0.9): a backup only comes off the restore list when its file is really gone, old backups are cleaned up at the
// start of a run too, and backup files that are on no list can be found and deleted.
public sealed class BackupCleanupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("audioremover-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string name, string content = "x")
    {
        var path = Path.Combine(_dir, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static BackupEntry Entry(string original, int daysOld) =>
        new BackupEntry { OriginalPath = original, BackupPath = original + BackupPaths.SideBySideSuffix, CreatedUtc = DateTime.UtcNow.AddDays(-daysOld) };

    [Fact]
    public void Remove_deletes_a_file_that_is_there()
    {
        var bak = Write("A/Movie.mkv.audioremover.bak");
        Assert.Equal(BackupCleanup.Result.Deleted, BackupCleanup.Remove(bak, out var why));
        Assert.Null(why);
        Assert.False(File.Exists(bak));
    }

    [Fact]
    public void Remove_says_already_gone_only_when_the_folder_listing_confirms_it()
    {
        Write("A/Movie.mkv");
        Assert.Equal(BackupCleanup.Result.AlreadyGone, BackupCleanup.Remove(Path.Combine(_dir, "A", "Movie.mkv.audioremover.bak"), out _));
    }

    [Fact]
    public void An_empty_folder_proves_nothing()
    {
        // What a share that is not mounted looks like: the folder is there, with nothing in it.
        Directory.CreateDirectory(Path.Combine(_dir, "Mount"));
        var bak = Path.Combine(_dir, "Mount", "Movie.mkv.audioremover.bak");
        Assert.False(BackupCleanup.ConfirmedGone(bak));
        Assert.Equal(BackupCleanup.Result.Kept, BackupCleanup.Remove(bak, out var why));
        Assert.Contains("can't be reached", why);
    }

    [Fact]
    public void A_missing_folder_counts_only_when_the_folder_above_is_there_with_something_in_it()
    {
        Write("Other/file.txt");
        Assert.True(BackupCleanup.ConfirmedGone(Path.Combine(_dir, "Gone", "Movie.mkv.audioremover.bak")));
        var nowhere = Path.Combine(Path.GetTempPath(), "audioremover-no-such-" + Guid.NewGuid().ToString("N"), "a", "b.audioremover.bak");
        // The temp folder above it exists and isn't empty: gone. A drive that doesn't answer at all is "not sure".
        Assert.True(BackupCleanup.ConfirmedGone(nowhere));
        Assert.False(BackupCleanup.ConfirmedGone(""));
    }

    [Fact]
    public void A_file_that_cannot_be_deleted_is_kept_with_the_reason()
    {
        // A folder where the file should be: File.Exists says no, the listing says the name is there.
        Directory.CreateDirectory(Path.Combine(_dir, "A", "Movie.mkv.audioremover.bak"));
        Assert.Equal(BackupCleanup.Result.Kept, BackupCleanup.Remove(Path.Combine(_dir, "A", "Movie.mkv.audioremover.bak"), out var why));
        Assert.NotNull(why);
    }

    [Fact]
    public void Old_backups_come_off_the_list_only_when_really_gone()
    {
        var deleted = Entry(Write("A/Old.mkv"), 30);
        Write("A/Old.mkv.audioremover.bak", "backup");
        var gone = Entry(Write("B/Gone.mkv"), 30);                       // its backup was deleted by hand
        Directory.CreateDirectory(Path.Combine(_dir, "Offline"));        // an unmounted share
        var unreachable = Entry(Path.Combine(_dir, "Offline", "Away.mkv"), 30);
        var young = Entry(Write("C/New.mkv"), 2);
        Write("C/New.mkv.audioremover.bak");
        var state = new AudioRemoverState();
        state.Backups.AddRange(new[] { deleted, gone, unreachable, young });
        var options = new PluginOptions { BackupRetentionDays = 7 };

        var result = RemoveAudioTask.CleanOldBackups(options, state, new NullLogger(), DateTime.UtcNow);

        Assert.Equal((1, 1, 1), (result.Deleted, result.Gone, result.Kept));
        Assert.Equal(6, result.Bytes);
        Assert.False(File.Exists(deleted.BackupPath));
        Assert.Equal(new[] { unreachable, young }, state.Backups);       // the unreachable one is tried again next run
        Assert.True(File.Exists(young.BackupPath));
    }

    [Fact]
    public void Only_the_ticked_old_backups_are_deleted()
    {
        var ticked = Entry(Write("A/One.mkv"), 30);
        Write("A/One.mkv.audioremover.bak", "backup");
        var unticked = Entry(Write("B/Two.mkv"), 30);
        Write("B/Two.mkv.audioremover.bak", "backup");
        var state = new AudioRemoverState();
        state.Backups.AddRange(new[] { ticked, unticked });

        var only = Plugin.PickedPaths(ticked.BackupPath + "
");
        var result = RemoveAudioTask.CleanOldBackups(new PluginOptions { BackupRetentionDays = 7 }, state, new NullLogger(), DateTime.UtcNow, only);

        Assert.Equal(1, result.Deleted);
        Assert.False(File.Exists(ticked.BackupPath));
        Assert.True(File.Exists(unticked.BackupPath));
        Assert.Equal(new[] { unticked }, state.Backups);
    }

    [Fact]
    public void Picked_paths_empty_means_every_marked_file()
    {
        Assert.Null(Plugin.PickedPaths(null));
        Assert.Null(Plugin.PickedPaths(" 
 "));
        Assert.Equal(new[] { "/m/a b,c.bak", "/m/d.bak" }, Plugin.PickedPaths("/m/a b,c.bak
/m/d.bak
").OrderBy(x => x));
    }

    [Fact]
    public void Retention_zero_keeps_everything()
    {
        var state = new AudioRemoverState();
        state.Backups.Add(Entry(Write("A/Old.mkv"), 900));
        var options = new PluginOptions { BackupRetentionDays = 0 };
        Assert.Empty(RemoveAudioTask.OldBackups(options, state, DateTime.UtcNow));
    }

    [Theory]
    [InlineData("Movie.mkv.audioremover.bak", "Movie.mkv")]
    [InlineData("Movie.mkv.AUDIOREMOVER.BAK", "Movie.mkv")]
    [InlineData("Movie.mkv.audioremover.bak.older-20261201-141500", "Movie.mkv")]
    [InlineData("Movie.en.srt.audioremover.bak", "Movie.en.srt")]
    [InlineData("Movie.mkv.audioremover.bak.txt", null)]
    [InlineData("Movie.mkv.subremover.bak", null)]
    [InlineData(".audioremover.bak", null)]
    [InlineData("Movie.mkv", null)]
    public void Original_of_a_backup_name(string name, string? original)
    {
        var got = BackupCleanup.OriginalOf(Path.Combine(_dir, name));
        Assert.Equal(original == null ? null : Path.Combine(_dir, original), got);
    }

    [Fact]
    public void Finds_backup_files_that_are_on_no_list()
    {
        Write("Movies/A/A.mkv", "video");
        var orphan = Write("Movies/A/A.mkv.audioremover.bak", "1234567890");
        Write("Movies/B/B.mkv", "video");
        var listed = Write("Movies/B/B.mkv.audioremover.bak");
        var onlyCopy = Write("Movies/C/C.mkv.audioremover.bak");           // no C.mkv next to it
        Write("Movies/D/D.mkv", "");                                     // an empty video is no video
        var emptyVideo = Write("Movies/D/D.mkv.audioremover.bak");
        var deletedSubtitle = Write("Movies/E/E.en.srt.audioremover.bak"); // AudioRemover deleted E.en.srt on purpose
        Write("Movies/F/F.mkv", "video");
        var older = Write("Movies/F/F.mkv.audioremover.bak.older-20261201-141500");
        Write("Movies/G/G.mkv.subremover.bak");                        // another plugin's: not ours
        Write("TV/Show/S01E01.mkv", "video");
        var tv = Write("TV/Show/S01E01.mkv.audioremover.bak");

        var roots = new[] { Path.Combine(_dir, "Movies"), Path.Combine(_dir, "TV"), Path.Combine(_dir, "Movies"), Path.Combine(_dir, "NoSuchLibrary") };
        var found = BackupCleanup.FindOrphans(roots, new[] { listed.ToUpperInvariant() }, out var unreadable);

        Assert.Equal(1, unreadable);                                     // the library that isn't there
        Assert.Equal(new[] { orphan, onlyCopy, emptyVideo, deletedSubtitle, older, tv }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            found.Select(o => o.Path));
        Assert.Equal(new[] { orphan, deletedSubtitle, older, tv }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            found.Where(o => o.CanDelete).Select(o => o.Path));
        Assert.Equal(10, found.Single(o => o.Path == orphan).Bytes);
        Assert.Equal(Path.Combine(_dir, "Movies", "A", "A.mkv"), found.Single(o => o.Path == orphan).OriginalPath);
    }

    [Fact]
    public void Sizes_read_well()
    {
        Assert.Equal("1 KB", BackupCleanup.Size(10));
        Assert.Equal("5 MB", BackupCleanup.Size(5L << 20));
        Assert.Equal("162.5 GB", BackupCleanup.Size((long)(162.5 * (1L << 30))));
    }
}
