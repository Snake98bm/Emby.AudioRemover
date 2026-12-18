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
