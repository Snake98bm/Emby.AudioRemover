using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Serialization;

namespace Emby.AudioRemover.Core
{
    public class FileStamp
    {
        public long Size { get; set; }
        public long LastWriteTicksUtc { get; set; }

        public static FileStamp Of(string path)
        {
            var info = new FileInfo(path);
            return new FileStamp { Size = info.Length, LastWriteTicksUtc = info.LastWriteTimeUtc.Ticks };
        }

        public bool Matches(FileStamp other) =>
            other != null && other.Size == Size && other.LastWriteTicksUtc == LastWriteTicksUtc;
    }

    public class BackupEntry
    {
        public string OriginalPath { get; set; }
        public string BackupPath { get; set; }
        public DateTime CreatedUtc { get; set; }

        /// <summary>What AudioRemover changed (see BackupNotes), shown in the restore list. Null for backups made before 1.0.1.</summary>
        public List<string> Changes { get; set; }

        /// <summary>
        /// Size and date of the file AudioRemover put in the original's place (the latest rewrite). Tells a later run that
        /// the file is still that one, and not a new copy someone put there. Null for backups made before 1.0.8.
        /// </summary>
        public FileStamp Result { get; set; }

        /// <summary>
        /// Size and date of the files its rewrites started from, newest last. SubTools looks here to tell a video changed by
        /// AudioRemover from a new copy. Null for backups made before 1.2.
        /// </summary>
        public List<FileStamp> StartedFrom { get; set; }

        /// <summary>
        /// The backup of an earlier file with this name: the file was replaced by a new copy since. Kept and listed, but
        /// never taken for the new file's original, and only restored when it is ticked on its own.
        /// </summary>
        public bool Superseded { get; set; }

        /// <summary>When a later rewrite last used this backup as the original; null when none has.</summary>
        public DateTime? LastUsedUtc { get; set; }

        /// <summary>Where "Delete backups older than (days)" counts from: the latest change it undoes.</summary>
        public DateTime AgeFromUtc() => LastUsedUtc.HasValue && LastUsedUtc.Value > CreatedUtc ? LastUsedUtc.Value : CreatedUtc;
    }

    /// <summary>A video whose rewrite failed: the file as it was then, and how many runs in a row it failed.</summary>
    public class FailureRecord
    {
        public FileStamp Stamp { get; set; }
        public int Count { get; set; }
        public DateTime LastFailureUtc { get; set; }

        /// <summary>Why the last try failed (ffmpeg's error or the check that rejected the new file), so it outlives the run log.</summary>
        public string LastError { get; set; }

        /// <summary>
        /// Which checks the failures were counted with. Failures from older versions (0) don't stop a video: 1.1.0 fixed
        /// the length check that wrongly failed Godzilla: King of the Monsters, so such videos get tried again.
        /// </summary>
        public int Checks { get; set; }

        public const int CurrentChecks = 1;
    }

    /// <summary>A file whose original is waiting under another name to be put back (see <see cref="Leftovers.PutBackMissing"/>).</summary>
    public class MissingOriginal
    {
        public string Path { get; set; }
        public string From { get; set; }
    }

    public class RunSummary
    {
        public DateTime FinishedUtc { get; set; }
        public bool DryRun { get; set; }
        public int Changed { get; set; }
        public int WouldChange { get; set; }
        public int NothingToDo { get; set; }
        public int AlreadyDone { get; set; }
        public int Failed { get; set; }

        /// <summary>Videos left unchanged because the disk didn't have room to rewrite them.</summary>
        public int NoSpace { get; set; }

        /// <summary>Videos left alone because their rewrite failed too often.</summary>
        public int GivenUp { get; set; }

        /// <summary>Videos left for a later run: waiting for SubTools, or for something that wasn't working.</summary>
        public int Later { get; set; }

        /// <summary>How many of <see cref="Later"/> wait for SubTools to check them first.</summary>
        public int WaitingForSubTools { get; set; }

        public string LogFile { get; set; }

        /// <summary>Set when the run stopped before checking any videos, e.g. no libraries selected.</summary>
        public string Problem { get; set; }

        /// <summary>The run did start, but a media share went away: <see cref="Problem"/> says which.</summary>
        public bool StoppedEarly { get; set; }
    }

    public class AudioRemoverState
    {
        public RunSummary LastRun { get; set; }

        public Dictionary<string, FileStamp> Processed { get; set; } = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        public List<BackupEntry> Backups { get; set; } = new List<BackupEntry>();
        public string SettingsSignature { get; set; }

