using Emby.AudioRemover.Core;
using Xunit;

namespace Emby.AudioRemover.Tests;

/// <summary>Names MediaHealth changed are followed from its list.</summary>
public class RenameListTests
{
    [Fact]
    public void Videos_MediaHealth_renamed_keep_their_records_and_backups()
    {
        var dir = Directory.CreateTempSubdirectory("renames-").FullName;
        try
        {
            RenameList.Own = Path.Combine(dir, RenameList.FileName);
            string P(string folder, string name) => Path.Combine(dir, folder, name);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            FileStamp S(long n) => new FileStamp { Size = n, LastWriteTicksUtc = n };
            var state = new AudioRemoverState();
            string film = P("Film (2008)", "Film (2008).mkv"), e1 = P("S1", "Show S01E01.mkv"), e2 = P("S1", "Show S01E02.mkv");
            state.Processed[film] = S(1);
            state.Processed[e1] = S(2);
            state.Processed[e2] = S(3);
            state.Restored.Add(e2);
            var bak = film + BackupPaths.SideBySideSuffix;
            state.Backups.Add(new BackupEntry { OriginalPath = film, BackupPath = bak });
            // The first look only marks the place in the list.
            RenameList.Add(new[] { new KeyValuePair<string, string>(e1, P("S1", "old.mkv")) });
            Assert.Empty(MovedVideos.Reconnect(state, state.Processed.Keys.ToList(), files.Contains, _ => null));
            Assert.True(state.RenamesSeen > 0);

            Thread.Sleep(30);
            // The folder and the film get another year; the backup keeps its name in the renamed folder.
            var mid = P("Film (2009)", "Film (2009).mkv");
            var now = P("Film (2010)", "Film (2010).mkv");
            RenameList.Add(new[] { new KeyValuePair<string, string>(film, mid) });
            Thread.Sleep(30);
            // Then again, and two episodes change places.
            RenameList.Add(new[] { new KeyValuePair<string, string>(mid, now), new KeyValuePair<string, string>(e1, e2), new KeyValuePair<string, string>(e2, e1) });
            files.UnionWith(new[] { now, e1, e2, P("Film (2010)", Path.GetFileName(bak)) });
            var moves = MovedVideos.Reconnect(state, new[] { now, e1, e2 }, files.Contains, _ => null);
            Assert.Equal(3, moves.Count);
            Assert.Equal(now, moves.Single(m => m.From == film).To);
            Assert.Equal(1, state.Processed[now].Size);
            Assert.Equal(2, state.Processed[e2].Size);
            Assert.Equal(3, state.Processed[e1].Size);
            Assert.Equal(new[] { e1 }, state.Restored);
            var backup = Assert.Single(state.Backups);
            Assert.Equal(now, backup.OriginalPath);
            Assert.Equal(P("Film (2010)", Path.GetFileName(bak)), backup.BackupPath);
            // Followed once: a later look changes nothing.
            Assert.Empty(MovedVideos.Reconnect(state, new[] { now, e1, e2 }, files.Contains, _ => null));
            Assert.Equal(2, state.Processed[e2].Size);
        }
        finally
        {
            RenameList.Own = null;
            Directory.Delete(dir, true);
        }
    }
}
