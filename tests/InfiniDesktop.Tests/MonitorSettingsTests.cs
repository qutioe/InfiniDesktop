using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 14: window modes (#5) and the other monitors' views (#14/15), as saved in the settings.</summary>
    [Collection("settings file")]
    public sealed class MonitorSettingsTests : IDisposable
    {
        private readonly string _saved = AppSettings.PathOnDisk;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests-" + Guid.NewGuid().ToString("N"));

        public MonitorSettingsTests()
        {
            Directory.CreateDirectory(_dir);
            AppSettings.PathOnDisk = Path.Combine(_dir, "settings.json");
        }

        public void Dispose()
        {
            AppSettings.PathOnDisk = _saved;
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void Each_monitor_keeps_its_desktop_view_mode_and_window()
        {
            new AppSettings
            {
                WindowMode = "OnTop",
                WindowBounds = new[] { 10, 20, 1280, 800 },
                MonitorViews = new List<MonitorRecord>
                {
                    new MonitorRecord { Monitor = @"\\.\DISPLAY2", Desktop = @"C:\Work", CameraX = 100, CameraY = 200, DisplayMode = "Fisheye", WindowMode = "Window", WindowBorderless = true },
                },
            }.Save();
            var back = AppSettings.Load();
            Assert.Equal("OnTop", back.WindowMode);
            Assert.Equal(new[] { 10, 20, 1280, 800 }, back.WindowBounds);
            var m = Assert.Single(back.MonitorViews);
            Assert.Equal((@"C:\Work", 100.0, 200.0), (m.Desktop, m.CameraX.Value, m.CameraY.Value));
            Assert.Equal(("Fisheye", "Window", true), (m.DisplayMode, m.WindowMode, m.WindowBorderless));
        }

        [Fact]
        public void Nonsense_in_the_file_falls_back_to_the_defaults()
        {
            File.WriteAllText(AppSettings.PathOnDisk,
                "{\"WindowMode\":\"Sideways\",\"WindowBounds\":[1,2,3],\"MonitorViews\":[{\"Monitor\":\"\"},{\"Monitor\":\"X\",\"DisplayMode\":\"Upside\",\"WindowMode\":\"Nope\",\"CameraX\":\"NaN\"}]}");
            var s = AppSettings.Load();
            Assert.Equal("Desktop", s.WindowMode);
            Assert.Null(s.WindowBounds);
            var m = Assert.Single(s.MonitorViews); // the one without a monitor name is dropped
            Assert.Null(m.DisplayMode);             // as on the main monitor
            Assert.Equal("Desktop", m.WindowMode);
            Assert.Null(m.CameraX);
        }

        [Fact]
        public void An_old_settings_file_has_no_other_monitors_and_the_canvas_on_the_desktop()
        {
            File.WriteAllText(AppSettings.PathOnDisk, "{\"BackgroundPreview\":true}");
            var s = AppSettings.Load();
            Assert.Equal("Desktop", s.WindowMode);
            Assert.Empty(s.MonitorViews);
            Assert.False(s.DefaultBackgroundReshaped);
        }
    }
}
