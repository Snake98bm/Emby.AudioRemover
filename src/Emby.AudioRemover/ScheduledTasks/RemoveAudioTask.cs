using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Emby.AudioRemover.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace Emby.AudioRemover.ScheduledTasks
{
    public class RemoveAudioTask : IScheduledTask
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _embyLog;
        private readonly string _logDirectory;
        private readonly StateStore _store;
        private readonly Func<ILogger, MediaProcessor> _newProcessor;
        private ILogger _log;

        public RemoveAudioTask(ILibraryManager libraryManager, ILogManager logManager, IFfmpegManager ffmpegManager,
            ILibraryMonitor libraryMonitor, IProviderManager providerManager, IFileSystem fileSystem,
            IJsonSerializer json, IApplicationPaths appPaths, ISubtitleManager subtitleManager)
        {
            _libraryManager = libraryManager;
            _embyLog = logManager.GetLogger("AudioRemover");
            _log = _embyLog;
            _logDirectory = RunLog.FolderIn(appPaths.PluginConfigurationsPath);
            _store = new StateStore(appPaths.PluginConfigurationsPath, json);
            var runner = FfmpegRunner.FromEmby(ffmpegManager);
            var hashes = new OriginalHashStore(appPaths.PluginConfigurationsPath, json);
            // SubRemover's settings are read at the start of each run, so a change there counts from the next run.
            _newProcessor = log => new MediaProcessor(runner, libraryMonitor, providerManager, fileSystem, json, log, Plugin.Instance?.Whisper,
                l => new HashMatchedSubtitles(subtitleManager, hashes, l, "AudioRemover"),
                SubRemoverSettings.Read(appPaths.PluginConfigurationsPath, json),
                () => SubRemoverChecks.Read(appPaths.PluginConfigurationsPath, json));
        }

        public string Name => "Remove foreign audio tracks";
        public string Key => "AudioRemoverRemoveAudio";
        public string Description => "Removes audio tracks that aren't in your kept languages. Configure under Plugins → AudioRemover.";
        public string Category => "AudioRemover";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            // Set when NewVideoWatcher started this run: check only the videos Emby just added.
            var newVideos = Plugin.Instance.NewVideos.Take();

            using (var runLog = new RunLog(_logDirectory, "audioremover", _embyLog))
            {
                if (!TaskGate.TryEnter())
                {
                    const string busy = "another AudioRemover task (restore) is running - try again when it has finished";
                    // Hand the new videos back, so the next run still gets to them.
                    Plugin.Instance.NewVideos.AddRange(newVideos);
                    runLog.Summary("AudioRemover: {0}", busy);
                    var state = _store.Load();
                    state.LastRun = new RunSummary { FinishedUtc = DateTime.UtcNow, Problem = busy, LogFile = runLog.FileName };
                    _store.Save(state);
                    return;
                }

                _log = runLog;
                try
                {
                    await Run(runLog, newVideos, cancellationToken, progress).ConfigureAwait(false);
                }
                finally
                {
                    _log = _embyLog;
                    TaskGate.Exit();
                }
            }
        }

        private async Task Run(RunLog runLog, ISet<string> newVideos, CancellationToken cancellationToken, IProgress<double> progress)
        {
            var options = Plugin.Instance.Options;
            var processor = _newProcessor(runLog);
            var version = typeof(Plugin).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            runLog.Summary("AudioRemover {0} starting{1}{2}. Details: {3}", version,
                newVideos == null ? "" : " for new videos added to the library",
                options.DryRun ? " in TEST MODE (no files will be changed)" : "", runLog.FileName);
            // One pre-built string: values such as paths may contain braces.
            _log.Info("AudioRemover settings for this run:\n    " + string.Join("\n    ", options.DescribeSettings(LibraryNames())));

            var problem = Validate(options);
            if (problem != null)
            {
                _log.Error("AudioRemover: {0}. Fix it under Plugins → AudioRemover.", problem);
                var failedState = _store.Load();
                failedState.LastRun = new RunSummary { FinishedUtc = DateTime.UtcNow, DryRun = options.DryRun, Problem = problem, LogFile = runLog.FileName };
                _store.Save(failedState);
                return;
            }

            var state = _store.Load();
            if (state.InProgress != null)
            {
                if (Leftovers.PutBackOriginal(state.InProgress)) _log.Warn("AudioRemover: put the original of {0} back; an interrupted run had set it aside", state.InProgress);
                foreach (var file in Leftovers.Clean(state.InProgress)) _log.Info("AudioRemover: deleted leftover {0} from an interrupted run", file);
                state.InProgress = null;
                _store.Save(state);
            }

            // Also at the start: a run that is stopped or fails never reaches the clean-up at its end, and old backups
            // then pile up for as long as no run finishes.
            try { CleanOldBackups(options, state); }
            catch (Exception ex) { _log.ErrorException("AudioRemover: cleaning up old backups failed", ex); }

            if (options.ReprocessAll && !options.DryRun)
            {
                _log.Info("AudioRemover: 'Re-check every video' is on - clearing the processed and restored lists");
                state.ForgetEverything();
                _store.Save(state);
                options.ReprocessAll = false;
                Plugin.Instance.Save(options);
            }

            var settings = MediaProcessor.SettingsFrom(options);
            if (options.CleanTitles)
            {
                // One pre-built string: a regex is full of braces.
                foreach (var skipped in settings.Titles.Problems)
                    _log.Warn("AudioRemover: 'Text to remove': " + skipped + ", so it's skipped");
            }
            var signature = settings.Signature();
            if (!options.DryRun && state.ApplySettingsSignature(signature))
            {
                _log.Info("AudioRemover: settings changed since the last run - checking every video again (restored videos stay untouched)");
            }
            if (!options.DryRun) _store.Save(state);

            // Test mode checks the videos a real run would check now, without forgetting anything.
            var history = options.DryRun ? state.PreviewFor(signature, options.ReprocessAll) : state;
            if (options.DryRun && options.ReprocessAll) _log.Info("AudioRemover: 'Re-check every video' is on - test mode includes videos already done or restored");

            var items = FindVideos(options, newVideos);
            if (newVideos != null)
            {
                _log.Info("AudioRemover: {0} new video{1} added; {2} of them in the selected libraries and path filter",
                    newVideos.Count, newVideos.Count == 1 ? "" : "s", items.Count);
            }
            _log.Info("AudioRemover: {0} video files to check", items.Count);
            FollowMovedVideos(history, items, options.DryRun);

            var counts = Enum.GetValues(typeof(Outcome)).Cast<Outcome>().ToDictionary(o => o, o => 0);
            var limit = LimitFor(options, newVideosOnly: newVideos != null);
            var changes = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested) Stopped(i, items.Count, cancellationToken);
                progress.Report(PercentDone(i, items.Count, changes, limit));

                Outcome outcome;
                try
                {
                    outcome = await processor.Process(items[i], options, history, _store, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Stopped(i, items.Count, cancellationToken);
                    throw;
                }
                catch (Exception ex)
                {
                    _log.ErrorException("AudioRemover: unexpected error on {0}", ex, items[i].Path);
                    outcome = Outcome.Failed;
                }
                counts[outcome]++;

                if (outcome == Outcome.Changed || outcome == Outcome.WouldChange) changes++;
                if (limit > 0 && changes >= limit)
                {
                    _log.Info("AudioRemover: reached the limit of {0} videos per run", limit);
                    break;
                }
            }

            if (processor.WaitingForSubRemover.Count > 0)
            {
                _log.Info("AudioRemover: {0} video{1} {2} for SubRemover to check {3} first", processor.WaitingForSubRemover.Count,
                    processor.WaitingForSubRemover.Count == 1 ? "" : "s", options.DryRun ? "would wait" : "wait",
                    processor.WaitingForSubRemover.Count == 1 ? "it" : "them");
                // New videos get another go soon; the rest wait for the next full run.
                if (newVideos != null && !options.DryRun) NewVideoWatcher.RetryLater(processor.WaitingForSubRemover);
            }

            CleanOldBackups(options, state);

            state.LastRun = new RunSummary
            {
                FinishedUtc = DateTime.UtcNow,
                DryRun = options.DryRun,
                Changed = counts[Outcome.Changed],
                WouldChange = counts[Outcome.WouldChange],
                NothingToDo = counts[Outcome.NothingToDo],
                AlreadyDone = counts[Outcome.AlreadyDone],
                Failed = counts[Outcome.Failed],
                NoSpace = counts[Outcome.NoSpace],
                LogFile = runLog.FileName
            };
            _store.Save(state);

            progress.Report(100);
            runLog.Summary("AudioRemover finished: {0} changed, {1} would change (test mode), {2} nothing to do, {3} already done, {4} failed. Details: {5}",
                counts[Outcome.Changed], counts[Outcome.WouldChange], counts[Outcome.NothingToDo], counts[Outcome.AlreadyDone], counts[Outcome.Failed], runLog.FileName);
            if (counts[Outcome.NoSpace] > 0)
                runLog.Summary("AudioRemover: {0} video{1} left unchanged because there wasn't enough free disk space to rewrite {2}. Free some space; the next run tries again.",
                    counts[Outcome.NoSpace], counts[Outcome.NoSpace] == 1 ? " was" : "s were", counts[Outcome.NoSpace] == 1 ? "it" : "them");
            if (options.CleanTitles)
            {
                // Above the totals, so they stay the log's last lines. One pre-built string: names may contain braces.
                var current = new TitleCleaner(options.TitleAds);
                // Lines deleted from "Suggested text" (or added from it) aren't suggested here either.
                var dismissed = new HashSet<string>(Plugin.Instance?.SuggestionStore.Read().Dismissed ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                var missed = TitleSuggestions.Find(processor.TrackNames, current).Where(s => !dismissed.Contains(s.Entry)).ToList();
                if (missed.Count > 0) _log.Info("AudioRemover: " + TitleSuggestions.Describe(missed));
                if (options.SuggestDuringRuns) KeepSuggestions(processor.TrackNames, current);
            }
            _log.Info(processor.Totals.Describe(options.DryRun));
        }

        // Videos moved on the share keep their "already done" record, backup and "restored" mark. In test mode only the
        // preview copy changes.
        private void FollowMovedVideos(AudioRemoverState state, IList<BaseItem> items, bool dryRun)
        {
            var moves = MovedVideos.Reconnect(state, items.Select(i => i.Path).ToList(), File.Exists, MovedVideos.StampOrNull);
            if (moves.Count == 0) return;
            if (!dryRun) _store.Save(state);
            // One pre-built string: paths may contain braces.
            _log.Info($"AudioRemover: {moves.Count} video{(moves.Count == 1 ? "" : "s")} moved since an earlier run" +
                      (dryRun ? " (test mode: a real run would note this)" : "") + "; their records and backups now follow them:" +
                      string.Concat(moves.Take(10).Select(m => $"\n    {m.From} -> {m.To}")) +
                      (moves.Count > 10 ? $"\n    and {moves.Count - 10} more" : ""));
        }

        // Built up across runs for "Suggested text" on the settings page. Only suggestions: a problem never fails the run.
        private void KeepSuggestions(List<(string Video, string Title)> names, TitleCleaner current)
        {
            try
            {
                Plugin.Instance?.SuggestionStore.Update(data => TitleSuggestions.Merge(data, names, current));
            }
            catch (Exception ex)
            {
                _log.Warn("AudioRemover: couldn't keep this run's suggestions for the settings page: " + ex.Message);
            }
        }

        /// <returns>How many videos a run may change; 0 is no limit. A run for new videos does all of them.</returns>
        internal static int LimitFor(PluginOptions options, bool newVideosOnly) => newVideosOnly ? 0 : options.MaxItemsPerRun;

        private static string Validate(PluginOptions o)
        {
            if (string.IsNullOrWhiteSpace(o.Libraries)) return "no libraries selected";
            if (PlannerSettings.ParseLanguages(o.KeepLanguages).Count == 0) return "no languages to keep - refusing to remove every audio track";
            if (o.BackupMode == BackupMode.BackupFolder && !Directory.Exists(o.BackupFolder)) return "backup folder '" + o.BackupFolder + "' does not exist";
            return null;
        }

        // Stop on the settings page or in Scheduled Tasks. The last line of the log says where it got to.
        private void Stopped(int done, int total, CancellationToken cancellationToken)
        {
            _log.Info("AudioRemover: stopped after {0} of {1} videos. What's done stays done; the next run goes on from there.", done, total);
            cancellationToken.ThrowIfCancellationRequested();
        }

        private Dictionary<string, string> LibraryNames() =>
            _libraryManager.GetVirtualFolders()
                .Where(f => f.ItemId != null)
                .GroupBy(f => f.ItemId)
                .ToDictionary(g => g.Key, g => g.First().Name);

        /// <summary>Every video Emby has in these libraries: by their folders, or by the libraries themselves when that finds none.</summary>
        internal static BaseItem[] LibraryVideos(ILibraryManager libraryManager, IList<VirtualFolderInfo> folders)
        {
            var locations = folders.SelectMany(f => f.Locations ?? Array.Empty<string>()).Select(WithTrailingSeparator).ToArray();

            var items = locations.Length == 0
                ? Array.Empty<BaseItem>()
                : libraryManager.GetItemList(new InternalItemsQuery
                {
                    Recursive = true,
                    MediaTypes = new[] { "Video" },
                    IsVirtualItem = false,
                    HasPath = true,
                    PathStartsWithAny = locations
                });

            if (items.Length == 0)
            {
                var ids = folders.Select(f => long.TryParse(f.ItemId, out var id) ? id : 0).Where(id => id != 0).ToArray();
                if (ids.Length > 0)
                {
                    items = libraryManager.GetItemList(new InternalItemsQuery
                    {
                        Recursive = true,
                        MediaTypes = new[] { "Video" },
                        IsVirtualItem = false,
                        AncestorIds = ids
                    });
                }
            }
            return items;
        }

        /// <param name="onlyThese">New videos only: still limited to the libraries and path filter.</param>
        private List<BaseItem> FindVideos(PluginOptions options, ISet<string> onlyThese)
        {
            var selected = new HashSet<string>(options.Libraries.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            var folders = _libraryManager.GetVirtualFolders().Where(f => selected.Contains(f.ItemId)).ToList();
            // The settings list only has the libraries' ids; this names them. One pre-built string: paths may contain braces.
            _log.Info("AudioRemover libraries: " + (folders.Count == 0 ? "none found"
                : string.Join(", ", folders.Select(f => $"{f.Name} ({string.Join("; ", f.Locations ?? Array.Empty<string>())})"))));
            return LibraryVideos(_libraryManager, folders)
                .Where(i => !i.IsShortcut && !string.IsNullOrEmpty(i.Path))
                .Where(i => PathFilter.Matches(i.Path, options.OnlyPathContains))
                // Before File.Exists, so a run for a few new videos doesn't touch every file on the share.
                .Where(i => onlyThese == null || onlyThese.Contains(i.Path))
                .Where(i => FfmpegArgs.MuxerFor(i.Path) != null && File.Exists(i.Path))
                .GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string WithTrailingSeparator(string path)
        {
            if (path.EndsWith("/") || path.EndsWith("\\")) return path;
            return path + (path.Contains("/") ? "/" : "\\");
        }

        /// <summary>
        /// How far this run is, for "Running - N% done". A run with "Videos to change per run" ends when that many are
        /// changed, long before every video is checked: its progress is the share of that limit, not the share of all
        /// videos. Whichever is further counts, so the number never goes back.
        /// </summary>
        internal static double PercentDone(int checkedSoFar, int total, int changes, int limit)
        {
            var ofAll = 100.0 * checkedSoFar / Math.Max(1, total);
            var ofLimit = limit > 0 ? 100.0 * changes / limit : 0;
            return Math.Max(0, Math.Min(100, Math.Max(ofAll, ofLimit)));
        }

        private void CleanOldBackups(PluginOptions options, AudioRemoverState state)
        {
            if (options.DryRun)
            {
                foreach (var entry in OldBackups(options, state, DateTime.UtcNow))
                    _log.Info("AudioRemover [TEST MODE]: would delete old backup {0}", entry.BackupPath);
                return;
            }
            var result = CleanOldBackups(options, state, _log, DateTime.UtcNow);
            if (result.Deleted + result.Gone > 0) _store.Save(state);
        }

        internal struct OldBackupResult
        {
            public int Deleted, Gone, Kept;
            public long Bytes;
        }

        /// <summary>The backups past their "Delete backups older than (days)"; 0 keeps them forever.</summary>
        internal static List<BackupEntry> OldBackups(PluginOptions options, AudioRemoverState state, DateTime now) =>
            options.BackupRetentionDays <= 0
                ? new List<BackupEntry>()
                : state.Backups.Where(b => b.CreatedUtc < now.AddDays(-options.BackupRetentionDays)).ToList();

        /// <summary>
        /// Deletes the backups that are past their time. A backup only comes off the list when its file is really gone
        /// (deleted now, or its folder's listing confirms it isn't there); otherwise it stays and is tried again next
        /// time. The caller saves the state.
        /// </summary>
        /// <param name="only">When given, only the old backups it says yes to (the ones ticked on the clean-up list).</param>
        internal static OldBackupResult CleanOldBackups(PluginOptions options, AudioRemoverState state, ILogger log, DateTime now, Func<BackupEntry, bool> only = null)
        {
            var result = new OldBackupResult();
            foreach (var entry in OldBackups(options, state, now))
            {
                if (only != null && !only(entry)) continue;
                long bytes = 0;
                try { bytes = new FileInfo(entry.BackupPath).Length; } catch (Exception) { }
                switch (BackupCleanup.Remove(entry.BackupPath, out var why))
                {
                    case BackupCleanup.Result.Deleted:
                        state.Backups.Remove(entry);
                        result.Deleted++;
                        result.Bytes += bytes;
                        log.Info("AudioRemover: deleted backup older than {0} days: {1}", options.BackupRetentionDays, entry.BackupPath);
                        break;
                    case BackupCleanup.Result.AlreadyGone:
                        state.Backups.Remove(entry);
                        result.Gone++;
                        log.Info("AudioRemover: backup older than {0} days was already gone, taken off the list: {1}", options.BackupRetentionDays, entry.BackupPath);
                        break;
                    default:
                        result.Kept++;
                        log.Warn("AudioRemover: could not delete old backup {0} ({1}); it stays on the list and is tried again next run", entry.BackupPath, why);
                        break;
                }
            }
            return result;
        }
    }
}
