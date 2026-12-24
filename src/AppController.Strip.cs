using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 36 (#85) and Phase 37 (docs/phase37-decisions.md): the taskbar on an edge of the canvas. One icon per plugin,
    /// like Windows 11's: pinned ones (on every desktop, or on this one) always, others while they have a window here; dots
    /// under an icon for its windows. Click: open it, or go to its window (the one with the keyboard: minimize it), or
    /// choose among several; Shift+click: a new window; right-click: its menu. "All windows" opens the control surface's
    /// Windows tab. Its edge (bottom, left, right, off) and auto-hide are on the control surface's Settings tab.
    /// </summary>
    internal sealed partial class AppController
    {
        private DeskView _stripView;            // auto-hide: the monitor it's out on (one at a time), or null
        private bool _stripShowing;
        private long _stripChanged;             // Stopwatch ticks when it last started sliding
        private System.Windows.Threading.DispatcherTimer _stripDwell, _stripLeave;
        private int _stripPressed = -3;         // the button pressed (−3: no press on the taskbar)
        private bool _stripPressShift;

        /// <summary>The active view's edge (Phase 44: each monitor has its own).</summary>
        private TaskbarSide StripSide => _settings.TaskbarSideOn(_v.Record, _views.Count > 1);
        /// <summary>Auto-hide off: out all the time, on the active view's monitor.</summary>
        private bool StripAlways => StripSide != TaskbarSide.Off && !_settings.TaskbarAutoHide;

        /// <summary>The active view's taskbar is out (or sliding).</summary>
        private bool StripOnThisView => StripSide != TaskbarSide.Off && (StripAlways || _stripView == _v && _renderer.StripChips != null);

        private double StripProgress => StripAlways ? 1 : _stripView != _v ? 0 :
            WindowStrip.Progress((Stopwatch.GetTimestamp() - _stripChanged) * 1000.0 / Stopwatch.Frequency, _stripShowing);

        /// <summary>The active view's buttons: pinned plugins and those with windows on its desktop, then "All windows".</summary>
        private List<StripChip> StripChips()
        {
            if (_plugins == null) return new List<StripChip>();
            var windows = _plugins.Instances.Where(i => i.Window == null && i.Manifest != null && (i.Scene == _scene && i.Item != null || _pinnedPlugins.Contains(i)))
                                            .Select(i => (i.Manifest.Key, i));
            var chips = WindowStrip.Arrange(_settings.TaskbarPins, _source?.TaskbarPins, windows, ManifestForKey, NameForKey);
            int others = _windowIndex.Where(kv => !NavigationModelSame(kv.Key, _currentFolder)).Sum(kv => kv.Value.Count);
            chips.Add(new StripChip { AllWindows = true, Others = others, Name = "All windows" });
            return chips;
        }

        private static bool NavigationModelSame(string a, string b) => Navigation.NavigationModel.Same(a, b);

        /// <summary>From hover processing (active view = the one under the pointer): bring the taskbar out, or let it go.</summary>
        private void UpdateStripHover(POINT? pt)
        {
            var side = StripSide;
            if (side == TaskbarSide.Off || _host == null) return;
            if (pt is POINT p)
            {
                var (dx, dy) = ToScreenDip(p.X, p.Y);
                if (StripAlways || _stripView == _v && _stripShowing)
                {
                    bool near = WindowStrip.Near(side, _camera.ViewWidth, _camera.ViewHeight, dx, dy);
                    int? chip = near ? WindowStrip.ChipAt(_renderer.StripChips?.Count ?? 0, _camera.ViewWidth, _camera.ViewHeight, StripProgress, dx, dy, side) : null;
                    int hover = chip ?? -2;
                    if (_renderer.StripHover != hover) { _renderer.StripHover = hover; Invalidate(); }
                    if (StripAlways) return;
                    if (near) _stripLeave?.Stop(); else StartStripTimer(ref _stripLeave, WindowStrip.LeaveMs, StripLeaveCheck);
                    return;
                }
                if (WindowStrip.AtEdge(side, _camera.ViewWidth, _camera.ViewHeight, dx, dy) && _pluginGesture == null && !_interaction.IsActive)
                {
                    StartStripTimer(ref _stripDwell, WindowStrip.DwellMs, StripDwellCheck);
                    return;
                }
            }
            else if (_renderer.StripHover != -2) { _renderer.StripHover = -2; Invalidate(); }
            _stripDwell?.Stop();
            if (!StripAlways && _stripShowing && _stripView == _v) StartStripTimer(ref _stripLeave, WindowStrip.LeaveMs, StripLeaveCheck);
        }

        /// <summary>The pointer is on another monitor's canvas (or none): the taskbar out on <see cref="_stripView"/> goes back in.</summary>
        private void StripHoverElsewhere(DeskView at)
        {
            if (_stripShowing && _stripView != null && _stripView != at) StartStripTimer(ref _stripLeave, WindowStrip.LeaveMs, StripLeaveCheck);
        }

        private void StartStripTimer(ref System.Windows.Threading.DispatcherTimer timer, int ms, Action check)
        {
            if (timer == null)
            {
                var t = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input, _dispatcher) { Interval = TimeSpan.FromMilliseconds(ms) };
                t.Tick += (s, e) => { t.Stop(); check(); };
                timer = t;
            }
            if (!timer.IsEnabled) timer.Start();
        }

        /// <summary>The pointer rested at the edge: still there? Out comes the taskbar (on that monitor).</summary>
        private void StripDwellCheck()
        {
            if (_disposed || !NativeMethods.GetCursorPos(out POINT p)) return;
            var view = _views.Count > 1 ? ViewAt(p.X, p.Y) : _v;
            if (view == null) return;
            WithView(view, () =>
            {
                if (StripSide == TaskbarSide.Off || StripAlways || _host == null || !_host.ScreenRect.Contains(p.X, p.Y)) return;
                var (dx, dy) = ToScreenDip(p.X, p.Y);
                if (!WindowStrip.Near(StripSide, _camera.ViewWidth, _camera.ViewHeight, dx, dy, -WindowStrip.Height + WindowStrip.EdgeBand + 2)) return; // moved away meanwhile
                ShowStrip(true);
            });
        }

        private void StripLeaveCheck()
        {
            if (_disposed || _stripView == null || !_stripShowing) return;
            WithView(_stripView, () =>
            {
                if (NativeMethods.GetCursorPos(out POINT p) && _host != null && _host.ScreenRect.Contains(p.X, p.Y))
                {
                    var (dx, dy) = ToScreenDip(p.X, p.Y);
                    if (WindowStrip.Near(StripSide, _camera.ViewWidth, _camera.ViewHeight, dx, dy)) return; // back on it
                }
                ShowStrip(false);
            });
        }

        /// <summary>Auto-hide: slides the taskbar out on the active view (in: on the view it's on).</summary>
        private void ShowStrip(bool up)
        {
            if (StripAlways) return;
            if (up)
            {
                if (_stripView != null && _stripView != _v) WithView(_stripView, () => { _renderer.StripChips = null; Invalidate(); });
                if (_stripView == _v && _stripShowing) return;
                _stripView = _v;
                _stripShowing = true;
                _renderer.StripChips = StripChips();
                Log.Info($"Taskbar out ({_renderer.StripChips.Count - 1} button(s))");
            }
            else
            {
                if (_stripView == null || !_stripShowing) return;
                _stripShowing = false;
            }
            _stripChanged = Stopwatch.GetTimestamp();
            _renderer.StripHover = -2;
            Invalidate();
        }

        /// <summary>From DrawFrame: the taskbar, and another frame while it slides.</summary>
        private void DrawStrip(Vortice.Direct2D1.ID2D1RenderTarget rt)
        {
            var side = StripSide;
            _renderer.StripSide = side;
            if (side == TaskbarSide.Off) { _renderer.StripChips = null; if (_stripView == _v) _stripView = null; return; }
            if (StripAlways)
            {
                _renderer.StripChips = StripChips();
                _renderer.StripProgress = 1;
                _renderer.DrawWindowStrip(rt, _camera.ViewWidth, _camera.ViewHeight);
                return;
            }
            if (_stripView != _v || _renderer.StripChips == null) return;
            double progress = StripProgress;
            _renderer.StripProgress = progress;
            _renderer.DrawWindowStrip(rt, _camera.ViewWidth, _camera.ViewHeight);
            bool sliding = _stripShowing ? progress < 1 : progress > 0;
            if (sliding) _renderer.NeedsAnotherFrame = true;
            else if (!_stripShowing) { _renderer.StripChips = null; _stripView = null; } // in: gone
        }

        /// <summary>A window opened, closed or changed, or a pin: the taskbar shows it.</summary>
        private void StripContentChanged()
        {
            foreach (var view in _views.ToArray()) WithView(view, () => { if (StripAlways) InvalidateThisView(); });
            if (_stripView == null || !_stripShowing) return;
            WithView(_stripView, () => { _renderer.StripChips = StripChips(); Invalidate(); });
        }

        /// <summary>The taskbar settings changed (Settings tab): whatever was out goes, and it's drawn anew.</summary>
        private void TaskbarSettingsChanged()
        {
            if (_stripView != null) WithView(_stripView, () => _renderer.StripChips = null);
            _stripView = null;
            _stripShowing = false;
            foreach (var view in _views.ToArray()) WithView(view, () => { _renderer.StripChips = null; _renderer.StripHover = -2; Invalidate(); });
            UpdateHoverTracking();
        }

        // ISurfaceHost (Phase 44): an edge per monitor.
        IReadOnlyList<(string label, TaskbarSide side)> ISurfaceHost.TaskbarEdges => _views.Select(v => (v.Label, WithView(v, () => StripSide))).ToList();

        void ISurfaceHost.SetTaskbarEdge(int index, TaskbarSide side)
        {
            if (index < 0 || index >= _views.Count) return;
            _settings.SetTaskbarSideOn(_views[index].Record, _views.Count > 1, side);
            Log.Info($"Taskbar on {_views[index].Label}: {side}");
            SettingsEdited();
        }

        /// <summary>The button at a screen point on the active view's taskbar (−1 between buttons), or null.</summary>
        private int? StripAt(int sx, int sy)
        {
            if (!StripOnThisView || (!StripAlways && !_stripShowing)) return null;
            var chips = _renderer.StripChips ?? (_renderer.StripChips = StripChips());
            var (dx, dy) = ToScreenDip(sx, sy);
            return WindowStrip.ChipAt(chips.Count, _camera.ViewWidth, _camera.ViewHeight, StripProgress, dx, dy, StripSide);
        }

        /// <summary>A press on the taskbar: taken (true); acted on at the release over the same button.</summary>
        private bool StripDown(int sx, int sy, InputModifiers mods)
        {
            if (!(StripAt(sx, sy) is int chip)) return false;
            _stripPressed = chip;
            _stripPressShift = (mods & InputModifiers.Shift) != 0;
            return true;
        }

        private bool StripUp(int sx, int sy)
        {
            if (_stripPressed == -3) return false;
            int pressed = _stripPressed;
            _stripPressed = -3;
            if (pressed >= 0 && StripAt(sx, sy) == pressed) RunStripChip(pressed, _stripPressShift);
            return true;
        }

        /// <summary>The button's chip, or null for the "more" button (or none).</summary>
        private StripChip StripChipAt(int index, out bool more)
        {
            more = false;
            var chips = _renderer.StripChips;
            if (chips == null || index < 0 || index >= chips.Count) return null;
            var (_, rects) = WindowStrip.Layout(chips.Count, _camera.ViewWidth, _camera.ViewHeight, 1, StripSide);
            more = index == rects.Count - 1 && rects.Count < chips.Count;
            return more ? null : chips[index];
        }

        private void RunStripChip(int index, bool shift)
        {
            var chip = StripChipAt(index, out bool more);
            if (more || chip == null || chip.AllWindows) { ShowWindowsTab(); return; }
            NativeMethods.GetCursorPos(out POINT pt);
            Launch(chip.Key, null, pt, forceNew: shift, fromTaskbar: true);
        }

        /// <summary>Right-click on a button: that plugin's menu. True if it was on the taskbar.</summary>
        private bool StripContextMenu(int sx, int sy, POINT pt)
        {
            if (!(StripAt(sx, sy) is int index)) return false;
            var chip = StripChipAt(index, out bool more);
            if (more || chip == null || chip.AllWindows) { ShowWindowsTab(); return true; }
            PluginKeyMenu(chip.Key, pt, null);
            StripContentChanged();
            return true;
        }

        /// <summary>The control surface, on its Windows tab.</summary>
        private void ShowWindowsTab()
        {
            ShowSurface();
            _surfaceWindow?.ShowWindows();
        }
    }
}
