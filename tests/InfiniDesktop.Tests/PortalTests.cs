using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniDesktop.Folder;
using InfiniDesktop.Portals;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class PortalGeometryTests
    {
        private static Portal At(double x, double y, double w = 400, double h = 300) => new Portal { X = x, Y = y, Width = w, Height = h };

        [Fact]
        public void Hit_parts_are_where_the_frame_draws_them()
        {
            var p = At(100, 100);
            Assert.Equal(PortalPart.TitleBar, p.HitTest(150, 110, 1920, 1080));
            Assert.Equal(PortalPart.Content, p.HitTest(250, 250, 1920, 1080));
            var close = Portal.CloseRect(p.Frame(1920, 1080));
            Assert.Equal(PortalPart.CloseButton, p.HitTest(close.X + 2, close.Y + 2, 1920, 1080));
            var full = Portal.FullscreenRect(p.Frame(1920, 1080));
            Assert.Equal(PortalPart.FullscreenButton, p.HitTest(full.X + 2, full.Y + 2, 1920, 1080));
            Assert.Equal(PortalPart.ResizeGrip, p.HitTest(498, 398, 1920, 1080));
            Assert.Equal(PortalPart.None, p.HitTest(50, 50, 1920, 1080));
        }

        [Fact]
        public void Fullscreen_covers_the_view_and_has_no_resize_grip()
        {
            var p = At(100, 100);
            p.Fullscreen = true;
            Assert.Equal(PortalPart.Content, p.HitTest(10, 900, 1920, 1080));      // anywhere below the title bar
            Assert.Equal(PortalPart.Content, p.HitTest(1915, 1075, 1920, 1080));   // corner: no grip when fullscreen
            Assert.Equal(PortalPart.TitleBar, p.HitTest(500, 10, 1920, 1080));
        }

        [Fact]
        public void Clamping_keeps_minimum_size_and_title_bar_on_screen()
        {
            var p = At(5000, -50, 20, 20);
            p.ClampToView(1920, 1080);
            Assert.Equal(Portal.MinWidth, p.Width);
            Assert.Equal(Portal.MinHeight, p.Height);
            Assert.Equal(1920 - Portal.MinWidth, p.X);
            Assert.Equal(0, p.Y);
        }

        [Fact]
        public void Camera_viewport_follows_the_content_area()
        {
            var p = At(0, 0, 400, 300);
            p.SyncCameraViewport(1920, 1080);
            Assert.Equal(400, p.Camera.ViewWidth);
            Assert.Equal(300 - Portal.TitleHeight, p.Camera.ViewHeight);
            p.Fullscreen = true;
            p.SyncCameraViewport(1920, 1080);
            Assert.Equal(1080 - Portal.TitleHeight, p.Camera.ViewHeight);
            Assert.True(p.ContentStale);
        }
    }

    public sealed class PortalPersistenceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        public PortalPersistenceTests() => Directory.CreateDirectory(_dir);
        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { }
        }

        [Fact]
        public void Portals_round_trip_through_the_layout_file()
        {
            var p = new Portal { Target = @"C:\Some\Folder", X = 10, Y = 20, Width = 480, Height = 320, Fullscreen = true };
            p.SyncCameraViewport(1920, 1080);
            p.Camera.MoveTo(1234, 5678);
            FolderLayoutStore.Save(_dir, new FolderLayout { Portals = new List<PortalRecord> { p.ToRecord() } });

            var back = FolderLayoutStore.Load(_dir).Portals.Single();
            Assert.Equal(@"C:\Some\Folder", back.Target);
            Assert.Equal(480, back.Width);
            Assert.True(back.Fullscreen);
            Assert.Equal(1234, back.CameraX);
        }

        [Fact]
        public void A_layout_without_portals_writes_none()
        {
            FolderLayoutStore.Save(_dir, new FolderLayout());
            Assert.DoesNotContain("Portals", File.ReadAllText(FolderLayoutStore.PathFor(_dir)));
            Assert.Null(FolderLayoutStore.Load(_dir).Portals);
        }
    }
}
