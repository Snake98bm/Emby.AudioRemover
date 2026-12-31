using System;
using System.IO;
using System.Threading;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// A settings file that survives a power cut or a full disk: it is written under another name and swapped in, and the
    /// save before it is kept. A file that is damaged is put aside and the save before it is used; one that can't be
    /// opened just now is never taken for "no settings", so factory settings can't be saved over it.
    /// </summary>
    public sealed class SettingsFile<T> where T : class
    {
        public const string PreviousSuffix = ".previous";
        public const string UnreadableSuffix = ".unreadable";

        private readonly string _path;
        private readonly Func<Stream, T> _read;
        private readonly Action<T, Stream> _write;
        private bool _damaged;
        private DateTime _lookAgainUtc;

        public SettingsFile(string path, Func<Stream, T> read, Action<T, Stream> write)
        {
            _path = path;
            _read = read;
            _write = write;
        }

        /// <summary>What went wrong with the file, for the settings page and the log; null when all is well.</summary>
        public string Problem { get; private set; }

        /// <summary>The file is there but couldn't be opened: nothing is known about the settings, and nothing may be saved.</summary>
        public bool Blocked { get; private set; }

        internal int WaitMs { get; set; } = 200;

        /// <returns>The saved settings; null when there are none (a new install), or none that can be read.</returns>
        public T Load()
        {
            // Asked for many times a second by the page and the watchers: a file that is locked isn't tried every time.
            if (Blocked && DateTime.UtcNow < _lookAgainUtc) return null;
            Problem = null;
            Blocked = false;
            _damaged = false;
            if (!File.Exists(_path)) return null;
            var loaded = Read(_path, out var why, out var cantOpen);
            if (loaded != null) return loaded;
            if (cantOpen)
            {
                Blocked = true;
                _lookAgainUtc = DateTime.UtcNow.AddMilliseconds(WaitMs * 25);
                Problem = $"The settings file {_path} can't be opened right now ({why}). Nothing is saved until it can be.";
                return null;
            }

            _damaged = true;
            try { File.Copy(_path, _path + UnreadableSuffix, true); } catch (Exception) { }
            var previous = _path + PreviousSuffix;
            var before = File.Exists(previous) ? Read(previous, out _, out _) : null;
            Problem = before != null
                ? $"The settings file was damaged ({why}), so the settings from the save before it are used. Check them and click Save."
                : $"The settings file was damaged ({why}) and there is no earlier copy, so these are the settings of a new install. Check them and click Save. The damaged file is kept as {Path.GetFileName(_path)}{UnreadableSuffix}.";
            return before;
        }

        private T Read(string path, out string why, out bool cantOpen)
        {
            why = null;
            cantOpen = false;
            for (var attempt = 1; ; attempt++)
            {
                byte[] bytes;
                try
                {
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var copy = new MemoryStream())
                    {
                        file.CopyTo(copy);
                        bytes = copy.ToArray();
                    }
                }
                catch (Exception ex)
                {
                    why = ex.Message;
                    cantOpen = true;
                    if (attempt == 3) return null;
                    Thread.Sleep(WaitMs);
                    continue;
                }
                cantOpen = false;
                if (bytes.Length == 0) { why = "it is empty"; return null; }
                try
                {
                    var loaded = _read(new MemoryStream(bytes));
                    if (loaded == null) why = "it holds no settings";
                    return loaded;
                }
                catch (Exception ex)
                {
                    why = ex.Message;
                    return null;
                }
            }
        }

        /// <exception cref="IOException">The file can't be opened, so what it holds isn't known: it is left as it is.</exception>
        public void Save(T settings)
        {
            if (Blocked) throw new IOException(Problem);
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            var temp = _path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
            {
                _write(settings, stream);
                // Through to the disk before the swap, so a power cut can't leave an empty file behind the real name.
                stream.Flush(true);
            }
            // A damaged file must not take the place of the good copy from before it.
            if (File.Exists(_path) && !_damaged) File.Replace(temp, _path, _path + PreviousSuffix);
            else
            {
                if (File.Exists(_path)) File.Replace(temp, _path, null);
                else File.Move(temp, _path);
            }
            _damaged = false;
            Problem = null;
        }
    }
}
