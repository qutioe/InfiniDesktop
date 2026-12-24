using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>0.5: the welcome card, About's diagnostics, and starting the removal of what InfiniDesktop left on the computer.</summary>
    internal sealed partial class AppController
    {
        private WelcomeWindow _welcome;

        public void ShowWelcome()
        {
            if (_windowed || _nav == null) return;
            if (_welcome != null) { _welcome.Activate(); return; }
            if (!_settings.ShowWelcome) { _settings.ShowWelcome = true; _settings.Save(); }
            DeskView Main() => _views.FirstOrDefault(v => v.Main);
            _welcome = new WelcomeWindow
            {
                State = () => new WelcomeState
                {
                    CanSwitch = !MainCanvasOff && Main() != null,
                    OnDesktop = !MainCanvasOff && Main() is DeskView main && !WithView(main, () => InWindow),
                    ExplorerIcons = ExplorerDesktopIcons.AreVisible(),
                    OtherMonitorsOff = CanvasMonitors.Any(m => !m.canvas),
                    Hotkey = SurfaceHotkeyWorks && !string.IsNullOrEmpty(_settings.SurfaceHotkey) ? _settings.SurfaceHotkey : null,
                },
                UseAsDesktop = on => { if (Main() is DeskView main) WithView(main, () => SetWindowMode(on ? CanvasWindowMode.Desktop : CanvasWindowMode.Window)); },
                HideExplorerIcons = hide => SetExplorerIconsVisible(!hide),
                OpenControlPanel = ShowSurface,
                On = () => { var all = Monitors.All(); return all.FirstOrDefault(m => m.Primary) ?? all.FirstOrDefault(); },
            };
            var card = _welcome;
            card.Closed += (s, e) =>
            {
                _welcome = null;
                if (!card.ClosedByUser) return;
                _settings.ShowWelcome = false;
                _settings.Save();
            };
            _welcome.Show();
        }

        /// <summary>About ▸ Diagnostics.</summary>
        private string DiagnosticsReport()
        {
            var facts = new List<(string, string)>
            {
                ("InfiniDesktop", AppVersion.Line + (AppVersion.BuildDate != null ? ", built " + AppVersion.BuildDate : "")),
                ("Windows", AppVersion.WindowsName + (System.Windows.Forms.SystemInformation.TerminalServerSession ? ", over Remote Desktop" : "")),
                (".NET", System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription),
            };
            void Fact(string what, Func<string> value)
            {
                try { facts.Add((what, value())); } catch (Exception ex) { facts.Add((what, "unknown (" + ex.GetType().Name + ")")); }
            }
            Fact("Graphics", () => _surface == null ? "none yet" : _surface.Description + (_settings.Renderer != "Auto" ? $" (Renderer: {_settings.Renderer})" : ""));
            foreach (var m in Monitors.All())
                Fact("Monitor", () =>
                {
                    var view = _views.FirstOrDefault(v => v.Monitor?.Name == m.Name);
                    string canvas = view == null || view.Main && MainCanvasOff ? "no canvas" : WithView(view, () => WindowMode) == CanvasWindowMode.Desktop ? "canvas on the desktop" : "canvas in a window";
                    return $"{m.Bounds.Width}x{m.Bounds.Height} at {m.Scale * 100:0}%{(m.Primary ? ", main" : "")}, {canvas}";
                });
            Fact("Explorer's icons", () => ExplorerDesktopIcons.AreVisible() is bool on ? on ? "showing" : "hidden" : "not found");
            Fact("Plugins", () => _plugins == null ? "none" : $"{_plugins.Instances.Count} window(s)");
            Fact("Memory", () => { using (var p = Process.GetCurrentProcess()) return $"{p.PrivateMemorySize64 / (1024 * 1024)} MB, running for {DateTime.Now - p.StartTime:d\\.hh\\:mm}"; });
            var names = new[] { Environment.UserName, Environment.UserDomainName, Environment.MachineName }.Concat(_settings.AllowedComputers.SelectMany(c => new[] { c.Name, c.Address }));
            return Diagnostics.Report(facts, Diagnostics.LogLines(), names);
        }

        /// <summary>Settings ▸ Starting ▸ Remove InfiniDesktop's traces: another run of this program does it, since this one has to close first.</summary>
        public void RemoveTraces()
        {
            try { Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, RemoveTracesWindow.Arg) { UseShellExecute = false })?.Dispose(); }
            catch (Exception ex) { Log.Info("Removing traces didn't start: " + ex.Message); }
        }
    }
}
