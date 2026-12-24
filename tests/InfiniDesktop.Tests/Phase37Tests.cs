using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Plugins;
using InfiniDesktop.Rendering;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 37: launcher icons, the taskbar (edges, pins, one button per plugin) and its settings.</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class Phase37Tests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public Phase37Tests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        // ───────── Keys ─────────

        [Fact]
        public void A_plugin_key_names_this_computers_plugin_by_id_and_anothers_by_computer_and_id()
        {
            Assert.Equal("infinidesktop.imageviewer", PluginKeys.Key(null, "infinidesktop.imageviewer"));
            Assert.Equal("DESKPC/infinidesktop.vnc", PluginKeys.Key("DESKPC", "infinidesktop.vnc"));
            Assert.Equal("DESKPC", PluginKeys.ComputerOf("DESKPC/infinidesktop.vnc"));
            Assert.Null(PluginKeys.ComputerOf("infinidesktop.vnc"));
            Assert.Equal("infinidesktop.vnc", PluginKeys.PluginIdOf("DESKPC/infinidesktop.vnc"));
            Assert.Equal("infinidesktop.vnc", PluginKeys.PluginIdOf("infinidesktop.vnc"));
            Assert.True(PluginKeys.Same("deskpc/X", "DESKPC/x"));
            Assert.Equal("infinidesktop.imageviewer", new PluginManifest { Id = "infinidesktop.imageviewer" }.Key);
        }

        // ───────── Launcher icons ─────────

        [Fact]
        public void Launcher_icons_and_this_desktops_pins_are_saved_with_its_layout()
        {
            var scene = new CanvasScene();
            var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher);
            source.Start();
            var item = source.AddLauncher(LauncherRecord.New(1000, 2000, "DESKPC/infinidesktop.vnc", "VNC viewer"));
            Assert.NotNull(item);
            Assert.Equal(CanvasItemKind.Launcher, item.Kind);
            Assert.Equal("VNC viewer", item.Label);
            scene.MoveTo(item, 1100, 2100);
            source.ItemMoved(item);
            source.SetTaskbarPin("infinidesktop.imageviewer", true);
            source.SetTaskbarPin("infinidesktop.documentviewer", true);
            source.SetTaskbarPin("infinidesktop.imageviewer", false);
            source.Dispose();

            var again = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            again.Start();
            var l = again.Launchers.Single();
            var rec = (LauncherRecord)l.Payload;
            Assert.Equal(("DESKPC/infinidesktop.vnc", "VNC viewer"), (rec.Key, rec.Name));
            Assert.Equal((1100.0, 2100.0), (l.X, l.Y));
            Assert.Equal(new[] { "infinidesktop.documentviewer" }, again.TaskbarPins.ToArray());
            again.RemoveLauncher(l);
            Assert.Empty(again.Launchers);
            again.Dispose();
        }

        // ───────── The taskbar ─────────

        [Fact]
        public void The_taskbar_has_one_button_per_plugin_pinned_ones_first()
        {
            var a1 = new HostedInstance { PluginId = "a" };
            var a2 = new HostedInstance { PluginId = "a" };
            var c1 = new HostedInstance { PluginId = "c" };
            var chips = WindowStrip.Arrange(new[] { "b", "a" }, new[] { "d", "b" }, new[] { ("c", c1), ("a", a1), ("a", a2) },
                                            k => k == "z" ? null : new PluginManifest { Id = k }, k => k.ToUpperInvariant());
            Assert.Equal(new[] { "b", "a", "d", "c" }, chips.Select(c => c.Key).ToArray());
            Assert.True(chips[0].PinnedEverywhere && chips[0].PinnedHere);
            Assert.Equal(2, chips[1].Windows.Count);
            Assert.True(chips[2].PinnedHere && !chips[2].PinnedEverywhere);
            Assert.False(chips[3].Pinned);
            Assert.Equal("C", chips[3].Name);
        }

        [Fact]
        public void The_taskbar_lies_along_its_edge_and_comes_out_from_it()
        {
            foreach (var side in new[] { TaskbarSide.Bottom, TaskbarSide.Left, TaskbarSide.Right })
            {
                var (bar, buttons) = WindowStrip.Layout(5, 1920, 1080, 1, side);
                Assert.Equal(5, buttons.Count);
                Assert.True(buttons.All(b => bar.Contains(b.X + 1, b.Y + 1) && bar.Contains(b.Right - 1, b.Bottom - 1)), side.ToString());
                Assert.Equal(2, WindowStrip.ChipAt(5, 1920, 1080, 1, buttons[2].X + 5, buttons[2].Y + 5, side));
                Assert.Null(WindowStrip.ChipAt(5, 1920, 1080, 0, buttons[2].X + 5, buttons[2].Y + 5, side)); // in: nothing there
            }
            var (left, _) = WindowStrip.Layout(1, 1920, 1080, 1, TaskbarSide.Left);
            Assert.Equal(0, left.X);
            var (right, _) = WindowStrip.Layout(1, 1920, 1080, 1, TaskbarSide.Right);
            Assert.Equal(1920 - WindowStrip.Height, right.X);
            var (hidden, _) = WindowStrip.Layout(1, 1920, 1080, 0, TaskbarSide.Left);
            Assert.True(hidden.Right <= 0);

            Assert.True(WindowStrip.AtEdge(TaskbarSide.Left, 1920, 1080, 2, 500));
            Assert.False(WindowStrip.AtEdge(TaskbarSide.Left, 1920, 1080, 500, 1078));
            Assert.True(WindowStrip.AtEdge(TaskbarSide.Right, 1920, 1080, 1919, 500));
            Assert.True(WindowStrip.AtEdge(TaskbarSide.Bottom, 1920, 1080, 500, 1078));
            Assert.False(WindowStrip.AtEdge(TaskbarSide.Off, 1920, 1080, 500, 1078));
        }

        [Fact]
        public void The_tip_over_a_button_says_what_clicking_it_does()
        {
            var off = new StripChip { Key = "DESKPC/x", Name = "VNC viewer" };
            Assert.Equal("VNC viewer (DESKPC isn't connected)", CanvasRenderer.DockLabel(off));
            var here = new StripChip { Key = "x", Name = "Image viewer", Manifest = new PluginManifest { Id = "x" } };
            Assert.Equal("Image viewer", CanvasRenderer.DockLabel(here));
            here.Windows.Add(new HostedInstance { PluginId = "x" });
            here.Windows.Add(new HostedInstance { PluginId = "x" });
            Assert.Equal("Image viewer: 2 windows", CanvasRenderer.DockLabel(here));
        }

        // ───────── Settings ─────────

        [Fact]
        public void The_taskbar_edge_follows_phase_36s_switch_until_chosen()
        {
            AppSettings Read(string json) => (AppSettings)new DataContractJsonSerializer(typeof(AppSettings)).ReadObject(new MemoryStream(Encoding.UTF8.GetBytes(json)));
            var old = Read("{\"WindowStrip\":false}");
            Assert.Equal(TaskbarSide.Off, old.TaskbarSide);
            Assert.True(old.TaskbarAutoHide);
            Assert.NotNull(old.TaskbarPins);
            Assert.Equal(TaskbarSide.Bottom, Read("{}").TaskbarSide);
            Assert.Equal(TaskbarSide.Left, Read("{\"TaskbarPosition\":\"left\"}").TaskbarSide);
            Assert.Equal(TaskbarSide.Bottom, Read("{\"TaskbarPosition\":\"sideways\"}").TaskbarSide);
            var s = Read("{}");
            s.TaskbarSide = TaskbarSide.Off;
            Assert.False(s.WindowStrip);
            Assert.Equal("Off", s.TaskbarPosition);
        }
    }
}
