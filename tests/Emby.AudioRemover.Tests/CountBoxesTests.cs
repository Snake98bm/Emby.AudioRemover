using Emby.AudioRemover.Core;
using Xunit;

namespace Emby.AudioRemover.Tests;

// The boxes above the tabs (movies and episodes changed, tracks removed, checked, left to check) and the lists they open.
public class CountBoxesTests
{
    private const string Kong = @"\\nas\Movies\Kong (2005)\Kong (2005).mkv";
    private const string Who7 = @"\\nas\TV\Doctor Who (2005)\Season 11\Doctor Who (2005) - S11E07.mkv";
    private const string Who9 = @"\\nas\TV\Doctor Who (2005)\Season 11\Doctor Who (2005) - S11E09.mkv";

    // Written by the code that writes the real file, so a change to its format shows up here.
    private static string Entry(string date, string path, AudioPlan plan) =>
        date + " changed " + MediaProcessor.DescribePlan(path, plan, false).Substring("AudioRemover ".Length) + "\n    backup:  " + path + ".audioremover.bak\r\n";

    private static AudioPlan Plan(params ProbeStream[] remove)
    {
        var plan = new AudioPlan();
        plan.Keep.Add(TestData.Audio(1, "eng"));
        plan.Remove.AddRange(remove);
        return plan;
    }

    private static List<ChangedVideo> History() => ChangesHistory.Parse(
        Entry("2026-12-18 02:05:00", Kong, Plan(TestData.Audio(2, "ita", title: "Stereo, 2.0"), TestData.Audio(3, "fre"), TestData.Audio(4, "fre"))) +
        Entry("2026-12-19 02:05:00", Who7, Plan(TestData.Audio(2, "eng", description: true, title: "Audio Description"))) +
        Entry("2026-12-20 02:05:00", Who9, Plan(TestData.Audio(2, "ita"), TestData.Audio(3, "eng", title: "Director's comments"))) +
        Entry("2026-12-21 02:05:00", Kong, Plan(TestData.Audio(2, "ger"))));

    private static CountBoxes.Video Movie(string path) => new CountBoxes.Video { Path = path };
    private static CountBoxes.Video Episode(string path, string show) => new CountBoxes.Video { Path = path, IsEpisode = true, Show = show };

    private static AudioRemoverState Done(params string[] paths)
    {
        var state = new AudioRemoverState();
        foreach (var p in paths) state.Processed[p] = new FileStamp { Size = 1 };
        return state;
    }

    [Fact]
    public void The_changes_list_is_read_back_with_each_video_once()
    {
        var videos = History();

        Assert.Equal(new[] { Kong, Who9, Who7 }, videos.Select(v => v.Path));
        Assert.Equal("Removed French (2), German, Italian", videos[0].Describe());
        Assert.Equal(new DateTime(2026, 12, 21, 2, 5, 0), videos[0].When);
        Assert.Equal("Removed English commentary, Italian", videos[1].Describe());
        Assert.Equal("Removed English audio description", videos[2].Describe());
    }

    [Fact]
    public void Nothing_changed_yet_or_other_text_gives_no_videos()
    {
        Assert.Empty(ChangesHistory.Parse("No videos changed yet."));
        Assert.Empty(ChangesHistory.Parse(null));
        Assert.Empty(ChangesHistory.Parse("2026-12-18 02:05:00 something else\n    remove:  #2 ita ac3"));
    }

    [Fact]
    public void A_rewrite_without_a_removed_track_says_what_it_did()
    {
        var video = ChangesHistory.Parse("2026-12-18 02:05:00 changed /m/A.mkv\n    keep:    #1 eng ac3\n    remove:  none\n    default: #1 eng ac3\n    titles:  1 cleaned: \"x\" -> none\n")[0];
        Assert.Empty(video.Removed);
        Assert.Equal("Default audio changed; names cleaned", video.Describe());
    }

    [Fact]
    public void The_numbers_count_movies_episodes_shows_tracks_and_languages()
    {
        var library = new List<CountBoxes.Video> { Movie(Kong), Episode(Who7, "Doctor Who"), Movie(@"\\nas\Movies\New.mkv") };
        var counts = new CountBoxes(History(), library, Done(Kong, Who7), false).Counts();

        Assert.Equal(1, counts.Movies);
        Assert.Equal(2, counts.Episodes);   // Who9 is no longer in Emby: known by its name
        Assert.Equal(7, counts.TracksRemoved);
        Assert.Equal(3, counts.LanguagesRemoved);   // English stayed: only its commentary and description went
        Assert.Equal(2, counts.Checked);
        Assert.Equal(1, counts.Left);
        Assert.Equal("18 Dec 2026", counts.Since);
    }

