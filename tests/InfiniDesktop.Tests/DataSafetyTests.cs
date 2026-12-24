using System;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Shell;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 32 (docs/phase32-data-safety-decisions.md): the user's layouts and settings survive locks, crashes and syncs.</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class DataSafetyTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public DataSafetyTests()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
        }

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                foreach (var d in Directory.EnumerateDirectories(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(d, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { }
        }

        private FolderCanvasSource NewSource()
        {
            var source = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            source.Start();
            return source;
        }

        /// <summary>A layout file with one real change in it; returns its path.</summary>
        private string MakeLayout()
        {
            var s = NewSource();
            s.ItemMoved(s.Items().Single());
            s.Dispose();
            return FolderLayoutStore.PathFor(_dir);
        }

        private string[] Kept(string tag) => Directory.GetFiles(_dir, FolderLayoutStore.FileName + "." + tag + "-*");

        /// <summary>The same layout with different bytes and a different time, as another computer's save would be.</summary>
        private static void ChangeOutside(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            File.SetAttributes(path, FileAttributes.Normal);
            File.WriteAllBytes(path, bytes.Concat(new[] { (byte)' ', (byte)'\n' }).ToArray());
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        }

        // ───────────────────────── JsonFiles ─────────────────────────

        [Fact]
        public void Atomic_write_replaces_a_hidden_file_and_leaves_no_temp_file()
        {
            string path = Path.Combine(_dir, "a.json");
            JsonFiles.WriteAtomically(path, new byte[] { 1 }, hidden: true);
            JsonFiles.WriteAtomically(path, new byte[] { 2, 3 }, hidden: true);

            Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(path));
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Hidden));
            Assert.False(File.Exists(path + ".tmp"));
        }

        [Fact]
        public void A_briefly_locked_file_is_read_once_it_is_released()
        {
            string path = Path.Combine(_dir, "a.json");
            File.WriteAllText(path, "{}");
            var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var release = new System.Threading.Thread(() => { System.Threading.Thread.Sleep(60); locked.Dispose(); });
            release.Start();
            try { Assert.Equal(2, JsonFiles.ReadAllBytes(path).Length); }
            finally { release.Join(); }
        }

        [Fact]
        public void A_write_that_cannot_happen_throws_and_leaves_the_file_and_no_temp_file()
        {
            string path = Path.Combine(_dir, "a.json");
            File.WriteAllText(path, "old");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.ThrowsAny<IOException>(() => JsonFiles.WriteAtomically(path, new byte[] { 1 }));
            Assert.Equal("old", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }

        [Fact]
        public void Only_the_newest_kept_copies_stay()
        {
            string path = Path.Combine(_dir, "a.json");
            for (int i = 0; i < JsonFiles.KeptCopies + 2; i++)
            {
                File.WriteAllText(path, "v" + i);
                Assert.NotNull(JsonFiles.KeepAside(path, "bad"));
            }
            var copies = Directory.GetFiles(_dir, "a.json.bad-*").OrderBy(f => f, StringComparer.Ordinal).ToArray();
            Assert.Equal(JsonFiles.KeptCopies, copies.Length);
            Assert.Equal("v" + (JsonFiles.KeptCopies + 1), File.ReadAllText(copies.Last())); // the newest is among them
            Assert.Equal("v" + (JsonFiles.KeptCopies + 1), File.ReadAllText(path));          // the file itself is untouched
        }

        // ───────────────────────── Layouts ─────────────────────────

        [Fact]
        public void A_layout_that_cannot_be_opened_is_never_saved_over()
        {
            string path = MakeLayout();
            byte[] before = File.ReadAllBytes(path);

            FolderCanvasSource source;
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                FolderLayoutStore.Load(_dir, out var result);
                Assert.Equal(FolderLayoutStore.LoadResult.Unreadable, result);
                source = NewSource(); // opens with a stand-in layout
            }
            int asked = 0;
            source.LayoutChangedOutside += () => asked++;
            source.ItemMoved(source.Items().Single());
            source.SaveNow();

            Assert.Equal(before, File.ReadAllBytes(path)); // the stand-in was not written
            Assert.Empty(Kept("bad"));                     // and the good file wasn't set aside as broken
            source.CheckLayoutFile();
            Assert.Equal(1, asked);                        // it can be opened now: the owner is asked to reopen the desktop
            source.Dispose();
            Assert.Equal(before, File.ReadAllBytes(path));
        }

        [Fact]
        public void A_layout_that_cannot_be_understood_is_kept_aside_before_a_new_one_is_written()
        {
            string path = MakeLayout();
            File.SetAttributes(path, FileAttributes.Normal);
            File.WriteAllText(path, "{ \"Version\": 2, \"Items\": [ { \"Na"); // cut short

            var layout = FolderLayoutStore.Load(_dir, out var result);
            Assert.Equal(FolderLayoutStore.LoadResult.Corrupt, result);
            Assert.NotNull(layout); // a fresh one to carry on with
            string kept = Kept("bad").Single();
            Assert.StartsWith("{ \"Version\": 2", File.ReadAllText(kept));
            Assert.True(File.GetAttributes(kept).HasFlag(FileAttributes.Hidden)); // never an icon on the desktop
        }

        [Fact]
        public void A_layout_changed_outside_is_reported_when_nothing_here_is_unsaved()
        {
            string path = MakeLayout();
            var source = NewSource();
            int asked = 0;
            source.LayoutChangedOutside += () => asked++;

            source.CheckLayoutFile();
            Assert.Equal(0, asked); // still the file it read

            ChangeOutside(path);
            source.CheckLayoutFile();
            Assert.Equal(1, asked);
            Assert.Empty(Kept("conflict"));
            source.Dispose();
        }

        [Fact]
        public void Changes_on_both_sides_keep_the_other_version_aside()
        {
            string path = MakeLayout();
            var source = NewSource();
            int asked = 0;
            source.LayoutChangedOutside += () => asked++;
            source.ItemMoved(source.Items().Single()); // unsaved here…
            ChangeOutside(path);                       // …and a new version arrives
            byte[] theirs = File.ReadAllBytes(path);

            source.CheckLayoutFile();
            Assert.Equal(0, asked); // not reloaded under the user's unsaved change
            source.SaveNow();

            Assert.Equal(theirs, File.ReadAllBytes(Kept("conflict").Single()));
            Assert.NotEqual(theirs, File.ReadAllBytes(path)); // ours is the layout now
            source.CheckLayoutFile();
            Assert.Equal(0, asked); // our own save is not an outside change
            source.Dispose();
            Assert.Single(Kept("conflict"));
        }

        [Fact]
        public void Saving_twice_in_a_row_keeps_nothing_aside()
        {
            MakeLayout();
            var source = NewSource();
            source.ItemMoved(source.Items().Single());
            source.SaveNow();
            source.ItemMoved(source.Items().Single());
            source.SaveNow();
            source.Dispose();
            Assert.Empty(Kept("conflict"));
        }

        // ───────────────────────── Explorer's icons ─────────────────────────

        [Theory]
        [InlineData("1234;638000000000000000", "1234;638000000000000000", true)]
        [InlineData("1234;638000000000000000\r\n", "1234;638000000000000000", true)]
        [InlineData("1234;638000000000000000", "5678;638000000000000111", false)] // Explorer restarted: its icons are back already
        [InlineData("", "1234;638000000000000000", false)]
        [InlineData("1234;638000000000000000", null, false)]
        public void The_hidden_icons_marker_only_counts_for_the_explorer_it_was_written_for(string marker, string shellNow, bool applies)
        {
            Assert.Equal(applies, ExplorerDesktopIcons.MarkerApplies(marker, shellNow));
        }
    }

    [Collection("settings file")]
    public sealed class SettingsSafetyTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        private readonly string _original = AppSettings.PathOnDisk;

        public SettingsSafetyTests()
        {
            Directory.CreateDirectory(_dir);
            AppSettings.PathOnDisk = Path.Combine(_dir, "settings.json");
        }

        public void Dispose()
        {
            AppSettings.PathOnDisk = _original;
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void Settings_that_cannot_be_opened_are_never_saved_over()
        {
            new AppSettings { ParallaxFactor = 0.25 }.Save();
            byte[] before = File.ReadAllBytes(AppSettings.PathOnDisk);

            AppSettings loaded;
            using (new FileStream(AppSettings.PathOnDisk, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                loaded = AppSettings.Load();

            Assert.True(loaded.ReadFailed);
            loaded.ParallaxFactor = 0.75;
            loaded.Save();
            Assert.Equal(before, File.ReadAllBytes(AppSettings.PathOnDisk));
            Assert.Equal(0.25, AppSettings.Load().ParallaxFactor);
        }

        [Fact]
        public void Settings_that_cannot_be_understood_are_kept_aside()
        {
            File.WriteAllText(AppSettings.PathOnDisk, "{ \"ParallaxFactor\": 0.2");

            var loaded = AppSettings.Load();

            Assert.False(loaded.ReadFailed); // defaults, which may be saved: the broken file is safe beside it
            string kept = Directory.GetFiles(_dir, "settings.json.bad-*").Single();
            Assert.Equal("{ \"ParallaxFactor\": 0.2", File.ReadAllText(kept));
            loaded.Save();
            Assert.False(File.Exists(AppSettings.PathOnDisk + ".tmp"));
            Assert.False(AppSettings.Load().ReadFailed);
        }
    }

    [Collection("log file")]
    public sealed class LogTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        private readonly string _original = Log.FilePath;

        public LogTests() { Directory.CreateDirectory(_dir); }

        public void Dispose()
        {
            Log.Flush(2000);
            Log.FilePath = _original;
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void The_last_runs_log_is_kept_when_a_new_run_starts()
        {
            Log.Flush(2000);
            Log.FilePath = Path.Combine(_dir, "test.log");
            Log.Reset();
            Log.Info("from the first run");
            Log.Flush(2000);

            Log.Reset(); // the next start
            Log.Info("from the second run");
            Log.Flush(2000);

            Assert.Contains("from the first run", ReadShared(Log.FilePath + ".1"));
            string now = ReadShared(Log.FilePath); // other tests' lines may be being written meanwhile
            Assert.Contains("from the second run", now);
            Assert.DoesNotContain("from the first run", now);
        }

        private static string ReadShared(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(f)) return r.ReadToEnd();
        }
    }
}
