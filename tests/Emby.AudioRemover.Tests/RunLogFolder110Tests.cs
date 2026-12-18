using System.Text;
using Emby.AudioRemover.Core;
using Xunit;

namespace Emby.AudioRemover.Tests;

// Dec 2026 (1.1.0): run logs lived in Emby's log folder, whose own clean-up deleted them after 3 days although the plugin
// keeps them 30; and once they were gone nothing said which track a video lost or why a video kept failing.
public class RunLogFolder110Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ar-runlog-" + Guid.NewGuid().ToString("N"));

    public RunLogFolder110Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Run_logs_live_in_their_own_folder_under_plugin_configurations()
    {
        Assert.Equal(Path.Combine(_root, "AudioRemover-logs"), RunLog.FolderIn(_root));
    }

    [Fact]
    public void Old_run_logs_move_out_of_Embys_log_folder_and_other_logs_stay()
    {
        var embyLogs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(embyLogs);
        File.WriteAllText(Path.Combine(embyLogs, "audioremover-20261216-020000.txt"), "run");
        File.WriteAllText(Path.Combine(embyLogs, "audioremover-restore-20261201-120000.txt"), "restore");
        File.WriteAllText(Path.Combine(embyLogs, "embyserver.txt"), "emby");
        var target = RunLog.FolderIn(_root);

        Assert.Equal(2, RunLog.MoveOldLogs(embyLogs, target));

        Assert.True(File.Exists(Path.Combine(target, "audioremover-20261216-020000.txt")));
        Assert.True(File.Exists(Path.Combine(target, "audioremover-restore-20261201-120000.txt")));
        Assert.True(File.Exists(Path.Combine(embyLogs, "embyserver.txt")));
        Assert.False(File.Exists(Path.Combine(embyLogs, "audioremover-20261216-020000.txt")));
        Assert.Equal(0, RunLog.MoveOldLogs(embyLogs, target));
    }

    [Fact]
    public void A_log_already_in_the_new_folder_is_not_overwritten()
    {
        var embyLogs = Path.Combine(_root, "logs");
        var target = RunLog.FolderIn(_root);
        Directory.CreateDirectory(embyLogs);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(embyLogs, "audioremover-20261216-020000.txt"), "old copy");
        File.WriteAllText(Path.Combine(target, "audioremover-20261216-020000.txt"), "new copy");

        Assert.Equal(0, RunLog.MoveOldLogs(embyLogs, target));
        Assert.Equal("new copy", File.ReadAllText(Path.Combine(target, "audioremover-20261216-020000.txt")));
    }

    [Fact]
    public void Missing_old_folder_moves_nothing()
    {
        Assert.Equal(0, RunLog.MoveOldLogs(Path.Combine(_root, "nope"), RunLog.FolderIn(_root)));
        Assert.Equal(0, RunLog.MoveOldLogs(null, RunLog.FolderIn(_root)));
    }

    [Fact]
    public void Changes_history_is_kept_by_the_run_log_clean_up()
    {
        var dir = RunLog.FolderIn(_root);
        RunLog.AppendChange(dir, "changed \\\\nas\\TV\\Doctor Who S11E07.mkv\n    remove:  #2 eng ac3 5.1 audio-description", new DateTime(2026, 12, 13, 2, 5, 0));
        for (var i = 0; i < 40; i++)
            File.WriteAllText(Path.Combine(dir, $"audioremover-202611{(i % 28) + 1:00}-{i:000000}.txt"), "x");
        foreach (var f in Directory.GetFiles(dir)) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-100));

        RunLog.DeleteOldFiles(dir, "audioremover", 29, 30, 1999, DateTime.UtcNow);

        Assert.True(RunLog.HasChanges(dir));
        Assert.DoesNotContain(RunLog.ChangesFileName, RunLog.ListFiles(dir));
        var text = RunLog.ReadChanges(dir);
        Assert.StartsWith("2026-12-13 02:05:00 changed", text);
        Assert.Contains("audio-description", text);
    }

    [Fact]
    public void Changes_history_is_cut_to_its_newer_half_at_whole_entries()
    {
        var dir = RunLog.FolderIn(_root);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, RunLog.ChangesFileName);
        var sb = new StringBuilder();
        for (var i = 0; i < 100; i++)
            sb.Append($"2026-12-01 00:00:{i % 60:00} changed video{i}\n    keep:    #1 eng\n    remove:  #2 ita\n");
        File.WriteAllText(path, sb.ToString());

        RunLog.TrimChanges(path, 100);

        var lines = File.ReadAllLines(path);
        Assert.Contains("changed video", lines[0]);
        Assert.Contains("changed video99", lines[^3]);
        Assert.DoesNotContain(lines, l => l.EndsWith("changed video0"));
        Assert.True(lines.Length < 300 && lines.Length >= 148);
    }

    [Fact]
    public void No_changes_yet_reads_as_such()
    {
        Assert.False(RunLog.HasChanges(_root));
        Assert.Equal("No videos changed yet.", RunLog.ReadChanges(_root));
    }

    [Fact]
    public void A_failure_keeps_its_reason()
    {
        var state = new AudioRemoverState();
        var stamp = new FileStamp { Size = 1, LastWriteTicksUtc = 2 };
        state.RecordFailure("a.mkv", stamp, DateTime.UtcNow, "the new file failed verification (duration changed (7900.0s -> 7889.9s))");
        Assert.True(state.Failures.TryGetValue("a.mkv", out var record));
        Assert.Contains("duration changed", record.LastError);

        state.RecordFailure("a.mkv", stamp, DateTime.UtcNow, new string('x', 5000));
        Assert.True(record.LastError.Length < 1100);
        state.RecordFailure("a.mkv", stamp, DateTime.UtcNow);
        Assert.Null(record.LastError);
    }
}

