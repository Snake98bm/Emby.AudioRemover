using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

// The same file is in SubRemover (Core/HashMatchedSubtitles.cs), with its own namespace: whichever plugin changes a
// video first does this step. Keep the two copies alike.
namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// The hash OpenSubtitles (and Emby's subtitle search) uses for a "perfect match": the file size plus every 8-byte
    /// number in its first and last 64 KB. Rewriting a video changes it, so a perfect match is only found before.
    /// </summary>
    public static class OpenSubtitlesHash
    {
        private const int Chunk = 64 * 1024;

        public static string Compute(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan))
            {
                return Compute(stream);
            }
        }

        public static string Compute(Stream stream)
        {
            var size = stream.Length;
            ulong hash = (ulong)size;
            hash += SumOf(stream, 0, (int)Math.Min(Chunk, size));
            hash += SumOf(stream, Math.Max(0, size - Chunk), (int)Math.Min(Chunk, size));
            return hash.ToString("x16");
        }

        private static ulong SumOf(Stream stream, long offset, int length)
        {
            var buffer = new byte[length];
            stream.Position = offset;
            var read = 0;
            while (read < length)
            {
                var n = stream.Read(buffer, read, length - read);
                if (n <= 0) break;
                read += n;
            }
            ulong sum = 0;
            for (var i = 0; i + 8 <= read; i += 8) sum += BitConverter.ToUInt64(buffer, i);
            return sum;
        }
    }

    /// <summary>A video's hash from before SubRemover or AudioRemover first changed it.</summary>
    public class OriginalHash
    {
        public string Hash { get; set; }
        public long Size { get; set; }
        public DateTime CheckedUtc { get; set; }

        /// <summary>"SubRemover" or "AudioRemover": the plugin that was about to change the video.</summary>
        public string CheckedBy { get; set; }

        /// <summary>Subtitle files downloaded because they matched this hash.</summary>
        public List<string> Downloaded { get; set; } = new List<string>();
        /// <summary>Downloads deleted straight away because their text wasn't the language asked for; they count toward
        /// the daily limit too.</summary>
        public int Rejected { get; set; }

        /// <summary>
        /// The day's download limit was reached part-way through this video: some languages were not looked up. The video
        /// is left unchanged and looked up again; the record is kept so the day's count stays right.
        /// </summary>
        public bool Unfinished { get; set; }
    }

    /// <summary>
    /// "Subremover.hashes.json" in Emby's plugin settings folder: video path -> its original hash. Shared by SubRemover and
    /// AudioRemover, so a video is looked up once, before whichever of them changes it first.
    /// </summary>
    public class OriginalHashStore
    {
        public const string FileName = "Subremover.hashes.json";
        private static readonly object InProcess = new object();
        private readonly string _path;
        private readonly IJsonSerializer _json;

        public OriginalHashStore(string configurationsFolder, IJsonSerializer json)
        {
            _path = Path.Combine(configurationsFolder, FileName);
            _json = json;
        }

        /// <summary>Looked up, with every language done. A look-up cut short by the day's limit doesn't count.</summary>
        public bool Has(string videoPath) => Load().TryGetValue(videoPath, out var record) && record?.Unfinished != true;

        /// <summary>The record of a look-up the day's limit cut short today, or null.</summary>
        public OriginalHash UnfinishedToday(string videoPath, DateTime utcDay) =>
            Load().TryGetValue(videoPath, out var record) && record != null && record.Unfinished && record.CheckedUtc.Date == utcDay.Date ? record : null;

        /// <summary>Subtitle files downloaded on this UTC day (the day providers such as OpenSubtitles count by), by either plugin.</summary>
        /// <exception cref="IOException">The file is there but can't be read now: the count is not known, and is never taken as zero.</exception>
        public int DownloadsOn(DateTime utcDay)
        {
            Dictionary<string, OriginalHash> all;
            lock (InProcess)
            {
                try
                {
                    var saved = File.Exists(_path) ? _json.DeserializeFromFile<Dictionary<string, OriginalHash>>(_path) : null;
                    all = saved ?? new Dictionary<string, OriginalHash>();
                }
                catch (Exception ex)
                {
                    throw new IOException("the record of today's downloads can't be read: " + ex.Message, ex);
                }
            }
            return all.Values.Where(r => r != null && r.CheckedUtc.Date == utcDay.Date).Sum(r => (r.Downloaded?.Count ?? 0) + r.Rejected)
                   + FindSubtitlesOn(utcDay);
        }

        /// <summary>What Find subtitles (in SubTools) keeps of a download; only the parts needed here.</summary>
        public class FinderRecord
        {
            public List<FinderDownload> Entries { get; set; }
        }

        public class FinderDownload
        {
            public DateTime Utc { get; set; }
            public string Account { get; set; }
            public bool Counted { get; set; } = true;
        }

        private const string FinderFile = "SubFinder.downloads.json";
        private static readonly Dictionary<string, (FileStamp Version, List<FinderDownload> Recent)> FinderRead =
            new Dictionary<string, (FileStamp, List<FinderDownload>)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Find subtitles' downloads through Emby's account that day: they come off the same allowance.</summary>
        private int FindSubtitlesOn(DateTime utcDay)
        {
            var path = Path.Combine(Path.GetDirectoryName(_path) ?? "", FinderFile);
            var version = MovedVideos.StampOrNull(path);
            if (version == null) return 0;
            lock (FinderRead)
            {
                if (!FinderRead.TryGetValue(path, out var known) || !version.Matches(known.Version))
                {
                    try
                    {
                        var entries = _json.DeserializeFromFile<FinderRecord>(path)?.Entries ?? new List<FinderDownload>();
                        known = (version, entries.Where(e => e != null && e.Counted && e.Utc >= DateTime.UtcNow.Date.AddDays(-2)
                                                             && string.Equals(e.Account, "emby", StringComparison.OrdinalIgnoreCase)).ToList());
                        FinderRead[path] = known;
                    }
                    catch (Exception)
                    {
                        // Being written right now: the last count, or none known yet.
                    }
                }
                return known.Recent?.Count(e => e.Utc.Date == utcDay.Date) ?? 0;
            }
        }

        public Dictionary<string, OriginalHash> Load()
        {
            lock (InProcess)
            {
                try
                {
                    var saved = File.Exists(_path) ? _json.DeserializeFromFile<Dictionary<string, OriginalHash>>(_path) : null;
                    return new Dictionary<string, OriginalHash>(saved ?? new Dictionary<string, OriginalHash>(), StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception)
                {
                    return new Dictionary<string, OriginalHash>(StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        /// <summary>
        /// For a change that is saved back: a file that can't be read is never taken as empty, or saving would wipe the
        /// original hashes of every other video. Busy: tried again, then the change fails. Damaged: set aside under
        /// another name and a new file is started.
        /// </summary>
        private Dictionary<string, OriginalHash> LoadForChange()
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var saved = File.Exists(_path) ? _json.DeserializeFromFile<Dictionary<string, OriginalHash>>(_path) : null;
                    if (saved == null && File.Exists(_path) && new FileInfo(_path).Length > 2) throw new InvalidDataException("the file has no records that can be read");
                    return new Dictionary<string, OriginalHash>(saved ?? new Dictionary<string, OriginalHash>(), StringComparer.OrdinalIgnoreCase);
                }
                catch (IOException) when (!(attempt >= 5))
                {
                    System.Threading.Thread.Sleep(200);
                }
                catch (Exception ex) when (!(ex is IOException) || ex is InvalidDataException)
                {
                    var aside = _path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
                    File.Move(_path, aside);
                    return new Dictionary<string, OriginalHash>(StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        public void Add(string videoPath, OriginalHash record)
        {
            lock (InProcess)
            {
                // The other plugin may write at the same moment: a lock file both of them open alone.
                using (OpenLock())
                {
                    var all = LoadForChange();
                    all[videoPath] = record;
                    Write(all);
                }
            }
        }

        /// <summary>
        /// Moved videos keep their original hash: subtitle sites know that one, not the hash of the file as it is now. A
        /// record at the new path stays only when there's none at the old one.
        /// </summary>
        public int ApplyMoves(IEnumerable<KeyValuePair<string, string>> moves)
        {
            var list = moves.Where(m => m.Key != null && m.Value != null && !string.Equals(m.Key, m.Value, StringComparison.OrdinalIgnoreCase)).ToList();
            if (list.Count == 0 || !File.Exists(_path)) return 0;
            var moved = 0;
            lock (InProcess)
            using (OpenLock())
            {
                var all = LoadForChange();
                // Taken out first, then put back: A may have moved to where B was.
                var taken = new List<KeyValuePair<string, OriginalHash>>();
                foreach (var m in list)
                    if (all.TryGetValue(m.Key, out var record))
                    {
                        all.Remove(m.Key);
                        taken.Add(new KeyValuePair<string, OriginalHash>(m.Value, record));
                    }
                foreach (var t in taken)
                {
                    all[t.Key] = t.Value;
                    moved++;
                }
                if (moved == 0) return 0;
                Write(all);
            }
            return moved;
        }

        private void Write(Dictionary<string, OriginalHash> all)
        {
            var temp = _path + ".tmp";
            _json.SerializeToFile(all, temp);
            if (File.Exists(_path)) File.Replace(temp, _path, null);
            else File.Move(temp, _path);
        }

        private FileStream OpenLock()
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                catch (IOException) when (attempt < 50)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    public enum HashCheck
    {
        /// <summary>Looked up (or nothing to look up): the video may be changed.</summary>
        Done,

        /// <summary>The subtitle search failed: leave the video unchanged so a later run can still find a perfect match.</summary>
        TryLater
    }

    public enum HashMode
    {
        /// <summary>Test mode of a run that changes videos: only log the languages it would look up. Asks no provider.</summary>
        LogOnly,

        /// <summary>"Count hash-matched subtitles": asks the providers, downloads nothing and saves no hash.</summary>
        CountOnly,

        /// <summary>Downloads the best perfect match per language and saves the video's original hash.</summary>
        Download
    }

    /// <summary>What a look-up found.</summary>
    public class HashLookup
    {
        public HashCheck Check { get; set; } = HashCheck.Done;

        /// <summary>Languages with a perfect match (downloaded, or in count mode: would be).</summary>
        public List<string> Found { get; } = new List<string>();

        /// <summary>The files saved.</summary>
        public List<string> Downloaded { get; } = new List<string>();

        /// <summary>TryLater because today's download limit is used up, not because a search failed.</summary>
        public bool LimitReached { get; set; }
    }

    /// <summary>
    /// "Download hash-matched subtitles before changing a video": before a video is first rewritten, asks Emby's subtitle
    /// providers (such as OpenSubtitles) for subtitles that are a perfect match for the file as it is, in each kept language
    /// with no subtitle file and no embedded text subtitle, and saves the best one the way Emby's own search does.
    /// </summary>
    public class HashMatchedSubtitles
    {
        /// <summary>SubRemover's own OCR offer in Emby's subtitle search; never a perfect match for a download.</summary>
        public const string OcrProviderName = "SubRemover OCR";

        // Providers limit how fast they may be asked; videos checked side by side take turns.
        private static readonly SemaphoreSlim OneAtATime = new SemaphoreSlim(1, 1);

        // After a failed search (often the provider's own daily limit) nothing is asked for an hour, so the rest of a run
        // doesn't send a failing request for every video.
        private static DateTime _pausedUntilUtc;
        private static DateTime _limitLoggedFor;

        private readonly ISubtitleManager _subtitles;
        private readonly OriginalHashStore _store;
        private readonly ILogger _log;
        private readonly string _plugin;

        public HashMatchedSubtitles(ISubtitleManager subtitles, OriginalHashStore store, ILogger log, string pluginName)
        {
            _subtitles = subtitles;
            _store = store;
            _log = log;
            _plugin = pluginName;
        }

        public bool AlreadyChecked(string videoPath) => _store.Has(videoPath);

        /// <summary>
        /// Languages worth a search. None when the original video has a built-in text subtitle (.srt-like) in a kept
        /// language or with no language set: that one is already exact. Otherwise each kept language with no subtitle file
        /// next to the video, so a video with only picture subtitles, or none, gets a search.
        /// </summary>
        public static List<string> LanguagesToSearch(IEnumerable<string> keepLanguages, IEnumerable<string> embeddedTextLanguages,
            IEnumerable<string> fileLanguages)
        {
            var keep = keepLanguages.Where(l => !string.IsNullOrEmpty(l) && l != "und").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (embeddedTextLanguages.Any(l => string.IsNullOrEmpty(l) || l == "und" || keep.Contains(l, StringComparer.OrdinalIgnoreCase)))
                return new List<string>();
            var files = new HashSet<string>(fileLanguages.Where(l => !string.IsNullOrEmpty(l)), StringComparer.OrdinalIgnoreCase);
            return keep.Where(l => !files.Contains(l)).ToList();
        }

        /// <summary>
        /// Looks the video up (see <see cref="HashMode"/>). In Download mode the video's hash is saved even when there's
        /// nothing to look up, so it's never looked at again.
        /// </summary>
        /// <param name="downloadsPerDay">Download mode: at most this many files a UTC day, counted across both plugins; 0 = no limit.
        /// A video that could go over it waits (TryLater) for the next day.</param>
        public async Task<HashLookup> Lookup(BaseItem item, IList<string> languages, HashMode mode, CancellationToken ct, int downloadsPerDay = 0)
        {
            var path = item.Path;
            var result = new HashLookup();
            var record = new OriginalHash { CheckedUtc = DateTime.UtcNow, CheckedBy = _plugin };
            if (mode == HashMode.CountOnly && languages.Count == 0) return result;
            try
            {
                record.Hash = OpenSubtitlesHash.Compute(path);
                record.Size = new FileInfo(path).Length;
            }
            catch (Exception ex)
            {
                _log.Warn($"{_plugin}: couldn't read {path} for its hash ({ex.Message}); leaving it for the next run");
                result.Check = HashCheck.TryLater;
                return result;
            }

            // A full test run would ask the provider about thousands of videos and use up its daily limit.
            if (mode == HashMode.LogOnly)
            {
                if (languages.Count > 0)
                    _log.Info($"{_plugin} [TEST MODE - no changes]: would look for hash-matched {string.Join(", ", languages)} subtitles " +
                              $"for {path} (hash {record.Hash}) before changing it");
                return result;
            }

            if (languages.Count > 0 && !HasProvider(item))
            {
                _log.Debug($"{_plugin}: no subtitle downloader is set up in Emby, so no hash-matched subtitles for {path}");
                languages = new List<string>();
            }

            var finished = false;
            var usedToday = 0;
            await OneAtATime.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (languages.Count > 0 && DateTime.UtcNow < _pausedUntilUtc)
                {
                    _log.Debug($"{_plugin}: subtitle searches are paused after a failure until {_pausedUntilUtc.ToLocalTime():HH:mm}; leaving {path} unchanged for the next run");
                    result.Check = HashCheck.TryLater;
                    return result;
                }
                if (mode == HashMode.Download && downloadsPerDay > 0 && languages.Count > 0)
                {
                    var today = DateTime.UtcNow.Date;
                    var used = _store.DownloadsOn(today);
                    // A look-up of this video the limit cut short earlier today: its downloads are in the day's count
                    // already and are carried into the new record, which replaces the old one.
                    var before = _store.UnfinishedToday(path, today);
                    if (before != null)
                    {
                        record.Downloaded.AddRange(before.Downloaded ?? new List<string>());
                        record.Rejected = before.Rejected;
                        used -= record.Downloaded.Count + record.Rejected;
                    }
                    usedToday = used;
                    if (used + record.Downloaded.Count + record.Rejected + languages.Count > downloadsPerDay)
                    {
                        if (_limitLoggedFor != today)
                        {
                            _limitLoggedFor = today;
                            _log.Info($"{_plugin}: {used} of the {downloadsPerDay} hash-matched subtitle downloads allowed today are used; " +
                                      "videos that still need a look-up are left unchanged until tomorrow (midnight UTC)");
                        }
                        _log.Debug($"{_plugin}: daily download limit reached; leaving {path} unchanged for the next run");
                        result.Check = HashCheck.TryLater;
                        result.LimitReached = true;
                        return result;
                    }
                }

                var overLimit = false;
                foreach (var language in languages)
                {
                    if (overLimit) break;
                    var matches = (await _subtitles.SearchSubtitles(item, language, true, false, null, ct).ConfigureAwait(false) ?? Array.Empty<MediaBrowser.Model.Providers.RemoteSubtitleInfo>())
                        .Where(r => r.IsHashMatch == true && r.IsForced != true && r.ProviderName != OcrProviderName)
                        .OrderBy(r => r.IsHearingImpaired == true)
                        .ThenByDescending(r => r.DownloadCount ?? 0)
                        .ToList();
                    // A little room between requests: providers turn away clients that ask too fast.
                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                    // Uploaders sometimes file a subtitle under the wrong hash: one named for another title isn't taken,
                    // and a download whose text isn't really this language (or is machine-translated) is deleted and the
                    // next match tried, up to MaxTries downloads.
                    var tries = 0;
                    var any = false;
                    foreach (var match in matches)
                    {
                        var wrong = WrongTitle(item, match.Name);
                        if (wrong != null)
                        {
                            _log.Info($"{_plugin}: skipped the hash-matched {match.ProviderName} {language} subtitle \"{match.Name}\" for {path}: " +
                                      $"{wrong}, so it's probably for another video");
                            continue;
                        }
                        any = true;
                        var what = $"{match.ProviderName} {language} subtitle \"{match.Name}\"{(match.IsHearingImpaired == true ? " (SDH)" : "")}";
                        if (mode == HashMode.CountOnly)
                        {
                            result.Found.Add(language);
                            _log.Info($"{_plugin}: found the hash-matched {what} for {path} (not downloaded: count only)");
                            break;
                        }
                        if (tries++ == MaxTries)
                        {
                            _log.Info($"{_plugin}: gave up on hash-matched {language} subtitles for {path} after {MaxTries} that weren't {language}");
                            break;
                        }
                        // Downloads rejected as the wrong language count too: never go past the day's limit.
                        if (mode == HashMode.Download && downloadsPerDay > 0
                            && usedToday + record.Downloaded.Count + record.Rejected >= downloadsPerDay)
                        {
                            _log.Info($"{_plugin}: the {downloadsPerDay} hash-matched subtitle downloads allowed today are used up; " +
                                      $"no more downloads for {path}");
                            overLimit = true;
                            break;
                        }
                        var saved = await _subtitles.DownloadSubtitles(item, match.Id, ct).ConfigureAwait(false);
                        var notLanguage = string.IsNullOrEmpty(saved) ? null : WrongText(saved, language);
                        if (notLanguage != null)
                        {
                            record.Rejected++;
                            TryDelete(saved);
                            _log.Info($"{_plugin}: deleted the hash-matched {what} just downloaded for {path}: {notLanguage}");
                            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                            continue;
                        }
                        result.Found.Add(language);
                        _log.Info($"{_plugin}: downloaded the hash-matched {what} for {path}" + (string.IsNullOrEmpty(saved) ? "" : " -> " + saved));
                        if (!string.IsNullOrEmpty(saved)) record.Downloaded.Add(saved);
                        break;
                    }
                    if (!any) _log.Debug($"{_plugin}: no hash-matched {language} subtitle for {path} (hash {record.Hash})");
                }
                finished = true;
                if (overLimit)
                {
                    // Languages are left: the video must stay unchanged, or their perfect match could never be found.
                    record.Unfinished = true;
                    result.Check = HashCheck.TryLater;
                    result.LimitReached = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Once the video is changed a perfect match can't be found any more, so it waits.
                _pausedUntilUtc = DateTime.UtcNow.AddHours(1);
                _log.Warn($"{_plugin}: the hash-matched subtitle search for {path} failed ({ex.Message}); leaving the video unchanged " +
                          "for the next run, and asking nothing more for an hour (the provider's daily limit may be used up)");
                result.Check = HashCheck.TryLater;
                return result;
            }
            finally
            {
                try
                {
                    // Saved before the next video takes its turn, so the daily count is right for it.
                    if (!finished && mode == HashMode.Download && record.Downloaded.Count + record.Rejected > 0)
                    {
                        // Stopped or failed part-way: what was downloaded still counts for the day, and the rest is looked
                        // up again.
                        record.Unfinished = true;
                        result.Downloaded.AddRange(record.Downloaded);
                        _store.Add(path, record);
                    }
                    if (mode == HashMode.Download && finished) _store.Add(path, record);
                }
                catch (Exception ex)
                {
                    // Never leaves the semaphore taken: that would hang every later look-up until Emby restarts.
                    _log.Warn($"{_plugin}: couldn't save the hash record of {path} ({ex.Message}); it may be looked up again next run");
                }
                finally
                {
                    OneAtATime.Release();
                }
            }

            result.Downloaded.AddRange(record.Downloaded);
            return result;
        }

        /// <summary>Downloads tried per language when they turn out not to be that language.</summary>
        public const int MaxTries = 3;

        private string WrongText(string savedPath, string language)
        {
            try
            {
                return SubtitleTextCheck.WhyNot(SubtitleTextCheck.ReadText(savedPath), language);
            }
            catch (Exception ex)
            {
                _log.Debug($"{_plugin}: couldn't read the downloaded {savedPath} to check its language: {ex.Message}");
                return null;
            }
        }

        private void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) { _log.Warn($"{_plugin}: couldn't delete {path}: {ex.Message}"); }
        }

        private static string WrongTitle(BaseItem item, string releaseName) =>
            item is MediaBrowser.Controller.Entities.TV.Episode episode
                ? HashMatchTitle.WhyNotEpisode(releaseName, episode.ParentIndexNumber, episode.IndexNumber)
                : HashMatchTitle.WhyNotMovie(releaseName, item.Name, item.ProductionYear, 1, item.OriginalTitle, true);

        private bool HasProvider(BaseItem item)
        {
            try
            {
                var providers = _subtitles.GetSupportedProviders(item);
                return providers == null || providers.Any(p => p.Name != OcrProviderName);
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
