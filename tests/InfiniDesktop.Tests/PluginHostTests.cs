using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Plugins;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class PluginSceneTests
    {
        private static CanvasItem AddPlugin(CanvasScene s, double x, double y, double w, double h)
        {
            var item = new CanvasItem();
            s.AddPlugin(item, x, y, w, h);
            return item;
        }

        [Fact]
        public void A_big_plugin_is_found_even_when_its_top_left_is_far_outside_the_view()
        {
            // The spatial grid only reaches a small footprint up/left of the view; big items live in their own list.
            var s = new CanvasScene();
            var item = AddPlugin(s, 1000, 1000, 900, 600);
            var hits = new List<CanvasItem>();
            s.Query(new CanvasRect(1800, 1500, 100, 100), hits);
            Assert.Contains(item, hits);
            Assert.Same(item, s.HitTest(1850, 1550));
            Assert.Equal(new CanvasRect(1000, 1000, 900, 600), item.Bounds);
        }

        [Fact]
        public void Resize_and_remove_keep_the_index_right()
        {
            var s = new CanvasScene();
            var item = AddPlugin(s, 1000, 1000, 400, 300);
            s.Resize(item, 100, 100);
            Assert.Null(s.HitTest(1300, 1250));
            Assert.Same(item, s.HitTest(1050, 1050));
            s.Resize(item, 800, 800);
            Assert.Same(item, s.HitTest(1700, 1700));
            s.Remove(item);
            Assert.Null(s.HitTest(1050, 1050));
            Assert.Null(item.Owner);
        }

        [Fact]
        public void Plugins_join_zones_by_their_top_left()
        {
            var s = new CanvasScene();
            var zones = new ZoneSet();
            zones.Load(new[] { new Zone { X = 900, Y = 900, Width = 300, Height = 300 } });
            var inside = AddPlugin(s, 950, 950, 1000, 1000);  // top-left in the zone, body far outside
            var outside = AddPlugin(s, 500, 500, 800, 800);   // body covers the zone, top-left outside
            zones.UpdateMembership(s.Items);
            Assert.NotNull(inside.Zone);
            Assert.Null(outside.Zone);
        }

        [Fact]
        public void The_frame_parts_are_hit_only_while_the_frame_shows()
        {
            var r = new CanvasRect(100, 100, 300, 200);
            Assert.Equal(PluginPart.Content, PluginChrome.HitTest(r, 110, 105, chrome: false));
            Assert.Equal(PluginPart.Bar, PluginChrome.HitTest(r, 110, 105, chrome: true));
            var close = PluginChrome.CloseButton(r);
            Assert.Equal(PluginPart.CloseButton, PluginChrome.HitTest(r, close.X + 2, close.Y + 2, chrome: true));
            var pin = PluginChrome.PinButton(r);
            Assert.Equal(PluginPart.PinButton, PluginChrome.HitTest(r, pin.X + 2, pin.Y + 2, chrome: true));
            Assert.Equal(PluginPart.ResizeGrip, PluginChrome.HitTest(r, 398, 298, chrome: true));
            Assert.Equal(PluginPart.None, PluginChrome.HitTest(r, 50, 50, chrome: true));
        }
    }

    public class DisplayListSanitizerTests
    {
        [Fact]
        public void Non_finite_ops_are_dropped_and_the_rest_clamped()
        {
            var ops = new List<InfiniDesktop.PluginSdk.DrawOp>
            {
                InfiniDesktop.PluginSdk.DrawOp.Label("x", 0, 0, 10, 10, float.NaN, 0xFFFFFFFF),          // NaN font: dropped
                InfiniDesktop.PluginSdk.DrawOp.Rect(float.PositiveInfinity, 0, 1, 1, 0xFFFFFFFF),         // dropped
                InfiniDesktop.PluginSdk.DrawOp.Rect(-5e9f, 3e9f, -10, 7e9f, 0xFFFFFFFF),                  // clamped
                InfiniDesktop.PluginSdk.DrawOp.Line(10, 10, 0, 0, 0xFFFFFFFF, 1e9f),                      // negative direction kept, thickness clamped
                new InfiniDesktop.PluginSdk.DrawOp { Kind = (InfiniDesktop.PluginSdk.DrawKind)99 },       // unknown kind: dropped
                null,
                InfiniDesktop.PluginSdk.DrawOp.Label(new string('a', 50000), 0, 0, 10, 10, 500, 0xFFFFFFFF),
            };
            var safe = DisplayListSanitizer.Sanitize(ops);
            Assert.Equal(3, safe.Count);
            Assert.Equal(-DisplayListSanitizer.MaxCoord, safe[0].X);
            Assert.Equal(0, safe[0].W);
            Assert.Equal(DisplayListSanitizer.MaxCoord, safe[0].H);
            Assert.Equal(-10, safe[1].W);
            Assert.Equal(DisplayListSanitizer.MaxThickness, safe[1].Thickness);
            Assert.Equal(DisplayListSanitizer.MaxTextChars, safe[2].Text.Length);
            Assert.Equal(DisplayListSanitizer.MaxFont, safe[2].FontSize);
            Assert.Empty(DisplayListSanitizer.Sanitize(null));
        }

        [Fact]
        public void Each_loaded_copy_of_an_instance_gets_its_own_runtime_id()
        {
            var a = new HostedInstance { SavedId = "saved" };
            var b = new HostedInstance { SavedId = "saved" };
            Assert.NotEqual(a.Id, b.Id);
        }
    }

    public sealed class PluginManifestTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        private readonly string _savedTrust = PluginTrust.FilePath;

        public PluginManifestTests()
        {
            Directory.CreateDirectory(_root);
            PluginTrust.FilePath = Path.Combine(_root, "approved.json");
        }

        public void Dispose()
        {
            PluginTrust.FilePath = _savedTrust;
            try { Directory.Delete(_root, true); } catch { }
        }

        private string MakePlugin(string root, string folder, string json, bool withExe = true)
        {
            string dir = Path.Combine(root, folder);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "plugin.json"), json);
            if (withExe) File.WriteAllText(Path.Combine(dir, "p.exe"), "not really an exe: " + folder);
            return dir;
        }

        [Fact]
        public void A_valid_manifest_loads_with_defaults_filled_in()
        {
            var dir = MakePlugin(_root, "a", "{\"id\":\"x.a\",\"executable\":\"p.exe\",\"fileTypes\":[\".txt\"]}");
            var m = PluginManifest.Load(dir);
            Assert.Equal("x.a", m.Id);
            Assert.Equal("x.a", m.Name);                  // no name: the id
            Assert.True(m.DefaultWidth >= PluginLimits.MinSize);
            Assert.True(m.Opens(@"C:\notes\todo.TXT"));
            Assert.False(m.Opens(@"C:\notes\photo.png"));
        }

        [Fact]
        public void Unusable_manifests_are_skipped()
        {
            Assert.Null(PluginManifest.Load(MakePlugin(_root, "noid", "{\"executable\":\"p.exe\"}")));
            Assert.Null(PluginManifest.Load(MakePlugin(_root, "noexe", "{\"id\":\"x\",\"executable\":\"p.exe\"}", withExe: false)));
            Assert.Null(PluginManifest.Load(MakePlugin(_root, "escape", "{\"id\":\"x\",\"executable\":\"..\\\\evil.exe\"}")));
            Assert.Null(PluginManifest.Load(MakePlugin(_root, "absolute", "{\"id\":\"x\",\"executable\":\"C:\\\\Windows\\\\notepad.exe\"}")));
            Assert.Null(PluginManifest.Load(MakePlugin(_root, "broken", "{ not json")));
        }

        [Fact]
        public void A_per_user_plugin_overrides_a_bundled_one_with_the_same_id()
        {
            string bundled = Path.Combine(_root, "bundled"), user = Path.Combine(_root, "user");
            MakePlugin(bundled, "v", "{\"id\":\"x.v\",\"name\":\"Bundled\",\"executable\":\"p.exe\"}");
            MakePlugin(user, "v", "{\"id\":\"X.V\",\"name\":\"Mine\",\"executable\":\"p.exe\"}");
            var all = PluginManifest.Discover(new[] { bundled, user, Path.Combine(_root, "missing") });
            Assert.Single(all);
            Assert.Equal("Mine", all[0].Name);
        }

        [Fact]
        public void Approval_is_remembered_and_tied_to_the_executable()
        {
            var dir = MakePlugin(_root, "t", "{\"id\":\"x.t\",\"executable\":\"p.exe\"}");
            var m = PluginManifest.Load(dir);
            var trust = new PluginTrust { Ask = _ => true };
            Assert.False(trust.IsApproved(m));
            Assert.True(trust.Confirm(m));
            Assert.True(new PluginTrust().IsApproved(m)); // saved

            File.WriteAllText(m.ExecutablePath, "a different executable now");
            File.SetLastWriteTimeUtc(m.ExecutablePath, DateTime.UtcNow.AddMinutes(1));
            Assert.False(new PluginTrust().IsApproved(m)); // changed exe: ask again
        }

        [Fact]
        public void A_no_is_remembered_for_the_run_only()
        {
            var m = PluginManifest.Load(MakePlugin(_root, "n", "{\"id\":\"x.n\",\"executable\":\"p.exe\"}"));
            var trust = new PluginTrust { Ask = _ => false };
            Assert.False(trust.Confirm(m));
            Assert.True(trust.WasDeclined(m));
            Assert.False(new PluginTrust().WasDeclined(m));
        }
    }

    public sealed class PluginPersistenceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        public PluginPersistenceTests() => Directory.CreateDirectory(_dir);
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
        public void Plugin_instances_round_trip_through_the_layout_file()
        {
            var records = new List<PluginRecord>
            {
                new PluginRecord { Id = "a1", PluginId = "x.viewer", X = 10, Y = 20, Width = 300, Height = 200, State = "C:\\pic.png" },
                new PluginRecord { Id = "b2", PluginId = "x.text", X = 5, Y = 6, Width = 380, Height = 300, Pinned = true },
            };
            FolderLayoutStore.Save(_dir, new FolderLayout { Plugins = records });
            var back = FolderLayoutStore.Load(_dir).Plugins;
            Assert.Equal(2, back.Count);
            Assert.Equal("C:\\pic.png", back[0].State);
            Assert.True(back[1].Pinned);
            Assert.Null(back[1].State);
            Assert.DoesNotContain("Plugins", File.ReadAllText(FolderLayoutStore.PathFor(SaveEmpty())));
        }

        [Fact]
        public void A_layout_saved_with_a_byte_order_mark_still_loads()
        {
            // Notepad and PowerShell write UTF-8 with a BOM; the JSON reader rejects it unless it's stripped.
            FolderLayoutStore.Save(_dir, new FolderLayout { CameraX = 123, Plugins = new List<PluginRecord> { new PluginRecord { Id = "a", PluginId = "x" } } });
            string path = FolderLayoutStore.PathFor(_dir);
            File.SetAttributes(path, FileAttributes.Normal);
            var bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(bytes).ToArray());
            var back = FolderLayoutStore.Load(_dir);
            Assert.Equal(123, back.CameraX);
            Assert.Single(back.Plugins);
        }

        private string SaveEmpty()
        {
            string d = Path.Combine(_dir, "empty");
            Directory.CreateDirectory(d);
            FolderLayoutStore.Save(d, new FolderLayout());
            return d;
        }
    }
}
