using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// Notices a media share that goes away while a run is going. Every video on it would fail with the same error, so
    /// the run leaves the rest of that share's videos for the next run, with one line in the log. Libraries on other
    /// drives or shares go on. Used by several threads.
    /// </summary>
    public sealed class ShareWatch
    {
        /// <summary>
        /// Windows can answer for a folder from its cache for some seconds after the share went away. This many files in a
        /// row that couldn't be reached count as "away" even while the folder still seems to be there.
        /// </summary>
        internal const int UnreachableInARow = 5;

        private readonly object _lock = new object();
        private readonly List<string> _folders;
        private readonly Func<string, bool> _folderIsUp;
        private readonly Action<string> _say;
        private readonly HashSet<string> _away = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _inARow = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <param name="libraryFolders">The ticked libraries' folders, each ending in a separator.</param>
        /// <param name="say">Gets the one line about folders that went away.</param>
        public ShareWatch(IEnumerable<string> libraryFolders, Action<string> say, Func<string, bool> folderIsUp = null)
        {
            _folders = (libraryFolders ?? Enumerable.Empty<string>()).Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(f => f.Length).ToList();
            _say = say;
            _folderIsUp = folderIsUp ?? IsUp;
        }

        /// <summary>What the run's status says when a share went away, or null.</summary>
        public string Problem
        {
            get
            {
                lock (_lock)
                    return _away.Count == 0 ? null
                        : (_away.Count == 1 ? "the library folder " : "the library folders ") + string.Join(", ", _away.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) +
                          " could not be reached any more";
            }
        }

        /// <summary>Whether this video's share was found to be away earlier in the run.</summary>
        public bool IsAway(string path)
        {
            lock (_lock) return _away.Count > 0 && FolderOf(path) is string folder && _away.Contains(folder);
        }

        /// <summary>A video failed: true when that is because its share is away.</summary>
        /// <param name="error">What was thrown, if anything.</param>
        public bool FailedByShare(string path, Exception error = null)
        {
            lock (_lock)
            {
                var folder = FolderOf(path);
                if (folder == null) return false;
                if (_away.Contains(folder)) return true;
                if (Up(folder))
                {
                    if (!CouldNotReach(error))
                    {
                        _inARow.Remove(folder);
                        return false;
                    }
                    _inARow.TryGetValue(folder, out var before);
                    _inARow[folder] = before + 1;
                    if (before + 1 < UnreachableInARow) return false;
                }
                _away.Add(folder);
                // Its other folders usually went with it: named in the same line, not each after a failure of its own.
                foreach (var other in _folders) if (!_away.Contains(other) && !Up(other)) _away.Add(other);
                _say?.Invoke(Problem + ". The videos in " + (_away.Count == 1 ? "it" : "them") +
                             " that weren't done yet are left for the next run; check that the share is up and that Emby can sign in to it.");
                return true;
            }
        }

        /// <summary>A video was read without trouble.</summary>
        public void Worked(string path)
        {
            lock (_lock) if (_inARow.Count > 0 && FolderOf(path) is string folder) _inARow.Remove(folder);
        }

        /// <summary>Before working on a video: false when its share is away (looked at only when the file isn't there).</summary>
        public bool CanReach(string path)
        {
            if (IsAway(path)) return false;
            return File.Exists(path) || !FailedByShare(path);
        }

        /// <summary>A network or disk error, and not simply a file or folder that isn't there.</summary>
        internal static bool CouldNotReach(Exception error) =>
            error is IOException && !(error is FileNotFoundException) && !(error is DirectoryNotFoundException);

        private string FolderOf(string path) =>
            path == null ? null : _folders.FirstOrDefault(f => path.StartsWith(f, StringComparison.OrdinalIgnoreCase));

        private bool Up(string folder)
        {
            try { return _folderIsUp(folder); }
            catch (Exception) { return false; }
        }

        // There but empty counts as away: that is what a share that isn't mounted looks like on Linux. A \\server\share
        // path is either reached (listing it works) or not.
        private static bool IsUp(string folder)
        {
            if (!Directory.Exists(folder)) return false;
            return Directory.EnumerateFileSystemEntries(folder).Any() || folder.StartsWith(@"\\", StringComparison.Ordinal);
        }
    }
}
