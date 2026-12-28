using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Emby.AudioRemover.Core;
using Xunit;

namespace Emby.AudioRemover.Tests;

public class ShareWatchTests
{
    private const string Movies = @"\\nas\Movies\";
    private const string Shows = @"\\nas\Shows\";
    private const string Local = @"D:\Movies\";
    private readonly List<string> _said = new();
    private readonly HashSet<string> _down = new();

    private ShareWatch Watch() => new(new[] { Movies, Shows, Local }, _said.Add, f => !_down.Contains(f));

    [Fact]
    public void A_share_that_goes_away_is_said_once_and_its_videos_are_left()
    {
        var watch = Watch();
        Assert.False(watch.FailedByShare(Movies + "a.mkv"));
        Assert.Null(watch.Problem);

        _down.Add(Movies);
        _down.Add(Shows);
        Assert.True(watch.FailedByShare(Movies + "b.mkv", new IOException("The network path was not found.")));
        for (var i = 0; i < 6000; i++) Assert.True(watch.IsAway(Shows + i + ".mkv"));
        Assert.True(watch.FailedByShare(Movies + "c.mkv"));

        var line = Assert.Single(_said);
        Assert.Contains(Movies, line);
        Assert.Contains(Shows, line);
        Assert.DoesNotContain(Local, line);
        Assert.False(watch.IsAway(Local + "a.mkv"));
        Assert.False(watch.CanReach(Movies + "d.mkv"));
    }

    [Fact]
    public void A_folder_answered_from_the_cache_is_away_after_a_few_unreachable_files_in_a_row()
    {
        var watch = Watch();
        var error = new IOException("The network path was not found.");
        for (var i = 1; i < ShareWatch.UnreachableInARow; i++) Assert.False(watch.FailedByShare(Movies + i + ".mkv", error));
        Assert.True(watch.FailedByShare(Movies + "last.mkv", error));
        Assert.False(watch.IsAway(Shows + "a.mkv"));
        Assert.Single(_said);
    }

    [Fact]
    public void Failures_that_are_about_the_video_never_count_as_a_share_that_went_away()
    {
        var watch = Watch();
        for (var i = 0; i < 50; i++)
        {
            Assert.False(watch.FailedByShare(Movies + i + ".mkv"));
            Assert.False(watch.FailedByShare(Movies + i + ".mkv", new FileNotFoundException()));
            Assert.False(watch.FailedByShare(Movies + i + ".mkv", new DirectoryNotFoundException()));
            Assert.False(watch.FailedByShare(Movies + i + ".mkv", new InvalidOperationException()));
        }
        // Unreachable now and then, with videos that work between them.
        for (var i = 0; i < 50; i++)
        {
            Assert.False(watch.FailedByShare(Movies + i + ".mkv", new IOException("busy")));
            watch.Worked(Movies + "ok.mkv");
        }
        Assert.False(watch.FailedByShare(@"E:\elsewhere\a.mkv", new IOException("x")));
        Assert.Empty(_said);
    }

    [Fact]
    public void Real_folders_a_deleted_video_isnt_a_share_problem_but_an_emptied_mount_is()
    {
        var dir = Directory.CreateTempSubdirectory("sharewatch").FullName + Path.DirectorySeparatorChar;
        try
        {
            File.WriteAllText(dir + "a.mkv", "x");
            var watch = new ShareWatch(new[] { dir }, _said.Add);
            Assert.True(watch.CanReach(dir + "a.mkv"));
            Assert.True(watch.CanReach(dir + "deleted.mkv"));
            File.Delete(dir + "a.mkv");
            Assert.False(watch.CanReach(dir + "a.mkv"));
            Assert.Single(_said);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_status_says_the_run_stopped_early()
    {
        var run = new RunSummary { FinishedUtc = DateTime.UtcNow, StoppedEarly = true, Changed = 3, Problem = "the library folder X could not be reached any more", LogFile = "l.txt" };
        var text = RunStatus.Describe(MediaBrowser.Model.Tasks.TaskState.Idle, null, null, run).StatusText;
        Assert.StartsWith("Last run stopped early at", text);
        Assert.Contains("3 changed before that", text);
    }
}
