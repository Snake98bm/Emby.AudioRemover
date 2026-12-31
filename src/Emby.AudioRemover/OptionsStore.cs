using System;
using System.IO;
using System.Text;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.AudioRemover
{
    /// <summary>
    /// Reads and writes the settings in the same "&lt;plugin name&gt;.json" file Emby's built-in settings page used,
    /// so settings saved by earlier versions carry over.
    /// </summary>
    /// <remarks>
    /// The tasks share one cached copy; the settings page always edits its own copy. The sample name and the suggestions
    /// box are never saved, and anything older versions saved for their page (lists, log text, help) is dropped on the next save.
    /// </remarks>
    public class OptionsStore
    {
        private readonly IJsonSerializer _json;
        private readonly ILogger _log;
        private readonly object _lock = new object();
        private readonly Core.SettingsFile<PluginOptions> _file;
        private PluginOptions _options;
        private string _said;

        public OptionsStore(string configurationsFolder, string pluginName, IJsonSerializer json, ILogger log)
        {
            FilePath = Path.Combine(configurationsFolder, pluginName + ".json");
            _json = json;
            _log = log;
            _file = new Core.SettingsFile<PluginOptions>(FilePath,
                stream => (PluginOptions)new PluginOptions().DeserializeFromJsonStream(stream, _json),
                (options, stream) => _json.SerializeToStream(options, stream, new JsonSerializerOptions { Indent = true }));
        }

        public string FilePath { get; }

        /// <summary>For a run: never the settings of a new install in place of ones that can't be read just now.</summary>
        public PluginOptions GetForRun()
        {
            lock (_lock)
            {
                var options = Get();
                if (_file.Blocked) throw new IOException(_file.Problem);
                return options;
            }
        }

        /// <summary>What is wrong with the settings file, for the settings page; null when all is well.</summary>
        public string Problem { get { lock (_lock) { Get(); return _file.Problem; } } }

        public PluginOptions Get()
        {
            lock (_lock)
            {
                if (_options != null) return _options;
                var saved = _file.Load();
                if (_file.Problem != null && _file.Problem != _said) _log.Error("AudioRemover: {0}", _file.Problem);
                _said = _file.Problem;
                var options = saved ?? new PluginOptions();
                if (saved != null)
                {
                    options.ClearDisplayOnlyFields();
                    options.CarryOverOldSettings();
                }
                // The file is there but can't be opened: not remembered, so the next call looks again.
                if (!_file.Blocked) _options = options;
                return options;
            }
        }

        public PluginOptions GetCopy()
        {
            lock (_lock)
            {
                var options = Get();
                // An edit of settings that couldn't be read would end up over the real ones.
                if (_file.Blocked) throw new IOException(_file.Problem);
                return Clone(options);
            }
        }

        public void Save(PluginOptions options)
        {
            lock (_lock)
            {
                var clean = Clone(options);
                clean.ClearDisplayOnlyFields();
                if (_options == null) Get();
                _file.Save(clean);
                _options = clean;
            }
        }

        private PluginOptions Clone(PluginOptions options)
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(_json.SerializeToString(options))))
            {
                return (PluginOptions)new PluginOptions().DeserializeFromJsonStream(stream, _json);
            }
        }
    }
}
