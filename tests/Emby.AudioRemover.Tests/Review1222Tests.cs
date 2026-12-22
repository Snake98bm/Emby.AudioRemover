using Emby.AudioRemover.Core;
using Emby.AudioRemover.ScheduledTasks;
using Xunit;
using static Emby.AudioRemover.Tests.TestData;

namespace Emby.AudioRemover.Tests;

/// <summary>Fixes from the Dec 21 2026 deep review (ar-A1 Medium and Low findings).</summary>
public class Review1222Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "review1222-" + Guid.NewGuid().ToString("N"));

    public Review1222Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // A picture track, one English sound track, then whatever else is given.
    private static ProbeResult Movie(params ProbeStream[] more)
    {
        var movie = new ProbeResult { format = new ProbeFormat { duration = "5400.000000" } };
        movie.streams.Add(new ProbeStream { index = 0, codec_type = "video", codec_name = "h264" });
        movie.streams.Add(Audio(1, "eng"));
        movie.streams.AddRange(more);
        return movie;
    }

    private string Write(string relative, string text = "x")
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void A_backup_folder_inside_above_or_equal_to_a_library_is_refused()
    {
        Assert.NotNull(BackupPaths.OverlapProblem("/media/Movies/backups", new[] { "/media/Movies" }));
        Assert.NotNull(BackupPaths.OverlapProblem("/media", new[] { "/media/Movies/" }));
        Assert.NotNull(BackupPaths.OverlapProblem(@"\\nas\Emby\Movies", new[] { "//nas/Emby/Movies/" }));
        Assert.Null(BackupPaths.OverlapProblem("/media/Movies2", new[] { "/media/Movies" }));
        Assert.Null(BackupPaths.OverlapProblem("/backups", new[] { "/media/Movies" }));
        Assert.True(BackupPaths.IsInside("/media/Movies/backups/a.mkv", "/media/Movies/backups"));
        Assert.False(BackupPaths.IsInside("/media/Movies/backups2/a.mkv", "/media/Movies/backups"));
    }

    [Fact]
    public void New_folder_backups_go_in_their_own_subfolder_and_old_ones_are_still_read()
    {
        var folder = Path.Combine(_dir, "bak");
        var video = Write("lib/A/a.srt", "original");
        var legacy = BackupPaths.Legacy(video, BackupMode.BackupFolder, folder)!;
        Assert.Contains(Path.DirectorySeparatorChar + BackupPaths.PluginFolder + Path.DirectorySeparatorChar,
            BackupPaths.For(video, BackupMode.BackupFolder, folder));

        // A backup at the place before 1.6 stays this file's original.
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "true original");
        var temp = Write("lib/A/a.srt.audioremover-tmp", "new");
        var result = BackupManager.Replace(video, temp, BackupMode.BackupFolder, folder);
        Assert.True(result.Success, result.Message);
        Assert.Equal(legacy, result.BackupPath);
        Assert.Equal("true original", File.ReadAllText(legacy));
        Assert.False(File.Exists(BackupPaths.For(video, BackupMode.BackupFolder, folder)));
    }

    [Fact]
    public void An_unreachable_media_share_is_named_plainly()
    {
        var problem = RemoveAudioTask.Unreachable(new[] { "/mnt/nas/Movies/" }, _ => false);
        Assert.Contains("could not be reached", problem);
        Assert.Contains("/mnt/nas/Movies/", problem);
        Assert.Null(RemoveAudioTask.Unreachable(new[] { "/a/", "/b/" }, f => f == "/b/"));
        Assert.Null(RemoveAudioTask.Unreachable(Array.Empty<string>(), _ => false));
    }

    [Fact]
    public void Dolby_vision_lost_in_the_rewrite_is_caught()
    {
        var before = Movie(Audio(2, "fre"));
        before.streams[0].side_data_list = new List<ProbeSideData> { new ProbeSideData { side_data_type = "DOVI configuration record" } };
        var lost = Movie();
        var kept = Movie();
        kept.streams[0].side_data_list = new List<ProbeSideData> { new ProbeSideData { side_data_type = "DOVI configuration record" } };

        Assert.Contains("Dolby Vision", RemuxVerifier.CheckSideData(before, lost, new[] { 2 }));
        Assert.Null(RemuxVerifier.CheckSideData(before, kept, new[] { 2 }));
        var args = FfmpegArgs.Remux("/m/a.mp4", "/m/a.mp4.audioremover-tmp", "mp4", new[] { 2 });
        Assert.Contains("unofficial", args);
        Assert.Contains("-xerror", args);
    }

    [Fact]
    public void A_cover_turned_into_a_picture_track_or_a_junk_track_is_caught()
    {
        var before = Movie(Audio(2, "fre"));
        before.streams.Add(new ProbeStream { index = 3, codec_type = "video", codec_name = "mjpeg", disposition = new Dictionary<string, int> { ["attached_pic"] = 1 } });
        var good = Movie();
        good.streams.Add(new ProbeStream { index = 2, codec_type = "video", codec_name = "mjpeg", disposition = new Dictionary<string, int> { ["attached_pic"] = 1 } });
        var cover = Movie();
        cover.streams.Add(new ProbeStream { index = 2, codec_type = "video", codec_name = "mjpeg", disposition = new Dictionary<string, int> { ["attached_pic"] = 0 } });
        var junk = Movie();
        junk.streams.AddRange(good.streams.Skip(2));
        junk.streams.Add(new ProbeStream { index = 3, codec_type = "data", codec_name = "bin_data" });

        Assert.Null(RemuxVerifier.CheckTracks(before, good, new[] { 2 }));
        Assert.Contains("cover picture", RemuxVerifier.CheckTracks(before, cover, new[] { 2 }));
        Assert.Contains("data", RemuxVerifier.CheckTracks(before, junk, new[] { 2 }));
    }

    [Fact]
    public void Chapter_text_timecode_and_mkv_covers_are_left_out_of_the_copy()
    {
        var mp4 = Movie();
        mp4.streams.Add(new ProbeStream { index = 2, codec_type = "data", codec_name = "bin_data", codec_tag_string = "text" });
        mp4.streams.Add(new ProbeStream { index = 3, codec_type = "data", codec_name = "unknown", codec_tag_string = "tmcd" });
        Assert.Equal(new[] { 2, 3 }, FfmpegArgs.LeftOutOfCopy(mp4, "mp4"));
        Assert.Empty(FfmpegArgs.LeftOutOfCopy(mp4, "matroska"));

        var mkv = Movie();
        mkv.streams.Add(new ProbeStream { index = 2, codec_type = "video", codec_name = "mjpeg", disposition = new Dictionary<string, int> { ["attached_pic"] = 1 } });
        Assert.Equal(new[] { 2 }, FfmpegArgs.LeftOutOfCopy(mkv, "matroska"));

        var args = FfmpegArgs.Remux("/m/a.mkv", "/m/a.mkv.t", "matroska", new[] { 2 }, attach: new List<FfmpegArgs.Attachment>
        {
            new FfmpegArgs.Attachment { File = "/m/p.tmp", MimeType = "image/jpeg", Name = "cover.jpg", TypeIndex = 1 }
        });
        Assert.Contains("-attach", args);
        Assert.Contains("-metadata:s:t:1", args);
        Assert.Contains("-mpegts_m2ts_mode", FfmpegArgs.Remux("/m/a.m2ts", "/m/a.m2ts.audioremover-tmp", "mpegts", new int[0]));
        Assert.DoesNotContain("-mpegts_m2ts_mode", FfmpegArgs.Remux("/m/a.ts", "/m/a.ts.audioremover-tmp", "mpegts", new int[0]));
    }

    [Fact]
    public void A_new_file_whose_picture_stops_early_fails_unless_the_original_ends_alike()
    {
        Assert.Null(RemuxVerifier.CheckNewFileWhole(5400, true, 5399.5, () => null));
        Assert.Contains("stop before", RemuxVerifier.CheckNewFileWhole(5400, true, 3000, () => false));
        Assert.Null(RemuxVerifier.CheckNewFileWhole(5400, true, null, () => true));   // a kept subtitle runs on in both
        Assert.NotNull(RemuxVerifier.CheckNewFileWhole(5400, false, null, () => true));
        Assert.True(RemuxVerifier.SameTail(true, null, true, null));
        Assert.False(RemuxVerifier.SameTail(true, 5000, true, null));
        Assert.Null(RemuxVerifier.SameTail(false, 5000, true, 5000));
    }

    [Fact]
    public void A_restore_that_fails_leaves_no_copy_and_the_video_in_place()
    {
        var video = Write("lib/Film.mkv", "changed");
        var entry = new BackupEntry { OriginalPath = video, BackupPath = Path.Combine(_dir, "missing", "Film.mkv") };
        Assert.ThrowsAny<Exception>(() => BackupManager.Restore(entry));
        Assert.Equal("changed", File.ReadAllText(video));
        Assert.False(File.Exists(video + Leftovers.RestoreSuffix));

        var backup = Write("bak/Film.mkv", "original");
        BackupManager.Restore(new BackupEntry { OriginalPath = video, BackupPath = backup });
        Assert.Equal("original", File.ReadAllText(video));
        Assert.False(File.Exists(video + Leftovers.OldSuffix));
    }

    [Fact]
    public void A_backup_folder_without_its_marker_but_with_listed_backups_stops_the_run()
    {
        var folder = Path.Combine(_dir, "bak");
        Directory.CreateDirectory(folder);
        Assert.NotNull(BackupPaths.MarkerProblem(folder, listHasBackupsThere: true));
        Assert.Null(BackupPaths.MarkerProblem(folder, listHasBackupsThere: false));
        Assert.True(File.Exists(Path.Combine(folder, BackupPaths.MarkerName)));
        Assert.Null(BackupPaths.MarkerProblem(folder, listHasBackupsThere: true));
    }

    private static FileStamp St(long size, long ticks) => new FileStamp { Size = size, LastWriteTicksUtc = ticks };

    private static OtherPluginRecord Other(FileStamp result, List<FileStamp> from, string path = "/m/a.mkv", bool superseded = false, FileStamp backupFile = null) =>
        new OtherPluginRecord(new List<OtherPluginRecord.SavedBackup>
        {
            new OtherPluginRecord.SavedBackup { OriginalPath = path, BackupPath = "/m/other.bak", Result = result, StartedFrom = from, Superseded = superseded }
        }, _ => backupFile!);

    [Fact]
    public void A_file_changed_by_the_other_plugin_keeps_its_first_backup_and_a_new_copy_gets_its_own()
    {
        var big = 5L << 30;
        var ours = St(big, 10);
        var now = St(big - 7, 20);
        var state = new AudioRemoverState();
        state.Backups.Add(new BackupEntry { OriginalPath = "/m/a.mkv", BackupPath = "/m/a.bak", CreatedUtc = DateTime.UtcNow, Result = ours });
        BackupEntry Pick(FileStamp current, OtherPluginRecord other, out bool replaced) =>
            BackupLedger.OriginalOf(state, "/m/a.mkv", current, _ => true, out replaced, other);

        Assert.NotNull(Pick(now, Other(now, new List<FileStamp> { St(1, 1), ours }), out var replaced));
        Assert.False(replaced);
        // An older version of the other plugin: the backup it made is the file written here.
        Assert.NotNull(Pick(now, Other(now, null, backupFile: ours), out replaced));
        Assert.False(replaced);
        // Only the date was reset.
        Assert.NotNull(Pick(St(big, 99), null, out replaced));
        Assert.False(replaced);

        // New copies: not on the other list, made from another file there, or there under another path.
        foreach (var other in new[]
                 {
                     null, Other(St(3, 3), new List<FileStamp> { ours }), Other(now, new List<FileStamp> { St(4, 4) }),
                     Other(now, null, backupFile: St(4, 4)), Other(now, new List<FileStamp> { ours }, "/m/b.mkv"),
                     Other(now, new List<FileStamp> { ours }, superseded: true)
                 })
        {
            Assert.Null(Pick(now, other, out replaced));
            Assert.True(replaced);
        }
        // A small file of the same size can well be another one.
        state.Backups[0].Result = St(900, 1);
        Assert.Null(Pick(St(900, 2), null, out replaced));
    }

    [Fact]
    public void The_backup_notes_what_each_rewrite_started_from_and_the_other_record_is_read_from_its_file()
    {
        var state = new AudioRemoverState();
        var made = new BackupEntry { OriginalPath = "/m/a.mkv", BackupPath = "/m/a.bak" };
        BackupLedger.Record(state, "/m/a.mkv", new ReplaceResult { Success = true, NewBackup = made }, null, false, St(2, 2), new List<string>(), St(1, 1));
        BackupLedger.Record(state, "/m/a.mkv", new ReplaceResult { Success = true }, made, false, St(4, 4), new List<string>(), St(3, 3));
        Assert.Equal(new long[] { 1, 3 }, made.StartedFrom.Select(f => f.Size));

        var json = new TestJsonSerializer();
        json.SerializeToFile(state, Path.Combine(_dir, OtherPluginRecord.FileName));
        var other = new OtherPluginRecord(_dir, json);
        Assert.True(other.Wrote("/M/A.mkv", St(4, 4)));
        Assert.False(other.Wrote("/m/a.mkv", St(2, 2)));
        Assert.True(other.ChangedInPlace("/m/a.mkv", St(3, 3), St(4, 4)));
        Assert.False(new OtherPluginRecord(Path.Combine(_dir, "none"), json).Wrote("/m/a.mkv", St(4, 4)));
    }

    [Fact]
    public void MediaHealths_record_is_read_too_and_a_chain_is_followed()
    {
        var json = new TestJsonSerializer();
        void Note(string file, FileStamp from, FileStamp result) => json.SerializeToFile(new OtherPluginRecord.SavedState
        {
            Backups = new List<OtherPluginRecord.SavedBackup> { new() { OriginalPath = "/m/a.mkv", BackupPath = "/m/x.bak", Result = result, StartedFrom = new List<FileStamp> { from } } }
        }, Path.Combine(_dir, file));
        // AudioRemover wrote 1, MediaHealth made 2 of it, SubTools made 3 of that.
        Note(OtherPluginRecord.MediaHealthFileName, St(1, 1), St(2, 2));
        Note(OtherPluginRecord.FileName, St(2, 2), St(3, 3));
        var other = new OtherPluginRecord(_dir, json);
        Assert.True(other.ChangedInPlace("/m/a.mkv", St(1, 1), St(2, 2)));
        Assert.True(other.ChangedInPlace("/m/a.mkv", St(1, 1), St(3, 3)));
        Assert.False(other.ChangedInPlace("/m/a.mkv", St(1, 1), St(4, 4)));
        Assert.False(other.ChangedInPlace("/m/b.mkv", St(1, 1), St(3, 3)));
    }

    [Fact]
    public void A_removed_SubRemover_is_not_followed_whatever_it_left_behind()
    {
        Write(SubRemoverSettings.FileName, "{\"DownloadHashMatchedSubtitles\":true}");
        Assert.Null(SubRemoverSettings.Read(_dir, new TestJsonSerializer(), subRemoverLoaded: false));
        Assert.True(SubRemoverSettings.IsSubRemover("Emby.Subremover"));
        Assert.True(SubRemoverSettings.IsSubRemover("Emby.SubTools"));
        Assert.False(SubRemoverSettings.IsSubRemover("Emby.AudioRemover"));
    }

    [Fact]
    public void A_video_is_not_waited_for_longer_than_two_weeks()
    {
        var state = new AudioRemoverState();
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(state.KeepWaiting("/m/a.mkv", start));
        Assert.True(state.KeepWaiting("/M/a.mkv", start.AddDays(13)));
        Assert.False(state.KeepWaiting("/m/a.mkv", start.AddDays(14)));
    }

    [Fact]
    public void Skipped_and_waiting_videos_are_in_the_status_with_a_warning_and_listed_with_their_error()
    {
        var status = RunStatus.Describe(null, null, null, new RunSummary { FinishedUtc = DateTime.UtcNow, AlreadyDone = 5, GivenUp = 2, Later = 4, WaitingForSubTools = 3, LogFile = "x" });
        Assert.Contains("5 already fine, 0 failed, 2 skipped after failures", status.StatusText);
        Assert.Contains("4 left for a later run (3 waiting for SubTools)", status.StatusText);
        Assert.Equal(Emby.Web.GenericEdit.Elements.ItemStatus.Warning, status.Status);

        var state = new AudioRemoverState();
        for (var i = 0; i < 2; i++) state.RecordFailure("/m/a.mkv", St(1, 1), DateTime.UtcNow, "disk said no");
        state.RecordFailure("/m/once.mkv", St(1, 1), DateTime.UtcNow, "x");
        Assert.Contains("disk said no", Assert.Single(RunStatus.GivenUpLines(state.GivenUpVideos(_ => St(1, 1)))));
        Assert.Empty(state.GivenUpVideos(_ => St(2, 2)));
        Assert.Empty(state.GivenUpVideos(_ => null!));
    }

    [Fact]
    public void Keep_free_space_leaves_a_video_that_would_go_below_it()
    {
        const long gb = 1L << 30;
        Assert.Null(FreeSpace.Problem(10 * gb, 50 * gb, false, null, false, 0));
        Assert.Contains("kept free", FreeSpace.Problem(10 * gb, 50 * gb, false, null, false, 100 * gb));
        Assert.Null(FreeSpace.Problem(10 * gb, 200 * gb, false, null, false, 100 * gb));
        Assert.Equal(100, new PluginOptions().KeepFreeGb);
    }
}
