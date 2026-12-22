using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Serialization;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// SubTools' (SubRemover's) and MediaHealth's own lists of backups, read from their records. All three plugins rewrite the same
    /// videos: when a video isn't the file AudioRemover wrote any more, this tells "another plugin changed that same file
    /// since" (AudioRemover's backup still holds the original) from "a new copy was put there" (it needs a backup of its own).
    /// </summary>
    public class OtherPluginRecord
    {
        public const string FileName = SubRemoverChecks.FileName;
        public const string MediaHealthFileName = "Emby.MediaHealth.state.json";

        // Only the parts needed here; the JSON reader skips the rest of the file. Public, so any JSON reader can fill them.
        public class SavedState
        {
            public List<SavedBackup> Backups { get; set; }
        }

        public class SavedBackup
        {
            public string OriginalPath { get; set; }
            public string BackupPath { get; set; }
            public FileStamp Result { get; set; }
            public List<FileStamp> StartedFrom { get; set; }
            public bool Superseded { get; set; }
        }

        /// <summary>One plugin's record, read again when its file changed: that plugin may save it while a run here is going.</summary>
        private sealed class Source
        {
            public Func<List<SavedBackup>> Read;
            public Func<FileStamp> Version;
            private FileStamp _readVersion;
            private List<SavedBackup> _backups;

            // One caller at a time: several videos may be worked on side by side.
            public List<SavedBackup> Backups()
            {
                lock (Read) return ReadBackups();
            }

            private List<SavedBackup> ReadBackups()
            {
                var version = Version();
                if (version == null) return new List<SavedBackup>();
                if (_backups != null && version.Matches(_readVersion)) return _backups;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var read = Read();
                        if (read != null)
                        {
                            _readVersion = version;
                            return _backups = read.Where(b => b?.OriginalPath != null).ToList();
                        }
                    }
                    catch (Exception)
                    {
                    }
                    System.Threading.Thread.Sleep(200);
                }
                // Can't be told: a file that isn't ours then counts as a new copy, which only costs a second backup.
                return new List<SavedBackup>();
            }
        }

        private readonly List<Source> _sources;
        private readonly Func<string, FileStamp> _stampOf;

        public OtherPluginRecord(string configurationsFolder, IJsonSerializer json)
        {
            _sources = new[] { FileName, MediaHealthFileName }.Select(name =>
            {
                var path = Path.Combine(configurationsFolder, name);
                return new Source { Version = () => MovedVideos.StampOrNull(path), Read = () => json.DeserializeFromFile<SavedState>(path)?.Backups };
            }).ToList();
            _stampOf = MovedVideos.StampOrNull;
        }

        /// <summary>For tests: a fixed list.</summary>
        internal OtherPluginRecord(List<SavedBackup> backups, Func<string, FileStamp> stampOf)
        {
            _sources = new List<Source> { new Source { Version = () => new FileStamp(), Read = () => backups } };
            _stampOf = stampOf;
        }

        private IEnumerable<SavedBackup> WroteIt(string path, FileStamp current) =>
            current == null
                ? Enumerable.Empty<SavedBackup>()
                : _sources.SelectMany(x => x.Backups()).Where(b => !b.Superseded && b.Result != null && b.Result.Matches(current)
                                       && string.Equals(b.OriginalPath, path, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether the file as it is now was written by one of the other plugins.</summary>
        public bool Wrote(string path, FileStamp current) => WroteIt(path, current).Any();

        /// <summary>
        /// Whether the other plugins made the present file, in one or more steps, out of <paramref name="ours"/>, the file
        /// this plugin wrote last. Versions before the one that notes what a rewrite started from kept that file as their backup.
        /// </summary>
        public bool ChangedInPlace(string path, FileStamp ours, FileStamp current)
        {
            if (ours == null || current == null) return false;
            var seen = new List<FileStamp>();
            var todo = new Stack<FileStamp>();
            todo.Push(current);
            while (todo.Count > 0)
            {
                var file = todo.Pop();
                if (seen.Any(file.Matches)) continue;
                seen.Add(file);
                foreach (var b in WroteIt(path, file).ToList())
                {
                    var from = (b.StartedFrom ?? new List<FileStamp>()).Where(x => x != null).ToList();
                    if (from.Count == 0 && b.BackupPath != null && _stampOf(b.BackupPath) is FileStamp kept) from.Add(kept);
                    if (from.Any(ours.Matches)) return true;
                    foreach (var x in from) todo.Push(x);
                }
            }
            return false;
        }
    }
}
