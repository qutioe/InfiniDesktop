using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using InfiniDesktop.Native;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 44: any monitor's canvas off (one stays), our taskbar per monitor, buttons on Windows' taskbar.</summary>
    public sealed class Phase44Tests
    {
        private static MonitorInfo Monitor(string name, bool primary = false) => new MonitorInfo { Name = name, Primary = primary };

        private static string[] On(IList<MonitorInfo> monitors, params string[] off) =>
            AppController.WithCanvas(monitors, m => off.Contains(m.Name)).Select(m => m.Name).ToArray();

        [Fact]
        public void The_main_monitor_can_be_off_like_any_other()
        {
            var all = new[] { Monitor("A", true), Monitor("B"), Monitor("C") };
            Assert.Equal(new[] { "A", "B", "C" }, On(all));
            Assert.Equal(new[] { "B" }, On(all, "A", "C"));
        }

        [Fact]
        public void One_canvas_always_stays()
        {
            var all = new[] { Monitor("B"), Monitor("A", true) };
            Assert.Equal(new[] { "A" }, On(all, "A", "B"));                       // all off by hand in the file: the main one
            Assert.Equal(new[] { "A" }, On(new[] { Monitor("A", true) }, "A"));  // the only one that was on is unplugged
            Assert.Equal(new[] { "B" }, On(new[] { Monitor("B") }, "B"));        // no main monitor reported
            Assert.Empty(On(new MonitorInfo[0], "A"));
        }

        private static AppSettings Read(string json)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                return ((AppSettings)new DataContractJsonSerializer(typeof(AppSettings)).ReadObject(ms)).Sanitized();
        }

        [Fact]
        public void With_Windows_buttons_the_main_monitor_leaves_our_taskbar_to_the_others()
        {
            var s = Read("{\"TaskbarPosition\":\"Left\"}");
            var other = new MonitorRecord { Monitor = "B" };
            Assert.Equal(TaskbarSide.Off, s.TaskbarSideOn(null, otherCanvas: true));
            Assert.Equal(TaskbarSide.Left, s.TaskbarSideOn(other, otherCanvas: true));
            Assert.Equal(TaskbarSide.Left, s.TaskbarSideOn(null, otherCanvas: false)); // nowhere else to have it
            s.TaskbarButtonMode = TaskbarButtonMode.Off;
            Assert.Equal(TaskbarSide.Left, s.TaskbarSideOn(null, otherCanvas: true));
        }

        [Fact]
        public void Each_monitor_keeps_the_edge_chosen_for_it()
        {
            var s = new AppSettings();
            var other = new MonitorRecord { Monitor = "B" };
            s.SetTaskbarSideOn(null, true, TaskbarSide.Right);
            s.SetTaskbarSideOn(other, true, TaskbarSide.Off);
            Assert.Equal(TaskbarSide.Right, s.TaskbarSideOn(null, true));
            Assert.Equal(TaskbarSide.Off, s.TaskbarSideOn(other, true));
            Assert.Equal(TaskbarSide.Bottom, s.TaskbarSideOn(new MonitorRecord { Monitor = "C" }, true)); // a new one: the default
        }

        [Fact]
        public void With_one_canvas_the_choice_shows_at_once_and_is_the_default()
        {
            var s = new AppSettings();
            s.SetTaskbarSideOn(null, false, TaskbarSide.Left);
            Assert.Equal(TaskbarSide.Left, s.TaskbarSideOn(null, false));
            Assert.Equal(TaskbarSide.Left, s.TaskbarSideOn(new MonitorRecord(), true));
            s.MainTaskbarPosition = "Right"; // chosen earlier, with two
            s.SetTaskbarSideOn(null, false, TaskbarSide.Bottom);
            Assert.Equal(TaskbarSide.Bottom, s.TaskbarSideOn(null, false));
        }

        [Fact]
        public void Old_or_odd_settings_files_get_the_defaults()
        {
            var s = Read("{}");
            Assert.Equal(TaskbarButtonMode.Shown, s.TaskbarButtonMode);
            Assert.True(s.TaskbarButtonsUncover);
            Assert.Null(s.MainTaskbarPosition);
            s = Read("{\"TaskbarButtons\":\"7\",\"MainTaskbarPosition\":\"up\",\"TaskbarButtonsUncover\":false}");
            Assert.Equal(TaskbarButtonMode.Shown, s.TaskbarButtonMode);
            Assert.Null(s.MainTaskbarPosition);
            Assert.False(s.TaskbarButtonsUncover);
            var r = new MonitorRecord { Monitor = "B", TaskbarPosition = "9" };
            r.Sanitize();
            Assert.Null(r.TaskbarPosition);
        }

        [Fact]
        public void A_picture_keeps_the_windows_shape_within_what_Windows_asked_for()
        {
            Assert.Equal((200, 100), CanvasRenderer.PictureSize(400, 200, 200, 120));
            Assert.Equal((60, 120), CanvasRenderer.PictureSize(400, 800, 200, 120));
            Assert.Equal((90, 40), CanvasRenderer.PictureSize(90, 40, 200, 120)); // never enlarged
            Assert.Equal((200, 1), CanvasRenderer.PictureSize(100000, 1, 200, 120));
        }

        [Fact]
        public void A_group_id_is_one_Windows_takes()
        {
            Assert.Equal("InfiniDesktop.Canvas.DESKPC_infinidesktop.clock", TaskbarButton.GroupId("DESKPC/infinidesktop.clock"));
            Assert.Equal(128, TaskbarButton.GroupId(new string('x', 500)).Length);
        }

        [Fact]
        public void A_windows_place_on_screen_uses_that_monitors_scale_and_stays_on_it()
        {
            var host = new RECT { Left = 3840, Top = 0, Right = 5760, Bottom = 1080 };
            Assert.Equal(new RECT { Left = 3990, Top = 75, Right = 4290, Bottom = 375 }, AppController.OnScreen(host, 100, 50, 200, 200, 1.5));
            var cut = AppController.OnScreen(host, -100, -100, 5000, 5000, 2);
            Assert.Equal(host, cut);
        }
    }
}
