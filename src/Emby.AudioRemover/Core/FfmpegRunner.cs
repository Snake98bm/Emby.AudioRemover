using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;

namespace Emby.AudioRemover.Core
{
    public class ProcessResult
    {
        public int ExitCode { get; set; }
        public string StdOut { get; set; }
        public string StdErr { get; set; }
        public bool Success => ExitCode == 0;
    }

    public class FfmpegRunner
    {
        private readonly Func<string> _ffmpegPath;
        private readonly Func<string> _ffprobePath;
        private readonly Func<IEnumerable<KeyValuePair<string, string>>> _environment;

        // Funcs, not values: the server admin can change the ffmpeg location while Emby is running.
        public FfmpegRunner(Func<string> ffmpegPath, Func<string> ffprobePath, Func<IEnumerable<KeyValuePair<string, string>>> environment = null)
        {
            _ffmpegPath = ffmpegPath;
            _ffprobePath = ffprobePath;
            _environment = environment ?? (() => Enumerable.Empty<KeyValuePair<string, string>>());
        }

        public static FfmpegRunner FromEmby(IFfmpegManager ffmpeg) => new FfmpegRunner(
            () => ffmpeg.FfmpegConfiguration.EncoderPath,
            () => ffmpeg.FfmpegConfiguration.ProbePath,
            () => (ffmpeg.FfmpegConfiguration.EnvironmentVariables ?? Array.Empty<EnvironmentVariableSetting>())
                .Select(v => new KeyValuePair<string, string>(v.VariableName, v.Value)));

        /// <param name="watchFile">With <paramref name="stallAfter"/>: the file ffmpeg writes. ffmpeg is stopped once neither it
        /// grew nor anything was printed for that long (a hung share or file), and the result says so.</param>
        public Task<ProcessResult> RunFfmpeg(IList<string> args, CancellationToken ct, string workingDirectory = null,
            string watchFile = null, TimeSpan? stallAfter = null) =>
            Run(_ffmpegPath(), args, ct, workingDirectory, true, watchFile, stallAfter);

        /// <summary>ffprobe only reads; one that runs this long is stuck on a hung share or file and is stopped.</summary>
        public static readonly TimeSpan ProbeLimit = TimeSpan.FromMinutes(10);

        /// <summary>A listening step (whisper-cli on a short clip) that runs this long is stuck and is stopped.</summary>
        public static readonly TimeSpan ProgramLimit = TimeSpan.FromMinutes(30);

        public Task<ProcessResult> RunFfprobe(IList<string> args, CancellationToken ct) => Run(_ffprobePath(), args, ct, null, true, null, ProbeLimit, true);

        /// <summary>Another program (whisper-cli), without the environment Emby sets up for ffmpeg.</summary>
        public Task<ProcessResult> RunProgram(string exe, IList<string> args, CancellationToken ct) =>
            Run(exe, args, ct, null, false, null, ProgramLimit, true);

        private async Task<ProcessResult> Run(string exe, IList<string> args, CancellationToken ct, string workingDirectory, bool withEnvironment = true,
            string watchFile = null, TimeSpan? stallAfter = null, bool totalLimit = false)
        {
            var psi = new ProcessStartInfo(exe, FfmpegArgs.ToCommandLine(args))
            {
                WorkingDirectory = workingDirectory ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                // ffmpeg writes UTF-8; without this Windows decodes it with the ANSI code page ("Español" -> "EspaÃ±ol").
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var variable in withEnvironment ? _environment() : Enumerable.Empty<KeyValuePair<string, string>>())
            {
                psi.EnvironmentVariables[variable.Key] = variable.Value;
            }

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            using (var proc = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                var exited = new TaskCompletionSource<bool>();
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (stderr) if (stderr.Length < 16000) stderr.AppendLine(e.Data); };
                proc.Exited += (s, e) => exited.TrySetResult(true);

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                var stalled = false;
                Timer watch = null;
                if (stallAfter.HasValue)
                {
                    var started = DateTime.UtcNow;
                    var lastChange = DateTime.UtcNow;
                    long lastSeen = -1;
                    var every = TimeSpan.FromSeconds(Math.Max(1, Math.Min(30, stallAfter.Value.TotalSeconds / 4)));
                    watch = new Timer(_ =>
                    {
                        if (totalLimit)
                        {
                            if (DateTime.UtcNow - started < stallAfter.Value) return;
                        }
                        else
                        {
                            long size = 0;
                            try { if (watchFile != null && File.Exists(watchFile)) size = new FileInfo(watchFile).Length; } catch { }
                            long seen;
                            lock (stdout) lock (stderr) seen = size + stdout.Length + stderr.Length;
                            if (seen != lastSeen) { lastSeen = seen; lastChange = DateTime.UtcNow; return; }
                            if (DateTime.UtcNow - lastChange < stallAfter.Value) return;
                        }
                        stalled = true;
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                    }, null, every, every);
                }

                using (watch)
                using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
                {
                    await exited.Task.ConfigureAwait(false);
                }
                proc.WaitForExit();
                ct.ThrowIfCancellationRequested();

                if (stalled)
                    return new ProcessResult
                    {
                        ExitCode = -1, StdOut = string.Empty,
                        StdErr = (totalLimit
                                     ? $"it ran for {stallAfter.Value.TotalMinutes:0} minutes without finishing, so it was stopped"
                                     : $"nothing was written for {stallAfter.Value.TotalMinutes:0} minutes, so it was stopped") +
                                 " (the share or the file may be stuck). " + stderr.ToString().Trim()
                    };
                return new ProcessResult { ExitCode = proc.ExitCode, StdOut = stdout.ToString(), StdErr = stderr.ToString().Trim() };
            }
        }
    }
}
