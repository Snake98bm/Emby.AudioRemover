using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.AudioRemover.Core
{
    public static class RemuxVerifier
    {
        public const double DurationToleranceSeconds = 5;

        /// <returns>null when the new file looks correct, otherwise the reason it was rejected.</returns>
        /// <param name="removedIndexes">
        /// Input indexes of the removed tracks. When given, a new file that is shorter than the original by exactly what
        /// the removed tracks ran past the kept ones is accepted (a foreign track that runs on after the picture ends).
        /// </param>
        public static string Verify(ProbeResult before, ProbeResult after, int removedAudio, long beforeBytes, long afterBytes,
            IReadOnlyCollection<int> removedIndexes = null)
        {
            if (after == null || after.streams.Count == 0) return "new file has no streams";

            if (after.Count("video") != before.Count("video"))
                return $"video track count changed ({before.Count("video")} -> {after.Count("video")})";

            var expectedAudio = before.Count("audio") - removedAudio;
            if (after.Count("audio") != expectedAudio)
                return $"expected {expectedAudio} audio tracks but found {after.Count("audio")}";
            if (expectedAudio < 1) return "the new file would have no audio";

            if (after.Count("subtitle") != before.Count("subtitle"))
                return $"subtitle track count changed ({before.Count("subtitle")} -> {after.Count("subtitle")})";

            var d1 = before.DurationSeconds;
            var d2 = after.DurationSeconds;
            if (d1.HasValue && d2.HasValue)
            {
                // A stream copy keeps the length; a few seconds covers rounding. A percentage would let a
                // 2-hour movie lose over a minute at the end without being noticed.
                if (Math.Abs(d1.Value - d2.Value) > DurationToleranceSeconds)
                {
                    var kept = KeptLength(before, removedIndexes);
                    var explained = kept.HasValue && d2.Value < d1.Value
                                    && Math.Abs(kept.Value - d2.Value) <= DurationToleranceSeconds;
                    if (!explained)
                        return $"duration changed ({d1:F1}s -> {d2:F1}s" +
                               (kept.HasValue ? $", kept tracks run {kept:F1}s)" : ")");
                }
            }

            // Removed audio can be most of a file (several lossless tracks next to a small video), so the size check
            // allows for what the removed tracks would take; only a file far smaller than that is suspicious.
            if (afterBytes < beforeBytes / 10)
                return $"new file is less than a tenth of the original size ({beforeBytes} -> {afterBytes} bytes)";

            return null;
        }

        /// <summary>
        /// How long the original's kept tracks run: the longest kept video, audio or subtitle track. Null unless the
        /// removed tracks are known and every kept video and audio track says how long it is.
        /// </summary>
        public static double? KeptLength(ProbeResult before, IReadOnlyCollection<int> removedIndexes)
        {
            if (before == null || removedIndexes == null || removedIndexes.Count == 0) return null;
            var kept = before.streams.Where(s => !removedIndexes.Contains(s.index)).ToList();
            var media = kept.Where(s => s.IsAudio || IsType(s, "video")).ToList();
            if (!media.Any(s => IsType(s, "video")) || media.Any(s => !s.DurationSeconds.HasValue)) return null;
            // A subtitle counts only by its own DURATION tag: ffprobe's duration for an MKV subtitle is the whole file's
            // length, removed tracks included, which made every such video fail (Godzilla, Dec 2026).
            return media.Select(s => s.DurationSeconds)
                        .Concat(kept.Where(s => IsType(s, "subtitle")).Select(s => s.TagDurationSeconds))
                        .Where(d => d.HasValue).Max();
        }

        /// <summary>
        /// ffprobe arguments that list the packets from a little before <paramref name="newEndSeconds"/> (from the keyframe
        /// before it) for a minute: "stream index,pts time" lines.
        /// </summary>
        public static IList<string> PacketsFromArgs(string input, double newEndSeconds) => new List<string>
        {
            "-v", "error", "-read_intervals",
            Math.Max(0, newEndSeconds - 2 * DurationToleranceSeconds).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "%+60",
            "-show_entries", "packet=stream_index,pts_time", "-of", "csv=p=0", input
        };

        /// <summary>The last video or audio packet time in <see cref="PacketsFromArgs"/>' output; no packets gives null.</summary>
        public static double? LastMediaPacket(string csv, ISet<int> mediaIndexes)
        {
            double? last = null;
            foreach (var line in (csv ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(',');
                if (parts.Length < 2 || !int.TryParse(parts[0], out var index) || !mediaIndexes.Contains(index)) continue;
                if (!double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t)) continue;
                if (last == null || t > last) last = t;
            }
            return last;
        }

        /// <summary>
        /// Whether the original and the new file end alike near one point: both have no video or audio there (a subtitle
        /// that is kept runs on past the picture in both), or their last such packets are within the tolerance. Null when
        /// either couldn't be read.
        /// </summary>
        public static bool? SameTail(bool originalRead, double? originalLast, bool newRead, double? newLast)
        {
            if (!originalRead || !newRead) return null;
            if (originalLast == null && newLast == null) return true;
            if (originalLast == null || newLast == null) return false;
            return Math.Abs(originalLast.Value - newLast.Value) <= DurationToleranceSeconds;
        }

        /// <summary>
        /// A problem when the new file's picture and sound don't reach the length its header gives (a read from the share
        /// failed while it was written and the header was written first) and the original doesn't end that way too.
        /// </summary>
        public static string CheckNewFileWhole(double? newLength, bool newRead, double? newLast, Func<bool?> sameAsOriginal)
        {
            if (!newLength.HasValue) return null;
            if (!newRead) return "the end of the new file couldn't be read";
            if (newLast.HasValue && Math.Abs(newLast.Value - newLength.Value) <= DurationToleranceSeconds) return null;
            return sameAsOriginal?.Invoke() == true
                ? null
                : $"the new file's picture and sound stop before its end ({(newLast.HasValue ? newLast.Value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "s" : "none near the end")} of {newLength.Value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}s); a read may have failed while it was written";
        }

        /// <summary>Kinds of side data (Dolby Vision's "DOVI configuration record") a rewrite must keep on a video track.</summary>
        public static readonly string[] KeptSideData = { "DOVI configuration record" };

        /// <returns>A problem when a video track of the original carries side data in <see cref="KeptSideData"/> that the new file lost.</returns>
        public static string CheckSideData(ProbeResult before, ProbeResult after, IEnumerable<int> removedIndexes)
        {
            var removed = (removedIndexes ?? Enumerable.Empty<int>()).ToList();
            foreach (var stream in before.streams.Where(s => s.codec_type == "video"))
            {
                foreach (var kind in KeptSideData.Where(stream.HasSideData))
                {
                    var outIndex = FfmpegArgs.OutputIndex(stream.index, removed);
                    var now = after.streams.FirstOrDefault(s => s.index == outIndex);
                    if (now == null || !now.HasSideData(kind))
                        return $"the picture track #{outIndex} lost its {kind} (Dolby Vision)";
                }
            }
            return null;
        }

        /// <summary>
        /// Compares every kept track of the original with the new file, in kind and codec, the cover-picture mark, and the
        /// number of data tracks, so a cover turned into a picture track or an extra junk track is noticed. Tracks ffmpeg
        /// writes anew (MP4 chapter text, timecode) count as data tracks on both sides.
        /// </summary>
        public static string CheckTracks(ProbeResult before, ProbeResult after, IEnumerable<int> removedIndexes)
        {
            var removed = new HashSet<int>(removedIndexes ?? Enumerable.Empty<int>());
            string Key(ProbeStream s) => $"{s.codec_type}/{(s.codec_type == "data" ? "data" : s.codec_name)}{(s.IsAttachedPicture ? " (cover picture)" : "")}";
            var was = before.streams.Where(s => !removed.Contains(s.index)).Select(Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var now = after.streams.Select(Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (was.SequenceEqual(now)) return null;
            var gone = was.ToList();
            foreach (var k in now) gone.Remove(k);
            var added = now.ToList();
            foreach (var k in was) added.Remove(k);
            return "the tracks changed beyond the subtitles" + (gone.Count > 0 ? "; lost: " + string.Join(", ", gone) : "") +
                   (added.Count > 0 ? "; new: " + string.Join(", ", added) : "");
        }

        private static bool IsType(ProbeStream s, string type) => string.Equals(s.codec_type, type, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Position of a kept audio track among the audio tracks the new file will have (0 = first). Counted among audio
        /// tracks only: muxers may move cover art and other attachments, so absolute stream numbers can change.
        /// </summary>
        public static int AudioPosition(ProbeResult before, int inputIndex, IEnumerable<int> removedIndexes)
        {
            var removed = new HashSet<int>(removedIndexes ?? Enumerable.Empty<int>());
            return before.streams.Where(s => s.IsAudio && !removed.Contains(s.index)).OrderBy(s => s.index)
                         .Select(s => s.index).ToList().IndexOf(inputIndex);
        }

        /// <returns>A problem unless the <paramref name="audioPosition"/>-th audio track (0 = first) is the only one flagged default.</returns>
        public static string CheckDefault(ProbeResult after, int audioPosition)
        {
            var audio = after.streams.Where(s => s.IsAudio).OrderBy(s => s.index).ToList();
            var flagged = audio.Where(s => s.IsDefault).Select(s => s.index).ToList();
            var wanted = audioPosition >= 0 && audioPosition < audio.Count ? audio[audioPosition].index : (int?)null;
            return wanted.HasValue && flagged.Count == 1 && flagged[0] == wanted.Value
                ? null
                : $"expected only audio track {audioPosition + 1}{(wanted.HasValue ? " (#" + wanted + ")" : "")} to be default " +
                  $"but found {(flagged.Count == 0 ? "none" : "#" + string.Join(", #", flagged))}";
        }
    }
}
