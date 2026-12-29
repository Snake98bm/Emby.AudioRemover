using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// The same file is in SubRemover (Core/HashMatchTitle.cs), with its own namespace. Keep the two copies alike.
namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// A "perfect" hash match isn't always for the right video: people upload subtitles under the wrong hash, so a
    /// provider can offer another film's, or the first film's for its sequel. This checks the subtitle's release name
    /// against the video's title and year before it is downloaded: fewer than half the title's words, a missing number
    /// from the title (a sequel's "2"), or another year turns it down. An episode is only turned down when its name says
    /// another season and episode; an empty name passes.
    /// </summary>
    public static class HashMatchTitle
    {
        // Words that say nothing about which film it is.
        private static readonly HashSet<string> Filler = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "a", "an", "of", "and", "in", "on", "at", "to", "for", "with", "from", "part"
        };

        private static readonly Dictionary<string, string> Roman = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["v"] = "5", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9", ["x"] = "10"
        };

        private static readonly Regex EpisodeCode = new Regex(@"\bs(\d{1,2})[ ._-]?e(\d{1,3})\b|\b(\d{1,2})x(\d{2,3})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Why a movie's hash match is for another title, or null when its name fits.</summary>
        /// <param name="yearSlack">How many years either way the name's year may be off (2 for the wider search).</param>
        /// <param name="originalTitle">The film's title in its own language, tried when the first one doesn't fit.</param>
        /// <param name="matched">The source found it by the file's hash or the film's own id, so a name that says nothing
        /// against it but another language's title ("Der Pate" for "The Godfather") passes when its year is right.</param>
        public static string WhyNotMovie(string releaseName, string title, int? year, int yearSlack = 1, string originalTitle = null, bool matched = false)
        {
            var problem = WhyNotTitle(releaseName, title, year, yearSlack);
            if (problem == null) return null;
            if (!string.IsNullOrWhiteSpace(originalTitle) && WhyNotTitle(releaseName, originalTitle, year, yearSlack) == null) return null;
            if (matched && year.HasValue && MayBeCalledOtherwise(title, originalTitle))
            {
                var exact = year.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (Words(releaseName).Contains(exact) && !Words(title).Contains(exact)) return null;
            }
            return problem;
        }

        // A translated title, one in another script, or one spelled with digits ("Se7en", "X2"): release names use another.
        private static bool MayBeCalledOtherwise(string title, string originalTitle) =>
            (!string.IsNullOrWhiteSpace(originalTitle) && !Words(originalTitle).SetEquals(Words(title)))
            || !Regex.IsMatch(Plain(title), "[a-z]")
            || Regex.IsMatch(title, @"\p{L}\d|\d\p{L}");

        private static string WhyNotTitle(string releaseName, string title, int? year, int yearSlack)
        {
            if (string.IsNullOrWhiteSpace(releaseName) || string.IsNullOrWhiteSpace(title)) return null;
            var release = Words(releaseName);
            var wanted = Words(title).Where(w => !Filler.Contains(w)).Distinct().ToList();
            if (wanted.Count == 0) return null;

            // A sequel's number must be there: "Movie 2" isn't "Movie". Unless the rest of the title and the exact year are:
            // "Star Trek The Wrath of Khan 1982" is "Star Trek II", and "T2 Judgment Day 1991" is "Terminator 2".
            var missingNumber = wanted.FirstOrDefault(w => IsNumber(w) && !release.Contains(w));
            if (missingNumber != null)
            {
                var others = wanted.Where(w => !IsNumber(w)).ToList();
                var exactYear = year.HasValue && release.Contains(year.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!exactYear || others.Count == 0 || others.Count(release.Contains) * 2 < others.Count)
                    return $"the name has no \"{missingNumber}\" from the title";
                return null;
            }

            var found = wanted.Count(release.Contains);
            if (found * 2 < wanted.Count) return "the name is for another title";

            if (year.HasValue)
            {
                var years = release.Where(w => w.Length == 4 && IsYear(w) && !wanted.Contains(w)).Select(int.Parse).ToList();
                if (years.Count > 0 && !years.Any(y => Math.Abs(y - year.Value) <= yearSlack)) return $"the name says {years[0]}, the video is from {year}";
            }
            return null;
        }

        /// <summary>Why an episode's hash match is for another episode, or null when its name fits (or doesn't say).</summary>
        public static string WhyNotEpisode(string releaseName, int? season, int? episode)
        {
            if (string.IsNullOrWhiteSpace(releaseName) || !season.HasValue || !episode.HasValue) return null;
            var codes = EpisodeCode.Matches(releaseName).Cast<Match>()
                .Select(m => m.Groups[1].Success
                    ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))
                    : (int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value)))
                .ToList();
            if (codes.Count == 0 || codes.Contains((season.Value, episode.Value))) return null;
            return $"the name is for S{codes[0].Item1:00}E{codes[0].Item2:00}, the video is S{season:00}E{episode:00}";
        }

        private static readonly Dictionary<string, string> Spelled = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["ten"] = "10"
        };

        // Lower-case words and numbers without accents ("Amélie" = "amelie"); roman and written-out numbers become digits
        // ("VII" and "seven" = "7"). "Hitman's" and "Hitmans" are one word: apostrophes go before the split.
        private static HashSet<string> Words(string text)
        {
            var words = Regex.Split(Regex.Replace(Plain(text), "['\u2018\u2019`\u00B4]", ""), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0);
            return new HashSet<string>(words.Select(w => Roman.TryGetValue(w, out var n) || Spelled.TryGetValue(w, out n) ? n : w), StringComparer.OrdinalIgnoreCase);
        }

        private static string Plain(string text)
        {
            var plain = new System.Text.StringBuilder(text.Length);
            foreach (var c in text.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormKD))
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
                switch (c)
                {
                    case 'ø': plain.Append('o'); break;
                    case 'ł': plain.Append('l'); break;
                    case 'đ': plain.Append('d'); break;
                    case 'ı': plain.Append('i'); break;
                    case 'æ': plain.Append("ae"); break;
                    case 'œ': plain.Append("oe"); break;
                    case 'ß': plain.Append("ss"); break;
                    default: plain.Append(c); break;
                }
            }
            return plain.ToString();
        }

        private static bool IsNumber(string word) => word.All(char.IsDigit);

        private static bool IsYear(string word) => IsNumber(word) && (word.StartsWith("19") || word.StartsWith("20"));
    }
}
