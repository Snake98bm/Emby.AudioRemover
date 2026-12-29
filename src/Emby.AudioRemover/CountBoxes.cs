using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Emby.AudioRemover.Core;

namespace Emby.AudioRemover
{
    /// <summary>The numbers in the boxes above the tabs.</summary>
    public class CountsDto
    {
        public int Movies { get; set; }
        public int Episodes { get; set; }
        public int Shows { get; set; }
        public int TracksRemoved { get; set; }
        public int LanguagesRemoved { get; set; }
        public int Checked { get; set; }
        public int Left { get; set; }

        /// <summary>How many of <see cref="Left"/> are skipped because their rewrite failed too often.</summary>
        public int LeftFailed { get; set; }

        /// <summary>The first change on record, "18 Dec 2026"; null when nothing was changed yet.</summary>
        public string Since { get; set; }

        /// <summary>Why the numbers couldn't be worked out; null when they could.</summary>
        public string Problem { get; set; }
    }

    public class CountListDto
    {
        /// <summary>How many there are, and what isn't on the list.</summary>
        public string Note { get; set; }
        public string DetailTitle { get; set; }
        public string WhenTitle { get; set; }
        public List<CountListRowDto> Items { get; set; }
    }

    public class CountListRowDto
    {
        public string File { get; set; }
        public string Folder { get; set; }
        public string Detail { get; set; }
        public string When { get; set; }
    }

    /// <summary>
    /// The boxes above the tabs and the list each one opens, the same way SubTools does it. "Checked" and "Left to check" go
    /// by the record of videos already done and the videos Emby has in the ticked libraries; no file is opened for them.
    /// </summary>
    internal sealed class CountBoxes
    {
        public const string Movies = "movies";
        public const string Episodes = "episodes";
        public const string Tracks = "tracks";
        public const string Checked = "checked";
        public const string Left = "left";

        /// <summary>The most rows shown; the search looks through all of them.</summary>
        public const int Most = 1000;

        /// <summary>A video Emby has. Show is null for a movie.</summary>
        internal sealed class Video
        {
            public string Path;
            public bool IsEpisode;
            public string Show;
        }

        private sealed class Row
        {
            public string Path;
            public string Detail;
            public DateTime? When;
        }

        private readonly List<ChangedVideo> _changed;
        private readonly Dictionary<string, ChangedVideo> _changedByPath;
        private readonly Dictionary<string, Video> _library;
        private readonly List<Video> _checked;
        private readonly List<Video> _left;
        private readonly AudioRemoverState _state;
        private readonly bool _testMode;

        /// <param name="library">The videos a run would look at, in the order it takes them.</param>
        /// <param name="state">The record as the next run will use it (see <see cref="AudioRemoverState.PreviewFor"/>).</param>
        public CountBoxes(List<ChangedVideo> changed, IList<Video> library, AudioRemoverState state, bool testMode)
        {
            _changed = changed;
            _changedByPath = changed.ToDictionary(c => c.Path, StringComparer.OrdinalIgnoreCase);
            _library = new Dictionary<string, Video>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in library) _library[v.Path] = v;
            _state = state;
            _testMode = testMode;
            var restored = new HashSet<string>(state.Restored, StringComparer.OrdinalIgnoreCase);
            _checked = library.Where(v => state.Processed.ContainsKey(v.Path) || restored.Contains(v.Path)).ToList();
            _left = library.Where(v => !state.Processed.ContainsKey(v.Path) && !restored.Contains(v.Path)).ToList();
        }

        public CountsDto Counts()
        {
            var episodes = _changed.Where(IsEpisode).ToList();
            return new CountsDto
            {
                Movies = _changed.Count - episodes.Count,
                Episodes = episodes.Count,
                Shows = episodes.Select(ShowOf).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                TracksRemoved = _changed.Sum(c => c.Removed.Count),
                LanguagesRemoved = _changed.SelectMany(c => c.Languages).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                Checked = _checked.Count,
                Left = _left.Count,
                LeftFailed = _left.Count(v => GaveUp(v.Path)),
                Since = Since()
            };
        }