        /// <summary>
        /// Rewrites that failed, by video. After <see cref="MaxFailures"/> failures of the same file it is left alone,
        /// instead of writing (and throwing away) a full copy every night, until the file changes.
        /// </summary>
        public Dictionary<string, FailureRecord> Failures { get; set; } = new Dictionary<string, FailureRecord>(StringComparer.OrdinalIgnoreCase);

        public const int MaxFailures = 2;

        /// <returns>How many times in a row this file has now failed.</returns>
        public int RecordFailure(string path, FileStamp stamp, DateTime nowUtc, string error = null)
        {
            if (!Failures.TryGetValue(path, out var record) || record.Stamp == null || !record.Stamp.Matches(stamp)
                || record.Checks < FailureRecord.CurrentChecks)
                record = Failures[path] = new FailureRecord { Stamp = stamp, Checks = FailureRecord.CurrentChecks };
            record.Count++;
            record.LastFailureUtc = nowUtc;
            record.LastError = Shorten(error);
            return record.Count;
        }

        internal static string Shorten(string error, int max = 1000) =>
            string.IsNullOrWhiteSpace(error) ? null : error.Length <= max ? error.Trim() : error.Substring(0, max).Trim() + " ...";

        /// <returns>true when this same file has failed <see cref="MaxFailures"/> times or more.</returns>
        public bool GaveUpOn(string path, FileStamp stamp, out FailureRecord record) =>
            Failures.TryGetValue(path, out record) && record?.Stamp != null && record.Stamp.Matches(stamp) && record.Count >= MaxFailures
            && record.Checks >= FailureRecord.CurrentChecks;

        /// <summary>Videos put back by the restore task. They are left alone until "Re-check every video" is used.</summary>
        public List<string> Restored { get; set; } = new List<string>();

        /// <summary>Up to when MediaHealth's list of renames (<see cref="RenameList"/>) was followed, in UTC ticks. 0: never yet.</summary>
        public long RenamesSeen { get; set; }

        /// <summary>
        /// Since when a video has waited for SubTools to check it. After <see cref="LongestWaitDays"/> days it is done
        /// without: SubTools may be in test mode or not cover its library, and would never get to it.
        /// </summary>
        public Dictionary<string, DateTime> WaitingSince { get; set; } = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public const int LongestWaitDays = 14;

        /// <returns>false when the video has waited long enough.</returns>
        public bool KeepWaiting(string path, DateTime nowUtc)
        {
            if (!WaitingSince.TryGetValue(path, out var since)) WaitingSince[path] = since = nowUtc;
            return nowUtc - since < TimeSpan.FromDays(LongestWaitDays);
        }

        /// <summary>The videos left alone after too many failures, unchanged since, with why; newest first.</summary>
        public List<KeyValuePair<string, FailureRecord>> GivenUpVideos(Func<string, FileStamp> stampOf) =>
            Failures.Where(f => f.Value != null && f.Value.Count >= MaxFailures && stampOf(f.Key) is FileStamp now && GaveUpOn(f.Key, now, out _))
                .OrderByDescending(f => f.Value.LastFailureUtc).ToList();

        /// <summary>The video being changed right now, so leftovers can be cleaned up if Emby stops mid-way.</summary>
        public string InProgress { get; set; }

        /// <summary>
        /// The backup being made of <see cref="InProgress"/>: noted before the swap, cleared once the backup is on the list.
        /// A hard stop in between would otherwise leave a backup that no list knows, or a half copy taken for one.
        /// </summary>
        public string InProgressBackup { get; set; }

        /// <summary>Files a failed swap left without their original (the share went away in between), and where it is.</summary>
        public List<MissingOriginal> MissingOriginals { get; set; } = new List<MissingOriginal>();

        public bool IsRestored(string path) => Restored.Contains(path, StringComparer.OrdinalIgnoreCase);

        public void MarkRestored(string path)
        {
            if (!IsRestored(path)) Restored.Add(path);
        }

        /// <summary>A settings change means every video needs checking again, except ones the user restored on purpose.</summary>
        /// <returns>true when videos had been checked before and now will be again.</returns>
        public bool ApplySettingsSignature(string signature)
        {
            if (SettingsSignature == signature) return false;
            var hadProcessed = Processed.Count > 0;
            Processed.Clear();
            Failures.Clear();
            SettingsSignature = signature;
            return hadProcessed;
        }

        public void ForgetEverything()
        {
            Processed.Clear();
            Failures.Clear();
            Restored.Clear();
        }

