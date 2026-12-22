using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Serialization;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// SubTools' (SubRemover's) own list of backups, read from its record. Both plugins rewrite the same videos: when a
    /// video isn't the file AudioRemover wrote any more, this tells "SubTools changed that same file since" (AudioRemover's
    /// backup still holds the original) from "a new copy was put there" (it needs a backup of its own).
    /// </summary>
    public class OtherPluginRecord
    {
        public const string FileName = SubRemoverChecks.FileName;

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

        private readonly Func<List<SavedBackup>> _read;
        private readonly Func<string, FileStamp> _stampOf;
        private readonly Func<FileStamp> _version;
        private FileStamp _readVersion;
        private List<SavedBackup> _backups;

        public OtherPluginRecord(string configurationsFolder, IJsonSerializer json)
        {
            var path = Path.Combine(configurationsFolder, FileName);
            _version = () => MovedVideos.StampOrNull(path);
            _read = () => json.DeserializeFromFile<SavedState>(path)?.Backups;
            _stampOf = MovedVideos.StampOrNull;
        }

        /// <summary>For tests: a fixed list.</summary>
        internal OtherPluginRecord(List<SavedBackup> backups, Func<string, FileStamp> stampOf)
        {
            _version = () => new FileStamp();
            _read = () => backups;
            _stampOf = stampOf;
        }

        // Read again when the file changed: the other plugin may save it while a run here is going.
        // One caller at a time: several videos may be worked on side by side.
        private List<SavedBackup> Backups()
        {
            lock (_read) return ReadBackups();
        }

        private List<SavedBackup> ReadBackups()
        {
            var version = _version();
            if (version == null) return new List<SavedBackup>();
            if (_backups != null && version.Matches(_readVersion)) return _backups;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var read = _read();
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

        private IEnumerable<SavedBackup> WroteIt(string path, FileStamp current) =>
            current == null
                ? Enumerable.Empty<SavedBackup>()
                : Backups().Where(b => !b.Superseded && b.Result != null && b.Result.Matches(current)
                                       && string.Equals(b.OriginalPath, path, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether the file as it is now was written by the other plugin.</summary>
        public bool Wrote(string path, FileStamp current) => WroteIt(path, current).Any();

        /// <summary>
        /// Whether the other plugin made the present file out of <paramref name="ours"/>, the file this plugin wrote last.
        /// Its versions before the one that notes what a rewrite started from kept that file as their backup.
        /// </summary>
        public bool ChangedInPlace(string path, FileStamp ours, FileStamp current) =>
            ours != null && WroteIt(path, current).Any(b => b.StartedFrom != null && b.StartedFrom.Count > 0
                ? b.StartedFrom.Any(ours.Matches)
                : b.BackupPath != null && ours.Matches(_stampOf(b.BackupPath)));
    }
}
