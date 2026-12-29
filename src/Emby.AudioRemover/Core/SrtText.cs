using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// The same file is in SubRemover (Core/SrtText.cs), with its own namespace. Keep the two copies alike.
namespace Emby.AudioRemover.Core
{
    /// <summary>The words people read in an .srt file, without cue numbers, timings or formatting tags.</summary>
    public static class SrtText
    {
        private static readonly Regex CueSplit = new Regex(@"\n[ \t]*\n\s*", RegexOptions.Compiled);
        // CR LF, and CR CR LF (line ends changed twice): one line end.
        private static readonly Regex LineEnds = new Regex(@"\r+\n|\r", RegexOptions.Compiled);
        private static readonly Regex Timing = new Regex(@"^[ \t]*\d+[ \t]*$|^[ \t]*\d+:\d\d:\d\d[,.]\d+[ \t]*-->.*$", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex Markup = new Regex(@"<[^>]*>|\{[^}]*\}", RegexOptions.Compiled);

        /// <summary>The text of each cue, in order; empty cues are left out.</summary>
        public static List<string> Cues(string srt) =>
            CueSplit.Split(LineEnds.Replace(srt ?? string.Empty, "\n"))
                .Select(c => Markup.Replace(Timing.Replace(c, ""), "").Trim())
                .Where(c => c.Length > 0)
                .ToList();
    }
}
