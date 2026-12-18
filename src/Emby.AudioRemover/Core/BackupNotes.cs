using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// The lines the restore list shows under a video, saved with its backup: what AudioRemover changed.
    /// "Removed 2 audio tracks: French, Spanish" / "Default now English · language written into 1 track · 3 titles cleaned".
    /// </summary>
    public static class BackupNotes
    {
        public static List<string> Describe(AudioPlan plan)
        {
            var lines = new List<string>();
            if (plan.Remove.Count > 0)
                lines.Add($"Removed {plan.Remove.Count} audio track{(plan.Remove.Count == 1 ? "" : "s")}: {Grouped(plan.Remove.Select(Name))}");

            var other = new List<string>();
            if (plan.NewDefault != null) other.Add("default now " + Name(plan.NewDefault));
            if (plan.LanguageChanges.Count > 0)
                other.Add($"language written into {plan.LanguageChanges.Count} track{(plan.LanguageChanges.Count == 1 ? "" : "s")}");
            if (plan.TitleChanges.Count > 0)
                other.Add($"{plan.TitleChanges.Count} title{(plan.TitleChanges.Count == 1 ? "" : "s")} cleaned");
            if (other.Count > 0)
            {
                var text = string.Join(" · ", other);
                lines.Add(char.ToUpperInvariant(text[0]) + text.Substring(1));
            }
            if (lines.Count == 0) lines.Add("Rewrote the video");
            return lines;
        }

        private static string Name(ProbeStream s)
        {
            var name = string.IsNullOrEmpty(s.Language) || s.Language == "und" ? "no language" : Languages.NameOf(s.Language);
            // By flag or by name: Doctor Who's "Audio Description" tracks (Dec 2026) have no flag, and the note said only "English".
            if (s.IsCommentary) name += " commentary";
            if (s.IsAudioDescription) name += " audio description";
            return name;
        }

        // "French, Spanish (2), German"
        private static string Grouped(IEnumerable<string> names) =>
            string.Join(", ", names.GroupBy(n => n).Select(g => g.Count() == 1 ? g.Key : $"{g.Key} ({g.Count()})"));
    }

    /// <summary>Why a backup was made, read from its notes, for the restore list's "Why" filter.</summary>
    public static class BackupReasons
    {
        public const string Any = "any";
        public const string UnrecordedValue = "unrecorded";
        public const string UnrecordedLabel = "Not recorded (backups made before 1.0.1)";

        public static readonly IReadOnlyList<(string Value, string Label, Func<string, bool> Matches)> All = new List<(string, string, Func<string, bool>)>
        {
            ("tracks", "Audio tracks removed", n => n.StartsWith("Removed ", StringComparison.Ordinal) && n.Contains(" audio track")),
            ("default", "Default audio track changed", n => Has(n, "default now")),
            ("language", "Language tags written", n => Has(n, "language written into")),
            ("titles", "Track titles cleaned", n => Has(n, " cleaned")),
        };

        public static List<string> Of(BackupEntry backup)
        {
            if (backup.Changes == null) return new List<string> { UnrecordedValue };
            return All.Where(r => backup.Changes.Any(n => n != null && r.Matches(n))).Select(r => r.Value).ToList();
        }

        public static IEnumerable<BackupEntry> Filter(IEnumerable<BackupEntry> backups, string why)
        {
            if (string.IsNullOrEmpty(why) || string.Equals(why, Any, StringComparison.OrdinalIgnoreCase)) return backups;
            if (!All.Any(r => r.Value == why) && why != UnrecordedValue) return backups;
            return backups.Where(b => Of(b).Contains(why));
        }

        public static List<(string Value, string Label, int Count)> Counts(IEnumerable<BackupEntry> backups)
        {
            var reasons = backups.Select(Of).ToList();
            return All.Select(r => (r.Value, r.Label, reasons.Count(x => x.Contains(r.Value))))
                .Concat(new[] { (UnrecordedValue, UnrecordedLabel, reasons.Count(x => x.Contains(UnrecordedValue))) })
                .Where(r => r.Item3 > 0)
                .ToList();
        }

        private static bool Has(string note, string what) => note.IndexOf(what, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
