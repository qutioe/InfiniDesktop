using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Updater;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>The review before 0.5.0: slow sync, folders out of reach, and updates that can't finish.</summary>
    [Collection("Review")]
    public class ReviewTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktop.Review." + Guid.NewGuid().ToString("N"));
        public ReviewTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }


        private static CanvasItem Item(FolderCanvasSource s, CanvasScene scene, string name) => scene.Items.Single(i => i.Name == name);

        [Fact]
        public void The_place_of_a_file_that_has_not_arrived_yet_survives_a_save()
        {
            // The layout came first through a sync tool; "big.zip" is still on its way.
            var layout = new FolderLayout();
            layout.Items = new List<ItemRecord> { new ItemRecord { Name = "big.zip", X = 4000, Y = 3000 }, new ItemRecord { Name = "a.txt", X = 5000, Y = 5000 } };
            FolderLayoutStore.Save(_dir, layout);
            File.WriteAllText(Path.Combine(_dir, "a.txt"), "");
            var scene = new CanvasScene();
            var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher);
            source.Start();
            source.ItemMoved(Item(source, scene, "a.txt"));
            source.Dispose();

            var saved = FolderLayoutStore.Load(_dir);
            var rec = saved.Items.Single(i => i.Name == "big.zip");
            Assert.Equal(4000, rec.X);
            Assert.NotNull(rec.GoneSince);

            // It arrives: it's where it was put, and no longer counted as gone.
            File.WriteAllText(Path.Combine(_dir, "big.zip"), "");
            scene = new CanvasScene();
            source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher);
            source.Start();
            Assert.Equal(4000, Item(source, scene, "big.zip").X);
            source.ItemMoved(Item(source, scene, "a.txt"));
            source.Dispose();
            Assert.Null(FolderLayoutStore.Load(_dir).Items.Single(i => i.Name == "big.zip").GoneSince);
        }

        [Fact]
        public void A_file_gone_for_long_is_dropped_from_the_layout()
        {
            var layout = new FolderLayout();
            layout.Items = new List<ItemRecord>
            {
                new ItemRecord { Name = "old.txt", X = 1, Y = 1, GoneSince = FolderCanvasSource.Today() - FolderCanvasSource.KeepGoneDays - 1 },
                new ItemRecord { Name = "a.txt", X = 5000, Y = 5000 },
            };
            FolderLayoutStore.Save(_dir, layout);
            File.WriteAllText(Path.Combine(_dir, "a.txt"), "");
            var scene = new CanvasScene();
            var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher);
            source.Start();
            source.ItemMoved(Item(source, scene, "a.txt"));
            source.Dispose();
            Assert.Equal(new[] { "a.txt" }, FolderLayoutStore.Load(_dir).Items.Select(i => i.Name));
        }

        [Theory]
        [InlineData(false)] // only a spot found for a new file is unsaved: the other computer's version stays
        [InlineData(true)]  // the user moved something: theirs is written, the other version kept aside
        public void Another_computers_layout_against_unsaved_changes_here(bool userMoved)
        {
            File.WriteAllText(Path.Combine(_dir, "a.txt"), "");
            FolderLayoutStore.Save(_dir, new FolderLayout { Items = new List<ItemRecord> { new ItemRecord { Name = "a.txt", X = 5000, Y = 5000 } } });
            var scene = new CanvasScene();
            var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher);
            bool told = false;
            source.LayoutChangedOutside += () => told = true;
            source.Start();
            File.WriteAllText(Path.Combine(_dir, "new.txt"), "");
            source.Reconcile(); // new.txt gets a spot: unsaved, but not the user's doing
            Assert.False(source.HasUnsavedChanges);
            if (userMoved) source.ItemMoved(Item(source, scene, "a.txt"));
            Assert.Equal(userMoved, source.HasUnsavedChanges);

            FolderLayoutStore.Save(_dir, new FolderLayout { Items = new List<ItemRecord> { new ItemRecord { Name = "a.txt", X = 5000, Y = 5000 }, new ItemRecord { Name = "new.txt", X = 7777, Y = 6666 } } });
            source.SaveNow();
            Assert.Equal(!userMoved, told);
            Assert.Equal(!userMoved, FolderLayoutStore.Load(_dir).Items.Single(i => i.Name == "new.txt").X == 7777);
            Assert.Equal(userMoved ? 1 : 0, Directory.GetFiles(_dir, "*.conflict-*").Length);
            source.Dispose();
            Assert.Equal(!userMoved, FolderLayoutStore.Load(_dir).Items.Single(i => i.Name == "new.txt").X == 7777);
        }

        [Fact]
        public void An_unreachable_share_costs_one_short_wait()
        {
            var (file, dir, net, wait) = (NetworkPaths.FileProbe, NetworkPaths.DirectoryProbe, NetworkPaths.IsNetworkProbe, NetworkPaths.WaitMs);
            var gate = new ManualResetEventSlim();
            try
            {
                NetworkPaths.WaitMs = 100;
                NetworkPaths.IsNetworkProbe = p => p.StartsWith(@"\\");
                NetworkPaths.DirectoryProbe = p => { gate.Wait(20000); return true; };
                string root = @"\\review-" + Guid.NewGuid().ToString("N") + @"\share\";
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 20; i++) Assert.False(NetworkPaths.DirectoryExists(root + i));
                Assert.InRange(clock.ElapsedMilliseconds, 50, 1500); // one wait, not twenty
                gate.Set();
                Assert.True(SpinWait.SpinUntil(() => NetworkPaths.DirectoryExists(root + 0), 5000)); // the answer came
            }
            finally
            {
                gate.Set();
                (NetworkPaths.FileProbe, NetworkPaths.DirectoryProbe, NetworkPaths.IsNetworkProbe, NetworkPaths.WaitMs) = (file, dir, net, wait);
            }
        }

        [Theory]
        [InlineData(@"\\server\share\x", true)]
        [InlineData(@"\\?\UNC\server\share\x", true)]
        [InlineData(@"\\?\C:\x", false)]
        [InlineData(@"C:\Windows", false)]
        [InlineData("vd:123", false)]
        [InlineData("", false)]
        public void Network_paths_are_told_apart(string path, bool network) => Assert.Equal(network, NetworkPaths.IsNetwork(path));

        // ───────────────────────── The updater ─────────────────────────

        private (string zip, string app) MakeUpdate()
        {
            string app = Path.Combine(_dir, "app"), zip = Path.Combine(_dir, "p.zip");
            Directory.CreateDirectory(Path.Combine(app, "plugins"));
            File.WriteAllText(Path.Combine(app, "a.dll"), "old a");
            File.WriteAllText(Path.Combine(app, "plugins", "b.dll"), "old b");
            File.WriteAllText(Path.Combine(app, "mine.txt"), "mine");
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
                foreach (var (name, text) in new[] { ("P/net48/a.dll", "new a"), ("P/net48/c/new.dll", "new c"), ("P/net48/plugins/b.dll", "new b"), ("P/READ ME.txt", "x"), ("P/net48/../../evil.txt", "evil") })
                    using (var w = new StreamWriter(z.CreateEntry(name).Open())) w.Write(text);
            return (zip, app);
        }

        [Fact]
        public void An_update_replaces_the_files_and_leaves_the_rest()
        {
            var (zip, app) = MakeUpdate();
            var files = Package.Unpack(zip, "P/net48/", Path.Combine(app, ".update-new"));
            Assert.Equal(3, files.Count);
            Package.Exchange(files, Path.Combine(app, ".update-new"), app, Path.Combine(app, ".update-old"));
            Assert.Equal("new a", File.ReadAllText(Path.Combine(app, "a.dll")));
            Assert.Equal("new b", File.ReadAllText(Path.Combine(app, "plugins", "b.dll")));
            Assert.Equal("new c", File.ReadAllText(Path.Combine(app, "c", "new.dll")));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(app, "mine.txt")));
            Assert.False(Directory.Exists(Path.Combine(app, ".update-old")));
            Assert.Empty(Directory.GetFiles(_dir, "evil.txt", SearchOption.AllDirectories));
        }

        [Fact]
        public void An_update_that_cannot_finish_puts_the_old_files_back()
        {
            var (zip, app) = MakeUpdate();
            var files = Package.Unpack(zip, "P/net48/", Path.Combine(app, ".update-new"));
            using (File.Open(Path.Combine(app, "plugins", "b.dll"), FileMode.Open, FileAccess.Read, FileShare.Read)) // in use
                Assert.ThrowsAny<IOException>(() => Package.Exchange(files, Path.Combine(app, ".update-new"), app, Path.Combine(app, ".update-old"), attempts: 2));
            Assert.Equal("old a", File.ReadAllText(Path.Combine(app, "a.dll")));
            Assert.Equal("old b", File.ReadAllText(Path.Combine(app, "plugins", "b.dll")));
            Assert.False(File.Exists(Path.Combine(app, "c", "new.dll")));
            Assert.False(Directory.Exists(Path.Combine(app, ".update-old")));
        }
    }
}
