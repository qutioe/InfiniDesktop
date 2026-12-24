using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Plugins;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 15: desktops synced between computers (#47) and plugins that belong to a computer (#48).</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class SyncedDesktopTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        private readonly string _computer = FolderViewStore.Computer;
        private readonly string _local = FolderViewStore.LocalDirectory;

        public SyncedDesktopTests()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
            FolderViewStore.LocalDirectory = _dir + "-local-views"; // beside the desktop, not in it (it would show up as a folder on it)
        }

        public void Dispose()
        {
            FolderViewStore.Computer = _computer;
            FolderViewStore.LocalDirectory = _local;
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                foreach (var d in Directory.EnumerateDirectories(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(d, FileAttributes.Normal);
                Directory.Delete(_dir, true);
                if (Directory.Exists(_dir + "-local-views")) Directory.Delete(_dir + "-local-views", true);
            }
            catch { }
        }

        private static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (s, e) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        /// <summary>Shows the folder as <paramref name="computer"/> would, runs <paramref name="act"/>, and closes it (saving).</summary>
        private FolderCanvasSource Open(string computer, Action<FolderCanvasSource> act = null)
        {
            FolderViewStore.Computer = computer;
            var source = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            source.Start();
            act?.Invoke(source);
            source.Dispose();
            return source;
        }

        [Fact]
        public void Each_computer_keeps_its_own_view_and_panning_never_touches_the_layout()
        {
            // The layout exists (a real change was made at home), so views are saved from now on.
            Open("HOME", s => { var notes = s.Items().Single(); s.ItemMoved(notes); });
            string layoutPath = FolderLayoutStore.PathFor(_dir);
            byte[] layout = File.ReadAllBytes(layoutPath);

            Open("HOME", s => s.CameraMoved(1000, 2000));
            Open("WORK", s => s.CameraMoved(5000, 6000));

            Assert.Equal(layout, File.ReadAllBytes(layoutPath)); // nothing to sync
            Assert.Equal(1000, Open("HOME").SavedCameraX);
            Assert.Equal(5000, Open("WORK").SavedCameraX);
            var views = Path.Combine(_dir, FolderViewStore.DirectoryName);
            Assert.True(File.GetAttributes(views).HasFlag(FileAttributes.Hidden)); // never an icon
            Assert.Equal(new[] { "HOME.json", "WORK.json" }, Directory.GetFiles(views).Select(Path.GetFileName).OrderBy(n => n));
        }

        [Fact]
        public void Each_computer_sees_where_the_others_look_but_not_itself()
        {
            Open("HOME", s => s.ItemMoved(s.Items().Single()));
            Open("HOME", s => s.CameraMoved(1000, 2000, 1920.4, 1080));
            Open("WORK", s => s.CameraMoved(5000, 6000, 2560, 1440));

            FolderViewStore.Computer = "HOME";
            var source = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            try
            {
                Assert.True(source.RefreshOtherViews(1600, 900));
                var work = source.OtherViews.Single();                          // WORK only: HOME is this computer
                Assert.Equal("WORK", work.Computer);
                Assert.Equal(new CanvasRect(5000, 6000, 2560, 1440), work.Rect);
                Assert.False(work.SizeGuessed);
                Assert.False(source.RefreshOtherViews(1600, 900));              // nothing new: the files aren't reread

                // An older computer's file has no size: this computer's own view size stands in for it.
                File.WriteAllText(Path.Combine(_dir, FolderViewStore.DirectoryName, "LAPTOP.json"), "{\"Computer\":\"LAPTOP\",\"CameraX\":10,\"CameraY\":20}");
                Assert.True(source.RefreshOtherViews(1600, 900));
                var laptop = source.OtherViews.First();                          // in name order
                Assert.Equal(new CanvasRect(10, 20, 1600, 900), laptop.Rect);
                Assert.True(laptop.SizeGuessed);

                File.Delete(Path.Combine(_dir, FolderViewStore.DirectoryName, "WORK.json"));
                Assert.True(source.RefreshOtherViews(1600, 900));
                Assert.Equal(new[] { "LAPTOP" }, source.OtherViews.Select(v => v.Computer));
            }
            finally { source.Dispose(); }
            Assert.Equal(1920, FolderViewStore.Load(FolderViewStore.InFolderPath(_dir)).ViewWidth); // rounded
        }

        [Fact]
        public void Another_computers_label_says_how_long_ago_it_looked()
        {
            var now = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);
            string Label(TimeSpan ago) => AppController.OtherViewLabel(new FolderCanvasSource.OtherView { Computer = "WORK", WrittenUtc = now - ago }, now);
            Assert.Equal("WORK", Label(TimeSpan.FromSeconds(30)));
            Assert.Equal("WORK · 5 min ago", Label(TimeSpan.FromMinutes(5)));
            Assert.Equal("WORK · 3 h ago", Label(TimeSpan.FromHours(3.5)));
            Assert.Equal("WORK · 2 d ago", Label(TimeSpan.FromDays(2)));
        }

        [Fact]
        public void A_computer_new_to_the_desktop_starts_where_the_layout_says()
        {
            FolderLayoutStore.Save(_dir, new FolderLayout { CameraX = 777, CameraY = 888 });
            Assert.Equal(777, Open("NEWPC").SavedCameraX);
        }

        [Fact]
        public void Panning_inside_a_portal_is_this_computers_but_moving_it_is_the_layouts()
        {
            Open("HOME", s => s.ItemMoved(s.Items().Single()));
            string layoutPath = FolderLayoutStore.PathFor(_dir);
            Open("HOME", s => s.PortalsChanged(new[] { new PortalRecord { Target = @"C:\X", X = 10, Y = 20, Width = 300, Height = 200, CameraX = 1, CameraY = 2 } }));
            byte[] withPortal = File.ReadAllBytes(layoutPath);

            Open("HOME", s => s.PortalsChanged(new[] { new PortalRecord { Target = @"C:\X", X = 10, Y = 20, Width = 300, Height = 200, CameraX = 900, CameraY = 950 } }));
            Assert.Equal(withPortal, File.ReadAllBytes(layoutPath));                        // looking around inside it: no layout change
            Assert.Equal(900, Open("HOME").SavedPortals.Single().CameraX);                  // …but this computer remembers it
            Assert.Equal(1, Open("WORK").SavedPortals.Single().CameraX);                    // the other starts from the layout's

            Open("HOME", s => s.PortalsChanged(new[] { new PortalRecord { Target = @"C:\X", X = 50, Y = 20, Width = 300, Height = 200, CameraX = 900, CameraY = 950 } }));
            Assert.NotEqual(withPortal, File.ReadAllBytes(layoutPath));                     // moved: that's the layout
        }

        [Fact]
        public void A_remote_plugin_runs_locally_on_its_own_computer_and_follows_its_name_elsewhere()
        {
            string saved = RemoteHub.ManifestId("26.1.2.3", "infinidesktop.netspeed");
            var thisComputer = PluginIdentity.ThisComputer;
            var addresses = PluginIdentity.LocalAddresses;
            try
            {
                PluginIdentity.ThisComputer = "HOME";
                PluginIdentity.LocalAddresses = () => new HashSet<string> { "127.0.0.1", "26.9.9.9" };
                var agents = new[] { ("26.4.4.4", "WORK") };

                Assert.Equal("infinidesktop.netspeed", PluginIdentity.Resolve(saved, "HOME", agents));                  // its own computer, by name
                Assert.Equal("infinidesktop.netspeed", PluginIdentity.Resolve(RemoteHub.ManifestId("26.9.9.9", "infinidesktop.netspeed"), null, agents)); // …or by address
                Assert.Equal(RemoteHub.ManifestId("26.4.4.4", "infinidesktop.netspeed"), PluginIdentity.Resolve(saved, "WORK", agents)); // WORK moved to .4.4.4
                Assert.Equal(saved, PluginIdentity.Resolve(saved, "LAPTOP", agents));                                   // not connected: wait at its last address
                Assert.Equal("infinidesktop.textviewer", PluginIdentity.Resolve("infinidesktop.textviewer", "WORK", agents)); // a local plugin runs anywhere
                Assert.Equal("infinidesktop.netspeed", PluginIdentity.BareId(saved));
            }
            finally
            {
                PluginIdentity.ThisComputer = thisComputer;
                PluginIdentity.LocalAddresses = addresses;
            }
        }

        [Fact]
        public void A_plugin_record_keeps_its_computer()
        {
            var layout = new FolderLayout { Plugins = new List<PluginRecord> { new PluginRecord { Id = "a", PluginId = "remote:26.1.2.3:x", Computer = "WORK" } } };
            FolderLayoutStore.Save(_dir, layout);
            Assert.Equal("WORK", FolderLayoutStore.Load(_dir).Plugins.Single().Computer);
        }
    }

    internal static class SourceTestExtensions
    {
        public static List<CanvasItem> Items(this FolderCanvasSource source) =>
            ((CanvasScene)typeof(FolderCanvasSource).GetField("_scene", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(source)).Items;
    }
}
