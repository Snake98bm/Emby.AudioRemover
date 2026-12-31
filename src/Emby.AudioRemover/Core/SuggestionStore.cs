using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Model.Serialization;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// What "Suggested text" builds up from, across runs: the text runs and "Find text to remove" found in track names, with
    /// the films and shows it was in, plus what was typed into the box or taken out of it.
    /// </summary>
    public sealed class SuggestionData
    {
        /// <summary>Each candidate seen so far, with the films and shows it turned up in (the first <see cref="TitleSuggestions.MostNamesKept"/>).</summary>
        public Dictionary<string, List<string>> Seen { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Lines taken out of the box: never suggested again.</summary>
        public List<string> Dismissed { get; set; } = new List<string>();

        /// <summary>Lines typed into the box or changed there, kept as they are until they're added to the list or taken out.</summary>
        public List<string> Typed { get; set; } = new List<string>();
    }

    /// <summary>Its own file next to the settings, written once per run or page action rather than with every video.</summary>
    public sealed class SuggestionStore
    {
        // Static: the run and the settings page each reach the file, and their changes must not undo each other.
        private static readonly object Lock = new object();
        private readonly SettingsFile<SuggestionData> _file;

        public SuggestionStore(string folder, IJsonSerializer json)
        {
            _file = new SettingsFile<SuggestionData>(Path.Combine(folder, "Emby.AudioRemover.suggestions.json"),
                stream => json.DeserializeFromStream<SuggestionData>(stream), (data, stream) => json.SerializeToStream(data, stream));
        }

        public SuggestionData Read()
        {
            lock (Lock) return Load();
        }

        /// <summary>Reads, changes and writes the file in one go.</summary>
        public void Update(Action<SuggestionData> change)
        {
            lock (Lock)
            {
                var data = Load();
                change(data);
                // In use by something else (a virus scanner, a backup): what it holds isn't written over. Only suggestions, so
                // this change is let go rather than stopping a run or the page.
                if (!_file.Blocked) _file.Save(data);
            }
        }

        private SuggestionData Load()
        {
            // A damaged file goes on from the save before it.
            var data = _file.Load() ?? new SuggestionData();

            // The file's own dictionary minds capitals; one entry per word whatever its capitals.
            var seen = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in data.Seen ?? new Dictionary<string, List<string>>())
                if (kv.Key != null && !seen.ContainsKey(kv.Key)) seen[kv.Key] = kv.Value ?? new List<string>();
            data.Seen = seen;
            data.Dismissed = data.Dismissed ?? new List<string>();
            data.Typed = data.Typed ?? new List<string>();
            return data;
        }
    }
}