    [Fact]
    public void Shows_are_counted_once_by_Embys_name_or_by_the_folder_above_the_season()
    {
        Assert.Equal(1, new CountBoxes(History(), new List<CountBoxes.Video>(), new AudioRemoverState(), false).Counts().Shows);
        var known = new List<CountBoxes.Video> { Episode(Who7, "Doctor Who"), Episode(Who9, "Doctor Who") };
        Assert.Equal(1, new CountBoxes(History(), known, new AudioRemoverState(), false).Counts().Shows);
    }

    [Fact]
    public void Each_list_has_as_many_rows_as_its_box_says()
    {
        var library = new List<CountBoxes.Video> { Movie(Kong), Episode(Who7, "Doctor Who"), Movie(@"\\nas\Movies\New.mkv") };
        var boxes = new CountBoxes(History(), library, Done(Kong, Who7), false);
        var counts = boxes.Counts();

        Assert.Equal(counts.Movies, boxes.List(CountBoxes.Movies, null).Items.Count);
        Assert.Equal(counts.Episodes, boxes.List(CountBoxes.Episodes, null).Items.Count);
        Assert.Equal(counts.Checked, boxes.List(CountBoxes.Checked, null).Items.Count);
        Assert.Equal(counts.Left, boxes.List(CountBoxes.Left, null).Items.Count);
        Assert.Contains("Italian (2)", boxes.List(CountBoxes.Tracks, null).Note);

        var row = boxes.List(CountBoxes.Movies, null).Items[0];
        Assert.Equal("Kong (2005).mkv", row.File);
        Assert.Equal(@"\\nas\Movies\Kong (2005)", row.Folder);
        Assert.Equal("21 Dec 02:05", row.When);
    }

    [Fact]
    public void The_search_looks_in_names_and_languages_past_the_rows_shown()
    {
        var library = Enumerable.Range(0, 1500).Select(i => Movie($"/m/Film {i:0000}.mkv")).ToList();
        var boxes = new CountBoxes(History(), library, new AudioRemoverState(), false);

        var all = boxes.List(CountBoxes.Left, "");
        Assert.Equal(CountBoxes.Most, all.Items.Count);
        Assert.Contains("The first 1,000 are shown", all.Note);
        Assert.Equal("Film 1499.mkv", Assert.Single(boxes.List(CountBoxes.Left, "film 1499").Items).File);
        Assert.Equal("Kong (2005).mkv", Assert.Single(boxes.List(CountBoxes.Tracks, "german").Items).File);
    }

    [Fact]
    public void Left_to_check_says_why()
    {
        var state = Done();
        state.RecordFailure("/m/Twice.mkv", new FileStamp { Size = 1 }, DateTime.UtcNow, "disk error");
        state.RecordFailure("/m/Twice.mkv", new FileStamp { Size = 1 }, DateTime.UtcNow, "disk error");
        state.RecordFailure("/m/Once.mkv", new FileStamp { Size = 1 }, DateTime.UtcNow, "disk error");
        state.WaitingSince["/m/Wait.mkv"] = DateTime.UtcNow;
        var library = new[] { "/m/New.mkv", "/m/Once.mkv", "/m/Twice.mkv", "/m/Wait.mkv" }.Select(Movie).ToList();
        var boxes = new CountBoxes(new List<ChangedVideo>(), library, state, false);

        Assert.Equal(1, boxes.Counts().LeftFailed);
        var why = boxes.List(CountBoxes.Left, null).Items.Select(i => i.Detail).ToList();
        Assert.Equal("Not checked yet", why[0]);
        Assert.Equal("Failed, tried again in the next run: disk error", why[1]);
        Assert.StartsWith("Skipped until the file changes, it failed 2 times: disk error", why[2]);
        Assert.StartsWith("Waiting for SubTools", why[3]);
    }

    [Fact]
    public void A_settings_change_leaves_every_video_to_check_but_restored_ones_stay()
    {
        var state = Done("/m/A.mkv");
        state.SettingsSignature = "old";
        state.MarkRestored("/m/B.mkv");
        var library = new[] { "/m/A.mkv", "/m/B.mkv" }.Select(Movie).ToList();

        var counts = new CountBoxes(new List<ChangedVideo>(), library, state.PreviewFor("new", false), false).Counts();
        Assert.Equal(1, counts.Left);
        Assert.Equal(1, counts.Checked);
        Assert.Null(counts.Since);
    }
}
