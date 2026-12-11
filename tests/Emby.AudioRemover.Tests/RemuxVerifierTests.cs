using Emby.AudioRemover.Core;
using Xunit;
using static Emby.AudioRemover.Tests.TestData;

namespace Emby.AudioRemover.Tests;

public class RemuxVerifierTests
{
    private static readonly ProbeResult Before = Movie(Audio(1, "eng"), Audio(2, "fre"));

    [Fact]
    public void Accepts_a_correct_remux()
    {
        Assert.Null(RemuxVerifier.Verify(Before, Movie(Audio(1, "eng")), 1, 1000, 600));
    }

    [Fact]
    public void Rejects_the_wrong_audio_count()
    {
        Assert.Contains("audio", RemuxVerifier.Verify(Before, Movie(Audio(1, "eng"), Audio(2, "fre")), 1, 1000, 990));
        Assert.Contains("audio", RemuxVerifier.Verify(Before, Movie(), 1, 1000, 990));
    }

    [Fact]
    public void Never_accepts_a_file_without_audio()
    {
        Assert.Contains("no audio", RemuxVerifier.Verify(Before, Movie(), 2, 1000, 990));
    }

    [Fact]
    public void Rejects_a_lost_subtitle()
    {
        var after = Movie(Audio(1, "eng"));
        after.streams.RemoveAll(s => s.codec_type == "subtitle");
        Assert.Contains("subtitle", RemuxVerifier.Verify(Before, after, 1, 1000, 600));
    }

    [Fact]
    public void Rejects_a_truncated_file()
    {
        var after = Movie(Audio(1, "eng"));
        after.format.duration = "2700";
        Assert.Contains("duration", RemuxVerifier.Verify(Before, after, 1, 1000, 600));
        Assert.Contains("size", RemuxVerifier.Verify(Before, Movie(Audio(1, "eng")), 1, 1000, 90));
    }

    [Fact]
    public void Rejects_an_empty_probe()
    {
        Assert.NotNull(RemuxVerifier.Verify(Before, new ProbeResult(), 1, 1000, 990));
        Assert.NotNull(RemuxVerifier.Verify(Before, null, 1, 1000, 990));
    }

    [Fact]
    public void Checks_that_only_the_new_default_audio_is_flagged()
    {
        Assert.Null(RemuxVerifier.CheckDefault(Movie(Audio(1, "eng"), Audio(2, "eng", isDefault: true)), 1));
        Assert.Equal("expected only audio track 2 (#2) to be default but found none", RemuxVerifier.CheckDefault(Movie(Audio(1, "eng"), Audio(2, "eng")), 1));
        Assert.Equal("expected only audio track 2 (#2) to be default but found #1, #2",
            RemuxVerifier.CheckDefault(Movie(Audio(1, "eng", isDefault: true), Audio(2, "eng", isDefault: true)), 1));
        Assert.NotNull(RemuxVerifier.CheckDefault(Movie(Audio(1, "eng", isDefault: true)), 3));
    }

    // Where the Wild Things Are (Dec 2026): cover art stored between the two audio tracks; the muxer writes it last,
    // so the 5.1 track moved from #3 to #2 and the old check (by stream number) rejected a good file every night.
    [Fact]
    public void Finds_the_default_by_audio_order_when_cover_art_moves()
    {
        var before = new ProbeResult { format = new ProbeFormat { duration = "5400" } };
        before.streams.Add(new ProbeStream { index = 0, codec_type = "video", codec_name = "h264" });
        before.streams.Add(Audio(1, "eng", channels: 2, isDefault: true));
        before.streams.Add(new ProbeStream { index = 2, codec_type = "attachment", codec_name = "mjpeg" });
        before.streams.Add(Audio(3, "eng", channels: 6));

        var after = new ProbeResult { format = new ProbeFormat { duration = "5400" } };
        after.streams.Add(new ProbeStream { index = 0, codec_type = "video", codec_name = "h264" });
        after.streams.Add(Audio(1, "eng", channels: 2));
        after.streams.Add(Audio(2, "eng", channels: 6, isDefault: true));
        after.streams.Add(new ProbeStream { index = 3, codec_type = "attachment", codec_name = "mjpeg" });

        var position = RemuxVerifier.AudioPosition(before, 3, new int[0]);
        Assert.Equal(1, position);
        Assert.Null(RemuxVerifier.CheckDefault(after, position));
        Assert.NotNull(RemuxVerifier.CheckDefault(after, 0));
    }

