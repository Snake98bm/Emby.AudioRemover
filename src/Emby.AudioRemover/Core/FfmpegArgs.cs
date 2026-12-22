using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Emby.AudioRemover.Core
{
    public static class FfmpegArgs
    {
        private static readonly Dictionary<string, string> MuxerByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".mkv", "matroska" },
            { ".mk3d", "matroska" },
            { ".webm", "webm" },
            { ".mp4", "mp4" },
            { ".m4v", "mp4" },
            { ".mov", "mov" },
            { ".avi", "avi" },
            { ".ts", "mpegts" },
            { ".m2ts", "mpegts" },
            { ".mts", "mpegts" },
        };

        // MPEG-TS and AVI can't store a track's default flag, so changing it there would fail verification on every run.
        private static readonly HashSet<string> MuxersWithDefaultFlags = new HashSet<string> { "matroska", "webm", "mp4", "mov" };

        public static bool CanSetDefaultFlags(string path)
        {
            var muxer = MuxerFor(path);
            return muxer != null && MuxersWithDefaultFlags.Contains(muxer);
        }

        public static string MuxerFor(string path) =>
            MuxerByExtension.TryGetValue(Path.GetExtension(path) ?? "", out var muxer) ? muxer : null;

        public static IList<string> Probe(string input) => new List<string>
        {
            "-v", "error", "-print_format", "json", "-show_format", "-show_streams", input
        };

        /// <param name="setDefault">Default flags to change, by input stream index: true sets it, false clears it.</param>
        /// <param name="setTitles">Track names to change, by input stream index; "" removes the name.</param>
        /// <param name="fileTitle">The file's new title, "" to remove it, or null to leave it.</param>
        /// <param name="setLanguages">Language tags to change, by input stream index.</param>
        public static IList<string> Remux(string input, string output, string muxer, IEnumerable<int> removeStreamIndexes,
            IDictionary<int, bool> setDefault = null, IDictionary<int, string> setTitles = null, string fileTitle = null,
            IDictionary<int, string> setLanguages = null, IEnumerable<int> notDefault = null)
        {
            var removed = removeStreamIndexes.OrderBy(i => i).ToList();
            var args = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-y", "-i", input, "-map", "0" };
            foreach (var index in removed)
            {
                args.Add("-map");
                args.Add("-0:" + index);
            }
            args.AddRange(new[] { "-c", "copy", "-map_metadata", "0", "-map_chapters", "0" });

            // "+default"/"-default" change only that flag; a plain value would also wipe comment and visual_impaired.
            // Every kept video, audio and subtitle track without a default mark gets an explicit "-default": without any
            // disposition argument, ffmpeg marks the first track of a kind default when none of that kind is, so a film
            // that played without subtitles would start with them on.
            var changes = new SortedDictionary<int, bool>();
            foreach (var index in notDefault ?? Enumerable.Empty<int>())
                if (!removed.Contains(index)) changes[index] = false;
            foreach (var change in setDefault ?? new Dictionary<int, bool>()) changes[change.Key] = change.Value;
            foreach (var change in changes)
            {
                args.Add("-disposition:" + OutputIndex(change.Key, removed));
                args.Add(change.Value ? "+default" : "-default");
            }

            // An empty value deletes the name.
            if (fileTitle != null)
            {
                args.Add("-metadata");
                args.Add("title=" + fileTitle);
            }
            foreach (var change in (setTitles ?? new Dictionary<int, string>()).OrderBy(c => c.Key))
            {
                args.Add("-metadata:s:" + OutputIndex(change.Key, removed));
                args.Add("title=" + change.Value);
            }
            foreach (var change in (setLanguages ?? new Dictionary<int, string>()).OrderBy(c => c.Key))
            {
                args.Add("-metadata:s:" + OutputIndex(change.Key, removed));
                args.Add("language=" + change.Value);
            }
            args.AddRange(new[]
            {
                "-max_muxing_queue_size", "4096", "-f", muxer, output
            });
            return args;
        }

        /// <summary>A clip of one audio track as 16 kHz mono WAV, the form Whisper listens to.</summary>
        public static IList<string> AudioClip(string input, int streamIndex, double startSeconds, int seconds, string output) => new List<string>
        {
            "-hide_banner", "-nostdin", "-v", "error", "-y",
            "-ss", startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", input, "-map", "0:" + streamIndex, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", output
        };

        /// <summary>Index a kept stream has in the remuxed file: removed streams before it shift it down.</summary>
        public static int OutputIndex(int inputIndex, IEnumerable<int> removedIndexes) =>
            inputIndex - removedIndexes.Count(i => i < inputIndex);

        // .NET Standard 2.0 has no ProcessStartInfo.ArgumentList, so quote per the Windows/.NET argv rules.
        public static string ToCommandLine(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;

            var sb = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                }
                else
                {
                    sb.Append('\\', backslashes);
                }
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
