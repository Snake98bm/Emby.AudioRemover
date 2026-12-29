using Emby.AudioRemover.Core;
using Emby.AudioRemover.ScheduledTasks;
using Xunit;

namespace Emby.AudioRemover.Tests;

/// <summary>The fixes of 1.3.0.</summary>
public sealed class AudioRemover130Tests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "audioremover-130-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void A_stop_right_after_the_swap_puts_the_backup_on_the_list()
    {
        var film = Write("Film.mkv", "original");
        var state = new AudioRemoverState { InProgress = film, InProgressBackup = BackupPaths.For(film, BackupMode.NextToOriginal, null) };
        Assert.True(BackupManager.ReplaceVideo(film, Write("Film.mkv.new", "changed"), BackupMode.NextToOriginal, null, null).Success);

        Assert.Contains("listed the backup", Leftovers.RepairSwap(state));
        var entry = Assert.Single(state.Backups);
        Assert.Equal("original", File.ReadAllText(entry.BackupPath));
        Assert.True(BackupLedger.IsOurOutput(entry, MovedVideos.StampOrNull(film)));
        Assert.Null(state.InProgressBackup);
        Assert.Null(Leftovers.RepairSwap(state));
    }

    [Fact]
    public void A_stop_while_the_backup_is_copied_leaves_no_half_backup()
    {
        var film = Write("Media/Film.mkv", "original");
        Write("Media/Film.mkv" + Leftovers.TempSuffix, "changed");
        var half = Write("Backups/Film.mkv", "orig");
        var state = new AudioRemoverState { InProgress = film, InProgressBackup = half };
        Assert.Contains("deleted the backup copy", Leftovers.RepairSwap(state));
        Assert.False(File.Exists(half));
        Assert.Empty(state.Backups);
        Assert.Equal("original", File.ReadAllText(film));
    }

    [Fact]
    public void A_stop_between_the_two_renames_brings_the_video_back()
    {
        var film = Path.Combine(_dir, "Film.mkv");
        var state = new AudioRemoverState { InProgress = film, InProgressBackup = Write("Film.mkv" + BackupPaths.SideBySideSuffix, "original") };
        Assert.Contains("back from the backup", Leftovers.RepairSwap(state));
        Assert.Equal("original", File.ReadAllText(film));
    }

    [Fact]
    public void New_videos_waiting_for_their_run_are_still_there_after_a_restart()
    {
        var file = Path.Combine(_dir, "new-videos.txt");
        var before = new PendingVideos();
        Assert.Equal(0, before.KeepIn(file));
        before.Add("/media/A.mkv");
        before.AddRange(new[] { "/media/B.mkv" });
        var after = new PendingVideos();
        Assert.Equal(2, after.KeepIn(file));
        Assert.Equal(2, after.Take().Count);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_backup_folder_in_a_library_that_isnt_ticked_is_refused()
    {
        var other = Directory.CreateDirectory(Path.Combine(_dir, "Other")).FullName;
        var backups = Directory.CreateDirectory(Path.Combine(other, "Backups")).FullName;
        var options = new PluginOptions { Libraries = "1", KeepLanguages = "eng", BackupMode = BackupMode.BackupFolder, BackupFolder = backups };
        var ticked = new[] { Path.Combine(_dir, "Movies") + Path.DirectorySeparatorChar };
        Assert.Null(RemoveAudioTask.Validate(options, ticked, _ => true));
        Assert.NotNull(RemoveAudioTask.Validate(options, ticked, _ => true, ticked.Append(other + Path.DirectorySeparatorChar)));
    }

    [Fact]
    public void SubTools_rewrite_without_a_backup_is_known_from_its_list()
    {
        FileStamp Stamp(long n) => new() { Size = n, LastWriteTicksUtc = n * 10 };
        RewriteList.Add(RewriteList.PathIn(_dir, RewriteList.SubToolsFile), "/media/Film.mkv", Stamp(1), Stamp(2));
        RewriteList.Add(RewriteList.PathIn(_dir, RewriteList.MediaHealthFile), "/media/Film.mkv", Stamp(2), Stamp(3));
        var others = new OtherPluginRecord(_dir, new TestJsonSerializer());
        Assert.True(others.ChangedInPlace("/media/Film.mkv", Stamp(1), Stamp(3)));
        Assert.False(others.ChangedInPlace("/media/Film.mkv", Stamp(1), Stamp(4)));
    }

    [Theory]
    [InlineData("Amelie.2001.1080p.BluRay.x264-GRP", "Amélie", 2001)]
    [InlineData("T2.Judgment.Day.1991.Remastered", "Terminator 2: Judgment Day", 1991)]
    public void The_same_film_under_another_spelling_fits(string release, string title, int year) =>
        Assert.Null(HashMatchTitle.WhyNotMovie(release, title, year));
}
