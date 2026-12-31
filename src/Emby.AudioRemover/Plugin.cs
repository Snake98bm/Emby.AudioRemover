using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Emby.AudioRemover.Core;
using Emby.AudioRemover.ScheduledTasks;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace Emby.AudioRemover
{
    public class Plugin : BasePlugin, IHasWebPages, IHasThumbImage
    {
        private readonly IApplicationHost _applicationHost;
        private readonly ILibraryManager _libraryManager;
        private readonly OptionsStore _store;
        private readonly StateStore _state;
        private readonly string _logDirectory;

        public Plugin(IApplicationHost applicationHost, ILibraryManager libraryManager)
        {
            _applicationHost = applicationHost;
            _libraryManager = libraryManager;
            _store = new OptionsStore(
                applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath,
                SettingsFileName,
                applicationHost.Resolve<IJsonSerializer>(),
                applicationHost.Resolve<ILogManager>().GetLogger(Name));
            _logDirectory = RunLog.FolderIn(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath);
            // Run logs of 1.0.6 and older sit in Emby's log folder, where Emby's own clean-up deletes them after a few days.
            MediaProcessor.ChangesFolder = _logDirectory;
            try { RunLog.MoveOldLogs(applicationHost.Resolve<IApplicationPaths>().LogDirectoryPath, _logDirectory); } catch (Exception) { }
            // Read by the other plugins, to tell a rewrite made here from a new copy of the video.
            RewriteList.Own = RewriteList.PathIn(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, RewriteList.AudioRemoverFile);
            RenameList.Own = RewriteList.PathIn(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, RenameList.FileName);
            OriginalHashes = new OriginalHashStore(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, applicationHost.Resolve<IJsonSerializer>());
            OtherPlugin = new OtherPluginRecord(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, applicationHost.Resolve<IJsonSerializer>());
            _state = new StateStore(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, applicationHost.Resolve<IJsonSerializer>());
            Whisper = new WhisperInstall(Path.Combine(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, "AudioRemover-whisper"));
            SuggestionStore = new SuggestionStore(applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, applicationHost.Resolve<IJsonSerializer>());
            Instance = this;
            RunLog.KeepDays = () => Options.KeepLogDays;
        }

        public static Plugin Instance { get; private set; }

        /// <summary>The videos' hashes from before they were first changed (shared with SubTools).</summary>
        internal OriginalHashStore OriginalHashes { get; }

        /// <summary>whisper.cpp and its model, for listening to audio; downloaded on first use.</summary>
        internal WhisperInstall Whisper { get; }

        /// <summary>The last "Find text to remove".</summary>
        internal TitleSuggestionSearch Suggestions { get; } = new TitleSuggestionSearch();

        /// <summary>What "Suggested text" builds up from, across runs and searches.</summary>
        internal SuggestionStore SuggestionStore { get; }

        internal const string SuggestionsCaption = "Find text to remove";

        // Runs on after the click: reading every video's track names from Emby's database takes a few seconds. What it finds
        // joins what runs found, in "Suggested text".
        internal void StartFindingSuggestions(PluginOptions options)
        {
            if (!Suggestions.TryStart()) return;
            var list = options.TitleAds;
            var libraries = options.Libraries;
            Task.Run(() =>
            {
                try
                {
                    var names = TrackNames(libraries, out var videos);
                    SuggestionStore.Update(data => TitleSuggestions.Merge(data, names, new TitleCleaner(list)));
                    Suggestions.Finish(videos);
                }
                catch (Exception ex)
                {
                    Suggestions.Fail(ex.Message);
                }
            });
        }

        // The names Emby stored when it scanned each file: no file is opened.
        private List<(string Video, string Title)> TrackNames(string libraries, out int videos)
        {
            var selected = new HashSet<string>((libraries ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            var folders = _libraryManager.GetVirtualFolders().Where(f => selected.Contains(f.ItemId)).ToList();
            var items = RemoveAudioTask.LibraryVideos(_libraryManager, folders);
            var streams = _applicationHost.Resolve<IMediaSourceManager>();
            var names = new List<(string, string)>();
            foreach (var item in items)
            {
                var video = MediaProcessor.VideoName(item);
                names.AddRange(streams.GetMediaStreams(item.InternalId)
                    .Where(s => !string.IsNullOrWhiteSpace(s.Title))
                    .Select(s => (video, s.Title)));
            }
            videos = items.Length;
            return names;
        }

        internal StatusItem SuggestionsStatus()
        {
            var search = Suggestions;
            if (search.Running)
                return new StatusItem(SuggestionsCaption, "Looking through the track names Emby has for your libraries… This line updates when it's done.", ItemStatus.InProgress);
            if (search.Problem != null)
                return new StatusItem(SuggestionsCaption, "Couldn't look through the track names: " + search.Problem, ItemStatus.Failed);
            if (search.VideosLookedAt != null)
                return new StatusItem(SuggestionsCaption,
                    $"Looked through {search.VideosLookedAt} videos' track names; what keeps turning up is in 'Suggested text' below.", ItemStatus.Succeeded);
            return new StatusItem(SuggestionsCaption,
                "Looks through your libraries' track names for text that keeps turning up across different films and shows but isn't " +
                "on the list yet, and puts it in 'Suggested text' below. Runs add to it too.",
                ItemStatus.None);
        }

        /// <summary>"Suggested text" as the page shows it: what's waiting and what was typed there, and where each was found.</summary>
        internal (string Text, List<SuggestionPlaceDto> Places) SuggestionBox(string titleAds)
        {
            var data = SuggestionStore.Read();
            var waiting = TitleSuggestions.Waiting(data, new TitleCleaner(titleAds));
            return (TitleSuggestions.BoxText(data, waiting), SuggestionPlacesFor(waiting));
        }

        internal static List<SuggestionPlaceDto> SuggestionPlacesFor(IEnumerable<TitleSuggestion> waiting) =>
            waiting.Select(s => new SuggestionPlaceDto
            {
                Entry = s.Entry,
                Where = $"In {(s.Videos >= TitleSuggestions.MostNamesKept ? TitleSuggestions.MostNamesKept + "+" : s.Videos.ToString(CultureInfo.InvariantCulture))} " +
                        $"films or shows: {string.Join(", ", s.VideoNames.Take(10))}{(s.VideoNames.Count > 10 ? $" and {s.VideoNames.Count - 10} more" : "")}"
            }).ToList();

        /// <summary>Keeps what was done in "Suggested text" before the page is saved: lines taken out, typed or changed.</summary>
        internal void KeepSuggestionEdits(PluginOptions options)
        {
            if (options.SuggestedText == null && options.SuggestedTextShown == null) return;
            var shown = options.SuggestedTextShown;
            var now = options.SuggestedText;
            SuggestionStore.Update(data => TitleSuggestions.KeepEdits(data, shown, now));
            options.SuggestedTextShown = now;
        }

        internal StatusItem AddSuggestedText(PluginOptions options) => AddSuggestedText(options, SuggestionStore);

        /// <summary>"Add to the list": every line in the box that passes the list's checks goes on the list; the rest stay.</summary>
        internal static StatusItem AddSuggestedText(PluginOptions options, SuggestionStore store)
        {
            var lines = TitleSuggestions.Lines(options.SuggestedText);
            if (lines.Count == 0)
                return new StatusItem(SuggestionsCaption, "Nothing to add: 'Suggested text' is empty.", ItemStatus.Warning);

            var refused = lines.Select(l => (Line: l, Problems: new TitleCleaner(l).Problems)).Where(r => r.Problems.Count > 0).ToList();
            var added = lines.Where(l => refused.All(r => r.Line != l)).ToList();
            if (added.Count > 0)
            {
                options.TitleAds = WithEntries(options.TitleAds, added);
                options.AddedFromSuggestions = string.Join("\n", TitleSuggestions.Lines(options.AddedFromSuggestions + "\n" + string.Join("\n", added)));
                store.Update(data => TitleSuggestions.Added(data, added));
            }

            var text = added.Count > 0
                ? $"Added to the list: {string.Join(", ", added)}. " +
                  (options.CleanWhereSuggested ? "The next run cleans them out of the names they're in; test mode shows what it would change." : "Runs use them from now on.")
                : "Nothing added.";
            if (refused.Count > 0) text += " Left in the box: " + string.Join("; ", refused.SelectMany(r => r.Problems)) + ".";
            return new StatusItem(SuggestionsCaption, text, refused.Count > 0 ? ItemStatus.Warning : ItemStatus.Succeeded);
        }

        /// <summary>
        /// The list with the picked entries added, each once, and sorted so it stays easy to read: website endings, then
        /// words, then regular expressions, each A-Z.
        /// </summary>
        internal static string WithEntries(string list, IEnumerable<string> entries)
        {
            var lines = (list ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            foreach (var entry in entries)
                if (!lines.Any(l => string.Equals(l, entry, StringComparison.OrdinalIgnoreCase))) lines.Add(entry);
            int Kind(string l) => l.StartsWith("*.", StringComparison.Ordinal) ? 0 : l.Length > 2 && l[0] == '/' && l[l.Length - 1] == '/' ? 2 : 1;
            return string.Join("\n", lines.OrderBy(Kind).ThenBy(l => l, StringComparer.OrdinalIgnoreCase));
        }

        // Not awaited: it runs on after the click, and the page shows how far it is. It sets its progress before it
        // first waits, so the status right after the click already says it's downloading.
        internal void StartWhisperDownload(PluginOptions options) => _ = DownloadWhisper(options.WhisperModel, CheckModelOf(options));

        // The chosen model first, then (for "Act on it") the check model; the second waits for the first.
        private async Task DownloadWhisper(string model, string checkModel)
        {
            if (await Whisper.Ensure(model, CancellationToken.None).ConfigureAwait(false) == null && checkModel != null)
                await Whisper.Ensure(checkModel, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>The model for the 10-clip check when acting on what's heard; null when it isn't needed or is the chosen one.</summary>
        internal static string CheckModelOf(PluginOptions options)
        {
            if (!MediaProcessor.DoubleChecks(options)) return null;
            var check = WhisperFiles.CheckModelFor(options.WhisperModel).Name;
            return check == WhisperFiles.Model(options.WhisperModel).Name ? null : check;
        }

        internal StatusItem WhisperStatusFor(PluginOptions options) => WhisperStatus(Whisper, options.WhisperModel, CheckModelOf(options));

        private static string ModelText(WhisperModelInfo info) => $"the {info.Name} model ({WhisperFiles.SizeText(info.File.Size)}, dated {info.Date})";

        internal static StatusItem WhisperStatus(WhisperInstall whisper, string model, string checkModel = null)
        {
            var info = WhisperFiles.Model(model);
            var check = checkModel != null ? WhisperFiles.Model(checkModel) : null;
            var pinned = $"whisper.cpp v{WhisperFiles.ProgramVersion} ({WhisperFiles.ProgramDate})";
            var models = ModelText(info) + (check != null ? $", and {ModelText(check)} for the 10-clip check" : "");
            if (whisper.Downloading != null)
                return new StatusItem(PluginOptions.WhisperCaption, "Downloading " + whisper.Downloading + ". This line updates as it goes.", ItemStatus.InProgress);
            if (whisper.IsReady(model) && (check == null || whisper.IsReady(check.Name)))
            {
                var installed = whisper.InstalledVersion == null ? "whisper-cli (put there by hand)"
                    : whisper.InstalledVersion == WhisperFiles.ProgramVersion ? pinned
                    : "whisper.cpp v" + whisper.InstalledVersion;
                var downloaded = whisper.ModelDownloaded(model)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return new StatusItem(PluginOptions.WhisperCaption,
                    $"Ready: {installed} with {models}, downloaded {downloaded}, in {whisper.Folder}.{NewerWhisper(whisper, info, check)}",
                    ItemStatus.Succeeded);
            }
            if (whisper.LastProblem != null)
                return new StatusItem(PluginOptions.WhisperCaption, "Download failed: " + whisper.LastProblem, ItemStatus.Failed);
            if (whisper.IsOldDownload)
                return new StatusItem(PluginOptions.WhisperCaption,
                    $"whisper.cpp v{whisper.InstalledVersion} is downloaded; this AudioRemover uses {pinned}. It's downloaded the next time " +
                    "Whisper is needed, or click Download Whisper.", ItemStatus.None);
            var old = new[] { info, check }.FirstOrDefault(m => m != null && whisper.IsOldModel(m.Name));
            if (old != null)
                return new StatusItem(PluginOptions.WhisperCaption,
                    $"An older {old.Name} model file is downloaded; this AudioRemover uses a newer one. It's downloaded the next time " +
                    "Whisper is needed, or click Download Whisper.", ItemStatus.None);
            return new StatusItem(PluginOptions.WhisperCaption,
                $"Not downloaded yet: {pinned}, about 10 MB, and {models}. " +
                "Click Download Whisper, or the first run that needs it downloads it.", ItemStatus.None);
        }

        // Only once the daily check has an answer. AudioRemover doesn't fetch newer files by itself: they come with an
        // AudioRemover update, after they've been tried, with their own checksums.
        internal static string NewerWhisper(WhisperInstall whisper, WhisperModelInfo model, WhisperModelInfo checkModel = null)
        {
            var models = new[] { model, checkModel }.Where(m => m != null).ToList();
            var changed = models.Where(m => whisper.ModelUnchanged(m.Name) == false).ToList();
            var current = models.Where(m => whisper.ModelUnchanged(m.Name) == true).ToList();
            var program = whisper.LatestVersion;
            if (program == null && changed.Count == 0 && current.Count == 0) return "";

            var programNewer = program != null && WhisperInstall.IsNewer(program, WhisperFiles.ProgramVersion);
            var on = whisper.AnsweredUtc?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var latest = " Latest check" + (on != null ? $" ({on})" : "") + ": ";

            // Every answer is in and nothing is newer. Only said of a whisper.cpp AudioRemover downloaded itself: one put
            // there by hand could be any build.
            if (program != null && !programNewer && current.Count == models.Count && whisper.InstalledVersion == WhisperFiles.ProgramVersion)
                return latest + $"you have the current version of all files: whisper.cpp v{WhisperFiles.ProgramVersion} and {Models(models, " model", " models")}.";

            var news = new List<string>();
            if (program != null) news.Add(programNewer ? $"whisper.cpp v{program} is out" : "that's the newest whisper.cpp");
            if (changed.Count > 0) news.Add(Models(changed, " model file on Hugging Face has changed", " model files on Hugging Face have changed"));
            if (current.Count > 0) news.Add(Models(current, " model is current", " models are current"));
            return latest + string.Join("; ", news) + "." +
                   (programNewer || changed.Count > 0 ? " AudioRemover moves to newer files in one of its own updates, after trying them." : "");
        }

        // "the Base model is current", "the Base and Small models are current".
        private static string Models(IList<WhisperModelInfo> models, string one, string several) =>
            "the " + string.Join(" and ", models.Select(m => m.Name)) + (models.Count > 1 ? several : one);

        // The settings file keeps the name earlier versions used, so saved settings carry over after the rename.
        private const string SettingsFileName = "AudioRemover";

        /// <summary>"0.6.9", or "0.6.9-alpha.3" for a local build.</summary>
        public static string VersionText
        {
            get
            {
                var informational = typeof(Plugin).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrEmpty(informational)) return informational.Split('+')[0];
                var v = typeof(Plugin).Assembly.GetName().Version;
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }
        }

        public override string Name => "AudioRemover";

        public override string Description => "Removes foreign-language audio tracks from video files, with test mode and backups." + (IsBeta ? " This is a beta version." : "");

        /// <summary>A beta build: its version has "-beta" (1.1.0-beta.1), and it came from a GitHub pre-release.</summary>
        public static bool IsBeta => VersionText.IndexOf("-beta", StringComparison.OrdinalIgnoreCase) >= 0;

        public override Guid Id => new Guid("06efe7db-0598-4638-a4b2-a0917e318ca9");

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public Stream GetThumbImage() => GetType().Assembly.GetManifestResourceStream("Emby.AudioRemover.thumb.png");

        internal const string PageName = "AudioRemoverSettings";

        /// <summary>
        /// The settings page (Configuration/settings.html) and its script. It's the page under Plugins and, when
        /// 'Show in the server sidebar menu' is on, also in the sidebar.
        /// </summary>
        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo
            {
                Name = PageName,
                DisplayName = Name,
                EmbeddedResourcePath = "Emby.AudioRemover.Configuration.settings.html",
                IsMainConfigPage = true,
                EnableInMainMenu = Options.ShowInSidebar,
                // The sidebar's top "Server" section, next to SubRemover and SubFinder (up to 1.0.2: on its own under Advanced).
                MenuSection = "server",
                MenuIcon = "volume_off"
            },
            new PluginPageInfo
            {
                Name = PageName + "Js",
                EmbeddedResourcePath = "Emby.AudioRemover.Configuration.settings.js"
            }
        };

        public PluginOptions Options => _store.Get();

        /// <summary>For a run: throws when the settings can't be read just now, rather than run with a new install's.</summary>
        internal PluginOptions OptionsForRun() => _store.GetForRun();

        /// <summary>What is wrong with the settings file; null when all is well.</summary>
        internal string SettingsProblem => _store.Problem;

        internal PluginOptions OptionsForEditing() => _store.GetCopy();

        public void Save(PluginOptions options) => _store.Save(options);

        public override PluginInfo GetPluginInfo()
        {
            var info = base.GetPluginInfo();
            info.ConfigurationFileName = _store.FilePath;
            return info;
        }

        // The task manager is looked up when needed rather than at startup, when not every service is ready yet.
        private IScheduledTaskWorker RemoveTaskWorker() =>
            _applicationHost.Resolve<ITaskManager>().ScheduledTasks.FirstOrDefault(w => w.ScheduledTask is RemoveAudioTask);

        /// <returns>The status line to show after the click.</returns>
        internal StatusItem RunNow()
        {
            var worker = RemoveTaskWorker();
            if (worker != null && worker.State != TaskState.Idle) return CurrentStatus();

            NewVideos.Take(); // a full run checks them anyway
            _applicationHost.Resolve<ITaskManager>().QueueIfNotRunning<RemoveAudioTask>();
            return RunStatus.Started(DateTime.Now);
        }

        /// <returns>The status line to show after the click.</returns>
        internal StatusItem StopRun()
        {
            var worker = RemoveTaskWorker();
            // Already stopping: the status says so ("Stopping…"); clicking again changes nothing.
            if (worker?.State == TaskState.Cancelling) return CurrentStatus();
            if (worker == null || worker.State != TaskState.Running) return RunStatus.NothingToStop(CurrentStatus());

            // Like Stop on Emby's Scheduled Tasks page: the video being changed is left as it was, its new copy deleted.
            _applicationHost.Resolve<ITaskManager>().Cancel(worker);
            return RunStatus.Stopping();
        }

        // Never let a status problem stop the settings page from opening.
        public const string RestoreCaption = "Restore";

        /// <summary>
        /// Every video with a backup, newest first so what was just changed is at the top, or why the Restore button won't.
        /// The path filter isn't used: the ticks on the list decide what's restored.
        /// </summary>
        /// <param name="why">A <see cref="Core.BackupReasons"/> value; "any" or empty for every reason.</param>
        /// <returns>Also every backup before the reason filter, for the reason list's counts.</returns>
        internal (string Refusal, List<BackupEntry> Backups, List<BackupEntry> All) RestorePlan(string why = null)
        {
            var busy = _applicationHost.Resolve<ITaskManager>().ScheduledTasks
                .Any(w => (w.ScheduledTask is RemoveAudioTask || w.ScheduledTask is RestoreBackupsTask) && w.State != TaskState.Idle)
                // Also "Clean up old backup files" and deleting backups: they hold the gate, and a restore would do nothing.
                || TaskGate.IsBusy;
            var all = _state.Load().Backups;
            var backups = NewestFirst(Core.BackupReasons.Filter(all, why));
            var refusal = RestoreRefusal(busy, backups.Count);
            // Backups, just none for that reason: say so, rather than "no backups".
            if (!busy && backups.Count == 0 && all.Count > 0) refusal = "There are no backups made for that reason.";
            return (refusal, backups, all);
        }

        internal static List<BackupEntry> NewestFirst(IEnumerable<BackupEntry> backups) =>
            backups.OrderByDescending(b => b.CreatedUtc).ThenBy(b => b.OriginalPath, StringComparer.OrdinalIgnoreCase).ToList();

        // New videos Emby added, handed over by NewVideoWatcher: the next run checks only these.
        internal PendingVideos NewVideos { get; } = new PendingVideos();

        // The videos selected on the restore list, for the restore task to take instead of the path filter.
        private List<string> _pendingRestore;

        internal List<string> TakePendingRestore() => System.Threading.Interlocked.Exchange(ref _pendingRestore, null);

        /// <returns>The status line to show under the Restore button.</returns>
        internal StatusItem StartRestore(IList<BackupEntry> chosen)
        {
            _pendingRestore = chosen.Select(b => b.BackupPath).ToList();
            _applicationHost.Resolve<ITaskManager>().QueueIfNotRunning<RestoreBackupsTask>();
            return new StatusItem(RestoreCaption,
                $"Restoring {chosen.Count} video{(chosen.Count == 1 ? "" : "s")}, started at {DateTime.Now:HH:mm}. Its log is on the Logs tab.", ItemStatus.InProgress);
        }

        /// <summary>
        /// Deletes the chosen backups for good: the backup file, and its line on the restore list. The original stays as it
        /// is now (changed). Runs here, not as a task: deleting files is quick. Only while nothing else is changing the record.
        /// </summary>
        internal StatusItem DeleteBackups(IList<BackupEntry> chosen)
        {
            if (!TaskGate.TryEnter()) return new StatusItem(RestoreCaption, "Nothing deleted: another AudioRemover task is going. Try again when it has finished.", ItemStatus.Warning);
            try
            {
                var state = _state.Load();
                int deleted = 0, gone = 0, failed = 0;
                var log = _applicationHost.Resolve<ILogManager>().GetLogger("AudioRemover");
                foreach (var backup in chosen)
                {
                    var entry = state.Backups.FirstOrDefault(b => string.Equals(b.BackupPath, backup.BackupPath, StringComparison.OrdinalIgnoreCase)
                                                                  && string.Equals(b.OriginalPath, backup.OriginalPath, StringComparison.OrdinalIgnoreCase));
                    if (entry == null) continue;
                    // Off the list only when the file is really gone: a backup that can't be reached right now stays.
                    switch (BackupCleanup.Remove(entry.BackupPath, out var why))
                    {
                        case BackupCleanup.Result.Deleted:
                            deleted++;
                            state.Backups.Remove(entry);
                            log.Info("AudioRemover: deleted the backup {0} of {1} (asked for on the restore list)", entry.BackupPath, entry.OriginalPath);
                            break;
                        case BackupCleanup.Result.AlreadyGone:
                            gone++;
                            state.Backups.Remove(entry);
                            log.Info("AudioRemover: the backup {0} of {1} was already gone; taken off the restore list", entry.BackupPath, entry.OriginalPath);
                            break;
                        default:
                            failed++;
                            log.Error("AudioRemover: couldn't delete the backup {0}: {1}", entry.BackupPath, why);
                            break;
                    }
                }
                _state.Save(state);
                var text = $"Deleted {deleted} backup{(deleted == 1 ? "" : "s")}" +
                           (gone > 0 ? $"; {gone} {(gone == 1 ? "was" : "were")} already gone and came off the list" : "") +
                           (failed > 0 ? $"; {failed} couldn't be deleted (see Emby's log)" : "") + ". Those files can't be restored now.";
                return new StatusItem(RestoreCaption, text, failed > 0 ? ItemStatus.Warning : ItemStatus.Succeeded);
            }
            finally
            {
                TaskGate.Exit();
            }
        }

        // ---- Updates from GitHub releases

        internal UpdateStateStore UpdateStore =>
            new UpdateStateStore(_applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, _applicationHost.Resolve<IJsonSerializer>());

        /// <summary>
        /// The DLL Emby loaded AudioRemover from, which an update replaces: the file of that name in the plugins folder (where
        /// Emby looks at startup), else the file it was loaded from.
        /// </summary>
        internal string PluginFile()
        {
            var pluginsPath = _applicationHost.Resolve<IApplicationPaths>().PluginsPath;
            var location = typeof(Plugin).Assembly.Location;
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(location)) candidates.Add(Path.Combine(pluginsPath, Path.GetFileName(location)));
            candidates.Add(Path.Combine(pluginsPath, Updater.AssetName));
            if (!string.IsNullOrEmpty(location)) candidates.Add(location);
            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }

        internal Updater CreateUpdater() => new Updater(
            new GitHubReleaseSource(_applicationHost.Resolve<IJsonSerializer>()),
            UpdateStore,
            PluginVersion.Parse(VersionText),
            PluginFile(),
            Path.Combine(_applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, "audioremover-update"))
        { Beta = Options.UpdateToBeta, EmbyStartedUtc = Updater.ProcessStart() };

        // Set by "Install now": the next update run installs even when installing automatically is off.
        private int _updateInstallClick;

        internal bool TakeUpdateInstallClick() => System.Threading.Interlocked.Exchange(ref _updateInstallClick, 0) == 1;

        private IScheduledTaskWorker UpdateTaskWorker() =>
            _applicationHost.Resolve<ITaskManager>().ScheduledTasks.FirstOrDefault(w => w.ScheduledTask is UpdateTask);

        /// <summary>"Check for updates now" (install = false) or "Install now".</summary>
        internal StatusItem StartUpdate(bool install)
        {
            var worker = UpdateTaskWorker();
            if (worker != null && worker.State != TaskState.Idle) return UpdateStatus().Status;
            if (install) System.Threading.Interlocked.Exchange(ref _updateInstallClick, 1);
            _applicationHost.Resolve<ITaskManager>().QueueIfNotRunning<UpdateTask>();
            return new StatusItem(Updater.Caption, install ? "Installing the newest release…" : "Checking GitHub for a newer release…", ItemStatus.InProgress);
        }

        /// <summary>The update status line, the version an Install now button would install (or null), and the release's page.</summary>
        internal (StatusItem Status, string Available, string ReleaseUrl) UpdateStatus()
        {
            try
            {
                var state = UpdateStore.Load();
                var worker = UpdateTaskWorker();
                if (worker != null && worker.State != TaskState.Idle)
                    return (new StatusItem(Updater.Caption, UpdateTask.Live ?? "Checking for updates…", ItemStatus.InProgress), null, state.ReleaseUrl);
                var (text, status, available) = Updater.Describe(state, PluginVersion.Parse(VersionText), Options.AutoUpdate);
                return (new StatusItem(Updater.Caption, text, status), available, state.ReleaseUrl);
            }
            catch (Exception ex)
            {
                return (new StatusItem(Updater.Caption, "Update status unavailable: " + ex.Message, ItemStatus.Unknown), null, null);
            }
        }

        public const string CleanupCaption = "Clean up";

        internal class CleanupPlan
        {
            public List<BackupEntry> Old = new List<BackupEntry>();
            public long OldBytes;
            /// <summary>The size of each backup in Old, in the same order (0 when it couldn't be read).</summary>
            public List<long> OldSizes = new List<long>();
            /// <summary>The backups in Old whose video isn't there: listed, but not ticked by themselves.</summary>
            public HashSet<BackupEntry> OnlyCopy = new HashSet<BackupEntry>();
            public List<BackupCleanup.Orphan> Orphans = new List<BackupCleanup.Orphan>();
            public int Unreadable;

            public List<BackupCleanup.Orphan> Deletable => Orphans.Where(o => o.CanDelete).ToList();
            public List<BackupCleanup.Orphan> OnlyCopies => Orphans.Where(o => !o.CanDelete).ToList();
            public bool Anything => Old.Count > 0 || Deletable.Count > 0;

            /// <summary>Changes when what would be deleted changes: Delete only works on the list that was shown.</summary>
            public string Key => Old.Count + "-" + OldBytes + "-" + Deletable.Count + "-" + Deletable.Sum(o => o.Bytes);

            public string Describe(PluginOptions options)
            {
                var parts = new List<string>();
                parts.Add(Old.Count == 0
                    ? "No backup on the restore list is past its time"
                    : $"{Count(Old.Count, "backup")} on the restore list {(Old.Count == 1 ? "is" : "are")} past {(Old.Count == 1 ? "its" : "their")} time ({(OldBytes > 0 ? BackupCleanup.Size(OldBytes) : "size unknown: the files can't be read right now")})");
                var deletable = Deletable;
                parts.Add(deletable.Count == 0
                    ? "no left-behind backup files were found in the libraries"
                    : $"{Count(deletable.Count, "backup file")} on no list {(deletable.Count == 1 ? "was" : "were")} found in the libraries ({BackupCleanup.Size(deletable.Sum(o => o.Bytes))})");
                var text = string.Join("; ", parts) + ".";
                var only = OnlyCopies;
                if (only.Count > 0)
                    text += $" {Count(only.Count, "more backup file")} on no list {(only.Count == 1 ? "is" : "are")} kept: the video next to {(only.Count == 1 ? "it" : "them")} is missing, so {(only.Count == 1 ? "it" : "they")} may be the only copy (first: {only[0].Path}).";
                if (Unreadable > 0) text += $" {Count(Unreadable, "folder")} couldn't be read and {(Unreadable == 1 ? "was" : "were")} skipped.";
                return text;
            }

            private static string Count(int n, string noun) => n + " " + noun + (n == 1 ? "" : "s");

            /// <summary>Every file the count is about, for the list under it: what would be deleted first, then what is kept.</summary>
            public List<CleanupFile> Files()
            {
                var files = new List<CleanupFile>();
                for (var i = 0; i < Old.Count; i++)
                    files.Add(new CleanupFile
                    {
                        Path = Old[i].BackupPath,
                        Size = i < OldSizes.Count && OldSizes[i] > 0 ? BackupCleanup.Size(OldSizes[i]) : "can't read",
                        Why = (OnlyCopy.Contains(Old[i]) ? "Past its time, but its video is missing: this may be the only copy" : "Past its time") +
                              " (made " + Old[i].CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ")",
                        Delete = true,
                        Unticked = OnlyCopy.Contains(Old[i])
                    });
                foreach (var o in Deletable)
                    files.Add(new CleanupFile { Path = o.Path, Size = BackupCleanup.Size(o.Bytes), Delete = true, Unticked = o.MayBeListed,
                        Why = o.MayBeListed ? "May be the moved or renamed backup of a video on the restore list" : "On no list" });
                foreach (var o in OnlyCopies)
                    files.Add(new CleanupFile { Path = o.Path, Size = BackupCleanup.Size(o.Bytes), Why = "Kept: its video is missing, so it may be the only copy", Delete = false });
                return files;
            }
        }

        /// <summary>The last clean-up scan, as kept in audioremover-cleanup-scan.json.</summary>
        public class SavedCleanupScan
        {
            public DateTime ScannedUtc { get; set; }
            public string Text { get; set; }
            public string State { get; set; }
            public string Key { get; set; }
            public bool CanDelete { get; set; }
            public List<CleanupFile> Files { get; set; }
        }

        /// <summary>One line of the list under the clean-up count.</summary>
        public class CleanupFile
        {
            public string Path { get; set; }
            public string Size { get; set; }
            public string Why { get; set; }
            /// <summary>False: shown, but never deleted.</summary>
            public bool Delete { get; set; }
            /// <summary>It can be deleted, but only when it is ticked by hand: it may be the only copy.</summary>
            public bool Unticked { get; set; }
        }

        /// <summary>What the page shows for "Clean up old backup files".</summary>
        internal class CleanupView
        {
            public StatusItem Status;
            public string Key;
            public bool CanDelete;
            public bool Running;
            /// <summary>True when the last thing done was a delete: the page counts its backups again.</summary>
            public bool Deleted;
            public List<CleanupFile> Files = new List<CleanupFile>();
        }

        /// <summary>What a look or a delete ended with.</summary>
        internal class CleanupOutcome
        {
            /// <summary>The count that Delete would act on; null after a delete.</summary>
            public CleanupPlan Plan;
            /// <summary>Said before the count, when a delete did nothing.</summary>
            public string Note;
            /// <summary>The result of a delete.</summary>
            public StatusItem Done;
        }

        private readonly BackgroundJob<CleanupOutcome> _cleanup = new BackgroundJob<CleanupOutcome>();

        /// <summary>The last scan, kept so the page shows it (with its date and time) after a restart too.</summary>
        private string CleanupScanFile => Path.Combine(_applicationHost.Resolve<IApplicationPaths>().PluginConfigurationsPath, "audioremover-cleanup-scan.json");

        /// <summary>Starts looking (unless a look or delete is going) and says what is going on.</summary>
        internal CleanupView StartCleanupLook()
        {
            _cleanup.Start("look", () => Saved(new CleanupOutcome { Plan = PlanCleanup(FollowedState(), Options) }));
            return CleanupState();
        }

        /// <summary>Starts deleting what the shown count (its key) was about, and says what is going on.</summary>
        internal CleanupView StartCleanupDelete(string key, ICollection<string> selected = null)
        {
            _cleanup.Start("delete", () => Saved(CleanUpBackups(key, selected)));
            return CleanupState();
        }

        // A new count is kept on disk; after a delete the old count is out of date, so it goes.
        private CleanupOutcome Saved(CleanupOutcome outcome)
        {
            try
            {
                if (outcome.Plan == null) { if (File.Exists(CleanupScanFile)) File.Delete(CleanupScanFile); return outcome; }
                var view = CleanupViewOf(new BackgroundJob<CleanupOutcome>.State { Result = outcome, FinishedUtc = DateTime.UtcNow }, Options, DateTime.UtcNow);
                var saved = new SavedCleanupScan
                {
                    ScannedUtc = DateTime.UtcNow, Text = view.Status?.StatusText, State = (view.Status?.Status ?? ItemStatus.None).ToString(),
                    Key = view.Key, CanDelete = view.CanDelete, Files = view.Files
                };
                _applicationHost.Resolve<IJsonSerializer>().SerializeToFile(saved, CleanupScanFile);
            }
            catch (Exception ex)
            {
                _applicationHost.Resolve<ILogManager>().GetLogger("AudioRemover").Warn("AudioRemover: couldn't keep the clean-up scan: {0}", ex.Message);
            }
            return outcome;
        }

        internal CleanupView CleanupState()
        {
            var job = _cleanup.Get();
            if (job.Running || job.Error != null || job.Result != null) return CleanupViewOf(job, Options, DateTime.UtcNow);
            // Nothing since Emby started: the last scan from before.
            try
            {
                if (!File.Exists(CleanupScanFile)) return new CleanupView();
                return ViewOfSaved(_applicationHost.Resolve<IJsonSerializer>().DeserializeFromFile<SavedCleanupScan>(CleanupScanFile));
            }
            catch (Exception)
            {
                return new CleanupView();
            }
        }

        /// <summary>The last scan as it was saved. Delete still works from it: the files are looked at again first, and
        /// when anything changed since, nothing is deleted and the new count is shown.</summary>
        internal static CleanupView ViewOfSaved(SavedCleanupScan saved)
        {
            if (saved == null || string.IsNullOrEmpty(saved.Text)) return new CleanupView();
            Enum.TryParse<ItemStatus>(saved.State, out var state);
            return new CleanupView
            {
                Status = new StatusItem(CleanupCaption, ScanTime(saved.ScannedUtc) + saved.Text, state),
                Key = saved.Key, CanDelete = saved.CanDelete, Files = saved.Files ?? new List<CleanupFile>()
            };
        }

        internal static string ScanTime(DateTime utc) =>
            "Last scan " + utc.ToLocalTime().ToString("ddd d MMM, h:mm tt", System.Globalization.CultureInfo.InvariantCulture) + ": ";

        internal static CleanupView CleanupViewOf(BackgroundJob<CleanupOutcome>.State job, PluginOptions options, DateTime nowUtc)
        {
            if (job.Running)
            {
                var minutes = (int)(nowUtc - job.StartedUtc).TotalMinutes;
                var going = minutes < 1 ? "" : $" Going for {minutes} minute{(minutes == 1 ? "" : "s")}.";
                return new CleanupView
                {
                    Running = true,
                    Status = new StatusItem(CleanupCaption, job.Doing == "delete"
                        ? "Deleting…" + going
                        : "Looking through the libraries for old backup files… This can take a few minutes on a big library. You can leave this page; the result is kept." + going,
                        ItemStatus.InProgress)
                };
            }
            if (job.Error != null)
                return new CleanupView { Status = new StatusItem(CleanupCaption, "That failed: " + job.Error, ItemStatus.Failed) };
            var outcome = job.Result;
            if (outcome == null) return new CleanupView();
            if (outcome.Done != null) return new CleanupView { Status = outcome.Done, Deleted = true };
            var plan = outcome.Plan;
            var text = ScanTime(job.FinishedUtc) + (outcome.Note ?? "") + plan.Describe(options) + (plan.Anything ? " Nothing is deleted yet. The files are listed below." : "");
            return new CleanupView
            {
                Status = new StatusItem(CleanupCaption, text, plan.Anything || outcome.Note != null ? ItemStatus.Warning : ItemStatus.Succeeded),
                Key = plan.Key,
                CanDelete = plan.Anything,
                Files = plan.Files()
            };
        }

        /// <summary>
        /// The state with moved or renamed videos followed (their backups would otherwise show as "On no list"). Only when
        /// no other task is going; otherwise as saved.
        /// </summary>
        private AudioRemoverState FollowedState()
        {
            if (!TaskGate.TryEnter()) return _state.Load();
            try { return FollowMoves(_state.Load()); }
            finally { TaskGate.Exit(); }
        }

        /// <summary>Follows moved videos in <paramref name="state"/> (saved when something moved). Call while holding the gate.</summary>
        private AudioRemoverState FollowMoves(AudioRemoverState state)
        {
            var log = _applicationHost.Resolve<ILogManager>().GetLogger("AudioRemover");
            try { RemoveAudioTask.FollowMoves(_libraryManager, Options, state, _state, log); }
            catch (Exception ex) { log.Warn("AudioRemover: couldn't follow moved videos: {0}", ex.Message); }
            return state;
        }

        /// <summary>What "Clean up old backup files" would delete: the listed backups past their time, and backup files
        /// in the libraries that are on no list (left behind by versions before 1.0.2).</summary>
        internal CleanupPlan PlanCleanup(AudioRemoverState state, PluginOptions options)
        {
            var plan = new CleanupPlan { Old = RemoveAudioTask.OldBackups(options, state, DateTime.UtcNow) };
            foreach (var entry in plan.Old)
            {
                long size = 0;
                try { size = new FileInfo(entry.BackupPath).Length; } catch (Exception) { }
                plan.OldBytes += size;
                plan.OldSizes.Add(size);
                if (RemoveAudioTask.MayBeOnlyCopy(entry)) plan.OnlyCopy.Add(entry);
            }
            var roots = _libraryManager.GetVirtualFolders().SelectMany(f => f.Locations ?? Array.Empty<string>()).ToList();
            plan.Orphans = BackupCleanup.FindOrphans(roots, state.Backups.Select(b => b.BackupPath).Concat(state.MissingOriginals.Select(m => m.From)), out plan.Unreadable, entries: state.Backups);
            return plan;
        }

        /// <summary>Deletes what the count with this key was about. Looks again first: when the backups changed since,
        /// nothing is deleted and the new count is the outcome.</summary>
        /// <param name="selected">The backup files ticked on the list; null deletes every one marked 🗑.</param>
        internal CleanupOutcome CleanUpBackups(string key, ICollection<string> selected = null)
        {
            var ticked = selected == null ? null : new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
            var options = Options;
            if (!TaskGate.TryEnter())
                return new CleanupOutcome { Plan = PlanCleanup(_state.Load(), options), Note = "Nothing deleted: another AudioRemover task is going. Try again when it has finished. " };
            try
            {
                var state = FollowMoves(_state.Load());
                var plan = PlanCleanup(state, options);
                if (plan.Key != key)
                    return new CleanupOutcome { Plan = plan, Note = "Nothing deleted: the backups changed since they were counted. " };
                var log = _applicationHost.Resolve<ILogManager>().GetLogger("AudioRemover");
                if (ticked != null && ticked.Count == 0)
                    return new CleanupOutcome { Plan = plan, Note = "Nothing deleted: no file was ticked. " };
                var old = RemoveAudioTask.CleanOldBackups(options, state, log, DateTime.UtcNow,
                    ticked == null ? (Func<BackupEntry, bool>)(b => !RemoveAudioTask.MayBeOnlyCopy(b)) : b => ticked.Contains(b.BackupPath));
                _state.Save(state);
                int deleted = 0, failed = 0;
                long bytes = old.Bytes;
                foreach (var orphan in plan.Deletable)
                {
                    if (ticked == null ? orphan.MayBeListed : !ticked.Contains(orphan.Path)) continue;
                    if (BackupCleanup.Remove(orphan.Path, out var why) == BackupCleanup.Result.Kept)
                    {
                        failed++;
                        log.Error("AudioRemover: couldn't delete the left-behind backup {0}: {1}", orphan.Path, why);
                    }
                    else
                    {
                        deleted++;
                        bytes += orphan.Bytes;
                        log.Info("AudioRemover: deleted the left-behind backup {0} (on no list; asked for with 'Clean up old backup files')", orphan.Path);
                    }
                }
                var text = $"Deleted {old.Deleted + deleted} backup file{(old.Deleted + deleted == 1 ? "" : "s")} ({BackupCleanup.Size(bytes)})" +
                           (old.Gone > 0 ? $"; {old.Gone} already gone came off the list" : "") +
                           (old.Kept + failed > 0 ? $"; {old.Kept + failed} couldn't be deleted (see Emby's log) and will be tried again" : "") + ".";
                return new CleanupOutcome { Done = new StatusItem(CleanupCaption, text, old.Kept + failed > 0 ? ItemStatus.Warning : ItemStatus.Succeeded) };
            }
            finally
            {
                TaskGate.Exit();
            }
        }

        /// <summary>The word to type before backups are deleted; any capitals.</summary>
        internal static bool IsDeleteConfirmed(string typed) => string.Equals((typed ?? "").Trim(), "delete", StringComparison.OrdinalIgnoreCase);

        public const int RestoreListLimit = 200;

        /// <summary>The listed videos that are selected, in list order.</summary>
        internal static List<BackupEntry> SelectedBackups(IList<BackupEntry> listed, IEnumerable<int> selection) =>
            (selection ?? Enumerable.Empty<int>())
                .Where(i => i >= 0 && i < Math.Min(listed.Count, RestoreListLimit))
                .Distinct()
                .OrderBy(i => i)
                .Select(i => listed[i])
                .ToList();

        internal static string RestoreRefusal(bool busy, int backups)
        {
            if (busy) return "Nothing restored: AudioRemover is running. Try again when it has finished.";
            if (backups == 0) return "There are no backups to restore.";
            return null;
        }

        internal StatusItem CurrentStatus()
        {
            try
            {
                var worker = RemoveTaskWorker();
                return RunStatus.Describe(worker?.State, worker?.CurrentProgress, worker?.LastExecutionResult, _state.Load().LastRun);
            }
            catch (Exception ex)
            {
                return new StatusItem("Status", "Status unavailable: " + ex.Message, ItemStatus.Unknown);
            }
        }

        /// <summary>SubTools' list of backups, to tell its changes from a new copy.</summary>
        internal OtherPluginRecord OtherPlugin { get; }

        /// <summary>The videos skipped after failures, for the settings page.</summary>
        internal List<string> GivenUpLines()
        {
            try { return RunStatus.GivenUpLines(_state.Load().GivenUpVideos(MovedVideos.StampOrNull)); }
            catch (Exception ex) { return new List<string> { "List unavailable: " + ex.Message }; }
        }

        private readonly object _countsLock = new object();
        private List<CountBoxes.Video> _countVideos;
        private string _countVideosFor;
        private DateTime _countVideosUtc;

        /// <summary>
        /// The boxes above the tabs. Emby's list of videos is kept for a minute: a page asks again while a run goes on, and
        /// for every letter typed in a list's search.
        /// </summary>
        internal CountBoxes CountBoxes()
        {
            var options = OptionsForEditing();
            var key = string.Join("|", options.Libraries, options.OnlyPathContains, options.BackupMode, options.BackupFolder);
            List<CountBoxes.Video> videos;
            lock (_countsLock)
            {
                var age = DateTime.UtcNow - _countVideosUtc;
                if (_countVideos == null || _countVideosFor != key || age > TimeSpan.FromMinutes(1) || age < TimeSpan.Zero)
                {
                    _countVideos = RemoveAudioTask.VideosForCounts(_libraryManager, options);
                    _countVideosFor = key;
                    _countVideosUtc = DateTime.UtcNow;
                }
                videos = _countVideos;
            }
            // The record as the next run will use it: after a settings change every video is left to check again.
            var state = _state.Load().PreviewFor(MediaProcessor.SettingsFrom(options).Signature(), options.ReprocessAll);
            return new CountBoxes(ChangesHistory.Parse(RunLog.ReadChanges(_logDirectory, int.MaxValue)), videos, state, options.DryRun);
        }

        internal string BackupCountText()
        {
            try
            {
                var count = _state.Load().Backups.Count;
                return count == 1 ? "1 video has a backup." : $"{count} videos have a backup.";
            }
            catch (Exception ex)
            {
                return "Backups unavailable: " + ex.Message;
            }
        }

        /// <summary>What the settings page shows under "Text to remove": skipped entries and why, and the sample name cleaned.</summary>
        internal static StatusItem CheckTitleAds(string list, string sample)
        {
            var cleaner = new TitleCleaner(list);
            var text = cleaner.Problems.Count == 0
                ? $"All {cleaner.EntryCount} entries are fine."
                : $"{cleaner.Problems.Count} skipped: " + string.Join("; ", cleaner.Problems) + ".";
            if (!string.IsNullOrWhiteSpace(sample))
            {
                var after = cleaner.Clean(sample.Trim());
                text += $" '{sample.Trim()}' becomes " + (after.Length == 0 ? "no title (removed)." : $"'{after}'.");
            }
            return new StatusItem(PluginOptions.TitleAdsCaption, text, cleaner.Problems.Count == 0 ? ItemStatus.Succeeded : ItemStatus.Warning);
        }

        /// <summary>The libraries that can be picked: everything but music, books and photos.</summary>
        internal List<EditorSelectOption> LibraryChoices() =>
            _libraryManager.GetVirtualFolders()
                .Where(f => f.CollectionType != "music" && f.CollectionType != "books" && f.CollectionType != "photos")
                .Select(f => new EditorSelectOption { Value = f.ItemId, Name = f.Name, IsEnabled = true })
                .ToList();

        /// <summary>The Whisper line on the Listen tab. While listening is on, it also looks for newer files once a day.</summary>
        internal StatusItem WhisperStatusChecked(PluginOptions options)
        {
            if (options.Listen)
            {
                Whisper.CheckForNewerDaily(DateTime.UtcNow, options.WhisperModel);
                var check = CheckModelOf(options);
                if (check != null) Whisper.CheckForNewerDaily(DateTime.UtcNow, check);
            }
            return WhisperStatusFor(options);
        }

        // Only the kept languages: the default can't go to an audio track that gets removed.
        internal static List<EditorSelectOption> DefaultLanguageChoicesFor(string keepLanguages)
        {
            var choices = new List<EditorSelectOption> { new EditorSelectOption { Value = string.Empty, Name = "Automatic", IsEnabled = true } };
            choices.AddRange(PlannerSettings.ParseLanguages(keepLanguages)
                .Where(code => code != "und")
                .OrderBy(Languages.NameOf, StringComparer.OrdinalIgnoreCase)
                .Select(code => new EditorSelectOption { Value = code, Name = $"{Languages.NameOf(code)} ({code})", IsEnabled = true }));
            return choices;
        }

        // Codes saved earlier that aren't in the standard list stay selectable, so saving never drops them.
        internal static List<EditorSelectOption> LanguageChoicesFor(string selected)
        {
            var standard = Languages.All.Select(l => new EditorSelectOption { Value = l.Code, Name = $"{l.Name} ({l.Code})", IsEnabled = true });
            var extra = PlannerSettings.ParseLanguages(selected)
                .Where(code => Languages.All.All(l => l.Code != code))
                .Select(code => new EditorSelectOption { Value = code, Name = code, IsEnabled = true });
            return standard.Concat(extra).ToList();
        }
    }
}
