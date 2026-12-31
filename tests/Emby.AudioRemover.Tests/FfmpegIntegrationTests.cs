using Emby.AudioRemover.Core;
using Xunit;

namespace Emby.AudioRemover.Tests;

// Runs real ffmpeg on a tiny generated video. Uses Emby's ffmpeg copied into tools/ffmpeg (or the folder in
// the AUDIOREMOVER_FFMPEG_DIR environment variable); skipped when it isn't there.
public sealed class FfmpegIntegrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("audioremover-ffmpeg-").FullName;
    private readonly FfmpegRunner _runner;

    public FfmpegIntegrationTests()
    {
        var folder = FindFfmpegFolder();
        if (folder == null) return;
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        _runner = new FfmpegRunner(() => Path.Combine(folder, "ffmpeg" + exe), () => Path.Combine(folder, "ffprobe" + exe));
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static string FindFfmpegFolder()
    {
        var exe = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var fromEnv = Environment.GetEnvironmentVariable("AUDIOREMOVER_FFMPEG_DIR");
        if (!string.IsNullOrEmpty(fromEnv) && File.Exists(Path.Combine(fromEnv, exe))) return fromEnv;

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "ffmpeg");
            if (File.Exists(Path.Combine(candidate, exe))) return candidate;
        }
        return null;
    }

    private void RequireFfmpeg()
    {
        if (_runner == null && Environment.GetEnvironmentVariable("AUDIOREMOVER_NEED_FFMPEG") == "1") Assert.Fail("ffmpeg is needed here and wasn't found");
        if (_runner == null) Assert.Skip("Emby's ffmpeg not found in tools/ffmpeg (or AUDIOREMOVER_FFMPEG_DIR)");
    }

    // whisper.cpp with the base model, laid out as AudioRemover downloads it: tools/whisper/Release (or AUDIOREMOVER_WHISPER_DIR).
    private static string FindWhisperFolder()
    {
        var exe = OperatingSystem.IsWindows() ? "whisper-cli.exe" : "whisper-cli";
        bool Complete(string folder) => File.Exists(Path.Combine(folder, exe)) && File.Exists(Path.Combine(folder, "ggml-base.bin"));

        var fromEnv = Environment.GetEnvironmentVariable("AUDIOREMOVER_WHISPER_DIR");
        if (!string.IsNullOrEmpty(fromEnv) && Complete(fromEnv)) return fromEnv;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "whisper", "Release");
            if (Complete(candidate)) return candidate;
        }
        return null;
    }

    [Fact]
    public void A_whisper_cli_an_earlier_alpha_unpacked_is_recognised_by_its_checksum()
    {
        var folder = FindWhisperFolder();
        if (folder == null || !OperatingSystem.IsWindows()) Assert.Skip("needs the pinned whisper-cli.exe in tools/whisper/Release");

        // Unpacked without the version file, as alpha.6 and alpha.7 did.
        var install = Directory.CreateDirectory(Path.Combine(_dir, "old-download")).FullName;
        File.Copy(Path.Combine(folder, "whisper-cli.exe"), Path.Combine(install, "whisper-cli.exe"));
        Assert.Equal(WhisperFiles.ProgramVersion, new WhisperInstall(install).InstalledVersion);
        Assert.True(File.Exists(Path.Combine(install, "whisper.cpp-version.txt")));

        // Anything else is still "put there by hand".
        var byHand = Directory.CreateDirectory(Path.Combine(_dir, "by-hand")).FullName;
        File.WriteAllText(Path.Combine(byHand, "whisper-cli.exe"), "some other build");
        Assert.Null(new WhisperInstall(byHand).InstalledVersion);
    }

    [Fact]
    public async Task A_whisper_cli_that_cannot_start_is_reported_not_counted_as_a_failed_video()
    {
        RequireFfmpeg();
        var ct = TestContext.Current.CancellationToken;
        var video = Path.Combine(_dir, "Tone.mkv");
        var make = await _runner.RunFfmpeg(new List<string>
        {
            "-hide_banner", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "sine=duration=100", "-c:a", "aac", video
        }, ct);
        Assert.True(make.Success, make.StdErr);

        // As when security software blocks it, or the folder is empty: no whisper-cli to start.
        var missing = new WhisperInstall(Directory.CreateDirectory(Path.Combine(_dir, "no-whisper")).FullName);
        var listener = new LanguageListener(_runner, missing, "Base");

        var failure = await Assert.ThrowsAsync<WhisperFailedException>(() => listener.Listen(video, new ProbeStream { index = 0 }, 100, ct));
        Assert.StartsWith("whisper-cli couldn't start: ", failure.Message);
    }

    [Fact]
    public async Task Whisper_hears_three_clips_and_a_tone_never_counts_as_a_language()
    {
        RequireFfmpeg();
        var folder = FindWhisperFolder();
        if (folder == null) Assert.Skip("whisper.cpp not found in tools/whisper/Release (or AUDIOREMOVER_WHISPER_DIR)");
        var ct = TestContext.Current.CancellationToken;

        var video = Path.Combine(_dir, "Tone.mkv");
        var make = await _runner.RunFfmpeg(new List<string>
        {
            "-hide_banner", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=100",
            "-c:a", "aac", "-metadata:s:a:0", "language=fin", video
        }, ct);
        Assert.True(make.Success, make.StdErr);

        var heard = await new LanguageListener(_runner, new WhisperInstall(folder), "Base").Listen(video, new ProbeStream { index = 0 }, 100, ct);

        // Every clip was cut, heard and answered; a tone just never gets sure enough to name a language.
        Assert.Equal(3, heard.Clips.Count);
        Assert.Null(heard.Language);
        Assert.DoesNotContain(Directory.GetFiles(Path.GetTempPath(), "audioremover-*.wav"), f => File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddMinutes(-1));
    }

    private async Task<ProbeResult> Probe(string path)
    {
        var result = await _runner.RunFfprobe(FfmpegArgs.Probe(path), TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.StdErr);
        return TestData.Parse(result.StdOut);
    }

    // 3-second video with four audio tracks - French (default), English, English commentary, and one with no
    // language - plus an English subtitle (MKV) so we can check it survives.
    private async Task<string> MakeSampleVideo(string name, bool withSubtitle = true, bool withAds = false)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=duration=3:size=160x120:rate=10"
        };
        for (var i = 0; i < 4; i++) args.AddRange(new[] { "-f", "lavfi", "-i", $"sine=frequency={300 + i * 100}:duration=3" });
        if (withSubtitle)
        {
            var srt = Path.Combine(_dir, "sub.srt");
            File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n\n");
            args.AddRange(new[] { "-i", srt });
        }

        args.AddRange(new[] { "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:a", "-map", "4:a" });
        if (withSubtitle) args.AddRange(new[] { "-map", "5:s", "-c:s", "srt", "-metadata:s:s:0", "language=eng" });
        args.AddRange(new[]
        {
            "-c:v", "mpeg4", "-c:a", "aac",
            "-metadata:s:a:0", "language=fre", "-metadata:s:a:0", "title=Français",
            "-metadata:s:a:1", "language=eng",
            "-metadata:s:a:2", "language=eng", "-metadata:s:a:2", "title=Commentary",
            "-disposition:a:0", "default", "-disposition:a:1", "0", "-disposition:a:2", "comment", "-disposition:a:3", "0"
        });
        if (withAds)
        {
            // What download sites do: their name on the file and on every track.
            args.AddRange(new[]
            {
                "-metadata", "title=Sample Movie (2020) - SomeSite.com", "-metadata:s:v:0", "title=SomeSite.com",
                "-metadata:s:a:1", "title=- SomeSite.com"
            });
            if (withSubtitle) args.AddRange(new[] { "-metadata:s:s:0", "title=Forced - SomeSite.com" });
        }

        var output = Path.Combine(_dir, name);
        args.Add(output);

        var result = await _runner.RunFfmpeg(args, TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.StdErr);
        return output;
    }

    // Review row 37: without any disposition argument ffmpeg marks the first subtitle track default when none is.
    [Fact]
    public async Task A_rewrite_leaves_subtitles_without_a_default_mark_unmarked()
    {
        RequireFfmpeg();
        var ct = TestContext.Current.CancellationToken;
        var args = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc=duration=3:size=160x120:rate=10" };
        for (var i = 0; i < 2; i++) args.AddRange(new[] { "-f", "lavfi", "-i", $"sine=frequency={300 + i * 100}:duration=3" });
        for (var i = 0; i < 2; i++)
        {
            var srt = Path.Combine(_dir, $"sub{i}.srt");
            File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n\n");
            args.AddRange(new[] { "-i", srt });
        }
        args.AddRange(new[] { "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s", "-c:v", "mpeg4", "-c:a", "aac", "-c:s", "srt",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=fre",
            "-disposition:a:0", "default", "-disposition:a:1", "0", "-disposition:s:0", "0", "-disposition:s:1", "0" });
        var video = Path.Combine(_dir, "No Default Subtitles.mkv");
        args.Add(video);
        var made = await _runner.RunFfmpeg(args, ct);
        Assert.True(made.Success, made.StdErr);
        var before = await Probe(video);
        Assert.DoesNotContain(before.streams, s => s.codec_type == "subtitle" && s.Disposition("default"));

        var temp = video + ".audioremover-tmp";
        var remux = await _runner.RunFfmpeg(FfmpegArgs.Remux(video, temp, "matroska", new[] { 2 }, notDefault: before.NotDefault()), ct);
        Assert.True(remux.Success, remux.StdErr);

        var after = await Probe(temp);
        Assert.Equal(1, after.Count("audio"));
        Assert.Equal(2, after.Count("subtitle"));
        Assert.DoesNotContain(after.streams, s => s.codec_type == "subtitle" && s.Disposition("default"));
        Assert.Contains(after.streams, s => s.codec_type == "audio" && s.Disposition("default"));
    }

    // Godzilla: King of the Monsters (Dec 2026): the removed Italian track ran ~10 s past the picture and English audio.
    [Theory]
    [InlineData("Long Foreign Track.mkv", "matroska")]
    [InlineData("Long Foreign Track.mp4", "mp4")]
    public async Task A_removed_track_that_ran_past_the_picture_passes_verification(string name, string muxer)
    {
        RequireFfmpeg();
        var video = Path.Combine(_dir, name);
        var make = await _runner.RunFfmpeg(new List<string>
        {
            "-hide_banner", "-nostdin", "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=duration=6:size=160x120:rate=10",
            "-f", "lavfi", "-i", "sine=frequency=400:duration=6",
            "-f", "lavfi", "-i", "sine=frequency=600:duration=14",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "mpeg4", "-c:a", "aac",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=ita", "-disposition:a:0", "default", video
        }, TestContext.Current.CancellationToken);
        Assert.True(make.Success, make.StdErr);

        var before = await Probe(video);
        Assert.True(before.DurationSeconds > 13);
        var temp = video + ".audioremover-tmp";
        var removed = new List<int> { 2 };
        var remux = await _runner.RunFfmpeg(FfmpegArgs.Remux(video, temp, muxer, removed), TestContext.Current.CancellationToken);
        Assert.True(remux.Success, remux.StdErr);

        var after = await Probe(temp);
        Assert.True(after.DurationSeconds < 7);
        Assert.Contains("duration", RemuxVerifier.Verify(before, after, 1, new FileInfo(video).Length, new FileInfo(temp).Length));
        Assert.Null(RemuxVerifier.Verify(before, after, 1, new FileInfo(video).Length, new FileInfo(temp).Length, removed));
    }

    [Theory]
    [InlineData("Sample Movie (2020).mkv", "matroska")]
    [InlineData("Sample Movie (2020).mp4", "mp4")]
    public async Task Removes_foreign_audio_moves_the_default_and_passes_verification(string name, string muxer)
    {
        RequireFfmpeg();
        var video = await MakeSampleVideo(name, withSubtitle: muxer == "matroska");
        var before = await Probe(video);
        Assert.Equal(4, before.Count("audio"));

        var settings = new PlannerSettings { KeepLanguages = PlannerSettings.ParseLanguages("eng"), RemoveCommentary = true };
        var plan = AudioPlanner.Plan(before, settings, video);
        Assert.Equal(new[] { 1, 3 }, plan.Remove.Select(s => s.index));
        Assert.Equal(2, plan.NewDefault.index);

        var temp = video + ".audioremover-tmp";
        var removed = plan.Remove.Select(s => s.index).ToList();
        var remux = await _runner.RunFfmpeg(FfmpegArgs.Remux(video, temp, muxer, removed, plan.DefaultChanges()), TestContext.Current.CancellationToken);
        Assert.True(remux.Success, remux.StdErr);

        var after = await Probe(temp);
        Assert.Null(RemuxVerifier.Verify(before, after, plan.Remove.Count, new FileInfo(video).Length, new FileInfo(temp).Length, removed));
        Assert.Null(RemuxVerifier.CheckDefault(after, RemuxVerifier.AudioPosition(before, plan.NewDefault.index, removed)));

        var audio = after.streams.Where(s => s.IsAudio).ToList();
        Assert.Equal(new[] { "eng", "und" }, audio.Select(s => s.Language));
        Assert.True(audio[0].IsDefault);

        var swap = BackupManager.Replace(video, temp, BackupMode.NextToOriginal, null);
        Assert.True(swap.Success, swap.Message);
        Assert.Equal(2, (await Probe(video)).Count("audio"));
        Assert.Equal(4, (await Probe(video + BackupPaths.SideBySideSuffix)).Count("audio"));
    }

    // MKV keeps every title; MP4 only stores the file's own title, so that's all there is to clean there.
    [Theory]
    [InlineData("Ads (2020).mkv", "matroska")]
    [InlineData("Ads (2020).mp4", "mp4")]
    public async Task Website_ads_are_taken_out_of_the_titles(string name, string muxer)
    {
        RequireFfmpeg();
        var video = await MakeSampleVideo(name, withSubtitle: muxer == "matroska", withAds: true);
        var before = await Probe(video);
        var settings = new PlannerSettings { KeepLanguages = PlannerSettings.ParseLanguages("eng"), CleanTitles = true, CleanFileTitle = true };
        var plan = AudioPlanner.Plan(before, settings, video);

        var temp = video + ".audioremover-tmp";
        var removed = plan.Remove.Select(s => s.index).ToList();
        var remux = await _runner.RunFfmpeg(FfmpegArgs.Remux(video, temp, muxer, removed, plan.DefaultChanges(), plan.StreamTitles(), plan.FileTitle),
            TestContext.Current.CancellationToken);
        Assert.True(remux.Success, remux.StdErr);

        var after = await Probe(temp);
        Assert.Null(RemuxVerifier.Verify(before, after, plan.Remove.Count, new FileInfo(video).Length, new FileInfo(temp).Length));
        Assert.Equal("Sample Movie (2020)", after.format.Tag("title"));
        Assert.DoesNotContain(after.streams, s => s.Title.Contains("SomeSite"));
        Assert.Empty(AudioPlanner.Plan(after, settings, video).TitleChanges);

        if (muxer != "matroska") return;
        Assert.Equal("", after.streams.First(s => s.IsAudio).Title);
        Assert.Equal("Forced", after.streams.Single(s => s.codec_type == "subtitle").Title);
    }

    [Fact]
    public async Task Reads_audio_flags_and_titles_from_ffprobe()
    {
        RequireFfmpeg();
        var audio = (await Probe(await MakeSampleVideo("Flags.mkv"))).streams.Where(s => s.IsAudio).ToList();

        Assert.Equal("Français", audio[0].Title);
        Assert.True(audio[0].IsDefault);
        Assert.True(audio[2].IsCommentary);
        Assert.Equal("und", audio[3].Language);
        Assert.Equal(1, audio[1].channels);
    }

    [Fact]
    public async Task A_video_cut_off_mid_read_is_caught_even_though_ffmpeg_reports_success()
    {
        RequireFfmpeg();
        var ct = TestContext.Current.CancellationToken;
        var full = Path.Combine(_dir, "Full.mkv");
        var make = await _runner.RunFfmpeg(new List<string>
        {
            "-hide_banner", "-nostdin", "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=duration=21:size=320x240:rate=10", "-f", "lavfi", "-i", "sine=duration=21",
            "-f", "lavfi", "-i", "sine=frequency=600:duration=21",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "mpeg4", "-q:v", "3", "-c:a", "aac",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=fre", full
        }, ct);
        Assert.True(make.Success, make.StdErr);

        // Same as a network drop: the reader only gets the first half of the file.
        var cut = Path.Combine(_dir, "Cut.mkv");
        var bytes = File.ReadAllBytes(full);
        File.WriteAllBytes(cut, bytes.Take(bytes.Length / 2).ToArray());
        var before = await Probe(full);

        var remuxTo = Path.Combine(_dir, "Cut.mkv.audioremover-tmp");
        var remux = await _runner.RunFfmpeg(FfmpegArgs.Remux(cut, remuxTo, "matroska", new[] { 2 }), ct);
        var problem = OutputChecks.TruncationMessage(remux.StdErr)
                      ?? RemuxVerifier.Verify(before, await Probe(remuxTo), 1, bytes.Length, new FileInfo(remuxTo).Length);
        Assert.NotNull(problem);
    }

    [Fact]
    public async Task Handles_paths_with_spaces_quotes_and_unicode()
    {
        RequireFfmpeg();
        var video = await MakeSampleVideo("Zoë's \"Café\" Night (2020).mkv".Replace("\"", OperatingSystem.IsWindows() ? "" : "\""));
        var probe = await Probe(video);
        Assert.Equal(1, probe.Count("video"));
        Assert.Equal(4, probe.Count("audio"));
    }
}
