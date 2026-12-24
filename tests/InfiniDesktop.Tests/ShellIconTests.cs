using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;
using InfiniDesktop.Shell;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 19 (#56): Windows' special desktop icons on our desktops.</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public class ShellIconTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniShellIconTests_" + Guid.NewGuid().ToString("N").Substring(0, 8));

        public ShellIconTests()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
        }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (s, e) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        [Fact]
        public void An_added_one_is_an_icon_with_no_file_kept_with_the_desktop()
        {
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                source.AddShellIcon(DesktopShellIcons.ThisPC, (500, 600));
                var pc = scene.Items.Single(i => i.Kind == CanvasItemKind.ShellFolder);
                Assert.Equal(DesktopShellIcons.ThisPC, pc.Path);
                Assert.Equal((500.0, 600.0), (pc.X, pc.Y));
                Assert.Equal("This PC", pc.Label); // until Windows names it (its own language)
                source.SaveNow();
            }
            Assert.False(File.Exists(Path.Combine(_dir, DesktopShellIcons.ThisPC))); // nothing on disk but the layout

            var scene2 = new CanvasScene();
            using (var source2 = new FolderCanvasSource(_dir, scene2, Dispatcher.CurrentDispatcher))
            {
                source2.Start();
                var pc = scene2.Items.Single(i => i.Kind == CanvasItemKind.ShellFolder);
                Assert.Equal((500.0, 600.0), (pc.X, pc.Y)); // back where it was
                source2.RemoveShellIcon(DesktopShellIcons.ThisPC);
                Assert.DoesNotContain(scene2.Items, i => i.Kind == CanvasItemKind.ShellFolder);
                Assert.Contains(scene2.Items, i => i.Name == "notes.txt");
            }
        }

        [Fact]
        public void Home_shows_Windows_own_until_one_is_removed_there()
        {
            var before = FolderCanvasSource.AutoShellIcons;
            FolderCanvasSource.AutoShellIcons = f => NavigationModel.Same(f, _dir) ? new[] { DesktopShellIcons.RecycleBin } : before(f);
            try
            {
                var scene = new CanvasScene();
                using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
                {
                    source.Start();
                    Assert.Equal(new[] { DesktopShellIcons.RecycleBin }, scene.Items.Where(i => i.Kind == CanvasItemKind.ShellFolder).Select(i => i.Path));
                    source.RemoveShellIcon(DesktopShellIcons.RecycleBin);
                    Assert.DoesNotContain(scene.Items, i => i.Kind == CanvasItemKind.ShellFolder);
                    source.SaveNow();
                }
                var scene2 = new CanvasScene();
                using (var source2 = new FolderCanvasSource(_dir, scene2, Dispatcher.CurrentDispatcher))
                {
                    source2.Start();
                    Assert.DoesNotContain(scene2.Items, i => i.Kind == CanvasItemKind.ShellFolder); // stays removed here
                    source2.AddShellIcon(DesktopShellIcons.RecycleBin, null); // and can come back
                    Assert.Single(scene2.Items, i => i.Kind == CanvasItemKind.ShellFolder);
                }
            }
            finally { FolderCanvasSource.AutoShellIcons = before; }
        }

        [Fact]
        public void Windows_settings_and_the_Recycle_Bin_can_be_read()
        {
            var shown = DesktopShellIcons.ShownByWindows(); // whatever this PC has; it mustn't throw
            Assert.All(shown, k => Assert.True(DesktopShellIcons.IsShellKey(k)));
            Assert.NotNull(DesktopShellIcons.RecycleBinFull());
            Assert.Equal(5, DesktopShellIcons.All.Count);
        }
    }
}
