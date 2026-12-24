using System;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using Xunit;

namespace InfiniDesktop.Tests
{
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class FolderTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public FolderTests()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
            File.WriteAllText(Path.Combine(_dir, "report.docx"), "x");
            Directory.CreateDirectory(Path.Combine(_dir, "Projects"));
            var hidden = Path.Combine(_dir, "desktop.ini");
            File.WriteAllText(hidden, "x");
            File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        }

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { }
        }

        /// <summary>Runs the dispatcher for a while so watcher events and debounce timers fire.</summary>
        private static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (s, e) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        private static CanvasItem ByName(CanvasScene s, string name) => s.Items.Single(i => i.Name == name);

        [Fact]
        public void Layout_store_round_trips_and_hides_its_file()
        {
            var layout = new FolderLayout { CameraX = 12.5, CameraY = 99 };
            layout.Items.Add(new ItemRecord { Name = "a.txt", X = 1, Y = 2 });
            layout.Items.Add(new ItemRecord { Name = "b.txt", X = 3, Y = 4, Size = 48 });
            FolderLayoutStore.Save(_dir, layout);
            FolderLayoutStore.Save(_dir, layout); // second save replaces the hidden+system file

            var path = FolderLayoutStore.PathFor(_dir);
            var attrs = File.GetAttributes(path);
            Assert.True(attrs.HasFlag(FileAttributes.Hidden) && attrs.HasFlag(FileAttributes.System));
            Assert.False(File.Exists(path + ".tmp"));

            var back = FolderLayoutStore.Load(_dir);
            Assert.Equal(12.5, back.CameraX);
            Assert.Equal(2, back.Items.Count);
            Assert.Equal(48, back.Items.Single(r => r.Name == "b.txt").Size);
        }

        [Fact]
        public void Just_browsing_a_folder_creates_no_layout_file()
        {
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                source.CameraMoved(1234, 5678); // panning around isn't a change worth a file
                Pump(1600);
            }
            Assert.False(FolderLayoutStore.Exists(_dir));
            Assert.False(File.Exists(FolderLayoutStore.PathFor(_dir)));
        }

        [Fact]
        public void Unwritable_locations_fall_back_to_the_per_user_store()
        {
            string original = FolderLayoutStore.FallbackDirectory;
            FolderLayoutStore.FallbackDirectory = Path.Combine(_dir, "fallback");
            try
            {
                // A folder path that can't take a file (it doesn't exist) stands in for C:\ or Program Files.
                string unwritable = Path.Combine(_dir, "does-not-exist", "deeper");
                var layout = new FolderLayout { CameraX = 42 };
                FolderLayoutStore.Save(unwritable, layout);

                Assert.True(File.Exists(FolderLayoutStore.FallbackPathFor(unwritable)));
                Assert.True(FolderLayoutStore.Exists(unwritable));
                Assert.Equal(42, FolderLayoutStore.Load(unwritable).CameraX);
                Assert.StartsWith(FolderLayoutStore.FallbackDirectory, FolderLayoutStore.FallbackPathFor(unwritable));
            }
            finally
            {
                FolderLayoutStore.FallbackDirectory = original;
            }
        }

        [Fact]
        public void Fallback_names_are_stable_and_distinct()
        {
            Assert.Equal(FolderLayoutStore.FallbackPathFor(@"C:\Program Files"), FolderLayoutStore.FallbackPathFor(@"c:\program files\"));
            Assert.NotEqual(FolderLayoutStore.FallbackPathFor(@"C:\A\Data"), FolderLayoutStore.FallbackPathFor(@"C:\B\Data"));
            Assert.Contains("c-", Path.GetFileName(FolderLayoutStore.FallbackPathFor(@"C:\"))); // drive roots get a readable name
        }

        [Fact]
        public void Corrupt_layout_is_kept_aside_and_replaced_with_a_fresh_one()
        {
            File.WriteAllText(FolderLayoutStore.PathFor(_dir), "{ not json");
            var layout = FolderLayoutStore.Load(_dir);
            Assert.Empty(layout.Items);
            Assert.Single(Directory.GetFiles(_dir, FolderLayoutStore.FileName + ".bad-*")); // Phase 32: dated, so a second bad file doesn't replace the first
        }

        [Fact]
        public void Shows_visible_entries_without_overlap_and_restores_positions()
        {
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                Assert.Equal(new[] { "notes.txt", "Projects", "report.docx" }, scene.Items.Select(i => i.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                var items = scene.Items;
                foreach (var a in items)
                    foreach (var b in items)
                        if (a != b) Assert.False(a.Bounds.Intersects(b.Bounds), $"{a.Name} overlaps {b.Name}");

                var notes = ByName(scene, "notes.txt");
                scene.MoveTo(notes, 3000, 4000);
                source.ItemMoved(notes);
                source.CameraMoved(2500, 3500);
            } // Dispose flushes the pending save

            var scene2 = new CanvasScene();
            using (var source2 = new FolderCanvasSource(_dir, scene2, Dispatcher.CurrentDispatcher))
            {
                source2.Start();
                var notes = ByName(scene2, "notes.txt");
                Assert.Equal(3000, notes.X);
                Assert.Equal(4000, notes.Y);
                Assert.Equal(2500, source2.SavedCameraX);
            }
        }

        [Fact]
        public void Follows_creates_deletes_and_renames_and_a_rename_keeps_the_position()
        {
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                var notes = ByName(scene, "notes.txt");
                scene.MoveTo(notes, 7000, 7000);
                source.ItemMoved(notes);

                File.WriteAllText(Path.Combine(_dir, "new file.txt"), "x");
                File.Delete(Path.Combine(_dir, "report.docx"));
                File.Move(Path.Combine(_dir, "notes.txt"), Path.Combine(_dir, "renamed.txt"));
                Pump(1500);

                var names = scene.Items.Select(i => i.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
                Assert.Equal(new[] { "new file.txt", "Projects", "renamed.txt" }, names);
                var renamed = ByName(scene, "renamed.txt");
                Assert.Equal(7000, renamed.X);
                Assert.Equal(7000, renamed.Y);
            }
        }

        [Fact]
        public void Own_layout_file_never_shows_up_as_an_item()
        {
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                var item = scene.Items.First();
                scene.MoveTo(item, 100, 100);
                source.ItemMoved(item);
                Pump(1600); // debounced save happens, watcher sees it
                Assert.DoesNotContain(scene.Items, i => i.Name.StartsWith(".infinidesktop", StringComparison.OrdinalIgnoreCase));
                Assert.True(File.Exists(FolderLayoutStore.PathFor(_dir)));
            }
        }
    }
}
