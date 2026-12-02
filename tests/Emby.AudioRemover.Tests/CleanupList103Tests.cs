using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Emby.AudioRemover.Core;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Elements;
using Xunit;

namespace Emby.AudioRemover.Tests
{
    /// <summary>1.0.3: the clean-up count lists its files, and is kept by the server so a redrawn page still shows it.</summary>
    public class CleanupList103Tests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 2, 16, 0, 0, DateTimeKind.Utc);

        private static Plugin.CleanupPlan Plan()
        {
            var plan = new Plugin.CleanupPlan();
            plan.Old.Add(new BackupEntry { OriginalPath = "/m/A.mkv", BackupPath = "/m/A.mkv.audioremover.bak", CreatedUtc = new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc) });
            plan.OldSizes.Add(3L << 30);
            plan.OldBytes = 3L << 30;
            plan.Orphans.Add(new BackupCleanup.Orphan { Path = "/m/B.mkv.audioremover.bak", OriginalPath = "/m/B.mkv", Bytes = 2L << 30, CanDelete = true });
            plan.Orphans.Add(new BackupCleanup.Orphan { Path = "/m/C.mkv.audioremover.bak", OriginalPath = "/m/C.mkv", Bytes = 1L << 30, CanDelete = false });
            return plan;
        }

        [Fact]
        public void Files_lists_every_file_with_size_and_why_and_what_is_kept_last()
        {
            var files = Plan().Files();
            Assert.Equal(new[] { "/m/A.mkv.audioremover.bak", "/m/B.mkv.audioremover.bak", "/m/C.mkv.audioremover.bak" }, files.Select(f => f.Path));
            Assert.Equal(new[] { true, true, false }, files.Select(f => f.Delete));
            Assert.Equal("3 GB", files[0].Size);
            Assert.StartsWith("Past its time (made 2026-11-0", files[0].Why);
            Assert.Equal("On no list", files[1].Why);
            Assert.StartsWith("Kept", files[2].Why);
        }

        [Fact]
        public void Files_that_get_deleted_match_the_count()
        {
            var plan = Plan();
            Assert.Equal(plan.Old.Count + plan.Deletable.Count, plan.Files().Count(f => f.Delete));
        }

        private static Plugin.CleanupView View(BackgroundJob<Plugin.CleanupOutcome>.State state, DateTime? now = null) =>
            Plugin.CleanupViewOf(state, new PluginOptions(), now ?? Now);

        [Fact]
        public void Nothing_done_yet_shows_nothing()
        {
            var view = View(new BackgroundJob<Plugin.CleanupOutcome>().Get());
            Assert.Null(view.Status);
            Assert.False(view.Running);
            Assert.False(view.CanDelete);
            Assert.Empty(view.Files);
        }

        [Fact]
        public void A_look_that_is_going_says_so_and_offers_no_delete()
        {
            var view = View(new BackgroundJob<Plugin.CleanupOutcome>.State { Running = true, Doing = "look", StartedUtc = Now.AddMinutes(-3) });
            Assert.True(view.Running);
            Assert.False(view.CanDelete);
            Assert.Null(view.Key);
            Assert.Equal(ItemStatus.InProgress, view.Status.Status);
            Assert.Contains("Going for 3 minutes", view.Status.StatusText);
        }

        [Fact]
        public void A_finished_count_is_still_shown_later_with_its_files_and_key()
        {
            var plan = Plan();
            var state = new BackgroundJob<Plugin.CleanupOutcome>.State { Result = new Plugin.CleanupOutcome { Plan = plan }, FinishedUtc = Now.AddMinutes(-20) };
            var view = View(state);
            Assert.True(view.CanDelete);
            Assert.Equal(plan.Key, view.Key);
            Assert.Equal(3, view.Files.Count);
            Assert.Contains("Nothing is deleted yet", view.Status.StatusText);
            Assert.Equal(ItemStatus.Warning, view.Status.Status);
        }

        [Fact]
        public void A_count_is_still_shown_the_next_day_with_the_time_it_was_made()
        {
            var state = new BackgroundJob<Plugin.CleanupOutcome>.State { Result = new Plugin.CleanupOutcome { Plan = Plan() }, FinishedUtc = Now.AddDays(-1) };
            var view = View(state);
            Assert.StartsWith(Plugin.ScanTime(Now.AddDays(-1)), view.Status.StatusText);
            Assert.StartsWith("Last scan ", view.Status.StatusText);
            Assert.True(view.CanDelete);
            Assert.Equal(3, view.Files.Count);
        }

        [Fact]
        public void A_saved_scan_is_shown_with_its_time_its_files_and_its_delete_button()
        {
            var plan = Plan();
            var live = View(new BackgroundJob<Plugin.CleanupOutcome>.State { Result = new Plugin.CleanupOutcome { Plan = plan }, FinishedUtc = Now });
            var saved = new Plugin.SavedCleanupScan
            {
                ScannedUtc = Now, Text = live.Status.StatusText.Substring(Plugin.ScanTime(Now).Length), State = live.Status.Status.ToString(),
                Key = live.Key, CanDelete = live.CanDelete, Files = live.Files
            };
            var json = new TestJsonSerializer();
            var back = json.DeserializeFromString<Plugin.SavedCleanupScan>(json.SerializeToString(saved));
            var view = Plugin.ViewOfSaved(back);
            Assert.Equal(live.Status.StatusText, view.Status.StatusText);
            Assert.Equal(ItemStatus.Warning, view.Status.Status);
            Assert.Equal(plan.Key, view.Key);
            Assert.True(view.CanDelete);
            Assert.Equal(live.Files.Select(f => f.Path), view.Files.Select(f => f.Path));
            Assert.Null(Plugin.ViewOfSaved(null).Status);
        }

        [Fact]
        public void A_delete_that_did_nothing_says_why_and_shows_the_new_count()
        {
            var state = new BackgroundJob<Plugin.CleanupOutcome>.State
            {
                Result = new Plugin.CleanupOutcome { Plan = Plan(), Note = "Nothing deleted: the backups changed since they were counted. " },
                FinishedUtc = Now
            };
            var view = View(state);
            Assert.StartsWith(Plugin.ScanTime(Now) + "Nothing deleted: the backups changed", view.Status.StatusText);
            Assert.True(view.CanDelete);
            Assert.False(view.Deleted);
        }

        [Fact]
        public void A_finished_delete_shows_its_result_and_no_delete_button()
        {
            var done = new StatusItem(Plugin.CleanupCaption, "Deleted 2 backup files (5 GB).", ItemStatus.Succeeded);
            var view = View(new BackgroundJob<Plugin.CleanupOutcome>.State { Result = new Plugin.CleanupOutcome { Done = done }, FinishedUtc = Now });
            Assert.Same(done, view.Status);
            Assert.True(view.Deleted);
            Assert.False(view.CanDelete);
            Assert.Null(view.Key);
            Assert.Empty(view.Files);
        }

        [Fact]
        public void Work_that_throws_is_shown_as_failed()
        {
            var job = new BackgroundJob<Plugin.CleanupOutcome>();
            job.Start("look", () => throw new InvalidOperationException("share is gone"), inline: true);
            var view = View(job.Get());
            Assert.Equal(ItemStatus.Failed, view.Status.Status);
            Assert.Contains("share is gone", view.Status.StatusText);
            Assert.False(view.Running);
        }

        [Fact]
        public void Only_one_piece_of_work_goes_at_a_time_and_its_result_is_kept()
        {
            var job = new BackgroundJob<string>();
            using (var started = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Assert.True(job.Start("look", () => { started.Set(); release.Wait(5000); return "first"; }));
                Assert.True(started.Wait(5000));
                Assert.True(job.Get().Running);
                Assert.Equal("look", job.Get().Doing);
                Assert.False(job.Start("delete", () => "second"));
                job.Clear();
                Assert.True(job.Get().Running);
                release.Set();
                Assert.True(SpinWait.SpinUntil(() => !job.Get().Running, 5000));
            }
            Assert.Equal("first", job.Get().Result);
            Assert.Null(job.Get().Error);
            job.Clear();
            Assert.Null(job.Get().Result);
        }
    }
}
