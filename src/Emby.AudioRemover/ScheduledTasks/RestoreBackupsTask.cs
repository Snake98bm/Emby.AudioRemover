using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.AudioRemover.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace Emby.AudioRemover.ScheduledTasks
{
    public class RestoreBackupsTask : IScheduledTask
    {
        private readonly ILibraryMonitor _libraryMonitor;
        private readonly ILogger _embyLog;
        private readonly string _logDirectory;
        private readonly StateStore _store;
        private ILogger _log;

        private readonly ILibraryManager _libraryManager;

        private readonly OtherPluginRecord _otherPlugin;

        public RestoreBackupsTask(ILibraryMonitor libraryMonitor, ILogManager logManager, IJsonSerializer json, IApplicationPaths appPaths,
            ILibraryManager libraryManager)
        {
            _libraryManager = libraryManager;
            _libraryMonitor = libraryMonitor;
            _embyLog = logManager.GetLogger("AudioRemover");
            _log = _embyLog;
            _logDirectory = RunLog.FolderIn(appPaths.PluginConfigurationsPath);
            _store = new StateStore(appPaths.PluginConfigurationsPath, json);
            _otherPlugin = new OtherPluginRecord(appPaths.PluginConfigurationsPath, json);
        }

        public string Name => "Restore originals from backups";
        public string Key => "AudioRemoverRestoreBackups";
        public string Description => "Undoes AudioRemover: puts the backed-up original files back. Honors 'Only process paths containing' so you can restore a single title.";
        public string Category => "AudioRemover";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            using (var runLog = new RunLog(_logDirectory, "audioremover-restore", _embyLog))
            {
                // Taken first: a start that is turned away drops the choice, so a later start never works from an old one.
                var ticked = Plugin.Instance?.TakePendingRestore();
                if (!TaskGate.TryEnter())
                {
                    runLog.Summary("AudioRemover: another AudioRemover task is running - try the restore again when it has finished");
                    return Task.CompletedTask;
                }

                _log = runLog;
                try
                {
                    Run(runLog, cancellationToken, progress, ticked);
                }
                finally
                {
                    _log = _embyLog;
                    TaskGate.Exit();
                }
            }
            return Task.CompletedTask;
        }

        /// <summary>The backups whose video path matches <paramref name="filter"/> (see <see cref="PathFilter"/>); all of them when it's empty.</summary>
        internal static List<BackupEntry> Matching(IEnumerable<BackupEntry> backups, string filter) =>
            backups.Where(b => PathFilter.Matches(b.OriginalPath, filter)).ToList();

        /// <summary>
        /// One backup per file. From the Restore button: the ticked backups (<paramref name="tickedBackups"/> holds their
        /// backup paths). From Scheduled Tasks: every backup the path filter matches, without backups of an earlier file
        /// of the same name. Where a file has several chosen, its own backup goes before one of an earlier file.
        /// </summary>
        internal static List<BackupEntry> Choose(IEnumerable<BackupEntry> backups, ICollection<string> tickedBackups, string filter, out List<BackupEntry> leftOut)
        {
            var chosen = tickedBackups != null
                ? backups.Where(b => tickedBackups.Contains(b.BackupPath, StringComparer.OrdinalIgnoreCase)).ToList()
                : Matching(backups, filter).Where(b => !b.Superseded).ToList();
            var picked = new List<BackupEntry>();
            leftOut = new List<BackupEntry>();
            foreach (var group in chosen.GroupBy(b => b.OriginalPath, StringComparer.OrdinalIgnoreCase))
            {
                var pick = group.Where(b => !b.Superseded).OrderBy(b => b.CreatedUtc).FirstOrDefault()
                           ?? group.OrderByDescending(b => b.CreatedUtc).First();
                picked.Add(pick);
                // Later copies of the same file are dealt with after its restore; only earlier files' backups are "left".
                leftOut.AddRange(group.Where(b => b != pick && (b.Superseded || pick.Superseded)));
            }
            return picked;
        }

        /// <summary>
        /// The backup to put back for a chosen one. A file can have more than one backup from before 1.0.8 (the backup
        /// setting was changed in between): the oldest is the true original, the later ones are already changed copies.
        /// A backup that can't be found is skipped and stays on the list.
        /// </summary>
        private BackupEntry TrueOriginal(AudioRemoverState state, BackupEntry chosen)
        {
            var candidates = chosen.Superseded ? new List<BackupEntry> { chosen } : BackupLedger.For(state, chosen.OriginalPath);
            foreach (var entry in candidates)
            {
                if (File.Exists(entry.BackupPath)) return entry;
                if (Storage.MayBeOffline(entry.BackupPath))
                {
                    _log.Warn("AudioRemover: backup {0} can't be reached right now (drive or share offline?). Nothing restored for {1}; the backup stays on the list.",
                        entry.BackupPath, entry.OriginalPath);
                    return null;
                }
                // Not forgotten here: the video may have moved with its backup. The clean-up forgets it.
                _log.Warn("AudioRemover: backup {0} can't be found (the video's folder may have been renamed or moved). Nothing restored for {1}; it stays on the list.",
                    entry.BackupPath, entry.OriginalPath);
                return null;
            }
            return null;
        }

        /// <summary>Whether the video there now is the file AudioRemover wrote, or that file changed by SubTools since (or there is none): only then may a restore replace it.</summary>
        internal static bool IsOurs(IEnumerable<BackupEntry> backups, BackupEntry entry, OtherPluginRecord other = null)
        {
            FileStamp present;
            try
            {
                if (!File.Exists(entry.OriginalPath)) return true;
                present = FileStamp.Of(entry.OriginalPath);
            }
            catch (Exception)
            {
                return false;
            }
            if (entry.Superseded) return false;
            return backups.Where(b => !b.Superseded && string.Equals(b.OriginalPath, entry.OriginalPath, StringComparison.OrdinalIgnoreCase))
                .Any(b => BackupLedger.StillHoldsOriginal(b, present, other));
        }

        // The original is back: later backups of the same file hold copies AudioRemover had already changed. Restoring one
        // would undo the restore, so they go.
        private void DropLaterCopies(AudioRemoverState state, string path)
        {
            foreach (var later in BackupLedger.For(state, path))
            {
                try
                {
                    if (File.Exists(later.BackupPath)) BackupManager.DeleteFile(later.BackupPath);
                    else if (Storage.MayBeOffline(later.BackupPath)) continue;
                    state.Backups.Remove(later);
                    _log.Info("AudioRemover: deleted the later backup {0}: it held an already changed copy of {1}", later.BackupPath, path);
                }
                catch (Exception ex)
                {
                    _log.Warn("AudioRemover: could not delete the later backup {0}: {1}", later.BackupPath, ex.Message);
                }
            }
        }

        private void Run(RunLog runLog, CancellationToken cancellationToken, IProgress<double> progress, List<string> ticked)
        {
            var options = Plugin.Instance.OptionsForRun();
            var filter = options.OnlyPathContains?.Trim();
            var state = _store.Load();
            var putBack = Leftovers.PutBackMissing(state);
            foreach (var line in putBack) _log.Warn("AudioRemover: " + line);
            if (putBack.Count > 0) _store.Save(state);
            if (state.InProgress != null)
            {
                var repaired = Leftovers.RepairSwap(state);
                if (repaired != null) _log.Warn("AudioRemover: " + repaired);
                if (Leftovers.PutBackOriginal(state.InProgress, b => state.Backups.Any(e => string.Equals(e.BackupPath, b, StringComparison.OrdinalIgnoreCase)))) _log.Warn("AudioRemover: put the original of {0} back; an interrupted run had set it aside", state.InProgress);
                foreach (var file in Leftovers.Clean(state.InProgress)) _log.Info("AudioRemover: deleted leftover {0} from an interrupted run", file);
                state.InProgress = null;
                _store.Save(state);
            }

            // Videos whose folder was renamed or moved: their backups follow them first, so they are found.
            try { RemoveAudioTask.FollowMoves(_libraryManager, options, state, _store, _log); }
            catch (Exception ex) { _log.Warn("AudioRemover: couldn't follow moved videos: {0}", ex.Message); }

            // Started from the Restore button: exactly the backups left ticked there. From Scheduled Tasks: the path filter.
            var entries = Choose(state.Backups, ticked, filter, out var leftOut);
            foreach (var left in leftOut)
                _log.Info("AudioRemover: left the backup {0} alone: one backup per file is restored in a run, and {1} has another one chosen", left.BackupPath, left.OriginalPath);

            runLog.Summary("AudioRemover: restoring {0} backups. Details: {1}", entries.Count, runLog.FileName);
            var restored = 0;
            var newer = 0;
            for (var i = 0; i < entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report(100.0 * i / entries.Count);

                var entry = TrueOriginal(state, entries[i]);
                if (entry == null) continue;

                // The file there now may be a newer copy (replaced by a better rip or an upgrade since the backup was made):
                // it is never deleted. A run for everything leaves such a file alone; a line ticked on its own is restored
                // and the newer copy is kept beside it under another name.
                string setAside = null;
                if (!IsOurs(state.Backups, entry, _otherPlugin))
                {
                    if (ticked == null || entries.Count > 1)
                    {
                        newer++;
                        _log.Warn("AudioRemover: left {0} alone: the video there now isn't the file AudioRemover wrote (it was replaced or changed since the backup). " +
                                  "To put the backup back anyway, tick only this line and restore it; the present file is then kept as {1}", entry.OriginalPath, Path.GetFileName(entry.OriginalPath) + Leftovers.NewerSuffix);
                        continue;
                    }
                    setAside = BackupManager.NewerCopyName(entry.OriginalPath);
                }

                _libraryMonitor.ReportFileSystemChangeBeginning(entry.OriginalPath);
                state.InProgress = entry.OriginalPath;
                _store.Save(state);
                try
                {
                    var backupGone = BackupManager.Restore(entry, setAside);
                    if (setAside != null) _log.Warn("AudioRemover: the newer copy of {0} that was there is kept as {1}", entry.OriginalPath, setAside);
                    if (backupGone) state.Backups.Remove(entry);
                    else _log.Warn("AudioRemover: {0} is restored, but its backup {1} couldn't be deleted (read-only or in use); it stays on the list", entry.OriginalPath, entry.BackupPath);
                    // Restored on purpose: later runs leave it alone, even after settings change.
                    state.MarkRestored(entry.OriginalPath);
                    restored++;
                    _log.Info("AudioRemover: restored {0}", entry.OriginalPath);
                    if (!entry.Superseded) DropLaterCopies(state, entry.OriginalPath);
                }
                catch (Exception ex)
                {
                    _log.ErrorException("AudioRemover: could not restore {0}", ex, entry.OriginalPath);
                }
                finally
                {
                    state.InProgress = null;
                    _libraryMonitor.ReportFileSystemChangeComplete(entry.OriginalPath, true);
                }
                _store.Save(state);
            }

            _store.Save(state);
            progress.Report(100);
            runLog.Summary("AudioRemover: restored {0} of {1} backups. Details: {2}", restored, entries.Count, runLog.FileName);
            if (newer > 0)
                runLog.Summary("AudioRemover: {0} left alone because the video there now is a newer copy than the one AudioRemover changed. Tick one such line on its own to restore it; the newer copy is then kept beside it.", newer);
        }
    }
}
