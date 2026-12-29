using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.AudioRemover.Core
{
    /// <summary>One video AudioRemover changed, read back from the changes list; a video changed twice is one of these.</summary>
    public class ChangedVideo
    {
        public string Path { get; set; }

        /// <summary>The latest change, in the server's local time.</summary>
        public DateTime When { get; set; }

        /// <summary>The first change on record.</summary>
        public DateTime First { get; set; }

        /// <summary>The removed audio tracks, by what a person calls them: "Italian", "English commentary".</summary>
        public List<string> Removed { get; } = new List<string>();

        /// <summary>The languages of the removed tracks. Commentary and audio description aren't there: their language was kept.</summary>
        public HashSet<string> Languages { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool DefaultChanged { get; set; }
        public bool TagsChanged { get; set; }
        public bool NamesCleaned { get; set; }

        public string Describe()
        {
            var parts = new List<string>();
            if (Removed.Count > 0) parts.Add("removed " + RemovedText());
            if (DefaultChanged) parts.Add("default audio changed");
            if (TagsChanged) parts.Add("language tag written");
            if (NamesCleaned) parts.Add("names cleaned");
            if (parts.Count == 0) return "Rewritten";
            var text = string.Join("; ", parts);
            return char.ToUpperInvariant(text[0]) + text.Substring(1);
        }

        /// <summary>"Italian, French (2)".</summary>
        public string RemovedText() => ChangesHistory.Grouped(Removed);
    }

    /// <summary>Reads the changes list (changes-history.txt, see RunLog.AppendChange) back into videos.</summary>
    public static class ChangesHistory
    {
        private const string Changed = " changed ";

        /// <returns>Every changed video once, newest first.</returns>
        public static List<ChangedVideo> Parse(string text)
        {
            var videos = new Dictionary<string, ChangedVideo>(StringComparer.OrdinalIgnoreCase);
            ChangedVideo current = null;
            foreach (var line in (text ?? "").Split('\n').Select(l => l.TrimEnd('\r')))
            {
                if (line.Length > 19 && DateTime.TryParseExact(line.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                {
                    current = null;
                    if (string.CompareOrdinal(line, 19, Changed, 0, Changed.Length) != 0) continue;
                    var path = line.Substring(19 + Changed.Length);
                    if (!videos.TryGetValue(path, out current)) current = videos[path] = new ChangedVideo { Path = path, First = when };
                    if (when > current.When) current.When = when;
                    if (when < current.First) current.First = when;
                    continue;
                }
                if (current == null) continue;
                var detail = line.Trim();
                if (detail.StartsWith("remove:", StringComparison.Ordinal)) AddRemoved(current, detail.Substring("remove:".Length).Trim());
                else if (detail.StartsWith("default:", StringComparison.Ordinal)) current.DefaultChanged = true;
                else if (detail.StartsWith("tags:", StringComparison.Ordinal)) current.TagsChanged = true;
                else if (detail.StartsWith("titles:", StringComparison.Ordinal)) current.NamesCleaned = true;
            }
            return videos.Values.OrderByDescending(v => v.When).ToList();
        }

        // As ProbeStream.Describe writes them: #3 eng mp2 2ch audio-description "Audio Description", #4 fre ac3 5.1
        private static readonly Regex Track = new Regex(@"^#\d+ (\S+)([^""]*)(.*)$", RegexOptions.CultureInvariant);

        private static void AddRemoved(ChangedVideo video, string tracks)
        {
            foreach (var one in Regex.Split(tracks, @", (?=#\d+ \S+ )"))
            {
                var m = Track.Match(one);
                if (!m.Success) continue;
                var code = m.Groups[1].Value;
                var name = code == "und" ? "no language" : Languages.NameOf(code);
                var description = m.Groups[2].Value.Contains(" audio-description");
                var commentary = m.Groups[2].Value.Contains(" commentary") || m.Groups[3].Value.IndexOf("comment", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!description && !commentary && code != "und") video.Languages.Add(name);
                video.Removed.Add(name + (commentary ? " commentary" : "") + (description ? " audio description" : ""));
            }
        }

        /// <summary>"Italian, French (2)": each name once, the most frequent first.</summary>
        public static string Grouped(IEnumerable<string> names, int most = int.MaxValue)
        {
            var groups = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
            return string.Join(", ", groups.Take(most).Select(g => g.Count() == 1 ? g.Key : g.Key + " (" + g.Count().ToString("N0", CultureInfo.InvariantCulture) + ")")) +
                   (groups.Count > most ? $" and {groups.Count - most} more" : "");
        }
    }
}
