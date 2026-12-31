using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Emby.AudioRemover.Core
{
    public class ReplaceResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public string BackupPath { get; set; }

        /// <summary>Set only when this call created the backup (an older backup is never overwritten).</summary>
        public BackupEntry NewBackup { get; set; }

        /// <summary>
        /// Set when a backup of an earlier file of the same name was in the way and was renamed (from, to). It can be
        /// set on a failure too: the rename is then still in force.
        /// </summary>
        public string OlderBackupFrom { get; set; }
        public string OlderBackupTo { get; set; }

        /// <summary>
        /// Set when the swap failed half-way and the original couldn't be put back either: where the original is now.
        /// The video itself is missing until <see cref="Leftovers.PutBackMissing"/> has moved it back.
        /// </summary>
        public string OriginalAt { get; set; }
    }

    public static class BackupManager
    {
        /// <summary>
        /// Puts <paramref name="replacement"/> in place of the subtitle file <paramref name="original"/>, backing the
        /// original up first. A backup already at the usual place is from an earlier run and is kept.
        /// </summary>
        public static ReplaceResult Replace(string original, string replacement, BackupMode mode, string backupFolder)
        {
            // A backup made before 1.2 sits straight under the backup folder; it is still this file's original.
            var keep = new[] { BackupPaths.Legacy(original, mode, backupFolder), BackupPaths.For(original, mode, backupFolder) }
                .FirstOrDefault(p => p != null && File.Exists(p));
            return ReplaceVideo(original, replacement, mode, backupFolder, keep);
        }

        /// <summary>
        /// Puts <paramref name="replacement"/> in place of <paramref name="original"/>, backing the original up first.
        /// The original is never deleted before the new file is in its place.
        /// </summary>
        /// <param name="keepBackup">
        /// The backup that is known to hold this file's true original (see <see cref="BackupLedger"/>): it is kept and no
        /// new one is made. Null makes a new backup; a file already at the backup's place then belongs to an earlier
        /// file of the same name and is set aside under another name, never taken for this file's original.
        /// </param>
        public static ReplaceResult ReplaceVideo(string original, string replacement, BackupMode mode, string backupFolder, string keepBackup)
        {
            var backup = keepBackup ?? BackupPaths.For(original, mode, backupFolder);
            var newBackup = keepBackup == null && backup != null;
            var created = File.GetCreationTimeUtc(original);
            var permissionNote = UnixPermissions.CopyFrom(original, replacement);
            string olderFrom = null, olderTo = null;
            var aside = original + Leftovers.OldSuffix;
            var sideBySide = newBackup && mode == BackupMode.NextToOriginal;
            // Only a backup file this call wrote may be deleted again when the swap fails.
            var copied = false;

            try
            {
                if (newBackup && File.Exists(backup))
                {
                    olderTo = FreeOlderName(backup);
                    File.Move(backup, olderTo);
                    olderFrom = backup;
                }

                if (sideBySide)
                {
                    File.Move(original, backup);
                }
                else
                {
                    if (newBackup)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backup));
                        copied = true;
                        File.Copy(original, backup);
                    }
                    // Set aside, not deleted: it goes only once the new file is in its place.
                    TryDelete(aside);
                    File.Move(original, aside);
                }
            }
            catch (Exception ex)
            {
                if (copied && File.Exists(original)) TryDelete(backup);
                if (olderFrom != null && !File.Exists(olderFrom)) { try { File.Move(olderTo, olderFrom); } catch { } }
                TryDelete(replacement);
                return new ReplaceResult { Message = "could not back up the original, it was left unchanged: " + ex.Message };
            }

            try
            {
                File.Move(replacement, original);
            }
            catch (Exception ex)
            {
                var from = sideBySide ? backup : aside;
                try
                {
                    File.Move(from, original);
                }
                catch (Exception back)
                {
                    return new ReplaceResult
                    {
                        Message = "could not move the new file into place (" + ex.Message + ") and could not put the original back (" + back.Message +
                                  "); the original is at " + from + " and is put back as soon as that works",
                        OriginalAt = from,
                        OlderBackupFrom = olderFrom, OlderBackupTo = olderTo
                    };
                }
                if (copied) TryDelete(backup);
                if (olderFrom != null && !File.Exists(olderFrom)) { try { File.Move(olderTo, olderFrom); olderFrom = olderTo = null; } catch { } }
                return new ReplaceResult
                {
                    Message = "could not move the new file into place (" + ex.Message + "); the original was put back",
                    OlderBackupFrom = olderFrom, OlderBackupTo = olderTo
                };
            }

            if (!sideBySide)
            {
                TryDelete(aside);
                if (File.Exists(aside))
                    permissionNote = (permissionNote == null ? "" : permissionNote + "; ") + UnixPermissions.Warning +
                                     "the original set aside as " + aside + " couldn't be deleted; delete it by hand";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try { File.SetCreationTimeUtc(original, created); } catch { }
            }

            return new ReplaceResult
            {
                Success = true,
                Message = permissionNote,
                BackupPath = backup,
                OlderBackupFrom = olderFrom,
                OlderBackupTo = olderTo,
                NewBackup = newBackup ? new BackupEntry { OriginalPath = original, BackupPath = backup, CreatedUtc = DateTime.UtcNow } : null
            };
        }

        /// <summary>"Movie.mkv.audioremover.bak" → "Movie.mkv.audioremover.bak.older-20261201-141500": a name nothing has yet.</summary>
        internal static string FreeOlderName(string backup, DateTime? now = null)
        {
            var stem = backup + OlderMark + (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var name = stem;
            for (var n = 2; File.Exists(name); n++) name = stem + "-" + n;
            return name;
        }

        /// <summary>In the name of a backup that was set aside because it belongs to an earlier file of the same name.</summary>
        public const string OlderMark = ".older-";

        /// <summary>
        /// Puts the backup back. <paramref name="setAsideTo"/>: when the file there now isn't the one AudioRemover wrote (a
        /// newer copy), it is moved to this name instead of being deleted. Null deletes the present file as before.
        /// </summary>
        /// <returns>
        /// False when the film is back but the backup copy in the backup folder couldn't be deleted (read-only, in use): it
        /// is restored all the same, and the backup stays on the list.
        /// </returns>
        public static bool Restore(BackupEntry entry, string setAsideTo = null)
        {
            var original = entry.OriginalPath;
            var sideBySide = entry.BackupPath == original + BackupPaths.SideBySideSuffix;
            // Backup in another folder (maybe another drive): copied next to the original first, so a failed copy never
            // loses the current file.
            var temp = sideBySide ? entry.BackupPath : original + Leftovers.RestoreSuffix;
            if (!sideBySide)
            {
                try { File.Copy(entry.BackupPath, temp, true); }
                catch { TryDelete(temp); throw; }
            }

            // As a rewrite does: the present file is set aside (never deleted first), the original moved in, and only then
            // is the one set aside deleted. A failure (the video is in use) puts everything back and leaves no copy behind.
            var aside = setAsideTo ?? original + Leftovers.OldSuffix;
            var movedAside = false;
            try
            {
                if (File.Exists(original))
                {
                    if (setAsideTo == null) TryDelete(aside);
                    File.Move(original, aside);
                    movedAside = true;
                }
                File.Move(temp, original);
            }
            catch
            {
                if (movedAside && !File.Exists(original)) { try { File.Move(aside, original); } catch { } }
                if (!sideBySide) TryDelete(temp);
                throw;
            }
            if (movedAside && setAsideTo == null) TryDelete(aside);
            if (sideBySide) return true;
            TryDelete(entry.BackupPath);
            return !File.Exists(entry.BackupPath);
        }

        /// <summary>Where a newer copy of <paramref name="original"/> goes when a backup is put back over it: a name Emby doesn't read as a video.</summary>
        public static string NewerCopyName(string original)
        {
            var aside = original + Leftovers.NewerSuffix;
            for (var n = 2; File.Exists(aside); n++) aside = original + Leftovers.NewerSuffix + "-" + n;
            return aside;
        }

        /// <summary>Deletes a file of ours; a read-only mark (Windows refuses to delete those) is cleared first.</summary>
        internal static void DeleteFile(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }

        /// <summary>Deletes a file of ours if it can.</summary>
        public static void TryDelete(string path)
        {
            try
            {
                if (path != null && File.Exists(path)) DeleteFile(path);
            }
            catch { }
        }
    }
}
