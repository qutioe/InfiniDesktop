using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Input;
using InfiniDesktop.Portals;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 20: drag & portals (#11 drag out, #34 portals panning with the canvas, #30 portal sets).</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public class DragPortalTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDragPortalTests_" + Guid.NewGuid().ToString("N").Substring(0, 8));

        public DragPortalTests()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "a.txt"), "a");
        }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        [Fact]
        public void An_anchored_portal_follows_the_canvas_and_saves_its_canvas_spot_only()
        {
            var p = new Portal { Target = @"C:\X", X = 300, Y = 200, Width = 480, Height = 320 };
            p.SetAnchored(true, camX: 1000, camY: 500);
            Assert.Equal((1300.0, 700.0), (p.AX, p.AY));
            p.FollowCanvas(1100, 450); // the canvas panned
            Assert.Equal((200.0, 250.0), (p.X, p.Y));
            p.ClampToView(1920, 1080);
            Assert.Equal((200.0, 250.0), (p.X, p.Y)); // not pulled back on screen
            p.FollowCanvas(5000, 5000);
            p.ClampToView(1920, 1080);
            Assert.True(p.X < 0); // off screen with its part of the canvas
            var r = p.ToRecord();
            Assert.True(r.Anchored);
            Assert.Equal((0.0, 0.0, 1300.0, 700.0), (r.X, r.Y, r.AX, r.AY)); // panning doesn't change what's saved

            p.SetAnchored(false, 5000, 5000);
            p.ClampToView(1920, 1080);
            Assert.True(p.X >= 0); // let go: back on screen
        }

        [Fact]
        public void Anchored_portals_and_portal_sets_are_saved_with_the_desktop()
        {
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                var portal = new PortalRecord { Target = @"C:\Projects", Width = 480, Height = 320, CameraX = 10, CameraY = 20, Anchored = true, AX = 900, AY = 400 };
                source.PortalsChanged(new[] { portal });
                source.PortalSetsChanged(new[] { new PortalSetRecord { Name = "Work", Portals = new List<PortalRecord> { portal } } });
                source.SaveNow();
            }
            var scene2 = new CanvasScene();
            using (var source2 = new FolderCanvasSource(_dir, scene2, Dispatcher.CurrentDispatcher))
            {
                source2.Start();
                var back = source2.SavedPortals.Single();
                Assert.True(back.Anchored);
                Assert.Equal((900.0, 400.0), (back.AX, back.AY));
                Assert.Equal((10.0, 20.0), (back.CameraX.Value, back.CameraY.Value)); // the view, from this computer's view file
                var set = source2.SavedPortalSets.Single();
                Assert.Equal("Work", set.Name);
                Assert.Equal(@"C:\Projects", set.Portals.Single().Target);
            }
        }

        [Fact]
        public void A_drag_out_parks_the_icons_at_home_and_a_later_move_picks_them_up()
        {
            var scene = new CanvasScene();
            var camera = new KineticCamera();
            camera.SetViewport(1920, 1080);
            var ix = new CanvasInteraction(scene, camera) { ScreenToCanvas = (x, y) => (x + camera.X, y + camera.Y), DpiScale = () => 1f };
            var item = new CanvasItem { Kind = CanvasItemKind.File, Path = @"C:\a.txt" };
            scene.Add(item, 100, 100, CanvasScene.SmallIconSize, "a");
            double t = 1000;
            ix.Down(108, 108, InputModifiers.None, t);
            for (int i = 1; i <= 10; i++) ix.Move(108 + 40 * i, 108, t += 0.016);
            Assert.True(ix.DraggingItems);
            Assert.Same(item, ix.DraggedItems.Single());
            Assert.True(item.X > 300);

            ix.ParkDrag(); // out to another program
            Assert.Equal((100.0, 100.0), (item.X, item.Y));
            ix.Tick(0.1);
            Assert.Equal((100.0, 100.0), (item.X, item.Y)); // stays home while parked

            ix.Move(600, 300, t += 0.016); // back over the canvas
            for (int i = 0; i < 30; i++) ix.Tick(0.016);
            Assert.True(item.X > 300);
            ix.Cancel();
        }
    }
}
