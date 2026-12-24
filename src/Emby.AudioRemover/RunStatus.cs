using System;
using System.Collections.Generic;
using System.Linq;
using Emby.AudioRemover.Core;
using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Model.Tasks;

namespace Emby.AudioRemover
{
    /// <summary>The status line under the Run now button.</summary>
    public static class RunStatus
    {
        private const string Caption = "Status";

        public static StatusItem Started(DateTime nowLocal) =>
            new StatusItem(Caption, $"Started at {nowLocal:HH:mm}. Reopen this page to see progress and the result.", ItemStatus.InProgress);

        public static StatusItem Stopping() =>
            new StatusItem(Caption, "Stopping… It stops after the step it's on; the video it's changing is left as it was.", ItemStatus.Warning);

        /// <summary>Stop clicked with no run going: says so, then how things stand.</summary>
        public static StatusItem NothingToStop(StatusItem current) =>
            new StatusItem(Caption, "Nothing is running. " + current.StatusText, current.Status);

        public static StatusItem Describe(TaskState? state, double? progress, TaskResult lastTaskResult, RunSummary lastRun)
        {
            if (state == TaskState.Running)
                return new StatusItem(Caption, progress.HasValue ? $"Running – {Math.Round(progress.Value)}% done" : "Running", ItemStatus.InProgress);

            if (state == TaskState.Cancelling)
                return new StatusItem(Caption, "Stopping…", ItemStatus.Warning);

            // Emby records cancelled and crashed runs; our own summary is only written when a run finishes normally.
            if (lastTaskResult != null && lastTaskResult.Status != TaskCompletionStatus.Completed
                && (lastRun == null || lastTaskResult.EndTimeUtc.UtcDateTime > lastRun.FinishedUtc.AddSeconds(5)))
            {
                var what = lastTaskResult.Status == TaskCompletionStatus.Cancelled ? "was cancelled" : "failed";
                var error = string.IsNullOrEmpty(lastTaskResult.ErrorMessage) ? "" : ": " + lastTaskResult.ErrorMessage;
                return new StatusItem(Caption, $"Last run {what} at {When(lastTaskResult.EndTimeUtc.UtcDateTime)}{error}", ItemStatus.Failed);
            }

            if (lastRun == null)
                return new StatusItem(Caption, "Not run yet", ItemStatus.None);

            if (lastRun.Problem != null)
                return new StatusItem(Caption, lastRun.StoppedEarly
                    ? $"Last run stopped early at {When(lastRun.FinishedUtc)}: {lastRun.Problem}. {lastRun.Changed} changed before that. Log: {lastRun.LogFile}"
                    : $"Didn't run at {When(lastRun.FinishedUtc)}: {lastRun.Problem}", ItemStatus.Failed);

            var counts = lastRun.DryRun
                ? $"{lastRun.WouldChange} would change"
                : $"{lastRun.Changed} changed";
            var text = $"Last run {When(lastRun.FinishedUtc)}{(lastRun.DryRun ? " (test mode)" : "")}: {counts}, " +
                       $"{lastRun.NothingToDo + lastRun.AlreadyDone} already fine, {lastRun.Failed} failed" +
                       (lastRun.NoSpace > 0 ? $", {lastRun.NoSpace} left unchanged: not enough free disk space" : "") +
                       (lastRun.GivenUp > 0 ? $", {lastRun.GivenUp} skipped after failures (listed below)" : "") +
                       (lastRun.Later > 0 ? $", {lastRun.Later} left for a later run" + Waiting(lastRun) : "") + $". Log: {lastRun.LogFile}";
            return new StatusItem(Caption, text, lastRun.Failed > 0 || lastRun.NoSpace > 0 || lastRun.GivenUp > 0 || lastRun.Later > 0 ? ItemStatus.Warning : ItemStatus.Succeeded);
        }

        private static string Waiting(RunSummary run) =>
            run.WaitingForSubTools == 0 ? "" : run.WaitingForSubTools == run.Later ? " (waiting for SubTools)" : $" ({run.WaitingForSubTools} waiting for SubTools)";

        /// <summary>The videos skipped after failures, each with its last error, for the list under the status; empty when there are none.</summary>
        public static List<string> GivenUpLines(IList<KeyValuePair<string, FailureRecord>> videos, int most = 100)
        {
            var lines = videos.Take(most).Select(v => v.Key + ": " + (string.IsNullOrEmpty(v.Value.LastError) ? "no error was noted" : v.Value.LastError) +
                                                      " (" + v.Value.LastFailureUtc.ToLocalTime().ToString("d MMM yyyy") + ")").ToList();
            if (videos.Count > most) lines.Add($"... and {videos.Count - most} more");
            return lines;
        }

        private static string When(DateTime utc) => utc.ToLocalTime().ToString("d MMM HH:mm");
    }
}
