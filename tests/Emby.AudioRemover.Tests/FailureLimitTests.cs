using Emby.AudioRemover.Core;
using Xunit;

namespace Emby.AudioRemover.Tests;

// Dec 2026: four movies failed verification every night and each failure wrote (and threw away) a full copy.
public class FailureLimitTests
{
    private static readonly FileStamp Stamp = new FileStamp { Size = 1000, LastWriteTicksUtc = 42 };
    private const string Path = @"\\nas\Movies\Godzilla (2019)\Godzilla (2019).mkv";

    [Fact]
    public void Gives_up_after_two_failures_of_the_same_file()
    {
        var state = new AudioRemoverState();
        Assert.False(state.GaveUpOn(Path, Stamp, out _));
        Assert.Equal(1, state.RecordFailure(Path, Stamp, DateTime.UtcNow));
        Assert.False(state.GaveUpOn(Path, Stamp, out _));
        Assert.Equal(2, state.RecordFailure(Path, Stamp, DateTime.UtcNow));
        Assert.True(state.GaveUpOn(Path.ToUpperInvariant(), Stamp, out var record));
        Assert.Equal(2, record.Count);
    }

    [Fact]
    public void A_changed_file_starts_counting_again()
    {
        var state = new AudioRemoverState();
        state.RecordFailure(Path, Stamp, DateTime.UtcNow);
        state.RecordFailure(Path, Stamp, DateTime.UtcNow);
        var changed = new FileStamp { Size = 999, LastWriteTicksUtc = 43 };
        Assert.False(state.GaveUpOn(Path, changed, out _));
        Assert.Equal(1, state.RecordFailure(Path, changed, DateTime.UtcNow));
    }

    [Fact]
    public void Recheck_everything_and_new_settings_forget_failures()
    {
        var state = new AudioRemoverState();
        state.RecordFailure(Path, Stamp, DateTime.UtcNow);
        state.RecordFailure(Path, Stamp, DateTime.UtcNow);
        state.ForgetEverything();
        Assert.False(state.GaveUpOn(Path, Stamp, out _));

        state.RecordFailure(Path, Stamp, DateTime.UtcNow);
        state.RecordFailure(Path, Stamp, DateTime.UtcNow);
        state.ApplySettingsSignature("new settings");
        Assert.False(state.GaveUpOn(Path, Stamp, out _));
    }

    [Fact]
    public void A_test_run_preview_does_not_change_the_real_list()
    {
        var state = new AudioRemoverState { SettingsSignature = "s" };
        state.RecordFailure(Path, Stamp, DateTime.UtcNow);
        var preview = state.PreviewFor("s", recheckEverything: false);
        preview.RecordFailure("other", Stamp, DateTime.UtcNow);
        Assert.Single(state.Failures);
        Assert.True(preview.Failures.ContainsKey(Path));
    }
}