        public CountListDto List(string kind, string find)
        {
            var before = _changed.Count == 0 ? "" : $"Changes from before {Since()} weren't saved.";
            switch (kind)
            {
                case Movies:
                    return Build(_changed.Where(c => !IsEpisode(c)).Select(FromChange), find, "What was done", "When", "movie", "movies", before);
                case Episodes:
                    var episodes = _changed.Where(IsEpisode).ToList();
                    var shows = episodes.Select(ShowOf).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                    return Build(episodes.Select(FromChange), find, "What was done", "When", "episode", "episodes",
                        (episodes.Count > 0 ? $"From {N(shows)} {(shows == 1 ? "show" : "shows")}. " : "") + before);
                case Tracks:
                    var with = _changed.Where(c => c.Removed.Count > 0).ToList();
                    return Build(with.Select(c => new Row { Path = c.Path, When = c.When, Detail = c.RemovedText() }), find, "Removed", "When", "video", "videos",
                        (with.Count > 0 ? "Tracks removed: " + ChangesHistory.Grouped(with.SelectMany(c => c.Removed), 12) + ". " : "") + before);
                case Checked:
                    return Build(_checked.Select(v => _changedByPath.TryGetValue(v.Path, out var c)
                        ? new Row { Path = v.Path, When = c.When, Detail = _state.IsRestored(v.Path) ? "Restored from its backup" : c.Describe() }
                        : new Row { Path = v.Path, Detail = _state.IsRestored(v.Path) ? "Restored from its backup" : "" })
                        .OrderByDescending(r => r.When), find, "What was done", "Changed", "video", "videos", "No text under 'What was done' means no change is on record.");
                case Left:
                    return Build(_left.Select(v => new Row { Path = v.Path, Detail = WhyLeft(v.Path) }), find, "Why", "", "video", "videos",
                        _testMode ? "Test mode is on: videos it looks at stay on this list." : "In the order a run takes them.");
                default:
                    return new CountListDto { Note = "There's no such list.", Items = new List<CountListRowDto>() };
            }
        }

        private Row FromChange(ChangedVideo c) =>
            new Row { Path = c.Path, When = c.When, Detail = c.Describe() + (_state.IsRestored(c.Path) ? "; restored from its backup since" : "") };

        private bool GaveUp(string path) => _state.Failures.TryGetValue(path, out var f) && f != null && f.Count >= AudioRemoverState.MaxFailures
                                            && f.Checks >= FailureRecord.CurrentChecks;

        private string WhyLeft(string path)
        {
            if (_state.Failures.TryGetValue(path, out var f) && f != null)
                return (GaveUp(path) ? $"Skipped until the file changes, it failed {f.Count} times" : "Failed, tried again in the next run") +
                       (string.IsNullOrEmpty(f.LastError) ? "" : ": " + AudioRemoverState.Shorten(f.LastError, 300));
            return _state.WaitingSince.ContainsKey(path) ? "Waiting for SubTools to check it first" : "Not checked yet";
        }

        // Emby says what is an episode; a video it no longer has (moved, renamed) goes by its name.
        private bool IsEpisode(ChangedVideo c) => _library.TryGetValue(c.Path, out var v) ? v.IsEpisode : EpisodeName.IsMatch(FileOf(c.Path));

        private static readonly Regex EpisodeName = new Regex(@"\bS\d{1,4} ?E\d{1,4}|\b\d{1,2}x\d{2,3}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private string ShowOf(ChangedVideo c)
        {
            if (_library.TryGetValue(c.Path, out var v) && !string.IsNullOrEmpty(v.Show)) return v.Show;
            var folder = FolderOf(c.Path);
            var name = FileOf(folder);
            return name.StartsWith("Season", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Specials", StringComparison.OrdinalIgnoreCase)
                ? FileOf(FolderOf(folder)) : name;
        }

        private string Since() => _changed.Count == 0 ? null : _changed.Min(c => c.First).ToString("d MMM yyyy", CultureInfo.InvariantCulture);

        private static CountListDto Build(IEnumerable<Row> rows, string find, string detailTitle, string whenTitle, string one, string many, string more)
        {
            var all = rows.ToList();
            var text = (find ?? "").Trim();
            var hits = text.Length == 0 ? all : all.Where(r => Has(r.Path, text) || Has(r.Detail, text)).ToList();
            var parts = new List<string>();
            if (all.Count == 0) parts.Add("Nothing here.");
            else if (text.Length > 0) parts.Add($"{N(hits.Count)} of {N(all.Count)} {many} have \"{text}\".");
            else parts.Add($"{N(all.Count)} {(all.Count == 1 ? one : many)}.");
            if (all.Count > 0 && text.Length == 0 && !string.IsNullOrEmpty(more)) parts.Add(more);
            if (hits.Count > Most) parts.Add($"The first {N(Most)} are shown; use the search for the others.");
            return new CountListDto
            {
                Note = string.Join(" ", parts),
                DetailTitle = detailTitle,
                WhenTitle = whenTitle,
                Items = hits.Take(Most).Select(r => new CountListRowDto
                {
                    File = FileOf(r.Path), Folder = FolderOf(r.Path), Detail = r.Detail,
                    When = r.When?.ToString("d MMM HH:mm", CultureInfo.InvariantCulture) ?? ""
                }).ToList()
            };
        }

        // Both kinds of separator, whatever Emby runs on.
        private static string FileOf(string path) => path.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1);

        private static string FolderOf(string path) => path.Substring(0, Math.Max(0, path.LastIndexOfAny(new[] { '/', '\\' })));

        private static bool Has(string text, string find) => text != null && text.IndexOf(find, StringComparison.OrdinalIgnoreCase) >= 0;

        private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
    }
}
