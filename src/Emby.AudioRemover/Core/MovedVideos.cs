using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// Videos moved on the share since an earlier run, or whose folder was: their "already done" record, backup and
    /// "restored" mark follow them to the new path. Found by file name among the videos Emby lists now - no folder is
    /// scanned - and, for "already done", by the same size and date, which a move keeps.
    /// </summary>
    public static class MovedVideos
    {
        public sealed class Move
        {
            public string From { get; set; }
            public string To { get; set; }
        }

        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        /// <param name="current">The videos this run checks, at their paths now.</param>
        /// <param name="exists">Whether a file is there; only asked about a recorded path once a video of the same name turns up.</param>
        /// <param name="stampOf">A file's size and date; null when it can't be read.</param>
        /// <returns>Each video that was found at a new path, once.</returns>
        public static List<Move> Reconnect(AudioRemoverState state, IReadOnlyCollection<string> current, Func<string, bool> exists, Func<string, FileStamp> stampOf)
        {
            var renamed = FollowRenames(state, exists);
            var moves = ReconnectByName(state, current, exists, stampOf);
            // Renamed by MediaHealth and moved again since: one step for the caller.
            foreach (var r in renamed)
            {
                var again = moves.FirstOrDefault(m => Paths.Equals(m.From, r.To));
                if (again == null) continue;
                r.To = again.To;
                moves.Remove(again);
            }
            return renamed.Concat(moves).ToList();
        }

        /// <summary>
        /// MediaHealth renames folders (a wrong year or title) and episodes. Its list says which name became which, so
        /// everything on record follows, also where two episodes swapped names and nothing looks gone.
        /// </summary>
        internal static List<Move> FollowRenames(AudioRemoverState state, Func<string, bool> exists)
        {
            var none = new List<Move>();
            var seen = state.RenamesSeen;
            // Renames from before this version were followed by file name, or not at all: only later ones count.
            if (seen == 0) { state.RenamesSeen = DateTime.UtcNow.Ticks; return none; }
            var batches = RenameList.Read(seen);
            if (batches == null || batches.Count == 0) return none;
            state.RenamesSeen = batches.Max(b => b.TicksUtc);

            // All batches as one step: where each first name ended up.
            var map = new Dictionary<string, string>(Paths);
            foreach (var batch in batches.OrderBy(b => b.TicksUtc))
            {
                var next = new Dictionary<string, string>(Paths);
                foreach (var m in map) next[m.Key] = batch.Paths.TryGetValue(m.Value, out var on) ? on : m.Value;
                var reached = new HashSet<string>(map.Values, Paths);
                foreach (var p in batch.Paths) if (!reached.Contains(p.Key) && !next.ContainsKey(p.Key)) next[p.Key] = p.Value;
                map = next;
            }
            // Put back by hand since: the old name is there again and the new one isn't.
            foreach (var m in map.ToList())
                if (Paths.Equals(m.Key, m.Value) || exists(m.Key) && !exists(m.Value)) map.Remove(m.Key);
            if (map.Count == 0) return none;

            var followed = new HashSet<string>(Paths);
            string To(string path)
            {
                if (path == null || !map.TryGetValue(path, out var to)) return path;
                followed.Add(path);
                return to;
            }
            void Keys<T>(Dictionary<string, T> records, Func<string, string> to)
            {
                var all = records.ToList();
                // Taken out first: one video's new name can be another's old one.
                var moving = all.Select(r => new KeyValuePair<string, T>(to(r.Key), r.Value)).ToList();
                if (all.Zip(moving, (a, b) => a.Key == b.Key).All(same => same)) return;
                foreach (var r in all.Zip(moving, (a, b) => new { a.Key, New = b.Key }).Where(r => r.Key != r.New)) records.Remove(r.Key);
                foreach (var r in all.Zip(moving, (a, b) => new { a.Key, New = b.Key, b.Value }).Where(r => r.Key != r.New)) records[r.New] = r.Value;
            }
            Keys(state.Processed, To);
            Keys(state.Failures, To);
            Keys(state.WaitingSince, To);
            for (var i = 0; i < state.Restored.Count; i++) state.Restored[i] = To(state.Restored[i]);
            foreach (var backup in state.Backups.Where(b => b.OriginalPath != null && map.ContainsKey(b.OriginalPath)).ToList())
            {
                var old = backup.OriginalPath;
                backup.OriginalPath = To(old);
                if (backup.BackupPath == null || !Paths.Equals(Path.GetDirectoryName(backup.BackupPath), Path.GetDirectoryName(old))) continue;
                // Next to the video: under its new name, or still under the old one in the renamed folder.
                var name = Path.GetFileName(backup.BackupPath);
                var folder = Path.GetDirectoryName(backup.OriginalPath);
                var renamed = name.StartsWith(Path.GetFileName(old), StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(folder, Path.GetFileName(backup.OriginalPath) + name.Substring(Path.GetFileName(old).Length)) : null;
                backup.BackupPath = new[] { renamed, Path.Combine(folder, name) }.FirstOrDefault(p => p != null && exists(p)) ?? backup.BackupPath;
            }
            return followed.Select(f => new Move { From = f, To = map[f] }).ToList();
        }

        private static List<Move> ReconnectByName(AudioRemoverState state, IReadOnlyCollection<string> current, Func<string, bool> exists, Func<string, FileStamp> stampOf)
        {
            var now = new HashSet<string>(current, Paths);
            var byName = current.GroupBy(Path.GetFileName, Paths).ToDictionary(g => g.Key, g => g.ToList(), Paths);
            List<string> SameName(string old) => byName.TryGetValue(Path.GetFileName(old), out var found) ? found : new List<string>();
            var moved = new Dictionary<string, string>(Paths);

            // Already done: the same file, gone from where it was.
            foreach (var old in state.Processed.Keys.Where(k => !now.Contains(k)).ToList())
            {
                var stamp = state.Processed[old];
                var to = SameName(old).FirstOrDefault(c => !state.Processed.ContainsKey(c) && stamp.Matches(stampOf(c)));
                if (to == null || exists(old)) continue;
                state.Processed.Remove(old);
                state.Processed[to] = stamp;
                moved[old] = to;
            }

            // Only the one video of that name, gone from where it was: enough for a "restored" mark, not for a backup.
            string NewPath(string old)
            {
                if (moved.TryGetValue(old, out var to)) return to;
                var same = SameName(old);
                return same.Count == 1 && !exists(old) ? same[0] : null;
            }

            // A backup follows its video only on evidence that it is the same video, never on the file name alone: a
            // different video of the same name would get the old backup, and a restore would overwrite it. Evidence:
            // its "already done" record moved (above), the backup file lies next to it, or the file is the one
            // AudioRemover wrote when it made the backup.
            string NewPathOfBackup(BackupEntry backup)
            {
                var old = backup.OriginalPath;
                if (moved.TryGetValue(old, out var to)) return to;
                if (exists(old)) return null;
                var sideBySide = Paths.Equals(backup.BackupPath, old + BackupPaths.SideBySideSuffix);
                var found = SameName(old)
                    .Where(c => sideBySide ? exists(c + BackupPaths.SideBySideSuffix) : BackupLedger.IsOurOutput(backup, stampOf(c)))
                    .ToList();
                return found.Count == 1 ? found[0] : null;
            }

            foreach (var backup in state.Backups.Where(b => !now.Contains(b.OriginalPath)).ToList())
            {
                var to = NewPathOfBackup(backup);
                if (to == null) continue;
                // A video there with a backup of its own is another video.
                if (!backup.Superseded && state.Backups.Any(b => b != backup && !b.Superseded && Paths.Equals(b.OriginalPath, to))) continue;
                // Next to the video it moved along; in the backup folder it stayed, and only where it goes back changes.
                if (Paths.Equals(backup.BackupPath, backup.OriginalPath + BackupPaths.SideBySideSuffix))
                {
                    if (!exists(to + BackupPaths.SideBySideSuffix)) continue;
                    backup.BackupPath = to + BackupPaths.SideBySideSuffix;
                }
                moved[backup.OriginalPath] = to;
                backup.OriginalPath = to;
            }

            for (var i = 0; i < state.Restored.Count; i++)
            {
                var old = state.Restored[i];
                if (now.Contains(old)) continue;
                var to = NewPath(old);
                if (to == null || state.IsRestored(to)) continue;
                state.Restored[i] = to;
                moved[old] = to;
            }

            return moved.Select(m => new Move { From = m.Key, To = m.Value }).ToList();
        }

        /// <summary>A file's size and date, or null when it can't be read: it then just isn't matched.</summary>
        public static FileStamp StampOrNull(string path)
        {
            try
            {
                return File.Exists(path) ? FileStamp.Of(path) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
