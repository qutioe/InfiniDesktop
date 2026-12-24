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
    /// <summary>Phase 36 (#85): plugin windows (title bars, minimize, maximize), the window strip and lists, and its settings.</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class Phase36Tests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public Phase36Tests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private static HostedInstance Window(CanvasScene scene, double x, double y, double w, double h, bool titleBar)
        {
            var inst = new HostedInstance { PluginId = "test", Manifest = new PluginManifest { Id = "test", Name = "Test", TitleBar = titleBar } };
            var item = new CanvasItem { Payload = inst };
            scene.AddPlugin(item, x, y, w, h + inst.Top);
            inst.Item = item;
            return inst;
        }

        // ───────── Title bars ─────────

        [Fact]
        public void A_title_bar_sits_above_the_content_and_the_plugin_still_gets_its_size()
        {
            var scene = new CanvasScene();
            var inst = Window(scene, 1000, 1000, 400, 300, titleBar: true);
            Assert.True(inst.ShowsTitleBar);
            Assert.Equal(400, inst.Width);
            Assert.Equal(300, inst.Height);                               // what the plugin draws into
            Assert.Equal(300 + PluginChrome.TitleHeight, inst.FrameHeight); // the window on the canvas
            Assert.Equal(new CanvasRect(1000, 1000 + PluginChrome.TitleHeight, 400, 300), PluginChrome.Content(inst.Item.Bounds, inst.Top));

            var widget = Window(scene, 2000, 2000, 200, 100, titleBar: false);
            Assert.Equal(0, widget.Top);
            Assert.Equal(100, widget.Height);

            widget.TitleBarChoice = true; // the user's choice wins over the plugin's
            Assert.True(widget.ShowsTitleBar);
            inst.TitleBarChoice = false;
            Assert.False(inst.ShowsTitleBar);
        }

        [Fact]
        public void A_title_bars_buttons_are_always_there_and_the_hover_frames_only_on_hover()
        {
            var frame = new CanvasRect(0, 0, 400, 328);
            double y = PluginChrome.TitleHeight / 2;
            var close = PluginChrome.CloseButton(frame, true);
            var max = PluginChrome.MaximizeButton(frame, true);
            var min = PluginChrome.MinimizeButton(frame, true);
            Assert.Equal(PluginPart.CloseButton, PluginChrome.HitTest(frame, close.X + 5, y, chrome: false, titleBar: true));
            Assert.Equal(PluginPart.MaximizeButton, PluginChrome.HitTest(frame, max.X + 5, y, chrome: false, titleBar: true));
            Assert.Equal(PluginPart.MinimizeButton, PluginChrome.HitTest(frame, min.X + 5, y, chrome: false, titleBar: true));
            Assert.Equal(PluginPart.Bar, PluginChrome.HitTest(frame, 40, y, chrome: false, titleBar: true));
            Assert.Equal(PluginPart.Content, PluginChrome.HitTest(frame, 200, 200, chrome: false, titleBar: true));
            Assert.Equal(PluginPart.Content, PluginChrome.HitTest(frame, 398, 326, chrome: false, titleBar: true)); // the grip: hover only
            Assert.Equal(PluginPart.ResizeGrip, PluginChrome.HitTest(frame, 398, 326, chrome: true, titleBar: true));

            // Without a title bar: nothing but content at rest; the slim bar's buttons on hover.
            Assert.Equal(PluginPart.Content, PluginChrome.HitTest(frame, PluginChrome.CloseButton(frame).X + 5, 8, chrome: false));
            Assert.Equal(PluginPart.CloseButton, PluginChrome.HitTest(frame, PluginChrome.CloseButton(frame).X + 5, 8, chrome: true));
            Assert.Equal(PluginPart.MinimizeButton, PluginChrome.HitTest(frame, PluginChrome.MinimizeButton(frame).X + 5, 8, chrome: true));

            // Buttons don't overlap.
            var buttons = new[] { close, max, min, PluginChrome.PinButton(frame, true) };
            for (int i = 0; i < buttons.Length; i++)
                for (int j = i + 1; j < buttons.Length; j++) Assert.False(buttons[i].Intersects(buttons[j]));
        }

        // ───────── Minimized ─────────

        [Fact]
        public void A_minimized_window_is_an_icon_but_keeps_its_size_for_the_plugin()
        {
            var scene = new CanvasScene();
            var inst = Window(scene, 1000, 1000, 400, 300, titleBar: true);
            (inst.NormalW, inst.NormalH) = (inst.Width, inst.Height);
            inst.Minimized = true;
            scene.Resize(inst.Item, PluginChrome.IconTileWidth, PluginChrome.IconTileHeight);
            Assert.Equal(0, inst.Top);              // no title bar on the icon
            Assert.Equal(400, inst.Width);          // the plugin isn't told to shrink
            Assert.Equal(300, inst.Height);
            Assert.Equal(PluginPart.Icon, PluginChrome.HitTest(inst.Item.Bounds, 1010, 1010, chrome: true, titleBar: true, minimized: true));
        }

        // ───────── Saved with the desktop ─────────

        [Fact]
        public void A_windows_title_bar_choice_and_state_are_saved_with_its_desktop()
        {
            var source = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            source.Start();
            source.PluginsChanged(new[]
            {
                new PluginRecord { Id = "a", PluginId = "p", X = 10, Y = 20, Width = 400, Height = 300, TitleBar = false, Title = "report.pdf",
                                   Maximized = true, RestoreX = 1, RestoreY = 2, RestoreW = 300, RestoreH = 200 },
                new PluginRecord { Id = "b", PluginId = "p", X = 50, Y = 60, Width = 500, Height = 350, Minimized = true },
            });
            source.Dispose();

            var again = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            again.Start();
            var a = again.SavedPlugins.Single(r => r.Id == "a");
            Assert.False(a.TitleBar);
            Assert.Equal("report.pdf", a.Title);
            Assert.True(a.Maximized);
            Assert.Equal((1.0, 2.0, 300.0, 200.0), (a.RestoreX, a.RestoreY, a.RestoreW, a.RestoreH));
            var b = again.SavedPlugins.Single(r => r.Id == "b");
            Assert.True(b.Minimized);
            Assert.Null(b.TitleBar); // never chosen: the plugin decides
            Assert.Equal((500.0, 350.0), (b.Width, b.Height));
            again.Dispose();
        }

        [Fact]
        public void A_plugin_says_in_its_manifest_whether_its_windows_have_a_title_bar()
        {
            string dir = Path.Combine(_dir, "plugin");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "p.exe"), "");
            File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"x\",\"executable\":\"p.exe\",\"titleBar\":true}");
            Assert.True(PluginManifest.Load(dir).TitleBar);
            File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"x\",\"executable\":\"p.exe\"}");
            Assert.False(PluginManifest.Load(dir).TitleBar); // a widget, as before
        }

        [Fact]
        public void Phase38_a_plugin_asks_for_the_right_button_in_its_manifest()
        {
            string dir = Path.Combine(_dir, "plugin38");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "p.exe"), "");
            File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"x\",\"executable\":\"p.exe\",\"rightClick\":true}");
            Assert.True(PluginManifest.Load(dir).RightClick);
            File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"x\",\"executable\":\"p.exe\"}");
            Assert.False(PluginManifest.Load(dir).RightClick); // the window menu, as before
        }

        [Fact]
        public void The_window_list_index_reads_back_what_it_wrote()
        {
            var file = new AppController.WindowIndexFile();
            file.Desktops[@"C:\Users\me\Desktop"] = new List<AppController.IndexedWindow> { new AppController.IndexedWindow { Id = "a", PluginId = "p", Title = "t", X = 5, Y = 6, Width = 7, Height = 8 } };
            var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
            byte[] bytes;
            using (var ms = new MemoryStream()) { new DataContractJsonSerializer(typeof(AppController.WindowIndexFile), settings).WriteObject(ms, file); bytes = ms.ToArray(); }
            Assert.Contains("\"C:\\\\Users\\\\me\\\\Desktop\":", Encoding.UTF8.GetString(bytes)); // readable: desktops as keys
            using (var ms = new MemoryStream(bytes))
            {
                var back = (AppController.WindowIndexFile)new DataContractJsonSerializer(typeof(AppController.WindowIndexFile), settings).ReadObject(ms);
                var w = back.Desktops[@"C:\Users\me\Desktop"].Single();
                Assert.Equal(("a", "p", "t", 7.0), (w.Id, w.PluginId, w.Title, w.Width));
            }
        }

        // ───────── The strip ─────────

        [Fact]
        public void The_strips_chips_fit_the_view_and_are_found_under_the_pointer()
        {
            var (strip, chips) = WindowStrip.Layout(3, 1920, 1080, 1);
            Assert.Equal(1080 - WindowStrip.Height, strip.Y);
            Assert.Equal(3, chips.Count);
            Assert.True(chips.All(c => c.X >= 0 && c.Right <= 1920 && c.Y >= strip.Y && c.Bottom <= 1080));
            Assert.Equal(1, WindowStrip.ChipAt(3, 1920, 1080, 1, chips[1].X + 5, chips[1].Y + 5));
            Assert.Equal(-1, WindowStrip.ChipAt(3, 1920, 1080, 1, 2, 1075));     // on the strip, between chips
            Assert.Null(WindowStrip.ChipAt(3, 1920, 1080, 1, 500, 500));          // not on it
            Assert.Null(WindowStrip.ChipAt(3, 1920, 1080, 0, chips[1].X + 5, chips[1].Y + 5)); // down: nothing there

            // Many windows on a narrow screen: as many as fit (the last one shown stands for the rest).
            var (_, many) = WindowStrip.Layout(60, 800, 600, 1);
            Assert.InRange(many.Count, 1, 59);
            Assert.True(many.Last().Right <= 800);
        }

        [Fact]
        public void The_strip_slides_up_and_down()
        {
            Assert.Equal(0, WindowStrip.Progress(0, showing: true));
            Assert.Equal(1, WindowStrip.Progress(WindowStrip.SlideMs * 2, showing: true));
            Assert.Equal(1, WindowStrip.Progress(0, showing: false));
            Assert.Equal(0, WindowStrip.Progress(WindowStrip.SlideMs, showing: false));
            Assert.InRange(WindowStrip.Progress(WindowStrip.SlideMs / 2.0, showing: true), 0.5, 0.95); // eased: fast start
        }

        // ───────── Settings ─────────

        [Fact]
        public void New_settings_are_on_when_an_older_file_doesnt_have_them()
        {
            var s = (AppSettings)new DataContractJsonSerializer(typeof(AppSettings)).ReadObject(new MemoryStream(Encoding.UTF8.GetBytes("{\"ShowDotFiles\":true}")));
            Assert.True(s.WindowStrip);
            Assert.True(s.CopyChangesOnly);
            Assert.True(s.PauseWhenCovered);
        }
    }
}
