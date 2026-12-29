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

        /// <summary>Another plugin's list of rewrites (<see cref="RewriteList"/>), read again when it changed.</summary>
        private sealed class Rewrites
        {
            private readonly string _path;
            private FileStamp _version;
            private List<RewriteList.Rewrite> _read;

            public Rewrites(string path)
            {
                _path = path;
            }

            /// <summary>What the file with this size and date was made from. Not by path: the video may have been moved since.</summary>
            public List<FileStamp> StartOf(FileStamp file)
            {
                lock (this)
                {
                    var version = MovedVideos.StampOrNull(_path);
                    if (version == null) return new List<FileStamp>();
                    if (_read == null || !version.Matches(_version))
                    {
                        try
                        {
                            _read = RewriteList.Read(_path);
                            _version = version;
                        }
                        catch (Exception)
                        {
                            if (_read == null) return new List<FileStamp>();
                        }
                    }
                    return _read.Where(r => r.To.Matches(file)).Select(r => r.From).ToList();
                }
            }
        }

        private readonly List<Source> _sources;
        private readonly List<Rewrites> _rewrites = new List<Rewrites>();
        private readonly Func<string, FileStamp> _stampOf;

        public OtherPluginRecord(string configurationsFolder, IJsonSerializer json)
        {
            _sources = new[] { FileName, MediaHealthFileName }.Select(name =>
            {
                var path = Path.Combine(configurationsFolder, name);
                return new Source { Version = () => MovedVideos.StampOrNull(path), Read = () => json.DeserializeFromFile<SavedState>(path)?.Backups };
            }).ToList();
            _rewrites = new[] { RewriteList.SubToolsFile, RewriteList.MediaHealthFile }
                .Select(name => new Rewrites(RewriteList.PathIn(configurationsFolder, name))).ToList();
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
        public bool Wrote(string path, FileStamp current) =>
            WroteIt(path, current).Any() || (current != null && _rewrites.Any(r => r.StartOf(current).Count > 0));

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
                // Also rewrites whose backup is gone, or that made none.
                foreach (var x in _rewrites.SelectMany(r => r.StartOf(file)))
                {
                    if (ours.Matches(x)) return true;
                    todo.Push(x);
                }
            }
            return false;
        }
    }
}
