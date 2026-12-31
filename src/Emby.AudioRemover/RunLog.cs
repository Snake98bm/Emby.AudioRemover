using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaBrowser.Model.Logging;

namespace Emby.AudioRemover
{
    /// <summary>
    /// Writes one run's full detail to its own file in the plugin's own log folder (<see cref="FolderName"/>). Errors also
    /// go to the main Emby log, everything else stays in the run file.
    /// </summary>
    public sealed class RunLog : ILogger, IDisposable
    {
        /// <summary>
        /// The run logs' folder, inside Emby's plugin configurations folder. Up to 1.0.6 they were written to Emby's own log
        /// folder, whose clean-up ("Delete log files older than", 3 days by default) deleted them long before the plugin's
        /// own "Keep run logs for (days)" was reached.
        /// </summary>
        public const string FolderName = "AudioRemover-logs";

        /// <summary>The list of every video AudioRemover changed, with the tracks it removed; never trimmed by date.</summary>
        public const string ChangesFileName = "changes-history.txt";

        /// <summary>The changes list is cut to its newer half when it grows past this.</summary>
        public const long ChangesMaxBytes = 20L * 1024 * 1024;

        private static readonly object ChangesLock = new object();

        public static string FolderIn(string pluginConfigurationsPath) => Path.Combine(pluginConfigurationsPath, FolderName);

        /// <summary>
        /// Moves the run logs left in Emby's log folder by earlier versions into <paramref name="toDirectory"/>.
        /// A file that is in use or already there stays where it is.
        /// </summary>
        /// <returns>How many were moved.</returns>
        public static int MoveOldLogs(string fromDirectory, string toDirectory)
        {
            if (string.IsNullOrEmpty(fromDirectory) || !Directory.Exists(fromDirectory)) return 0;
            if (string.Equals(Path.GetFullPath(fromDirectory).TrimEnd('\\', '/'), Path.GetFullPath(toDirectory).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return 0;
            var moved = 0;
            FileInfo[] files;
            try { files = new DirectoryInfo(fromDirectory).GetFiles("audioremover-*.txt"); }
            catch (Exception) { return 0; }
            foreach (var file in files)
            {
                try
                {
                    Directory.CreateDirectory(toDirectory);
                    var target = Path.Combine(toDirectory, file.Name);
                    if (File.Exists(target)) continue;
                    file.MoveTo(target);
                    moved++;
                }
                catch (Exception) { }
            }
            return moved;
        }

        /// <summary>
        /// Adds a video's change to the changes list (<see cref="ChangesFileName"/>), which outlives the run logs: it says
        /// which tracks were removed from which file, so a removal can still be checked weeks later.
        /// </summary>
        public static void AppendChange(string directory, string text, DateTime now)
        {
            try
            {
                lock (ChangesLock)
                {
                    Directory.CreateDirectory(directory);
                    var path = Path.Combine(directory, ChangesFileName);
                    File.AppendAllText(path, now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + $" {text}{Environment.NewLine}", new UTF8Encoding(false));
                    TrimChanges(path, ChangesMaxBytes);
                }
            }
            catch (Exception) { }
        }

        /// <summary>Keeps the newer half (whole entries) of a changes list that has grown past <paramref name="maxBytes"/>.</summary>
        internal static void TrimChanges(string path, long maxBytes)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= maxBytes) return;
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            var start = lines.Length / 2;
            // An entry starts with its date; the lines after it (keep:, remove:) belong to it.
            while (start < lines.Length && !StartsWithDate(lines[start])) start++;
            // Nothing that looks like an entry: left as it is, rather than emptied.
            if (start >= lines.Length) return;
            File.WriteAllLines(path, lines.Skip(start), new UTF8Encoding(false));
        }

        // Up to 1.3.0 the time was written the way the server's language does: "14.05.09" on a Finnish or Danish one.
        private static readonly string[] EntryDates = { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH.mm.ss" };

        /// <summary>An entry of the changes list starts with its date and time, 19 characters.</summary>
        internal static bool EntryDate(string line, out DateTime when)
        {
            when = default(DateTime);
            return line.Length >= 19 && DateTime.TryParseExact(line.Substring(0, 19), EntryDates, CultureInfo.InvariantCulture, DateTimeStyles.None, out when);
        }

        private static bool StartsWithDate(string line) => EntryDate(line, out _);

        public static bool HasChanges(string directory) => File.Exists(Path.Combine(directory, ChangesFileName));

        /// <summary>The changes list for display; the newest part when it is long.</summary>
        public static string ReadChanges(string directory, int maxChars = 200_000)
        {
            var path = Path.Combine(directory, ChangesFileName);
            if (!File.Exists(path)) return "No videos changed yet.";
            string text;
            lock (ChangesLock)
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    text = reader.ReadToEnd();
            }
            return text.Length <= maxChars ? text : "… (older entries cut off)" + Environment.NewLine + text.Substring(text.Length - maxChars);
        }

        /// <summary>The newest this many run logs are always kept, however old.</summary>
        public const int KeepFiles = 30;

        /// <summary>Never more than this many run logs, however young: a day with thousands of new videos can't fill the disk.</summary>
        public const int MaxFiles = 2000;

        /// <summary>Run logs younger than this many days are kept (the setting "Keep run logs for (days)"). Set by the plugin.</summary>
        public static Func<int> KeepDays { get; set; } = () => 30;

        private readonly ILogger _emby;
        private readonly StreamWriter _writer;
        private readonly object _lock = new object();