    [Fact]
    public void Audio_position_skips_removed_tracks()
    {
        var before = Movie(Audio(1, "fre"), Audio(2, "eng"), Audio(3, "eng"));
        Assert.Equal(1, RemuxVerifier.AudioPosition(before, 3, new[] { 1 }));
        Assert.Equal(0, RemuxVerifier.AudioPosition(before, 2, new[] { 1 }));
    }

    private static ProbeResult WithLengths(double file, double video, params (int index, string lang, double seconds)[] audio)
    {
        var result = Movie(audio.Select(a => Audio(a.index, a.lang)).ToArray());
        result.format.duration = file.ToString(System.Globalization.CultureInfo.InvariantCulture);
        result.streams[0].tags = new Dictionary<string, string> { ["DURATION"] = Clock(video) };
        foreach (var a in audio) result.streams.Single(s => s.index == a.index).tags["DURATION-eng"] = Clock(a.seconds);
        return result;
    }

    private static string Clock(double seconds) => TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\.fffffff") + "00";

    // Godzilla: King of the Monsters / The Bourne Identity (Dec 2026): the Italian track runs ~10 s past the picture.
    [Fact]
    public void Accepts_a_shorter_file_when_the_removed_track_ran_past_the_rest()
    {
        var before = WithLengths(7930.0, 7920.1, (1, "eng", 7920.0), (2, "ita", 7930.0));
        var after = Movie(Audio(1, "eng"));
        after.format.duration = "7920.1";
        Assert.Null(RemuxVerifier.Verify(before, after, 1, 1000, 900, new[] { 2 }));
        // Without knowing what was removed, it is still rejected as before.
        Assert.Contains("duration", RemuxVerifier.Verify(before, after, 1, 1000, 900));
    }

    [Fact]
    public void Still_rejects_a_cut_short_file_when_a_track_was_removed()
    {
        var before = WithLengths(7930.0, 7920.1, (1, "eng", 7920.0), (2, "ita", 7930.0));
        var after = Movie(Audio(1, "eng"));
        after.format.duration = "7000";
        Assert.Contains("duration", RemuxVerifier.Verify(before, after, 1, 1000, 900, new[] { 2 }));
        // Longer than the original is never explained by removing a track.
        after.format.duration = "7940";
        Assert.Contains("duration", RemuxVerifier.Verify(before, after, 1, 1000, 900, new[] { 2 }));
    }

    [Fact]
    public void Rejects_when_a_kept_track_has_no_known_length()
    {
        var before = WithLengths(7930.0, 7920.1, (1, "eng", 7920.0), (2, "ita", 7930.0));
        before.streams[1].tags.Remove("DURATION-eng");
        var after = Movie(Audio(1, "eng"));
        after.format.duration = "7920.1";
        Assert.Contains("duration", RemuxVerifier.Verify(before, after, 1, 1000, 900, new[] { 2 }));
    }

    [Fact]
    public void Reads_stream_lengths_from_ffprobe_or_mkv_tags()
    {
        Assert.Equal(12.5, new ProbeStream { duration = "12.500000" }.DurationSeconds);
        Assert.Equal(7920.123, new ProbeStream { tags = new Dictionary<string, string> { ["DURATION"] = "02:12:00.123000000" } }.DurationSeconds!.Value, 3);
        Assert.Equal(61.0, new ProbeStream { tags = new Dictionary<string, string> { ["DURATION-eng"] = "00:01:01.000000000" } }.DurationSeconds);
        Assert.Null(new ProbeStream().DurationSeconds);
        Assert.Null(new ProbeStream { tags = new Dictionary<string, string> { ["DURATION"] = "junk" } }.DurationSeconds);
    }
}
