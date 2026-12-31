using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace Emby.AudioRemover
{
    /// <summary>A AudioRemover log, for the "open in a new window" and "download" links on the settings page.</summary>
    [Route(Path, "GET", IsHidden = true)]
    [Authenticated(Roles = "Admin")] // the page fetches it with its own login; a new window has none
    public class GetAudioRemoverLog
    {
        public const string Path = "/AudioRemover/Log";

        public string Name { get; set; }
        public bool Download { get; set; }

        /// <summary>The link to a log for the settings page, whose script fetches it with the signed-in user's token.</summary>
        public static string Link(string name, bool download) =>
            Path.TrimStart('/') + "?Name=" + Uri.EscapeDataString(name) + (download ? "&Download=true" : "");
    }

    public class LogFileService : IService, IRequiresRequest
    {
        private readonly IHttpResultFactory _results;
        private readonly string _logDirectory;

        public LogFileService(IHttpResultFactory results, IApplicationPaths appPaths)
        {
            _results = results;
            _logDirectory = RunLog.FolderIn(appPaths.PluginConfigurationsPath);
        }

        public IRequest Request { get; set; }

        public object Get(GetAudioRemoverLog request)
        {
            // Only AudioRemover's own logs, by exact name: no paths, no other files.
            var changes = request.Name == RunLog.ChangesFileName && RunLog.HasChanges(_logDirectory);
            if (!changes && (string.IsNullOrEmpty(request.Name) || !RunLog.ListFiles(_logDirectory).Contains(request.Name)))
                throw new FileNotFoundException("No AudioRemover log with that name.");

            var headers = new Dictionary<string, string>();
            if (request.Download) headers["Content-Disposition"] = "attachment; filename=\"" + request.Name + "\"";

            var text = changes ? RunLog.ReadChanges(_logDirectory, int.MaxValue) : RunLog.ReadAll(_logDirectory, request.Name);
            return _results.GetResult(Request, new MemoryStream(Encoding.UTF8.GetBytes(text)), "text/plain; charset=utf-8", headers);
        }
    }
}
