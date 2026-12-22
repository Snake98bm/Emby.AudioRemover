using Emby.AudioRemover.Core;
using Emby.AudioRemover.ScheduledTasks;
using Xunit;

namespace Emby.AudioRemover.Tests;

/// <summary>
/// A restore never deletes a video that AudioRemover didn't write: the film may have been replaced by a newer copy of the
/// same name since the backup was made (review row 11).
/// </summary>
public class RestoreNewerCopyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("audioremover-restore-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private (string Path, BackupEntry Entry) Changed(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        var backup = path + BackupPaths.SideBySideSuffix;
        File.WriteAllText(backup, "original of " + name);
        return (path, new BackupEntry { OriginalPath = path, BackupPath = backup, CreatedUtc = DateTime.UtcNow, Result = FileStamp.Of(path) });
    }

    [Fact]
    public void The_file_AudioRemover_wrote_counts_as_ours()
    {
        var (_, entry) = Changed("Movie (2020).mkv", "changed by AudioRemover");
        Assert.True(RestoreBackupsTask.IsOurs(new[] { entry }, entry));
    }

    [Fact]
    public void A_missing_video_counts_as_ours_so_the_backup_can_go_back()
    {
        var (path, entry) = Changed("Movie (2020).mkv", "changed by AudioRemover");
        File.Delete(path);
        Assert.True(RestoreBackupsTask.IsOurs(new[] { entry }, entry));
    }

    [Fact]
    public void A_newer_copy_of_the_same_name_is_not_ours()
    {
        var (path, entry) = Changed("Movie (2020).mkv", "changed by AudioRemover");
        File.WriteAllText(path, "a better rip, much bigger than before");
        Assert.False(RestoreBackupsTask.IsOurs(new[] { entry }, entry));
    }

    [Fact]
    public void A_backup_of_an_earlier_file_is_never_ours()
    {
        var (_, entry) = Changed("Movie (2020).mkv", "changed by AudioRemover");
        entry.Superseded = true;
        Assert.False(RestoreBackupsTask.IsOurs(new[] { entry }, entry));
    }

    [Fact]
    public void Restoring_over_a_newer_copy_keeps_it_under_another_name()
    {
        var (path, entry) = Changed("Movie (2020).mkv", "changed by AudioRemover");
        File.WriteAllText(path, "a better rip");
        var aside = BackupManager.NewerCopyName(path);

        BackupManager.Restore(entry, aside);

        Assert.Equal("original of Movie (2020).mkv", File.ReadAllText(path));
        Assert.Equal("a better rip", File.ReadAllText(aside));
        Assert.EndsWith(Leftovers.NewerSuffix, aside);
        Assert.Empty(Leftovers.Clean(path));
        Assert.True(File.Exists(aside));
    }

    [Fact]
    public void A_second_newer_copy_does_not_overwrite_the_first()
    {
        var path = Path.Combine(_dir, "Movie (2020).mkv");
        File.WriteAllText(path + Leftovers.NewerSuffix, "first");
        Assert.Equal(path + Leftovers.NewerSuffix + "-2", BackupManager.NewerCopyName(path));
    }
}