        /// <summary>
        /// For a test-mode run: the lists a real run with these settings would use, so the test shows what that run
        /// would do. This state isn't changed.
        /// </summary>
        public AudioRemoverState PreviewFor(string signature, bool recheckEverything)
        {
            var copy = new AudioRemoverState
            {
                SettingsSignature = SettingsSignature,
                RenamesSeen = RenamesSeen,
                Processed = new Dictionary<string, FileStamp>(Processed, StringComparer.OrdinalIgnoreCase),
                Restored = new List<string>(Restored),
                WaitingSince = new Dictionary<string, DateTime>(WaitingSince, StringComparer.OrdinalIgnoreCase),
                Failures = new Dictionary<string, FailureRecord>(Failures, StringComparer.OrdinalIgnoreCase),
                // Copies: a test run may point them at moved videos, and that mustn't reach the real list.
                Backups = Backups.Select(b => new BackupEntry { OriginalPath = b.OriginalPath, BackupPath = b.BackupPath, CreatedUtc = b.CreatedUtc, Changes = b.Changes, Result = b.Result, StartedFrom = b.StartedFrom, Superseded = b.Superseded, LastUsedUtc = b.LastUsedUtc }).ToList()
            };
            if (recheckEverything) copy.ForgetEverything();
            copy.ApplySettingsSignature(signature);
            return copy;
        }
    }

    // Kept out of the plugin options so the settings page never has to load thousands of processed paths.
    public class StateStore
    {
        private readonly string _path;
        private readonly IJsonSerializer _json;

        // Static: the remove and restore tasks and the settings page each have their own StateStore for the same file.
        private static readonly object Lock = new object();

        public StateStore(string folder, IJsonSerializer json)
        {
            _path = Path.Combine(folder, "Emby.AudioRemover.state.json");
            _json = json;
        }

        public const string PreviousSuffix = ".previous";

        /// <summary>Set when a load fell back to the second copy; the next run logs it as a warning and clears it.</summary>
        public static string LastFallback { get; set; }

        public AudioRemoverState Load()
        {
            lock (Lock)
            {
                var previous = _path + PreviousSuffix;
                if (!File.Exists(_path) && !File.Exists(previous)) return new AudioRemoverState();
                AudioRemoverState state = null;
                try
                {
                    if (File.Exists(_path) && new FileInfo(_path).Length > 0) state = _json.DeserializeFromFile<AudioRemoverState>(_path);
                }
                catch (Exception ex)
                {
                    if (!File.Exists(previous)) throw;
                    LastFallback = $"the record file {_path} couldn't be read ({ex.Message}); using the copy from the save before";
                }
                if (state == null && File.Exists(previous))
                {
                    // Main file missing, empty or unreadable (a power cut just after a save): set aside, the save before used.
                    LastFallback = LastFallback ?? $"the record file {_path} was missing or empty; using the copy from the save before";
                    try { if (File.Exists(_path)) File.Move(_path, _path + ".damaged-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)); } catch (Exception) { }
                    state = _json.DeserializeFromFile<AudioRemoverState>(previous);
                }
                state = state ?? new AudioRemoverState();
                state.Processed = new Dictionary<string, FileStamp>(state.Processed ?? new Dictionary<string, FileStamp>(), StringComparer.OrdinalIgnoreCase);
                state.Backups = state.Backups ?? new List<BackupEntry>();
                state.Restored = state.Restored ?? new List<string>();
                state.MissingOriginals = (state.MissingOriginals ?? new List<MissingOriginal>())
                    .Where(m => !string.IsNullOrEmpty(m?.Path) && !string.IsNullOrEmpty(m.From)).ToList();
                state.Failures = new Dictionary<string, FailureRecord>(state.Failures ?? new Dictionary<string, FailureRecord>(), StringComparer.OrdinalIgnoreCase);
                return state;
            }
        }

        /// <summary>Load, change and save as one step, so a save by another task in between isn't undone.</summary>
        public void Update(Action<AudioRemoverState> change)
        {
            lock (Lock)
            {
                var state = Load();
                change(state);
                Save(state);
            }
        }

        public void Save(AudioRemoverState state)
        {
            lock (Lock)
            {
                var temp = _path + ".tmp";
                _json.SerializeToFile(state, temp);
                // Through to the disk before the swap, so a power cut can't leave an empty record behind the new name.
                try { using (var f = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite)) f.Flush(true); } catch (Exception) { }
                // One step, so a crash never leaves the record (and the list of backups) half-written or missing; the
                // record before it is kept as a second copy to fall back on.
                if (File.Exists(_path) && new FileInfo(_path).Length > 0) File.Replace(temp, _path, _path + PreviousSuffix);
                else
                {
                    if (File.Exists(_path)) File.Delete(_path);
                    File.Move(temp, _path);
                }
            }
        }
    }
}
