using Emby.AudioRemover.Core;
using Xunit;

namespace Emby.AudioRemover.Tests;

public class BackupNotesTests
{
    private static ProbeStream Audio(int index, string language) => new()
    {
        index = index, codec_type = "audio", codec_name = "ac3",
        tags = new Dictionary<string, string> { ["language"] = language },
        disposition = new Dictionary<string, int>()
    };

    [Fact]
    public void Notes_say_what_was_removed_and_what_else_changed()
    {
        var plan = new AudioPlan();
        plan.Keep.Add(Audio(1, "eng"));
        plan.Remove.Add(Audio(2, "fre"));
        plan.Remove.Add(Audio(3, "spa"));
        plan.Remove.Add(Audio(4, "spa"));
        plan.NewDefault = plan.Keep[0];
        plan.LanguageChanges[1] = "eng";

        var notes = BackupNotes.Describe(plan);

        Assert.Equal(2, notes.Count);
        Assert.StartsWith("Removed 3 audio tracks: ", notes[0]);
        Assert.Contains("(2)", notes[0]);
        Assert.StartsWith("Default now ", notes[1]);
        Assert.Contains("language written into 1 track", notes[1]);
    }

    [Fact]
    public void Reasons_filter_and_count_from_the_notes()
    {
        var removed = new BackupEntry { OriginalPath = "a.mkv", Changes = new List<string> { "Removed 1 audio track: French" } };
        var titles = new BackupEntry { OriginalPath = "b.mkv", Changes = new List<string> { "Default now English · 2 titles cleaned" } };
        var old = new BackupEntry { OriginalPath = "c.mkv" };
        var all = new[] { removed, titles, old };

        Assert.Equal(new[] { "tracks" }, BackupReasons.Of(removed));
        Assert.Equal(new[] { "default", "titles" }, BackupReasons.Of(titles));
        Assert.Equal(new[] { BackupReasons.UnrecordedValue }, BackupReasons.Of(old));
        Assert.Equal(new[] { titles }, BackupReasons.Filter(all, "titles"));
        Assert.Equal(all, BackupReasons.Filter(all, "any"));
        Assert.Equal(new[] { "tracks", "default", "titles", BackupReasons.UnrecordedValue }, BackupReasons.Counts(all).Select(c => c.Value));
    }
}
