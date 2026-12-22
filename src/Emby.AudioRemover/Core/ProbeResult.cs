using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.AudioRemover.Core
{
    // Property names deliberately match ffprobe's JSON keys so any JSON serializer can bind them without attributes.
    public class ProbeResult
    {
        public List<ProbeStream> streams { get; set; } = new List<ProbeStream>();
        public ProbeFormat format { get; set; }

        public int Count(string codecType) =>
            streams.Count(s => string.Equals(s.codec_type, codecType, StringComparison.OrdinalIgnoreCase));

        /// <summary>Video, audio and subtitle streams whose default flag is off: kept that way in a rewrite (see <see cref="FfmpegArgs.Remux"/>).</summary>
        public IEnumerable<int> NotDefault() =>
            streams.Where(s => (s.codec_type == "video" || s.codec_type == "audio" || s.codec_type == "subtitle")
                               && (s.disposition == null || !s.disposition.TryGetValue("default", out var d) || d == 0))
                   .Select(s => s.index);

        public double? DurationSeconds =>
            double.TryParse(format?.duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : (double?)null;
    }

    public class ProbeFormat
    {
        public string duration { get; set; }
        public string format_name { get; set; }
        public Dictionary<string, string> tags { get; set; }

        public string Tag(string name) =>
            tags?.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    public class ProbeSideData
    {
        public string side_data_type { get; set; }
    }

    public class ProbeStream
    {
        public int index { get; set; }
        public string codec_type { get; set; }
        public string codec_name { get; set; }
        public string codec_tag_string { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public List<ProbeSideData> side_data_list { get; set; }
        public int channels { get; set; }
        public string channel_layout { get; set; }
        public string profile { get; set; }
        public string bit_rate { get; set; }

        /// <summary>ffprobe's stream length in seconds (MP4 and most other containers; MKV gives a DURATION tag instead).</summary>
        public string duration { get; set; }
        public Dictionary<string, string> tags { get; set; }
        public Dictionary<string, int> disposition { get; set; }

        public bool IsAudio => string.Equals(codec_type, "audio", StringComparison.OrdinalIgnoreCase);

        public bool HasSideData(string type) =>
            side_data_list != null && side_data_list.Any(d => string.Equals(d?.side_data_type, type, StringComparison.OrdinalIgnoreCase));

        /// <summary>A cover picture stored in the file (Matroska attachment, MP4 cover art): one frame, not a picture track.</summary>
        public bool IsAttachedPicture => Disposition("attached_pic");

        /// <summary>What Whisper heard on this track, when it listened; null when it didn't.</summary>
        public HeardLanguage Heard { get; set; }

        public string Tag(string name)
        {
            if (tags == null) return null;
            foreach (var kv in tags)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
            return null;
        }

        public bool Disposition(string name)
        {
            if (disposition == null) return false;
            foreach (var kv in disposition)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value != 0;
            }
            return false;
        }

        public string Language => Languages.Normalize(Tag("language"));

        /// <summary>
        /// How long this track runs, in seconds: ffprobe's stream duration, or the DURATION tag MKV muxers write
        /// ("01:59:30.123000000"). Null when neither says.
        /// </summary>
        public double? DurationSeconds
        {
            get
            {
                if (double.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) return d;
                return TagDurationSeconds;
            }
        }

        /// <summary>
        /// The DURATION tag MKV muxers write, in seconds; null without one. For MKV subtitles this is the only length to
        /// trust: ffprobe gives a PGS track the whole file's length as its duration (Godzilla: King of the Monsters,
        /// Dec 2026: 7912.97 s from the file, 7891.3 s by its tag).
        /// </summary>
        public double? TagDurationSeconds
        {
            get
            {
                var tag = Tag("DURATION");
                if (tag == null && tags != null)
                {
                    tag = tags.FirstOrDefault(kv => kv.Key.StartsWith("DURATION", StringComparison.OrdinalIgnoreCase)).Value;
                }
                return ParseClock(tag);
            }
        }

        internal static double? ParseClock(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parts = text.Trim().Split(':');
            if (parts.Length != 3) return null;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h)) return null;
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m)) return null;
            if (!double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var sec)) return null;
            var total = h * 3600 + m * 60 + sec;
            return total > 0 ? total : (double?)null;
        }

        public string Title => Tag("title") ?? string.Empty;

        // The names MP4 muxers give every track of a kind; they say nothing about the track.
        private static readonly HashSet<string> StockHandlers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SoundHandler", "VideoHandler", "SubtitleHandler", "Core Media Audio", "Core Media Video", "Core Media Text",
            "Mainconcept MP4 Sound Media Handler", "Mainconcept MP4 Video Media Handler", "GPAC ISO Audio Handler",
            "GPAC ISO Video Handler", "ISO Media file produced by Google Inc.", "Apple Sound Media Handler", "Apple Video Media Handler",
            "TextHandler", "Text", "Sound", "Video", "Audio", "DataHandler"
        };

        /// <summary>
        /// The track's name for telling its kind (commentary, description): its title, or in MP4 files, which keep the
        /// name in the handler, the handler name unless it is a stock one.
        /// </summary>
        public string KindName
        {
            get
            {
                var title = Tag("title");
                if (!string.IsNullOrWhiteSpace(title)) return title;
                var handler = Tag("handler_name")?.Trim();
                return string.IsNullOrEmpty(handler) || StockHandlers.Contains(handler) ? string.Empty : handler;
            }
        }

        public bool IsDefault => Disposition("default");

        public bool IsCommentary =>
            Disposition("comment") || KindName.IndexOf("commentary", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>A narrator describes what's on screen, for blind and partially sighted viewers.</summary>
        public bool IsAudioDescription =>
            Disposition("visual_impaired") || Disposition("descriptions")
            || KindName.IndexOf("description", StringComparison.OrdinalIgnoreCase) >= 0
            || KindName.IndexOf("descriptive", StringComparison.OrdinalIgnoreCase) >= 0
            || KindName.IndexOf("visually impaired", StringComparison.OrdinalIgnoreCase) >= 0
            || AudioDescribed.IsMatch(KindName);

        // "English (AD)", "English [AD]": capitals and a separate word only, so "Headphones" or "Advanced" don't count.
        private static readonly Regex AudioDescribed = new Regex(@"\bAD\b", RegexOptions.CultureInvariant);

        /// <summary>"5.1", "stereo", or the channel count when ffprobe gives no layout.</summary>
        public string Channels =>
            !string.IsNullOrEmpty(channel_layout) ? channel_layout.Replace("(side)", "") : channels > 0 ? channels + "ch" : "";

        /// <summary>Bits per second: ffprobe's own figure, or the statistics tag mkvmerge writes. 0 when neither says.</summary>
        public long BitRate =>
            long.TryParse(bit_rate ?? Tag("BPS") ?? Tag("BPS-eng"), NumberStyles.None, CultureInfo.InvariantCulture, out var bps) ? bps : 0;

        /// <summary>Lossless sound: TrueHD, FLAC, ALAC, PCM or DTS-HD Master Audio.</summary>
        public bool IsLossless =>
            LosslessCodecs.Contains(codec_name ?? string.Empty)
            || (codec_name ?? string.Empty).StartsWith("pcm_", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(codec_name, "dts", StringComparison.OrdinalIgnoreCase) && (profile ?? string.Empty).Contains("DTS-HD MA"));

        private static readonly HashSet<string> LosslessCodecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "truehd", "mlp", "flac", "alac" };

        public string Describe() =>
            $"#{index} {Language} {codec_name}{(Channels.Length > 0 ? " " + Channels : "")}{(IsDefault ? " default" : "")}" +
            $"{(IsCommentary && Title.IndexOf("comment", StringComparison.OrdinalIgnoreCase) < 0 ? " commentary" : "")}" +
            $"{(IsAudioDescription ? " audio-description" : "")}" +
            $"{(Title.Length > 0 ? " \"" + Title + "\"" : "")}" +
            $"{(Heard != null ? " (" + Heard.Describe() + ")" : "")}";
    }
}
