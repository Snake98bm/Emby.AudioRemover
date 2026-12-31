using Emby.AudioRemover.Core;
using Emby.AudioRemover.ScheduledTasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;
using Xunit;

namespace Emby.AudioRemover.Tests;

// 1.3.1: originals left behind by a failed swap, settings files that can't be read, backups that may be the only copy.
public sealed class Fixes131Tests : IDisposable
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

    // ---- a swap that failed half-way

    [Fact]
    public void An_original_left_under_another_name_is_put_back_and_the_note_goes()
    {
        var bak = Write("A/Movie.mkv.audioremover.bak", "original");
        var video = Path.Combine(_dir, "A", "Movie.mkv");
        var state = new AudioRemoverState();
        Leftovers.NoteMissing(state, video, new ReplaceResult { OriginalAt = bak });

        Assert.Single(Leftovers.PutBackMissing(state));

        Assert.Equal("original", File.ReadAllText(video));
        Assert.False(File.Exists(bak));
        Assert.Empty(state.MissingOriginals);
    }

    [Fact]
    public void A_video_that_is_there_again_is_left_alone()
    {
        var bak = Write("A/Movie.mkv.audioremover.bak", "original");
        var video = Write("A/Movie.mkv", "a new copy");
        var state = new AudioRemoverState();
        state.MissingOriginals.Add(new MissingOriginal { Path = video, From = bak });

        Assert.Empty(Leftovers.PutBackMissing(state));

        Assert.Equal("a new copy", File.ReadAllText(video));
        Assert.True(File.Exists(bak));
        Assert.Empty(state.MissingOriginals);
    }

    [Fact]
    public void While_the_share_is_away_the_note_stays_and_survives_a_restart()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Mount"));   // empty: nothing mounted
        var video = Path.Combine(_dir, "Mount", "Movie.mkv");
        var state = new AudioRemoverState();
        state.MissingOriginals.Add(new MissingOriginal { Path = video, From = video + ".audioremover.bak" });
        Assert.Empty(Leftovers.PutBackMissing(state));

        var store = new StateStore(_dir, new TestJsonSerializer());
        store.Save(state);
        Assert.Equal(video, Assert.Single(store.Load().MissingOriginals).Path);
    }

    // ---- settings files

    private OptionsStore Settings() => new(_dir, "AudioRemover", new TestJsonSerializer(), new NullLogger());

    [Fact]
    public void A_damaged_settings_file_falls_back_to_the_save_before_it()
    {
        var store = Settings();
        store.Save(new PluginOptions { KeepLanguages = "eng" });
        store.Save(new PluginOptions { KeepLanguages = "eng,spa" });
        store.Save(new PluginOptions { KeepLanguages = "eng,spa,fre" });
        File.WriteAllText(store.FilePath, "{ \"KeepLang");

        var after = Settings();
        Assert.Equal("eng,spa", after.Get().KeepLanguages);
        Assert.Contains("damaged", after.Problem);
        Assert.True(File.Exists(store.FilePath + ".unreadable"));

        // Saving puts it right, and the good copy isn't replaced by the damaged file.
        after.Save(after.GetCopy());
        Assert.Null(after.Problem);
        Assert.Null(Settings().Problem);
        Assert.Contains("eng,spa", File.ReadAllText(store.FilePath + ".previous"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public void An_empty_settings_file_counts_as_damaged(string content)
    {
        File.WriteAllText(Path.Combine(_dir, "AudioRemover.json"), content);
        var store = Settings();
        Assert.Equal(new PluginOptions().KeepLanguages, store.Get().KeepLanguages);
        Assert.Contains("damaged", store.Problem);
    }

    [Fact]
    public void A_settings_file_that_cannot_be_opened_is_never_saved_over_nor_used_for_a_run()
    {
        // A folder where the file should be can't be opened as a file, but File.Exists says no; so a locked file instead.
        var file = Write("s.json", "real");
        var locked = true;
        var settings = new SettingsFile<string>(file, s => new StreamReader(s).ReadToEnd(), (t, s) => { using var w = new StreamWriter(s, leaveOpen: true); w.Write(t); }) { WaitMs = 1 };
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(settings.Load());
            Assert.True(settings.Blocked);
            Assert.Throws<IOException>(() => settings.Save("defaults"));
        }
        locked = false;
        Thread.Sleep(60);
        Assert.Equal("real", settings.Load());
        Assert.False(settings.Blocked || locked);
    }

    [Fact]
    public void A_first_start_has_no_problem()
    {
        var store = Settings();
        store.Get();
        Assert.Null(store.Problem);
        store.Save(store.GetCopy());
        Assert.Null(store.Problem);
    }

    // ---- backups that may be the only copy

    [Fact]
    public void A_moved_backup_of_a_listed_video_is_marked()
    {
        Write("New/Movie.mkv", "video");
        Write("New/Movie.mkv.audioremover.bak", "original");
        Write("Other/Film.mkv", "video");
        Write("Other/Film.mkv.audioremover.bak", "left behind");
        var renamed = Write("Renamed/Better Name.mkv.audioremover.bak", "renamed original");
        Write("Renamed/Better Name.mkv", "video");
        var entries = new[]
        {
            new BackupEntry { OriginalPath = Path.Combine(_dir, "Old", "Movie.mkv"), BackupPath = Path.Combine(_dir, "Old", "Movie.mkv.audioremover.bak") },
            new BackupEntry
            {
                OriginalPath = Path.Combine(_dir, "Renamed", "Name.mkv"), BackupPath = Path.Combine(_dir, "Renamed", "Name.mkv.audioremover.bak"),
                StartedFrom = new List<FileStamp> { FileStamp.Of(renamed) }
            }
        };

        var found = BackupCleanup.FindOrphans(new[] { _dir }, entries.Select(e => e.BackupPath), out _, entries: entries);

        Assert.Equal(new[] { "Better Name.mkv.audioremover.bak", "Movie.mkv.audioremover.bak" },
            found.Where(o => o.MayBeListed).Select(o => Path.GetFileName(o.Path)).OrderBy(n => n));
        Assert.Equal("Film.mkv.audioremover.bak", Path.GetFileName(Assert.Single(found, o => !o.MayBeListed).Path));

        var files = new Plugin.CleanupPlan { Orphans = found }.Files();
        Assert.Equal(2, files.Count(f => f.Delete && f.Unticked));
        Assert.Equal(1, files.Count(f => f.Delete && !f.Unticked));
    }

    [Fact]
    public void An_old_backup_whose_video_is_missing_is_listed_but_not_ticked()
    {
        var old = new BackupEntry { OriginalPath = Path.Combine(_dir, "Gone.mkv"), BackupPath = Path.Combine(_dir, "Gone.mkv.audioremover.bak"), CreatedUtc = new DateTime(2026, 12, 1) };
        Assert.True(RemoveAudioTask.MayBeOnlyCopy(old));
        Assert.False(RemoveAudioTask.MayBeOnlyCopy(new BackupEntry { OriginalPath = Write("There.mkv"), BackupPath = "x" }));

        var file = Assert.Single(new Plugin.CleanupPlan { Old = { old }, OnlyCopy = { old } }.Files());
        Assert.True(file.Unticked);
        Assert.Contains("only copy", file.Why);
    }

    // ---- small things

    [Fact]
    public void A_damaged_suggestions_file_goes_on_from_the_save_before_it()
    {
        var store = new SuggestionStore(_dir, new TestJsonSerializer());
        store.Update(d => d.Dismissed.Add("one"));
        store.Update(d => d.Dismissed.Add("two"));
        File.WriteAllText(Path.Combine(_dir, "Emby.AudioRemover.suggestions.json"), "{ \"Dism");
        Assert.Equal(new[] { "one" }, new SuggestionStore(_dir, new TestJsonSerializer()).Read().Dismissed);
    }

    [Fact]
    public void A_tag_in_brackets_is_one_entry_with_its_comma()
    {
        var cleaner = new TitleCleaner("[Group, 1080p]\n[A1], [B2]\nfoo, bar");
        Assert.Equal(5, cleaner.EntryCount);
        Assert.Equal("English", cleaner.Clean("English [Group, 1080p]"));
        Assert.Equal("Group talk, 1080p", cleaner.Clean("Group talk, 1080p"));
        Assert.Equal("English", cleaner.Clean("English, foo"));
        Assert.Equal("Surround", cleaner.Clean("[B2] Surround"));
    }

    [Fact]
    public void The_changes_list_is_written_and_read_the_same_in_any_language()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fi-FI");
            RunLog.AppendChange(_dir, "changed /m/New.mkv", new DateTime(2026, 12, 31, 14, 5, 9));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
        var text = File.ReadAllText(Path.Combine(_dir, RunLog.ChangesFileName));
        Assert.StartsWith("2026-12-31 14:05:09 changed", text);

        // What 1.3.0 wrote there is still read.
        var videos = ChangesHistory.Parse(text + "2026-12-30 08.01.02 changed /m/Old.mkv\n    remove:  #1 fre ac3 5.1\n");
        Assert.Equal(new[] { "/m/New.mkv", "/m/Old.mkv" }, videos.Select(v => v.Path));
        Assert.Equal(new DateTime(2026, 12, 30, 8, 1, 2), videos[1].When);
    }

    [Fact]
    public void A_changes_list_without_a_recognised_entry_is_not_emptied()
    {
        var path = Write("list.txt", string.Join("\n", Enumerable.Repeat("no date here", 100)));
        RunLog.TrimChanges(path, 10);
        Assert.Equal(100, File.ReadAllLines(path).Length);
    }

    [Fact]
    public void Logs_need_an_admin()
    {
        Assert.Empty(typeof(GetAudioRemoverLog).GetCustomAttributes(typeof(UnauthenticatedAttribute), true));
        Assert.Equal("Admin", Assert.IsType<AuthenticatedAttribute>(Assert.Single(typeof(GetAudioRemoverLog).GetCustomAttributes(typeof(AuthenticatedAttribute), true))).Roles);
    }
}
