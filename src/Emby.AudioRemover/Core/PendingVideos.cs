using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// New videos waiting for AudioRemover: collected as Emby adds them, then handed to one run as a batch.
    /// </summary>
    public sealed class PendingVideos
    {
        private readonly object _lock = new object();
        private string _file;
        private HashSet<string> _paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public void Add(string path)
        {
            lock (_lock)
                if (_paths.Add(path)) Save();
        }

        /// <summary>
        /// Keeps the list in this file too, and takes back what an Emby restart left in it: Emby reports a new video only
        /// once, so one still waiting then would never get its run.
        /// </summary>
        /// <returns>How many videos were left from before.</returns>
        public int KeepIn(string file)
        {
            lock (_lock)
            {
                _file = file;
                try
                {
                    if (File.Exists(file))
                        foreach (var line in File.ReadAllLines(file))
                            if (line.Trim().Length > 0) _paths.Add(line.Trim());
                }
                catch (Exception) { }
                return _paths.Count;
            }
        }

        // Never throws: without the file the list still works until Emby stops.
        private void Save()
        {
            if (_file == null) return;
            try
            {
                if (_paths.Count == 0) File.Delete(_file);
                else File.WriteAllLines(_file, _paths);
            }
            catch (Exception) { }
        }

        public int Count
        {
            get { lock (_lock) return _paths.Count; }
        }

        /// <returns>The waiting videos, now empty again; null when none were waiting.</returns>
        public HashSet<string> Take()
        {
            lock (_lock)
            {
                if (_paths.Count == 0) return null;
                var taken = _paths;
                _paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Save();
                return taken;
            }
        }

        public void AddRange(IEnumerable<string> paths)
        {
            lock (_lock)
            {
                foreach (var p in paths ?? Enumerable.Empty<string>()) _paths.Add(p);
                Save();
            }
        }
    }
}