// Godzilla: King of the Monsters (Dec 2026), measured on Brad's server: removing the Italian track that runs ~10 s past
// the rest shortened the file from 7912.970 s to 7903.104 s, which is right; but ffprobe gives the MKV's PGS subtitle the
// whole file's length as "duration", so the kept tracks seemed to run 7912.97 s and the good copy was rejected.
public class GodzillaLength110Tests
{
    private static ProbeStream S(int index, string type, string codec, string lang, string tagDuration, string duration = null, string title = null)
    {
        var tags = new Dictionary<string, string> { ["DURATION"] = tagDuration };
        if (lang != null) tags["language"] = lang;
        if (title != null) tags["title"] = title;
        return new ProbeStream { index = index, codec_type = type, codec_name = codec, duration = duration, tags = tags, disposition = new Dictionary<string, int>() };
    }

    private static ProbeResult Before() => new ProbeResult
    {
        format = new ProbeFormat { duration = "7912.970000" },
        streams =
        {
            S(0, "video", "hevc", null, "02:11:43.103000000"),
            S(1, "audio", "ac3", "eng", "02:11:43.104000000"),
            S(2, "subtitle", "hdmv_pgs_subtitle", "eng", "02:11:31.308000000", "7912.970000", "SDH"),
            S(3, "audio", "ac3", "ita", "02:11:52.970000000"),
        }
    };

    private static ProbeResult After() => new ProbeResult
    {
        format = new ProbeFormat { duration = "7903.104000" },
        streams =
        {
            S(0, "video", "hevc", null, "02:11:43.103000000"),
            S(1, "audio", "ac3", "eng", "02:11:43.104000000"),
            S(2, "subtitle", "hdmv_pgs_subtitle", "eng", "02:11:31.308000000", "7903.104000", "SDH"),
        }
    };

    [Fact]
    public void The_real_Godzilla_remux_is_accepted()
    {
        Assert.Equal(7903.104, RemuxVerifier.KeptLength(Before(), new[] { 3 })!.Value, 2);
        Assert.Null(RemuxVerifier.Verify(Before(), After(), 1, 16391756348, 15946898800, new[] { 3 }));
    }

    [Fact]
    public void A_Godzilla_copy_cut_short_is_still_rejected()
    {
        var after = After();
        after.format.duration = "7800.0";
        Assert.Contains("duration", RemuxVerifier.Verify(Before(), after, 1, 16391756348, 15446898800, new[] { 3 }));
    }

    [Fact]
    public void A_subtitle_with_only_ffprobes_duration_does_not_set_the_kept_length()
    {
        var before = Before();
        before.streams[2].tags.Remove("DURATION");
        Assert.Equal(7903.104, RemuxVerifier.KeptLength(before, new[] { 3 })!.Value, 2);
    }

    [Fact]
    public void A_failure_counted_before_110_no_longer_stops_the_video()
    {
        var stamp = new FileStamp { Size = 16391756348, LastWriteTicksUtc = 639319981515424671 };
        var state = new AudioRemoverState();
        const string path = @"\\192.168.10.18\Emby\Movies\Godzilla - King Of The Monsters (2019)\Godzilla - King Of The Monsters (2019).mkv";
        state.Failures[path] = new FailureRecord { Stamp = stamp, Count = 2, LastFailureUtc = new DateTime(2026, 12, 15, 11, 9, 0, DateTimeKind.Utc) };

        Assert.False(state.GaveUpOn(path, stamp, out _));
        Assert.Equal(1, state.RecordFailure(path, stamp, DateTime.UtcNow, "x"));
        Assert.Equal(2, state.RecordFailure(path, stamp, DateTime.UtcNow, "x"));
        Assert.True(state.GaveUpOn(path, stamp, out _));
    }

    [Fact]
    public void An_audio_description_track_named_only_by_its_title_says_so_in_the_notes_and_log()
    {
        var keep = S(1, "audio", "ac3", "eng", "00:48:50.835");
        var ad = S(2, "audio", "mp2", "eng", "00:48:50.835", title: "Audio Description");
        var plan = new AudioPlan();
        plan.Keep.Add(keep);
        plan.Remove.Add(ad);

        Assert.Equal("Removed 1 audio track: English audio description", BackupNotes.Describe(plan)[0]);
        Assert.Contains("audio-description \"Audio Description\"", ad.Describe());
    }
}
