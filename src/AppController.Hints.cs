using System;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;
using InfiniDesktop.Portals;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 42: the hints panel. A few times a second, while it's on, what's under the pointer is found the way a press
    /// there would be routed (corner map, taskbar, breadcrumb, windows, portals, then the canvas), and the panel says
    /// what the mouse and keys do there. Over another program's window it hides.
    /// </summary>
    internal sealed partial class AppController
    {
        private HintsWindow _hints;
        private DispatcherTimer _hintTimer;
        private int _hintMisses;
        private bool _hintFailureLogged;

        /// <summary>The setting changed (or at startup): start or stop.</summary>
        private void HintsSettingChanged()
        {
            bool on = _settings.ShowHints && _nav != null && !_windowed;
            if (on && _hintTimer == null)
            {
                _hints = new HintsWindow();
                _hints.TurnOffRequested += TurnOffHints;
                _hints.On = () => (_views.FirstOrDefault(v => v.Main) ?? _focused ?? _v).Monitor; // Phase 44: a monitor with a canvas
                _hints.Avoid = () => _surfaceWindow?.IsVisible == true && NativeMethods.GetWindowRect(new System.Windows.Interop.WindowInteropHelper(_surfaceWindow).Handle, out RECT r) ? r : (RECT?)null;
                _hintTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
                _hintTimer.Tick += (s, e) => UpdateHints();
                _hintTimer.Start();
                Log.Info("Hints: on");
            }
            else if (!on && _hintTimer != null) StopHints();
        }

        private void StopHints()
        {
            _hintTimer?.Stop();
            _hintTimer = null;
            _hints?.Close();
            _hints = null;
        }

        private void TurnOffHints()
        {
            _settings.ShowHints = false;
            SettingsEdited(); // saves, and stops them
            Log.Info("Hints: turned off from the panel");
            Notices.Post("Hints are off. Settings ▸ Control panel turns them on again.");
        }

        private void UpdateHints()
        {
            if (_hints == null || !NativeMethods.GetCursorPos(out POINT pt)) return;
            if (_hints.Contains(pt)) return; // reading it, or reaching for its ✕: keep what it says
            Hint hint = null;
            try { hint = HintAt(pt); }
            catch (Exception ex) when (!_hintFailureLogged) { _hintFailureLogged = true; Log.Info("Hints: " + ex); }
            catch (Exception) { }
            if (hint == null && ++_hintMisses < 4) return; // a moment's grace before hiding (crossing a gap between windows)
            if (hint != null)
            {
                _hintMisses = 0;
                var focused = FocusedPlugin;
                if (focused != null) HintTexts.AddKeyboardOwner(hint, focused.Name, focused.Manifest?.AllKeys == true);
            }
            _hints.Show(hint);
            _hints.Replace(); // the control surface may have moved, shown or hidden
        }

        /// <summary>What to say about screen point <paramref name="pt"/> (physical pixels); null: not ours (another program).</summary>
        private Hint HintAt(POINT pt)
        {
            switch (_surfaceWindow?.HintArea(pt))
            {
                case ControlSurfaceWindow.HintMap: return HintTexts.SurfaceMap();
                case ControlSurfaceWindow.HintPanel: return HintTexts.SurfacePanel(_settings.SurfaceHotkey);
            }
            var view = ViewAt(pt.X, pt.Y);
            if (view == null) return null;
            if (_views.Count <= 1 || view == _v) return HintInView(pt);
            Hint result = null;
            WithView(view, () => result = HintInView(pt));
            return result;
        }

        private Hint HintInView(POINT pt)
        {
            if (_view == null || !_view.HostRect.Contains(pt.X, pt.Y) || !IsDesktopSurface(_view, pt)) return null; // covered
            int sx = pt.X, sy = pt.Y;
            if (_zones?.EditMode == true) return HintTexts.EditZones();
            if (CornerMapPoint(sx, sy) != null) return HintTexts.CornerMap();
            if (StripAt(sx, sy) != null) return HintTexts.Taskbar();
            if (BreadcrumbAt(sx, sy) != -1) return HintTexts.Breadcrumb();
            var window = PluginAt(sx, sy) ?? PortalPluginAt(sx, sy);
            if (window != null) return WindowHint(window);
            var (portal, part) = PortalAt(sx, sy);
            if (portal != null) return PortalHint(portal, part, sx, sy);
            if (!CanTouchCanvasAt(sx, sy)) return HintTexts.FisheyeBorder();

            var (cx, cy) = ScreenToCanvas(sx, sy);
            var zone = _zones.HitTest(cx, cy);
            if (zone.Part == ZonePart.CollapseButton) return HintTexts.ZoneCollapse();
            if (zone.Part == ZonePart.Bundle) return HintTexts.ZoneBundle();
            var item = _scene.HitTest(cx, cy);
            int selected = _interaction?.Selection.Count ?? 0;
            if (item == null)
            {
                if (_zones.Wells.HitTest(cx, cy).group != null) return HintTexts.Well();
                var blank = HintTexts.Blank();
                if (selected > 0) HintTexts.AddSelectionKeys(blank, selected);
                return blank;
            }
            Hint h;
            string name = item.Kind == CanvasItemKind.File && item.Path != null ? System.IO.Path.GetFileName(item.Path.TrimEnd('\\')) : item.Label ?? item.Name; // (Name is the layout's key)
            if (item.Missing) h = HintTexts.Missing(name);
            else switch (item.Kind)
            {
                case CanvasItemKind.Note: return HintTexts.Note();
                case CanvasItemKind.Launcher: h = HintTexts.Launcher(name); break;
                case CanvasItemKind.VirtualDesktop: h = HintTexts.VirtualDesktop(name); break;
                case CanvasItemKind.ShellFolder: h = HintTexts.ShellIcon(name); break;
                default: h = item.IsFolder ? HintTexts.Folder(name) : HintTexts.File(name); break;
            }
            if (selected > 0 && item.IsSelected) HintTexts.AddSelectionKeys(h, selected);
            return h;
        }

        private static Hint WindowHint(PluginHit hit)
        {
            var inst = hit.Inst;
            string name = inst.Caption;
            switch (hit.Part)
            {
                case PluginPart.Bar: return HintTexts.WindowBar(name);
                case PluginPart.Icon: return HintTexts.MinimizedWindow(name);
                case PluginPart.ResizeGrip: return HintTexts.WindowGrip(name);
                case PluginPart.CloseButton: return HintTexts.WindowButton(name, "close it (the Windows page can open it again)");
                case PluginPart.MaximizeButton: return HintTexts.WindowButton(name, "maximize / back");
                case PluginPart.MinimizeButton: return HintTexts.WindowButton(name, "minimize it to an icon");
                case PluginPart.PinButton: return HintTexts.WindowButton(name, inst.Pinned ? "unpin it (it moves with the canvas again)" : "pin it to the screen (it stays when you pan)");
                default: return HintTexts.WindowContent(name, inst.Frameless, inst.Manifest?.RightClick == true);
            }
        }

        private Hint PortalHint(Portal portal, PortalPart part, int sx, int sy)
        {
            string name = System.IO.Path.GetFileName((portal.Target ?? "").TrimEnd('\\')) is string n && n.Length > 0 ? n : portal.Target;
            switch (part)
            {
                case PortalPart.TitleBar: return HintTexts.PortalBar(name);
                case PortalPart.ResizeGrip: return HintTexts.PortalGrip();
                case PortalPart.CloseButton: return HintTexts.PortalButton("close the portal");
                case PortalPart.FullscreenButton: return HintTexts.PortalButton("fullscreen (Esc comes back)");
                default: return HintTexts.PortalContent(name, PortalItemAt(portal, sx, sy) != null);
            }
        }
    }
}
