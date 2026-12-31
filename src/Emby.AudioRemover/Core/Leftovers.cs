using System;
using System.Collections.Generic;
using System.IO;

namespace Emby.AudioRemover.Core
{
    /// <summary>Removes temporary files left next to a video when Emby stopped while AudioRemover was working on it.</summary>
    public static class Leftovers
    {
        public const string TempSuffix = ".audioremover-tmp";
        public const string RestoreSuffix = ".audioremover-restore";

        /// <summary>The original, set aside for the moment the new file is moved into its place.</summary>
        public const string OldSuffix = ".audioremover-old";

        /// <summary>
        /// A newer copy of a video that a restore put a backup back over: kept under this name, never deleted by AudioRemover.
        /// </summary>
        public const string NewerSuffix = ".audioremover-newer";

        /// <summary>
        /// After a crash between "original set aside" and "new file in place": puts the original back. When the video is
        /// there, the set-aside copy is a leftover and <see cref="Clean"/> deletes it.
        /// </summary>
        /// <returns>true when the original was put back.</returns>
        /// <param name="isListed">
        /// When given: a video left missing with a backup next to it under the backup name that is on no list (Emby stopped
        /// between the two renames of the next-to-the-video mode) gets that file back as the video.
        /// </param>
        public static bool PutBackOriginal(string videoPath, Func<string, bool> isListed = null)
        {
            try
            {
                if (File.Exists(videoPath)) return false;
                var aside = videoPath + OldSuffix;
                if (File.Exists(aside))
                {
                    File.Move(aside, videoPath);
                    return true;
                }
                var sideBySide = videoPath + BackupPaths.SideBySideSuffix;
                if (isListed != null && File.Exists(sideBySide) && !isListed(sideBySide))
                {
                    File.Move(sideBySide, videoPath);
                    return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// After a hard stop during a swap (see <see cref="AudioRemoverState.InProgressBackup"/>): a video left missing gets
        /// its original back from the fresh backup; a backup made but not listed is listed when the new file is in place,
        /// or deleted when the swap never happened (the video there is still the original). Call before <see cref="Clean"/>.
        /// </summary>
        /// <returns>What was done, for the log; null when nothing.</returns>
        public static string RepairSwap(AudioRemoverState state)
        {
            var video = state.InProgress;
            var backup = state.InProgressBackup;
            state.InProgressBackup = null;
            if (video == null || backup == null) return null;
            try
            {
                if (!File.Exists(backup)) return null;
                if (state.Backups.Exists(b => string.Equals(b.BackupPath, backup, StringComparison.OrdinalIgnoreCase))) return null;
                var sideBySide = backup.EndsWith(BackupPaths.SideBySideSuffix, StringComparison.OrdinalIgnoreCase);
                if (sideBySide && !File.Exists(video) && !File.Exists(video + OldSuffix))
                {
                    // Side by side: the original was moved to the backup name, the new file not yet in place.
                    File.Move(backup, video);
                    return "put the original of " + video + " back from the backup an interrupted run was making";
                }
                if (File.Exists(video + OldSuffix) || File.Exists(video + TempSuffix))
                {
                    // The swap never finished: the video is (or is put back as) the original; a copy in the backup folder
                    // may be half written and goes. Side by side, the file at the backup's name is not this run's.
                    if (sideBySide) return null;
                    BackupManager.DeleteFile(backup);
                    return "deleted the backup copy " + backup + " an interrupted run had started; the video is unchanged";
                }
                // The new file is in place: the backup holds the original and goes on the list.
                state.Backups.Add(new BackupEntry
                {
                    OriginalPath = video, BackupPath = backup, CreatedUtc = DateTime.UtcNow, Result = MovedVideos.StampOrNull(video),
                    Changes = new List<string> { "Backup from a run that was interrupted just after the new file was in place." }
                });
                return "listed the backup " + backup + " of " + video + " from an interrupted run";
            }
            catch (Exception ex)
            {
                return "couldn't tidy up after the interrupted run on " + video + ": " + ex.Message;
            }
        }

        /// <summary>Notes a file whose original a failed swap couldn't put back, so it is tried again.</summary>
        internal static void NoteMissing(AudioRemoverState state, string path, ReplaceResult result)
        {
            if (result.OriginalAt == null) return;
            lock (state)
            {
                state.MissingOriginals.RemoveAll(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
                state.MissingOriginals.Add(new MissingOriginal { Path = path, From = result.OriginalAt });
            }
        }

        /// <summary>
        /// Puts back the originals that a failed swap left under another name. What can't be reached yet stays noted for the
        /// next time; a file that is there again (put back by hand, or a new copy) is left alone.
        /// </summary>
        /// <returns>What was done, for the log.</returns>
        public static List<string> PutBackMissing(AudioRemoverState state)
        {
            var done = new List<string>();
            lock (state)
            {
                foreach (var missing in state.MissingOriginals.ToArray())
                {
                    try
                    {
                        if (File.Exists(missing.Path))
                        {
                            state.MissingOriginals.Remove(missing);
                            continue;
                        }
                        if (File.Exists(missing.From))
                        {
                            File.Move(missing.From, missing.Path);
                            state.MissingOriginals.Remove(missing);
                            done.Add("put the original of " + missing.Path + " back from " + missing.From);
                        }
                        else if (BackupCleanup.ConfirmedGone(missing.From) && BackupCleanup.ConfirmedGone(missing.Path))
                        {
                            state.MissingOriginals.Remove(missing);
                            done.Add("the original of " + missing.Path + " is no longer at " + missing.From + "; moved or deleted by hand");
                        }
                    }
                    catch (Exception)
                    {
                        // Tried again the next time.
                    }
                }
            }
            return done;
        }

        /// <returns>The files that were deleted.</returns>
        public static List<string> Clean(string videoPath)
        {
            var deleted = new List<string>();
            var dir = Path.GetDirectoryName(videoPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return deleted;

            PutBackOriginal(videoPath);
            // Still there with no video: the original could not be put back. It must never be deleted.
            var keep = !File.Exists(videoPath) ? videoPath + OldSuffix : null;

            var name = Path.GetFileNameWithoutExtension(videoPath);
            foreach (var file in Directory.GetFiles(dir))
            {
                var fileName = Path.GetFileName(file);
                var ours = fileName.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
                           || fileName.EndsWith(RestoreSuffix, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(file, videoPath + OldSuffix, StringComparison.OrdinalIgnoreCase);
                if (keep != null && string.Equals(file, keep, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ours || !fileName.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    BackupManager.DeleteFile(file);
                    deleted.Add(file);
                }
                catch
                {
                }
            }
            return deleted;
        }
    }
}
