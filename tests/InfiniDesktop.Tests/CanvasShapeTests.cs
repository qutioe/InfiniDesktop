using System.Collections.Generic;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 14, backlog #8: the canvas is shaped like the monitor, with the old square's area.</summary>
    public class CanvasShapeTests
    {
        [Fact]
        public void A_16_by_9_canvas_has_the_old_squares_area()
        {
            Assert.Equal((26700, 15000), CanvasShape.ForAspect(16.0 / 9));
            Assert.Equal((20000, 20000), CanvasShape.ForAspect(1));
            var (w, h) = CanvasShape.ForAspect(9.0 / 16); // a portrait monitor
            Assert.Equal(15000, w);
            Assert.Equal(26700, h);
        }

        [Fact]
        public void An_old_layout_keeps_its_places_around_the_centre_and_strays_are_pulled_in()
        {
            var layout = new FolderLayout
            {
                Version = 1,
                CameraX = 9000, CameraY = 9500,
                Items = new List<ItemRecord>
                {
                    new ItemRecord { Name = "middle", X = 10000, Y = 10000 },
                    new ItemRecord { Name = "near the top", X = 4000, Y = 1000 },
                    new ItemRecord { Name = "near the bottom", X = 4000, Y = 19990 },
                },
                Zones = new List<ZoneRecord> { new ZoneRecord { Name = "tall", X = 100, Y = 0, Width = 500, Height = 18000 } },
                Plugins = new List<PluginRecord>
                {
                    new PluginRecord { PluginId = "a", X = 10000, Y = 10000, Width = 400, Height = 300 },
                    new PluginRecord { PluginId = "pinned", X = 50, Y = 60, Width = 400, Height = 300, Pinned = true },
                },
                Portals = new List<PortalRecord> { new PortalRecord { Target = "x", X = 50, Y = 60, CameraX = 10000, CameraY = 10000 } },
                Background = new Backgrounds.BackgroundRecord { AnchorX = 10000, AnchorY = 10000 },
            };

            Assert.True(layout.Reshape((26700, 15000)));

            Assert.Equal(FolderLayout.CurrentVersion, layout.Version);
            Assert.Equal((26700.0, 15000.0), (layout.CanvasWidth, layout.CanvasHeight));
            Assert.Equal((13350.0, 7500.0), (layout.Items[0].X, layout.Items[0].Y)); // the centre stays the centre
            Assert.Equal((7350.0, 0.0), (layout.Items[1].X, layout.Items[1].Y));    // was 2,500 above the new top edge
            Assert.Equal(15000 - CanvasScene.SmallIconSize, layout.Items[2].Y);       // just inside the bottom edge
            Assert.Equal((12350.0, 7000.0), (layout.CameraX.Value, layout.CameraY.Value));
            Assert.Equal(15000, layout.Zones[0].Height);                               // taller than the canvas: fits it
            Assert.Equal(0, layout.Zones[0].Y);
            Assert.Equal((13350.0, 7500.0), (layout.Plugins[0].X, layout.Plugins[0].Y));
            Assert.Equal((50.0, 60.0), (layout.Plugins[1].X, layout.Plugins[1].Y));   // pinned: screen units, untouched
            Assert.Equal((50.0, 60.0), (layout.Portals[0].X, layout.Portals[0].Y));   // on the screen
            Assert.Equal((13350.0, 7500.0), (layout.Portals[0].CameraX.Value, layout.Portals[0].CameraY.Value)); // its view moves too
            Assert.Equal((13350.0, 7500.0), (layout.Background.AnchorX, layout.Background.AnchorY));
        }

        [Fact]
        public void A_desktop_keeps_its_shape_whatever_the_monitor()
        {
            var layout = new FolderLayout { CanvasWidth = 24000, CanvasHeight = 16700, Items = { new ItemRecord { Name = "a", X = 100, Y = 100 } } };
            Assert.False(layout.Reshape((26700, 15000)));
            Assert.Equal((24000.0, 16700.0), (layout.CanvasWidth, layout.CanvasHeight));
            Assert.Equal(100, layout.Items[0].X);
        }

        [Fact]
        public void A_new_desktop_gets_the_shape_without_moving_anything()
        {
            var layout = new FolderLayout { Items = { new ItemRecord { Name = "a", X = 100, Y = 100 } } };
            Assert.True(layout.Reshape((26700, 15000)));
            Assert.Equal((26700.0, 15000.0), (layout.CanvasWidth, layout.CanvasHeight));
            Assert.Equal((100.0, 100.0), (layout.Items[0].X, layout.Items[0].Y));
        }

        [Fact]
        public void The_scene_and_camera_take_the_desktops_size()
        {
            var scene = new CanvasScene();
            var item = new CanvasItem { Kind = CanvasItemKind.File, Name = "low" };
            scene.Add(item, 500, 19000, CanvasScene.SmallIconSize, "low");
            scene.SetSize(26700, 15000);
            Assert.Equal(15000 - CanvasScene.SmallIconSize, item.Y);
            Assert.Same(item, scene.HitTest(item.X + 4, item.Y + 4)); // re-bucketed where it now is

            var camera = new KineticCamera();
            camera.SetViewport(1920, 1080);
            camera.SetCanvas(26700, 15000);
            camera.MoveTo(99999, 99999);
            Assert.Equal((26700 - 1920.0, 15000 - 1080.0), (camera.X, camera.Y));
        }
    }
}
