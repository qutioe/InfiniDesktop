using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Shell;
using Xunit;

namespace InfiniDesktop.Tests
{
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class ShellIntegrationTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public ShellIntegrationTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { }
        }

        /// <summary>Shell UI objects expect an STA thread, like the app's UI thread.</summary>
        private static void RunSta(Action action)
        {
            Exception error = null;
            var t = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (error != null) throw new Exception("STA test body failed", error);
        }

        private static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (s, e) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        [Fact]
        public void Shell_rename_keeps_hidden_extensions_and_renames_on_disk()
        {
            string path = Path.Combine(_dir, "alpha.txt");
            File.WriteAllText(path, "x");
            RunSta(() =>
            {
                string edit = ShellContextMenu.GetEditName(path);
                Assert.True(edit == "alpha.txt" || edit == "alpha", $"unexpected edit name '{edit}'"); // depends on the user's "hide extensions" setting
                Assert.True(ShellContextMenu.Rename(IntPtr.Zero, path, edit.Replace("alpha", "beta")));
            });
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(Path.Combine(_dir, "beta.txt"))); // the .txt survives either way, like Explorer
        }

        [Fact]
        public void Item_and_background_menus_can_be_built()
        {
            string a = Path.Combine(_dir, "one.txt"), b = Path.Combine(_dir, "two.txt");
            File.WriteAllText(a, "x");
            File.WriteAllText(b, "x");
            RunSta(() =>
            {
                using (var items = ShellContextMenu.ForItems(IntPtr.Zero, new[] { a, b }, extendedVerbs: false))
                    Assert.NotNull(items);
                using (var background = ShellContextMenu.ForFolderBackground(IntPtr.Zero, _dir, extendedVerbs: false))
                {
                    Assert.NotNull(background);
                    background.AddCustomItems(new[] { (ShellContextMenu.FirstCustomId, "Custom", false) });
                }
            });
        }

        [Fact]
        public void New_or_paste_hint_places_new_items_at_the_click_point_stacking_down()
        {
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                source.SuggestNextPlacement(12345, 6789);
                File.WriteAllText(Path.Combine(_dir, "New Text Document.txt"), "");
                Pump(1000);
                var made = scene.Items.Single(i => i.Name == "New Text Document.txt");
                Assert.Equal(12345, made.X);
                Assert.Equal(6789, made.Y);

                // A second item within the next few seconds (e.g. a multi-file paste) stacks directly below the first.
                File.WriteAllText(Path.Combine(_dir, "another.txt"), "");
                Pump(1000);
                var second = scene.Items.Single(i => i.Name == "another.txt");
                Assert.Equal(12345, second.X);
                Assert.Equal(6789 + 32, second.Y);
            }
        }

        [Fact]
        public void A_deleted_file_restored_while_running_returns_to_its_spot_and_the_layout_forgets_deleted_files()
        {
            string path = Path.Combine(_dir, "keep me.txt");
            File.WriteAllText(path, "x");
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                var item = scene.Items.Single();
                scene.MoveTo(item, 4321, 1234);
                source.ItemMoved(item);

                File.Move(path, path + ".bak"); // gone (simulates delete → Recycle Bin) …
                Pump(1600);
                Assert.Empty(scene.Items.Where(i => i.Name == "keep me.txt"));
                Assert.DoesNotContain("\"keep me.txt\"", File.ReadAllText(FolderLayoutStore.PathFor(_dir))); // saved without it

                File.Move(path + ".bak", path); // … and restored
                Pump(1000);
                var back = scene.Items.Single(i => i.Name == "keep me.txt");
                Assert.Equal(4321, back.X);
                Assert.Equal(1234, back.Y);
            }
        }
    }
}
