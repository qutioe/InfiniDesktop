using System;
using System.Collections.Generic;
using System.IO;
using InfiniDesktop.Canvas;
using InfiniDesktop.Navigation;
using InfiniDesktop.Surface;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 21: bookmarks & surface (#28 view links, #29 global bookmarks, #1 map zoom).</summary>
    public class BookmarkSurfaceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniBookmarkTests_" + Guid.NewGuid().ToString("N").Substring(0, 8));

        public BookmarkSurfaceTests() { Directory.CreateDirectory(_dir); }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        [Fact]
        public void A_view_link_round_trips_and_names_itself_freely()
        {
            string other = @"D:\Elsewhere\Plans";
            string path = ViewLink.FreePath(_dir, "Q3: plans?");
            Assert.Equal("Q3_ plans_" + ViewLink.Extension, Path.GetFileName(path)); // no characters a file name can't hold
            ViewLink.Write(path, "Q3: plans?", other, new CanvasRect(1200.4, 800, 1920, 1080));
            var back = ViewLink.Read(path).Value;
            Assert.Equal("Q3: plans?", back.name);
            Assert.Equal(other, back.desktop);
            Assert.Equal((1200.0, 800.0, 1920.0, 1080.0), (back.rect.X, back.rect.Y, back.rect.Width, back.rect.Height));
            Assert.True(ViewLink.Is(path));
            Assert.NotEqual(path, ViewLink.FreePath(_dir, "Q3: plans?")); // taken now: "… (2)"
        }

        [Fact]
        public void A_view_link_to_its_own_folder_or_the_profile_travels_between_computers()
        {
            Assert.Equal("", ViewLink.Portable(_dir, _dir));
            Assert.Equal(_dir, ViewLink.Resolve("", _dir)); // wherever the folder is on that computer
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string desk = Path.Combine(profile, "Desktop", "Projects");
            string stored = ViewLink.Portable(desk, _dir);
            Assert.StartsWith("%USERPROFILE%", stored);
            Assert.Equal(desk, ViewLink.Resolve(stored, _dir));
            Assert.Equal("vd:abc", ViewLink.Portable("vd:abc", _dir)); // virtual desktops are the same everywhere
        }

        [Fact]
        public void An_unreadable_view_link_is_null()
        {
            string path = Path.Combine(_dir, "bad" + ViewLink.Extension);
            File.WriteAllText(path, "not json");
            Assert.Null(ViewLink.Read(path));
            File.WriteAllText(path, "{\"Name\":\"x\",\"Desktop\":\"\",\"X\":0,\"Y\":0,\"Width\":0,\"Height\":10}");
            Assert.Null(ViewLink.Read(path)); // no size
        }

        [Fact]
        public void Global_bookmarks_without_a_desktop_or_size_are_dropped_from_the_settings()
        {
            var s = new AppSettings
            {
                GlobalBookmarks = new List<GlobalBookmarkRecord>
                {
                    new GlobalBookmarkRecord { Name = "ok", Desktop = @"C:\A", X = 1, Y = 2, Width = 100, Height = 50 },
                    new GlobalBookmarkRecord { Name = "no desktop", X = 1, Y = 2, Width = 100, Height = 50 },
                    new GlobalBookmarkRecord { Name = "no size", Desktop = @"C:\A" },
                    null,
                },
                MapListWidth = double.NaN,
            }.Sanitized();
            Assert.Single(s.GlobalBookmarks);
            Assert.Equal(AppSettings.DefaultMapListWidth, s.MapListWidth);
        }

        [Fact]
        public void The_map_zooms_around_the_pointer_and_back_to_the_fit()
        {
            var world = new CanvasRect(0, 0, 4000, 3000);
            var z = MinimapGeometry.ZoomAround(world, 1000, 1500, 0.5, minWidth: 500, fitWidth: 4000, maxWidth: 20000).Value;
            Assert.Equal((500.0, 750.0, 2000.0, 1500.0), (z.X, z.Y, z.Width, z.Height)); // (1000, 1500) stays where it was on the map
            var closest = MinimapGeometry.ZoomAround(z, 1000, 1500, 0.01, 500, 4000, 20000).Value;
            Assert.Equal(500, closest.Width, 6); // no closer than that
            Assert.Null(MinimapGeometry.ZoomAround(z, 1000, 1500, 1.98, 500, 4000, 20000)); // landing near the fit: back to it

            var wider = MinimapGeometry.ZoomAround(world, 1000, 1500, 1.25, 500, 4000, 20000).Value; // out past the fit
            Assert.Equal(5000, wider.Width, 6);
            Assert.Equal((-250.0, -375.0), (wider.X, wider.Y)); // still around the pointer
            var widest = MinimapGeometry.ZoomAround(wider, 1000, 1500, 100, 500, 4000, 20000).Value;
            Assert.Equal(20000, widest.Width, 6); // no farther than the whole canvas
        }

        [Fact]
        public void A_zoomed_map_follows_the_view_just_enough()
        {
            var zoom = new CanvasRect(1000, 1000, 2000, 1500);
            var inside = MinimapGeometry.Follow(zoom, new CanvasRect(1500, 1200, 800, 450));
            Assert.Equal((1000.0, 1000.0), (inside.X, inside.Y)); // already in it
            var right = MinimapGeometry.Follow(zoom, new CanvasRect(2800, 1200, 800, 450));
            Assert.Equal((1600.0, 1000.0), (right.X, right.Y)); // its right edge meets the view's
            var big = MinimapGeometry.Follow(zoom, new CanvasRect(0, 0, 3000, 450));
            Assert.Equal(500.0, big.X); // wider than the zoom: centred on it
        }
    }
}
