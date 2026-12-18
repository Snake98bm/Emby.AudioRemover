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
