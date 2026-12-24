using System;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Plugins;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 39: frameless plugin windows, and plugins that take every key.</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class Phase39Tests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public Phase39Tests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void A_frameless_window_has_no_title_bar_and_the_plugin_gets_the_whole_frame()
        {
            var scene = new CanvasScene();
            var inst = new HostedInstance { PluginId = "test", Manifest = new PluginManifest { Id = "test", Name = "Test", TitleBar = true } };
            var item = new CanvasItem { Payload = inst };
            scene.AddPlugin(item, 0, 0, 400, 300 + inst.Top);
            inst.Item = item;
            Assert.True(inst.ShowsTitleBar);
            inst.Frameless = true;
            Assert.False(inst.ShowsTitleBar);
            Assert.Equal(0, inst.Top);
            inst.TitleBarChoice = true; // even the user's title bar choice: frameless wins while it's on
            Assert.False(inst.ShowsTitleBar);
        }

        [Fact]
        public void Frameless_is_saved_with_the_desktop()
        {
            var source = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            source.Start();
            source.PluginsChanged(new[]
            {
                new PluginRecord { Id = "a", PluginId = "p", X = 10, Y = 20, Width = 400, Height = 300, Frameless = true },
                new PluginRecord { Id = "b", PluginId = "p", X = 50, Y = 60, Width = 500, Height = 350 },
            });
            source.Dispose();

            var again = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            again.Start();
            Assert.True(again.SavedPlugins.Single(r => r.Id == "a").Frameless);
            Assert.False(again.SavedPlugins.Single(r => r.Id == "b").Frameless);
            again.Dispose();
        }

        [Fact]
        public void A_plugin_asks_for_every_key_in_its_manifest()
        {
            string dir = Path.Combine(_dir, "plugin");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "p.exe"), "");
            File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"x\",\"executable\":\"p.exe\",\"allKeys\":true}");
            Assert.True(PluginManifest.Load(dir).AllKeys);
            File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"x\",\"executable\":\"p.exe\"}");
            Assert.False(PluginManifest.Load(dir).AllKeys); // Esc gives the keyboard back, as before
        }
    }
}
