using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Emby.AudioRemover.Core;
using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Services;

namespace Emby.AudioRemover
{
    // ------------------------------------------------------------------------------------
    // Administrator-only endpoints for the settings page (Configuration/settings.html).
    // ------------------------------------------------------------------------------------

    [Route("/AudioRemover/Page", "GET", Summary = "Everything the settings page shows", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetSettingsPage : IReturn<PageDto>
    {
    }

    [Route("/AudioRemover/Settings", "POST", Summary = "Saves the settings page", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class SaveSettings : IReturn<SaveResultDto>
    {
        /// <summary>The settings as a JSON object of name → value text.</summary>
        public string Json { get; set; }

        /// <summary>
        /// "Re-check every video" was changed on this page. Otherwise it stays as it is saved: a run turns it off, and a page
        /// opened before that would turn it on again.
        /// </summary>
        public bool RecheckChanged { get; set; }

        /// <summary>"Suggested text" as it is in the box, and as the page last showed it; null when the page didn't show it.</summary>
        public string SuggestedText { get; set; }
        public string SuggestedTextShown { get; set; }
    }

    [Route("/AudioRemover/Run", "POST", Summary = "Starts a run", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartRun : IReturn<StatusDto>
    {
    }

    [Route("/AudioRemover/Stop", "POST", Summary = "Stops the run in progress", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StopRun : IReturn<StatusDto>
    {
    }

    [Route("/AudioRemover/Status", "GET", Summary = "The run status line", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetRunStatus : IReturn<StatusDto>
    {
    }

    [Route("/AudioRemover/Counts", "GET", Summary = "The numbers in the boxes above the tabs", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetCounts : IReturn<CountsDto>
    {
    }

    [Route("/AudioRemover/CountList", "GET", Summary = "The list behind one of the boxes above the tabs", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetCountList : IReturn<CountListDto>
    {
        /// <summary>Which box: movies, episodes, tracks, checked or left.</summary>
        public string Kind { get; set; }

        /// <summary>Only rows with this text in them.</summary>
        public string Find { get; set; }
    }

    [Route("/AudioRemover/Whisper", "GET", Summary = "The Whisper status line", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetWhisperStatus : IReturn<StatusDto>
    {
    }

    [Route("/AudioRemover/Whisper", "POST", Summary = "Downloads Whisper for the saved model", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartWhisperDownload : IReturn<StatusDto>
    {
    }

    [Route("/AudioRemover/TitleAds/Check", "POST", Summary = "Checks a 'Text to remove' list, and what it leaves of a sample name", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class CheckTitleAds : IReturn<StatusDto>
    {
        public string List { get; set; }
        public string Sample { get; set; }
    }

    [Route("/AudioRemover/Suggestions", "GET", Summary = "'Suggested text' and the search status", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetSuggestions : IReturn<SuggestionsDto>
    {
    }

    [Route("/AudioRemover/Suggestions/Find", "POST", Summary = "Looks through the saved libraries' track names for text to remove", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class FindSuggestions : IReturn<SuggestionsDto>
    {
    }

    [Route("/AudioRemover/Suggestions/Add", "POST", Summary = "Adds 'Suggested text' to 'Text to remove'", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class AddSuggestions : IReturn<SuggestionsDto>
    {
        public string SuggestedText { get; set; }
        public string SuggestedTextShown { get; set; }
    }

    [Route("/AudioRemover/Backups", "GET", Summary = "Videos with a backup, for the restore list", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetBackups : IReturn<BackupListDto>
    {
        /// <summary>Why the backup was made (a BackupReasons value), or "any" (default).</summary>
        public string Why { get; set; }
    }

    [Route("/AudioRemover/Restore", "POST", Summary = "Restores the selected videos from their backups", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartRestore : IReturn<StatusDto>
    {
        /// <summary>The list the selection was made on, as GetBackups returned it.</summary>
        public string Key { get; set; }

        /// <summary>The selected rows, e.g. "0,3,5".</summary>
        public string Indexes { get; set; }

        /// <summary>The "Why" the list was made with, as passed to GetBackups.</summary>
        public string Why { get; set; }
    }

    [Route("/AudioRemover/DeleteBackups", "POST", Summary = "Deletes the selected backups for good", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class DeleteBackups : IReturn<StatusDto>
    {
        /// <summary>The list the selection was made on, as GetBackups returned it.</summary>
        public string Key { get; set; }
        public string Indexes { get; set; }
        public string Why { get; set; }

        /// <summary>What was typed to confirm: must be "delete" (any capitals).</summary>
        public string Confirm { get; set; }
    }

    [Route("/AudioRemover/Update", "POST", Summary = "Checks GitHub for a newer AudioRemover release, or installs it", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartUpdate : IReturn<UpdateStatusDto>
    {
        /// <summary>Install the newest release even when installing automatically is off; otherwise only check.</summary>
        public bool Install { get; set; }
    }

    [Route("/AudioRemover/Update/Status", "GET", Summary = "The update status line", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetUpdateStatus : IReturn<UpdateStatusDto>
    {
    }

    public class UpdateStatusDto
    {
        public StatusDto Status { get; set; }

        /// <summary>The newer version Install now would install; null when there's none.</summary>
        public string Available { get; set; }

        /// <summary>The newest release's page on GitHub.</summary>
        public string ReleaseUrl { get; set; }

        internal static UpdateStatusDto Current(Plugin plugin)
        {
            var (status, available, url) = plugin.UpdateStatus();
            return new UpdateStatusDto { Status = StatusDto.From(status), Available = available, ReleaseUrl = url };
        }
    }

    [Route("/AudioRemover/CleanBackups", "GET", Summary = "How the count or delete of old backup files is going, and its last result", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetCleanBackups : IReturn<CleanBackupsDto>
    {
    }

    [Route("/AudioRemover/CleanBackups", "POST", Summary = "Starts counting, or deleting, old and left-behind backup files", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class CleanBackups : IReturn<CleanBackupsDto>
    {
        /// <summary>Empty: only count. Else the Key of the count that was shown, to delete exactly that.</summary>
        public string Key { get; set; }

        /// <summary>With Key: must be "delete" (any capitals).</summary>
        public string Confirm { get; set; }

        /// <summary>With Key: the ticked backup files' paths, one per line, as the list showed them. Left out: every file marked to delete.</summary>
        public string Paths { get; set; }
    }

    public class CleanBackupsDto
    {
        public StatusDto Status { get; set; }
        public string Key { get; set; }
        public bool CanDelete { get; set; }

        /// <summary>True: still looking or deleting; ask again with GET.</summary>
        public bool Running { get; set; }
        public bool Deleted { get; set; }

        /// <summary>The files the count is about.</summary>
        public List<Plugin.CleanupFile> Files { get; set; }

        internal static CleanBackupsDto From(Plugin.CleanupView v) => new CleanBackupsDto
        {
            Status = v.Status == null ? null : StatusDto.From(v.Status), Key = v.Key, CanDelete = v.CanDelete,
            Running = v.Running, Deleted = v.Deleted, Files = v.Files
        };
    }

    [Route("/AudioRemover/LogView", "GET", Summary = "One run log, for the Logs tab", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetLogView : IReturn<LogViewDto>
    {
        public string Name { get; set; }
    }

    public class PageDto
    {
        public string Title { get; set; }
        public string Description { get; set; }

        /// <summary>A problem to show above everything, e.g. a settings file that couldn't be read; null when there is none.</summary>
        public string Banner { get; set; }
        public List<TabDto> Tabs { get; set; }
        public Dictionary<string, string> Values { get; set; }
        public List<OptionDto> Libraries { get; set; }
        public List<OptionDto> Languages { get; set; }
        public List<OptionDto> WhisperModels { get; set; }
        public StatusDto Status { get; set; }
        public UpdateStatusDto UpdateStatus { get; set; }
        public StatusDto Whisper { get; set; }
        public string WhisperNote { get; set; }
        public StatusDto TitleAdsCheck { get; set; }
        public string DefaultTitleAds { get; set; }
        public SuggestionsDto Suggestions { get; set; }
        public string BackupCount { get; set; }

        /// <summary>The videos skipped after failures, each with its last error.</summary>
        public List<string> GivenUp { get; set; }
        public List<string> Logs { get; set; }
    }

    public class SaveResultDto
    {
        public bool Ok { get; set; }
        public string Message { get; set; }
        public Dictionary<string, string> Values { get; set; }
        public SuggestionsDto Suggestions { get; set; }
    }

    public class StatusDto
    {
        public string Caption { get; set; }
        public string Text { get; set; }

        /// <summary>Emby's status names: None, InProgress, Succeeded, Failed, Warning, Unavailable, Unknown.</summary>
        public string State { get; set; }

        internal static StatusDto From(StatusItem item) =>
            new StatusDto { Caption = item?.Caption, Text = item?.StatusText, State = (item?.Status ?? ItemStatus.None).ToString() };
    }

    public class SuggestionsDto
    {
        public StatusDto Status { get; set; }
        public string Text { get; set; }
        public List<SuggestionPlaceDto> Places { get; set; }
        public Dictionary<string, string> Values { get; set; }
    }

    public class SuggestionPlaceDto
    {
        public string Entry { get; set; }
        public string Where { get; set; }
    }

    public class BackupListDto
    {
        public string Refusal { get; set; }
        public string Key { get; set; }
        public int Total { get; set; }
        public List<BackupRowDto> Items { get; set; }

        /// <summary>The reasons to filter by, with how many backups have each.</summary>
        public List<ReasonDto> Reasons { get; set; }
    }

    public class BackupRowDto
    {
        public string File { get; set; }
        public string Folder { get; set; }
        public string Made { get; set; }
        public bool Missing { get; set; }

        /// <summary>What AudioRemover changed, one or two lines.</summary>
        public List<string> Changes { get; set; }

        /// <summary>Shown instead when nothing was recorded (older backups).</summary>
        public string ChangesNote { get; set; }

        /// <summary>The video there now isn't the file AudioRemover wrote: it was replaced or changed since the backup.</summary>
        public bool Newer { get; set; }
    }

    public class ReasonDto
    {
        public string Value { get; set; }
        public string Label { get; set; }
        public int Count { get; set; }
    }

    public class LogViewDto
    {
        public string Name { get; set; }
        public string Text { get; set; }
        public string OpenUrl { get; set; }
        public string DownloadUrl { get; set; }
    }

    public class SettingsApi : IService
    {
        private readonly IJsonSerializer _json;
        private readonly string _logDirectory;

        public SettingsApi(IJsonSerializer json, IApplicationPaths appPaths)
        {
            _json = json;
            _logDirectory = RunLog.FolderIn(appPaths.PluginConfigurationsPath);
        }

        private static Plugin Plugin => Plugin.Instance ?? throw new InvalidOperationException("AudioRemover isn't loaded.");

        public object Get(GetSettingsPage request)
        {
            var plugin = Plugin;
            var options = plugin.OptionsForEditing();
            return new PageDto
            {
                Title = "AudioRemover v" + Plugin.VersionText + (Plugin.IsBeta ? " (beta)" : ""),
                Description = PluginOptions.PageDescription,
                Banner = plugin.SettingsProblem,
                Tabs = SettingsLayout.Page(),
                Values = SettingsLayout.Values(options),
                Libraries = plugin.LibraryChoices().Select(c => new OptionDto { Value = c.Value, Name = c.Name }).ToList(),
                Languages = Plugin.LanguageChoicesFor(options.KeepLanguages).Select(c => new OptionDto { Value = c.Value, Name = c.Name }).ToList(),
                WhisperModels = WhisperFiles.All.Select(m => new OptionDto { Value = m.Name, Name = m.Label }).ToList(),
                Status = StatusDto.From(plugin.CurrentStatus()),
                UpdateStatus = UpdateStatusDto.Current(plugin),
                Whisper = StatusDto.From(plugin.WhisperStatusChecked(options)),
                WhisperNote = PluginOptions.WhisperDownloadNote,
                TitleAdsCheck = StatusDto.From(Plugin.CheckTitleAds(options.TitleAds, null)),
                DefaultTitleAds = TitleCleaner.DefaultList,
                Suggestions = Suggestions(plugin, options),
                BackupCount = plugin.BackupCountText(),
                GivenUp = plugin.GivenUpLines(),
                Logs = SafeLogList()
            };
        }

        private static SuggestionsDto Suggestions(Plugin plugin, PluginOptions options)
        {
            var (text, places) = plugin.SuggestionBox(options.TitleAds);
            return new SuggestionsDto { Status = StatusDto.From(plugin.SuggestionsStatus()), Text = text, Places = places };
        }

        public object Post(SaveSettings request)
        {
            var plugin = Plugin;
            var (options, problem) = Read(request.Json, request.RecheckChanged);
            if (problem != null) return new SaveResultDto { Ok = false, Message = "Not saved: " + problem };

            // Lines taken out of, typed in or changed in "Suggested text" are kept in the suggestions file.
            if (request.SuggestedText != null || request.SuggestedTextShown != null)
            {
                options.SuggestedText = request.SuggestedText;
                options.SuggestedTextShown = request.SuggestedTextShown;
                plugin.KeepSuggestionEdits(options);
            }
            plugin.Save(options);
            var saved = plugin.OptionsForEditing();
            return new SaveResultDto { Ok = true, Message = "Saved.", Values = SettingsLayout.Values(saved), Suggestions = Suggestions(plugin, saved) };
        }

        /// <summary>The saved settings with the page's values on top, or what's wrong with them.</summary>
        private (PluginOptions Options, string Problem) Read(string json, bool recheckChanged)
        {
            Dictionary<string, string> values;
            try
            {
                values = string.IsNullOrEmpty(json) ? new Dictionary<string, string>() : _json.DeserializeFromString<Dictionary<string, string>>(json);
            }
            catch (Exception ex)
            {
                return (null, "couldn't read the settings: " + ex.Message);
            }

            if (!recheckChanged) values.Remove(nameof(PluginOptions.ReprocessAll));
            var options = Plugin.OptionsForEditing();
            var problem = SettingsLayout.Apply(options, values);
            if (problem == null)
            {
                try { options.ValidateOrThrow(); }
                catch (Exception ex) { problem = ex.Message; }
            }
            return (options, problem);
        }

        public object Post(StartRun request) => StatusDto.From(Plugin.RunNow());

        public object Post(StopRun request) => StatusDto.From(Plugin.StopRun());

        public object Get(GetRunStatus request) => StatusDto.From(Plugin.CurrentStatus());

        public object Get(GetCounts request)
        {
            try { return Plugin.CountBoxes().Counts(); }
            catch (Exception ex) { return new CountsDto { Problem = "The numbers are unavailable: " + ex.Message }; }
        }

        public object Get(GetCountList request)
        {
            try { return Plugin.CountBoxes().List(request.Kind, request.Find); }
            catch (Exception ex) { return new CountListDto { Note = "The list is unavailable: " + ex.Message, Items = new List<CountListRowDto>() }; }
        }

        public object Get(GetWhisperStatus request) => StatusDto.From(Plugin.WhisperStatusFor(Plugin.OptionsForEditing()));

        // The page saves first, so this downloads the model that's on the page.
        public object Post(StartWhisperDownload request)
        {
            var plugin = Plugin;
            var options = plugin.OptionsForEditing();
            plugin.StartWhisperDownload(options);
            return StatusDto.From(plugin.WhisperStatusFor(options));
        }

        // Checks the list as it is in the box, saved or not.
        public object Post(CheckTitleAds request) => StatusDto.From(Plugin.CheckTitleAds(request.List, request.Sample));

        public object Get(GetSuggestions request) => Suggestions(Plugin, Plugin.OptionsForEditing());

        // The page saves first, so the search uses the list and libraries that are on the page.
        public object Post(FindSuggestions request)
        {
            var plugin = Plugin;
            var options = plugin.OptionsForEditing();
            plugin.StartFindingSuggestions(options);
            return Suggestions(plugin, options);
        }

        // The page saves its settings first. The box's edits are kept, then every line that passes goes on the list.
        public object Post(AddSuggestions request)
        {
            var plugin = Plugin;
            var options = plugin.OptionsForEditing();
            options.SuggestedText = request.SuggestedText;
            options.SuggestedTextShown = request.SuggestedTextShown;
            plugin.KeepSuggestionEdits(options);
            var added = plugin.AddSuggestedText(options);
            plugin.Save(options);

            var saved = plugin.OptionsForEditing();
            var result = Suggestions(plugin, saved);
            result.Status = StatusDto.From(added);
            result.Values = SettingsLayout.Values(saved);
            return result;
        }

        public object Get(GetBackups request)
        {
            var (refusal, backups, all) = Plugin.RestorePlan(request.Why);
            return new BackupListDto
            {
                Refusal = refusal,
                Key = RestoreKey(backups),
                Total = backups.Count,
                Reasons = BackupReasons.Counts(all).Select(r => new ReasonDto { Value = r.Value, Label = r.Label, Count = r.Count }).ToList(),
                Items = backups.Take(Plugin.RestoreListLimit).Select(b => new BackupRowDto
                {
                    File = Path.GetFileName(b.OriginalPath),
                    Folder = Path.GetDirectoryName(b.OriginalPath),
                    Made = b.CreatedUtc.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture),
                    Missing = !File.Exists(b.BackupPath),
                    Changes = b.Changes ?? new List<string>(),
                    ChangesNote = b.Changes == null ? "Changes weren't recorded (backup made before 1.0.1)" : null,
                    Newer = !ScheduledTasks.RestoreBackupsTask.IsOurs(all, b, Plugin.OtherPlugin)
                }).ToList()
            };
        }

        // Restores only from the list the person looked at: if the backups changed since, nothing is restored.
        public object Post(StartRestore request)
        {
            var plugin = Plugin;
            var (refusal, backups, _) = plugin.RestorePlan(request.Why);
            if (refusal != null) return Warning(refusal);
            if (string.IsNullOrEmpty(request.Key) || request.Key != RestoreKey(backups))
                return Warning("Nothing restored: the list of backups changed. Click 'Restore originals from backups…' to see it again.");

            var chosen = Plugin.SelectedBackups(backups, ParseIndexes(request.Indexes));
            if (chosen.Count == 0) return Warning("Nothing restored: no video was selected.");
            return StatusDto.From(plugin.StartRestore(chosen));
        }

        // Deletes only from the list the person looked at, and only after they typed the word.
        public object Post(DeleteBackups request)
        {
            if (!Plugin.IsDeleteConfirmed(request.Confirm)) return Warning("Nothing deleted: type Delete to confirm.");
            var plugin = Plugin;
            var (refusal, backups, _) = plugin.RestorePlan(request.Why);
            if (refusal != null) return Warning(refusal.Replace("Nothing restored", "Nothing deleted"));
            if (string.IsNullOrEmpty(request.Key) || request.Key != RestoreKey(backups))
                return Warning("Nothing deleted: the list of backups changed. Click 'Restore originals from backups…' to see it again.");
            var chosen = Plugin.SelectedBackups(backups, ParseIndexes(request.Indexes));
            if (chosen.Count == 0) return Warning("Nothing deleted: no backup was selected.");
            return StatusDto.From(plugin.DeleteBackups(chosen));
        }

        public object Post(StartUpdate request)
        {
            var started = Plugin.StartUpdate(request.Install);
            var dto = UpdateStatusDto.Current(Plugin);
            dto.Status = StatusDto.From(started);
            return dto;
        }

        public object Get(GetUpdateStatus request) => UpdateStatusDto.Current(Plugin);

        public object Get(GetCleanBackups request) => CleanBackupsDto.From(Plugin.CleanupState());

        // Counting changes nothing. Deleting needs the key of the count that was shown, and the typed word.
        // Both are done off the request: the answer says "going", and GET says how it ended.
        public object Post(CleanBackups request)
        {
            var delete = !string.IsNullOrEmpty(request.Key);
            if (delete && !Plugin.IsDeleteConfirmed(request.Confirm))
                return new CleanBackupsDto { Status = Warning("Nothing deleted: type Delete to confirm.") };
            var ticked = request.Paths == null ? null
                : request.Paths.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            return CleanBackupsDto.From(delete ? Plugin.StartCleanupDelete(request.Key, ticked) : Plugin.StartCleanupLook());
        }

        public object Get(GetLogView request)
        {
            var logs = SafeLogList();
            var name = logs.Contains(request.Name) ? request.Name : logs.FirstOrDefault();
            if (name == null) return new LogViewDto { Text = "No runs yet." };

            string text;
            try { text = name == RunLog.ChangesFileName ? RunLog.ReadChanges(_logDirectory) : RunLog.ReadForDisplay(_logDirectory, name); }
            catch (Exception ex) { text = "Couldn't read the run log: " + ex.Message; }
            return new LogViewDto
            {
                Name = name,
                Text = text,
                OpenUrl = GetAudioRemoverLog.Link(name, download: false),
                DownloadUrl = GetAudioRemoverLog.Link(name, download: true)
            };
        }

        private List<string> SafeLogList()
        {
            // The list of changed videos comes last, so the newest run stays the one shown first.
            try { return RunLog.ListFiles(_logDirectory).Concat(RunLog.HasChanges(_logDirectory) ? new[] { RunLog.ChangesFileName } : new string[0]).ToList(); }
            catch { return new List<string>(); }
        }

        private static StatusDto Warning(string text) =>
            new StatusDto { Caption = Plugin.RestoreCaption, Text = text, State = ItemStatus.Warning.ToString() };

        internal static IEnumerable<int> ParseIndexes(string indexes) =>
            (indexes ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : -1)
                .Where(i => i >= 0);

        /// <summary>Stands for the list of backups the page showed, so a restore can tell the list hasn't changed since.</summary>
        internal static string RestoreKey(IEnumerable<BackupEntry> backups)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("|", backups.Select(b => b.OriginalPath))));
                return BitConverter.ToString(bytes, 0, 12).Replace("-", "").ToLowerInvariant();
            }
        }
    }
}
