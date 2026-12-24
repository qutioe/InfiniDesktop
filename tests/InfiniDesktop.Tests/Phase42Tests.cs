using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using InfiniDesktop.Surface;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 42: the control panel's new settings and the hints' texts.</summary>
    public sealed class Phase42Tests
    {
        [Fact]
        public void New_settings_have_their_defaults_when_missing_and_stay_in_range()
        {
            var ser = new DataContractJsonSerializer(typeof(AppSettings));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("{}")))
            {
                var s = ((AppSettings)ser.ReadObject(ms)).Sanitized();
                Assert.Equal(AppSettings.DefaultSurfaceCornerRadius, s.SurfaceCornerRadius);
                Assert.True(s.NoticeWhenWindowClosed);
                Assert.True(s.ShowHints); // on for everyone until turned off
                Assert.False(s.OutlineActiveWindow); // Phase 43: the blue title bar is enough
            }
            Assert.Equal(AppSettings.MaxSurfaceCornerRadius, new AppSettings { SurfaceCornerRadius = 99 }.Sanitized().SurfaceCornerRadius);
            Assert.Equal(0, new AppSettings { SurfaceCornerRadius = -3 }.Sanitized().SurfaceCornerRadius);
            Assert.Equal(AppSettings.DefaultSurfaceCornerRadius, new AppSettings { SurfaceCornerRadius = double.NaN }.Sanitized().SurfaceCornerRadius);
        }

        [Fact]
        public void Every_hint_has_a_title_and_lines()
        {
            var all = new[]
            {
                HintTexts.Blank(), HintTexts.FisheyeBorder(), HintTexts.File("a.txt"), HintTexts.Folder("Projects"), HintTexts.Note(),
                HintTexts.Launcher("Clock"), HintTexts.VirtualDesktop("New files"), HintTexts.Missing("gone.txt"), HintTexts.ShellIcon("Recycle Bin"),
                HintTexts.WindowContent("Clock", false, false), HintTexts.WindowContent("Clock", true, true), HintTexts.WindowBar("Clock"),
                HintTexts.WindowButton("Clock", "close it"), HintTexts.WindowGrip("Clock"), HintTexts.MinimizedWindow("Clock"),
                HintTexts.Taskbar(), HintTexts.Breadcrumb(), HintTexts.PortalBar("X"), HintTexts.PortalContent("X", true), HintTexts.PortalContent("X", false),
                HintTexts.PortalGrip(), HintTexts.PortalButton("close"), HintTexts.ZoneCollapse(), HintTexts.ZoneBundle(), HintTexts.Well(),
                HintTexts.EditZones(), HintTexts.CornerMap(), HintTexts.SurfaceMap(), HintTexts.SurfacePanel("Win+Alt+Space"), HintTexts.SurfacePanel(null),
            };
            foreach (var h in all)
            {
                Assert.False(string.IsNullOrWhiteSpace(h.Title));
                Assert.NotEmpty(h.Lines);
                Assert.All(h.Lines, l => { Assert.False(string.IsNullOrWhiteSpace(l.how)); Assert.False(string.IsNullOrWhiteSpace(l.what)); });
            }
            Assert.StartsWith("File: a.txt", HintTexts.File("a.txt").Title);
            Assert.EndsWith("…", HintTexts.File(new string('x', 80)).Title); // long names are cut
        }

        [Fact]
        public void A_hint_changes_its_key_when_lines_are_added()
        {
            var h = HintTexts.File("a.txt");
            string before = h.Key;
            HintTexts.AddSelectionKeys(h, 3);
            Assert.NotEqual(before, h.Key);
            Assert.Contains("3 selected", h.Key);
            Assert.Equal(HintTexts.Blank().Key, HintTexts.Blank().Key);
        }

        [Fact]
        public void The_keyboard_line_says_how_to_take_it_back()
        {
            var h = HintTexts.Blank();
            HintTexts.AddKeyboardOwner(h, "Clock", allKeys: false);
            Assert.Contains("Esc", h.Lines.Last().what);
            var all = HintTexts.Blank();
            HintTexts.AddKeyboardOwner(all, "Terminal", allKeys: true);
            Assert.DoesNotContain("Esc", all.Lines.Last().what); // Esc goes to such a plugin
        }
    }
}
