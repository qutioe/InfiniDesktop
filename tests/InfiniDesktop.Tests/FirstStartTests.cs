using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using Microsoft.Win32;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>0.5: the Public Desktop's icons, the first start's card, the diagnostics text, and removing InfiniDesktop's traces.</summary>
    [Collection("folder view store")]
    public class FirstStartTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniFirst." + Guid.NewGuid().ToString("N").Substring(0, 8));
        private readonly string _own, _public;
        private bool _shown = true;

        public FirstStartTests()
        {
            Directory.CreateDirectory(_own = Path.Combine(_dir, "own"));
            Directory.CreateDirectory(_public = Path.Combine(_dir, "public"));
            File.WriteAllText(Path.Combine(_own, "app.lnk"), "mine");
            File.WriteAllText(Path.Combine(_public, "app.lnk"), "everyone's");
            File.WriteAllText(Path.Combine(_public, "tool.lnk"), "everyone's");
            File.WriteAllText(Path.Combine(_public, "desktop.ini"), "");
            File.SetAttributes(Path.Combine(_public, "desktop.ini"), FileAttributes.Hidden | FileAttributes.System);
            FolderCanvasSource.PublicFolderFor = f => _shown && string.Equals(f, _own, StringComparison.OrdinalIgnoreCase) ? _public : null;
        }

        public void Dispose()
        {
            FolderCanvasSource.PublicFolderFor = _ => null;
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }

        private static bool PumpUntil(Func<bool> done, int ms = 5000)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (!done() && DateTime.UtcNow < until)
            {
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
                timer.Tick += (s, e) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            return done();
        }

        private FolderCanvasSource Open(CanvasScene scene, string folder = null)
        {
            var s = new FolderCanvasSource(folder ?? _own, scene, Dispatcher.CurrentDispatcher);
            s.Start();
            return s;
        }

        [Fact]
        public void The_desktop_shows_both_folders_even_the_same_name_twice()
        {
            var scene = new CanvasScene();
            using (Open(scene))
                Assert.Equal(new[] { Path.Combine(_own, "app.lnk"), Path.Combine(_public, "app.lnk"), Path.Combine(_public, "tool.lnk") }, scene.Items.Select(i => i.Path).OrderBy(p => p));
            Assert.All(scene.Items, i => Assert.DoesNotContain(":", i.Label)); // no key shows
            var other = new CanvasScene();
            using (Open(other, _dir)) Assert.DoesNotContain(other.Items, i => i.Path.EndsWith(".lnk")); // only on the Desktop
        }

        [Fact]
        public void Each_keeps_its_own_place_also_while_they_are_not_shown()
        {
            CanvasItem Of(CanvasScene s, string folder) => s.Items.Single(i => i.Path == Path.Combine(folder, "app.lnk"));
            var scene = new CanvasScene();
            using (var source = Open(scene))
            {
                scene.MoveTo(Of(scene, _own), 900, 700); source.ItemMoved(Of(scene, _own));
                scene.MoveTo(Of(scene, _public), 1500, 1100); source.ItemMoved(Of(scene, _public));
                _shown = false;
                source.Reconcile();
                Assert.Single(scene.Items);
                source.SaveNow();
            }
            _shown = true;
            var again = new CanvasScene();
            using (Open(again))
            {
                Assert.Equal((900.0, 700.0), (Of(again, _own).X, Of(again, _own).Y));
                Assert.Equal((1500.0, 1100.0), (Of(again, _public).X, Of(again, _public).Y));
            }
        }

        [Fact]
        public void New_renamed_and_removed_ones_are_followed()
        {
            var scene = new CanvasScene();
            using (var source = Open(scene))
            {
                var tool = scene.Items.Single(i => i.Path.EndsWith("tool.lnk"));
                scene.MoveTo(tool, 1300, 900); source.ItemMoved(tool);
                File.Move(Path.Combine(_public, "tool.lnk"), Path.Combine(_public, "tool 2.lnk"));
                string renamed = Path.Combine(_public, "tool 2.lnk");
                Assert.True(PumpUntil(() => scene.Items.Any(i => i.Path == renamed)));
                var now = scene.Items.Single(i => i.Path == renamed);
                Assert.Equal((1300.0, 900.0), (now.X, now.Y));
                File.WriteAllText(Path.Combine(_public, "installed.lnk"), "");
                Assert.True(PumpUntil(() => scene.Items.Any(i => i.Path == Path.Combine(_public, "installed.lnk"))));
                File.Delete(renamed);
                Assert.True(PumpUntil(() => scene.Items.All(i => i.Path != renamed)));
            }
        }

        [Fact]
        public void The_desktop_opens_without_a_public_one()
        {
            Directory.Delete(_public, true);
            var scene = new CanvasScene();
            using (Open(scene)) Assert.Single(scene.Items);
        }

        // ───────────────────────── Diagnostics ─────────────────────────

        [Theory]
        [InlineData(@"Opening C:\Users\pat\Tax 2026 (final).pdf failed: access denied", @"Opening C:\… access denied", false)]
        [InlineData(@"C:\Users\pat\it's mine.txt", @"C:\…", true)]
        [InlineData(@"on \\nas\Photos\2024", @"on \\…", true)]
        [InlineData(@"Plugin D:\Apps\Infini\plugins\Vnc\Vnc.exe started", @"Plugin <app>\plugins\Vnc\Vnc.exe started", true)]
        [InlineData(@"read C:\Users\pat\AppData\Local\InfiniDesktop\settings.json", @"read <data>\settings.json", true)]
        [InlineData(@"D:\Apps\Infini\x to D:\Apps\Infinite\y", @"<app>\x to D:\…", true)]
        [InlineData("Well 'Letters' couldn't open 'Mum & Dad'.", "Well '…' couldn't open '…'.", true)]
        [InlineData("Added to “Divorce”", "Added to “…”", true)]
        [InlineData("agent 192.168.1.20:5900 on PATS-PC, build 10.0.26200.1", "agent <address>:5900 on <name>, build 10.0.26200.1", true)]
        [InlineData("Pat's canvas, compatible path", "<name>'s canvas, compatible path", true)]
        public void Diagnostics_leave_out_what_is_private(string line, string expected, bool exact)
        {
            string got = Diagnostics.Redact(line, @"D:\Apps\Infini\", @"C:\Users\pat\AppData\Local\InfiniDesktop", new[] { "pat", "PATS-PC", null, "" });
            if (exact) Assert.Equal(expected, got);
            else { Assert.DoesNotContain("Tax", got); Assert.DoesNotContain("final", got); Assert.EndsWith("access denied", got); }
        }

        [Fact]
        public void Diagnostics_have_the_facts_and_the_ends_of_a_long_log()
        {
            string text = Diagnostics.Report(new[] { ("Windows", "Windows 11") }, Enumerable.Range(1, 500).Select(i => "line " + i + "."), new string[0]);
            Assert.StartsWith("Windows: Windows 11", text);
            Assert.Contains("line 1.", text);
            Assert.Contains("line 500.", text);
            Assert.DoesNotContain("line 250.", text);
            Assert.Contains("… 405 lines …", text);
        }

        // ───────────────────────── Settings ─────────────────────────

        [Fact]
        public void A_first_start_shows_the_card_and_the_public_desktop_is_on_unless_turned_off()
        {
            var s = new AppSettings();
            Assert.False(s.ShowWelcome);
            s.StartInAWindow(new string[0]);
            Assert.True(s.ShowWelcome);
            string file = Path.Combine(_dir, "settings.json");
            File.WriteAllText(file, "{\"EdgeDotsNearest\":true}"); // from before
            var old = AppSettings.Read(file);
            Assert.True(old.ShowPublicDesktop);
            Assert.False(old.ShowWelcome);
            Assert.Equal("{\"EdgeDotsNearest\":true}", File.ReadAllText(file)); // only read
            File.WriteAllText(file, "{\"ShowPublicDesktop\":false}");
            Assert.False(AppSettings.Read(file).ShowPublicDesktop);
            Assert.Null(AppSettings.Read(Path.Combine(_dir, "none.json")));
        }

        // ───────────────────────── Removing its traces ─────────────────────────

        [Fact]
        public void Its_traces_are_found_and_removed_and_nothing_else()
        {
            string root = @"Software\InfiniDesktop.Tests." + Guid.NewGuid().ToString("N");
            string data = Path.Combine(_dir, "data"), sendTo = Path.Combine(_dir, "sendto");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(sendTo);
            File.WriteAllText(Path.Combine(data, "settings.json"), "{\"SendToMade\":[\"InfiniDesktop - Work.lnk\",\"gone.lnk\",\"..\\\\outside.lnk\"]}");
            foreach (string f in new[] { Path.Combine(sendTo, "InfiniDesktop - Work.lnk"), Path.Combine(sendTo, "Mail.lnk"), Path.Combine(_dir, "outside.lnk") }) File.WriteAllText(f, "");
            void Remove(string path) { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); }
            try
            {
                using (var user = Registry.CurrentUser.CreateSubKey(root))
                {
                    void Set(string key, string name, string value) { using (var k = user.CreateSubKey(key)) k.SetValue(name, value); }
                    const string run = @"Software\Microsoft\Windows\CurrentVersion\Run", classes = @"Software\Classes\";
                    Set(run, "InfiniDesktop", "x"); Set(run, "InfiniDesktop Agent", "x"); Set(run, "Other", "x");
                    Set(classes + ".infiniview", "", "InfiniDesktop.ViewLink"); Set(classes + @"InfiniDesktop.ViewLink\shell\open\command", "", "x"); Set(classes + ".txt", "", "txtfile");
                    var traces = new Traces { User = user, DataFolder = data, SendToFolder = sendTo, Recycle = files => { foreach (var f in files) Remove(f); return true; } };

                    Assert.Equal("starting when you sign in, opening .infiniview links, 1 shortcut in Send to", traces.InWindows());
                    Assert.True(traces.RemoveFromWindows());
                    Assert.Equal("", traces.InWindows());
                    using (var k = user.OpenSubKey(run)) Assert.Equal(new[] { "InfiniDesktop Agent", "Other" }, k.GetValueNames().OrderBy(n => n));
                    using (var k = user.OpenSubKey(@"Software\Classes")) Assert.Equal(new[] { ".txt" }, k.GetSubKeyNames());
                    Assert.Equal(new[] { "Mail.lnk" }, Directory.GetFiles(sendTo).Select(Path.GetFileName));
                    Assert.True(File.Exists(Path.Combine(_dir, "outside.lnk")));

                    Set(classes + ".infiniview", "", "SomeoneElse"); // the type was given to another program: left alone
                    Assert.True(traces.RemoveFromWindows());
                    using (var k = user.OpenSubKey(classes + ".infiniview")) Assert.NotNull(k);

                    Assert.True(traces.RemoveData());
                    Assert.False(Directory.Exists(data));
                    Assert.True(traces.RemoveData()); // nothing left: fine
                }
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(root, false); }
        }

        [Fact]
        public void Arrangements_are_found_in_whole_trees_and_only_those_files_go()
        {
            string deep = Path.Combine(_own, "a", "b"), flat = Path.Combine(_dir, "flat"), below = Path.Combine(flat, "below");
            foreach (string d in new[] { deep, below, Path.Combine(deep, FolderViewStore.DirectoryName) }) Directory.CreateDirectory(d);
            string layout = Path.Combine(deep, FolderLayoutStore.FileName), views = Path.Combine(deep, FolderViewStore.DirectoryName), one = Path.Combine(flat, FolderLayoutStore.FileName), not = Path.Combine(below, FolderLayoutStore.FileName);
            foreach (string f in new[] { layout, Path.Combine(views, "PC.json"), one, not, Path.Combine(deep, "my.infinidesktop.json"), Path.Combine(deep, "photo.jpg") }) File.WriteAllText(f, "");
            string aside = JsonFiles.KeepAside(one, "conflict", hidden: true);

            var found = Traces.Search(new[] { (_own, true), (flat, false), (Path.Combine(_dir, "missing"), true) }, CancellationToken.None);
            Assert.Equal(new[] { layout, views, one, aside }.OrderBy(f => f), found.OrderBy(f => f));

            var asked = new List<string>();
            var traces = new Traces { Recycle = f => { asked.AddRange(f); return true; } };
            Assert.True(traces.RemoveFiles(found.Concat(new[] { Path.Combine(deep, "photo.jpg"), Path.Combine(_dir, "gone", FolderLayoutStore.FileName) })));
            Assert.Equal(found, asked);
        }
    }
}