        public RunLog(string logDirectory, string prefix, ILogger emby)
        {
            _emby = emby;
            Directory.CreateDirectory(logDirectory);
            int days;
            try { days = KeepDays?.Invoke() ?? 30; } catch (Exception) { days = 30; }
            // One place is left for the log about to be written.
            DeleteOldFiles(logDirectory, prefix, KeepFiles - 1, days, MaxFiles - 1, DateTime.UtcNow);

            FilePath = Path.Combine(logDirectory, prefix + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt");
            _writer = new StreamWriter(new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
            {
                AutoFlush = true
            };
        }

        public string FilePath { get; }

        public string FileName => Path.GetFileName(FilePath);

        /// <summary>A line for both the run file and the main Emby log.</summary>
        public void Summary(string message, params object[] paramList)
        {
            Write(LogSeverity.Info, message, paramList);
            _emby.Info(message, paramList);
        }

        public void Info(string message, params object[] paramList) => Write(LogSeverity.Info, message, paramList);
        public void Debug(string message, params object[] paramList) => Write(LogSeverity.Debug, message, paramList);
        public void Warn(string message, params object[] paramList) => Write(LogSeverity.Warn, message, paramList);

        public void Error(string message, params object[] paramList)
        {
            Write(LogSeverity.Error, message, paramList);
            _emby.Error(message, paramList);
        }

        public void Fatal(string message, params object[] paramList)
        {
            Write(LogSeverity.Fatal, message, paramList);
            _emby.Fatal(message, paramList);
        }

        public void ErrorException(string message, Exception exception, params object[] paramList)
        {
            Write(LogSeverity.Error, message + Environment.NewLine + exception, paramList);
            _emby.ErrorException(message, exception, paramList);
        }

        public void FatalException(string message, Exception exception, params object[] paramList)
        {
            Write(LogSeverity.Fatal, message + Environment.NewLine + exception, paramList);
            _emby.FatalException(message, exception, paramList);
        }

        public void LogMultiline(string message, LogSeverity severity, StringBuilder additionalContent) =>
            Log(severity, message + Environment.NewLine + additionalContent);

        public void Log(LogSeverity severity, string message, params object[] paramList)
        {
            switch (severity)
            {
                case LogSeverity.Error: Error(message, paramList); break;
                case LogSeverity.Fatal: Fatal(message, paramList); break;
                default: Write(severity, message, paramList); break;
            }
        }

        public void Log(LogSeverity severity, ReadOnlyMemory<char> message) => Log(severity, message.ToString());
        public void Error(ReadOnlyMemory<char> message) => Error(message.ToString());
        public void Warn(ReadOnlyMemory<char> message) => Warn(message.ToString());
        public void Info(ReadOnlyMemory<char> message) => Info(message.ToString());
        public void Debug(ReadOnlyMemory<char> message) => Debug(message.ToString());

        public void Dispose()
        {
            lock (_lock) _writer.Dispose();
        }

        private void Write(LogSeverity severity, string message, object[] paramList)
        {
            string text;
            try
            {
                text = paramList == null || paramList.Length == 0 ? message : string.Format(CultureInfo.InvariantCulture, message, paramList);
            }
            catch (FormatException)
            {
                text = message + " " + string.Join(" ", paramList);
            }

            lock (_lock)
            {
                _writer.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + $" {severity,-5} {text}");
            }
        }

        /// <summary>Run log file names, newest first.</summary>
        public static List<string> ListFiles(string directory)
        {
            if (!Directory.Exists(directory)) return new List<string>();
            return new DirectoryInfo(directory).GetFiles("audioremover-*.txt")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.Name)
                .ToList();
        }

        /// <summary>
        /// Reads a run log for display. Only names that are actually run logs in <paramref name="directory"/> are read,
        /// because the name comes from the browser.
        /// </summary>
        public static string ReadForDisplay(string directory, string fileName, int maxChars = 200_000)
        {
            if (string.IsNullOrEmpty(fileName) || !ListFiles(directory).Contains(fileName)) return "No run log yet. Click Run now to create one.";

            var text = ReadAll(directory, fileName);
            return text.Length <= maxChars
                ? text
                : "… (start of the log cut off; open it in a new window for all of it)" + Environment.NewLine + text.Substring(text.Length - maxChars);
        }

        /// <summary>The whole log, also while a run is still writing to it.</summary>
        public static string ReadAll(string directory, string fileName)
        {
            using (var stream = new FileStream(Path.Combine(directory, fileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        /// <summary>"audioremover-20261201-140000.txt" is a "audioremover" log; "audioremover-restore-20261201-140000.txt" is not.</summary>
        internal static bool IsOfKind(string fileName, string prefix) =>
            fileName.Length > prefix.Length + 1 && fileName.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) && char.IsDigit(fileName[prefix.Length + 1]);

        /// <summary>
        /// Deletes the run logs of this kind that are older than <paramref name="keepDays"/> days, except the newest
        /// <paramref name="keepNewest"/>; and, however young, all but the newest <paramref name="max"/>. (Up to the
        /// releases of Dec 2026 only the newest 30 were kept, which a day with many new videos used up within hours.)
        /// </summary>
        internal static void DeleteOldFiles(string directory, string prefix, int keepNewest, int keepDays, int max, DateTime nowUtc)
        {
            // Only this kind of log: "audioremover-*.txt" also matches the other tasks' logs ("audioremover-restore-..."), which
            // would take places among the run logs.
            var files = new DirectoryInfo(directory).GetFiles(prefix + "-*.txt")
                .Where(f => IsOfKind(f.Name, prefix))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();
            var cutoff = nowUtc - TimeSpan.FromDays(Math.Max(1, keepDays));
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                var old = i >= max || (i >= keepNewest && file.LastWriteTimeUtc < cutoff);
                if (!old) continue;
                try { file.Delete(); } catch { }
            }
        }
    }
}
