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
        /// The backup of an earlier file with this name: the file was replaced by a new copy since. Kept and listed, but
        /// never taken for the new file's original, and only restored when it is ticked on its own.
        /// </summary>
        public bool Superseded { get; set; }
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
        public string LogFile { get; set; }

        /// <summary>Set when the run stopped before checking any videos, e.g. no libraries selected.</summary>
        public string Problem { get; set; }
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

        /// <summary>The video being changed right now, so leftovers can be cleaned up if Emby stops mid-way.</summary>
        public string InProgress { get; set; }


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
                Processed = new Dictionary<string, FileStamp>(Processed, StringComparer.OrdinalIgnoreCase),
                Restored = new List<string>(Restored),
                Failures = new Dictionary<string, FailureRecord>(Failures, StringComparer.OrdinalIgnoreCase),
                // Copies: a test run may point them at moved videos, and that mustn't reach the real list.
                Backups = Backups.Select(b => new BackupEntry { OriginalPath = b.OriginalPath, BackupPath = b.BackupPath, CreatedUtc = b.CreatedUtc, Changes = b.Changes, Result = b.Result, Superseded = b.Superseded }).ToList()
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

        public AudioRemoverState Load()
        {
            lock (Lock)
            {
                if (!File.Exists(_path)) return new AudioRemoverState();
                var state = _json.DeserializeFromFile<AudioRemoverState>(_path) ?? new AudioRemoverState();
                state.Processed = new Dictionary<string, FileStamp>(state.Processed ?? new Dictionary<string, FileStamp>(), StringComparer.OrdinalIgnoreCase);
                state.Backups = state.Backups ?? new List<BackupEntry>();
                state.Restored = state.Restored ?? new List<string>();
                state.Failures = new Dictionary<string, FailureRecord>(state.Failures ?? new Dictionary<string, FailureRecord>(), StringComparer.OrdinalIgnoreCase);
                return state;
            }
        }

        public void Save(AudioRemoverState state)
        {
            lock (Lock)
            {
                var temp = _path + ".tmp";
                _json.SerializeToFile(state, temp);
                // One step, so a crash never leaves the record (and the list of backups) half-written or missing.
                if (File.Exists(_path)) File.Replace(temp, _path, null);
                else File.Move(temp, _path);
            }
        }
    }
}
