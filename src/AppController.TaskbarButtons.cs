using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using InfiniDesktop.Navigation;
using InfiniDesktop.Plugins;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 44 (docs/phase44-decisions.md): the canvas's windows on Windows' own taskbar, through stand-ins
    /// (<see cref="TaskbarButton"/>). A button takes you to its window; once more, away from it: the programs it was covered
    /// by come back, or it's minimized. While a canvas window has the keyboard, its stand-in is the active window, so Windows
    /// lights up its button; keys typed there go where the control window's go.
    /// </summary>
    internal sealed partial class AppController
    {
        private readonly Dictionary<string, TaskbarButton> _taskbarButtons = new Dictionary<string, TaskbarButton>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TaskbarButton> _buttonByInstance = new Dictionary<string, TaskbarButton>(); // HostedInstance.Id, for content changes
        private DispatcherTimer _buttonPictures;
        private readonly HashSet<TaskbarButton> _staleButtons = new HashSet<TaskbarButton>();
        private (string key, List<IntPtr> windows)? _uncovered; // the programs minimized to show a window, topmost first

        private sealed class ButtonWanted
        {
            public string Key, Title, PluginKey;
            public PluginManifest Manifest;
            public HostedInstance Inst; // null: on a desktop no monitor shows
            public RECT Monitor;
        }

        private List<ButtonWanted> ButtonsWanted()
        {
            var list = new List<ButtonWanted>();
            var mode = _settings.TaskbarButtonMode;
            if (mode == TaskbarButtonMode.Off || _plugins == null || _windowed || _disposed) return list;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var view in _views)
            {
                if (view.CurrentFolder == null) continue;
                foreach (var inst in _plugins.Instances)
                {
                    if (inst.Window != null || inst.Manifest == null || !(inst.Scene == view.Scene && inst.Item != null || view.PinnedPlugins.Contains(inst))) continue;
                    string key = KeyOf(view.CurrentFolder, inst.SavedId);
                    if (seen.Add(key)) list.Add(new ButtonWanted { Key = key, Title = inst.Caption, PluginKey = inst.Manifest.Key, Manifest = inst.Manifest, Inst = inst, Monitor = MonitorOf(view) });
                }
            }
            if (mode != TaskbarButtonMode.All || _views.Count == 0) return list;
            var first = MonitorOf(_views[0]);
            foreach (var desktop in _windowIndex)
            {
                if (_views.Any(v => NavigationModel.Same(v.CurrentFolder, desktop.Key))) continue; // shown: as it is now, above
                foreach (var w in desktop.Value)
                {
                    var m = _plugins.Find(PluginIdentity.Current(w.PluginId));
                    string key = KeyOf(desktop.Key, w.Id);
                    if (m == null || !seen.Add(key)) continue;
                    string name = string.IsNullOrEmpty(w.Title) ? m.Name : m.Name + " — " + w.Title;
                    list.Add(new ButtonWanted { Key = key, Title = $"{name} ({_nav?.Label(desktop.Key) ?? desktop.Key})", PluginKey = m.Key, Manifest = m, Monitor = first });
                }
            }
            return list;
        }

        /// <summary>The monitor a view is on (its canvas window's, if it's in a window that was moved elsewhere).</summary>
        private static RECT MonitorOf(DeskView view) =>
            view.Host?.Framed == true ? view.Host.ScreenRect : view.Monitor?.Bounds ?? view.Host?.ScreenRect ?? NativeMethods.GetPrimaryWorkArea();

        /// <summary>The buttons follow the windows: opened, closed, renamed, on another monitor.</summary>
        private void SyncTaskbarButtons()
        {
            var wanted = ButtonsWanted();
            _buttonByInstance.Clear();
            var keys = new HashSet<string>(wanted.Select(w => w.Key), StringComparer.OrdinalIgnoreCase);
            foreach (var gone in _taskbarButtons.Where(kv => !keys.Contains(kv.Key)).ToList()) RemoveTaskbarButton(gone.Key, gone.Value);
            foreach (var w in wanted)
            {
                if (_taskbarButtons.TryGetValue(w.Key, out var button)) button.Update(w.Title, w.Monitor);
                else
                {
                    try { button = AddTaskbarButton(w); }
                    catch (Exception ex) { Log.Info($"Taskbar button for {w.Title}: {ex.Message}"); continue; }
                }
                if (w.Inst != null) _buttonByInstance[w.Inst.Id] = button;
            }
        }

        private TaskbarButton AddTaskbarButton(ButtonWanted w)
        {
            var button = new TaskbarButton(w.Key, TaskbarButton.GroupId(w.PluginKey), w.Title, w.Monitor);
            IntPtr big = _renderer.PluginIconHandle(w.Manifest, 64), small = _renderer.PluginIconHandle(w.Manifest, 32);
            if (big != IntPtr.Zero && small != IntPtr.Zero) button.SetIcons(big, small);
            string key = w.Key;
            // Later: these arrive inside Windows' own messages (an activation under way), and may change desktops or close windows.
            void Post(Action action) => _dispatcher.BeginInvoke(new Action(() => { if (!_disposed && _taskbarButtons.ContainsKey(key)) action(); }), DispatcherPriority.Input);
            button.Chosen += () => Post(() => TaskbarButtonChosen(key));
            button.MinimizeRequested += () => Post(() => TaskbarButtonAgain(key));
            button.CloseRequested += () => Post(() => { Log.Info($"Taskbar button: close {key}"); CloseWindowByKey(key); });
            button.PictureWanted += (maxW, maxH) => Post(() => SupplyPicture(button, maxW, maxH));
            button.KeyPressed = (msg, wParam, lParam) => { bool handled = false; ControlWndProcCore(msg, wParam, lParam, ref handled); return handled; };
            _taskbarButtons[key] = button;
            button.Show();
            Log.Info($"Taskbar button: {w.Title}");
            return button;
        }

        private void RemoveTaskbarButton(string key, TaskbarButton button)
        {
            // The active window going away makes Windows pick another program's: keep the keyboard on the canvas instead.
            if (GetForegroundWindow() == button.Handle) SetForegroundWindow(_controlWindow.Handle);
            _taskbarButtons.Remove(key);
            _staleButtons.Remove(button);
            if (_uncovered?.key == key) _uncovered = null;
            button.Dispose();
        }

        private void DisposeTaskbarButtons()
        {
            _buttonPictures?.Stop();
            foreach (var kv in _taskbarButtons.ToList()) { kv.Value.Dispose(); _taskbarButtons.Remove(kv.Key); }
            _buttonByInstance.Clear();
        }

        // ───────────────────────── Going to a window, and back ─────────────────────────

        private void TaskbarButtonChosen(string key)
        {
            if (_claimsSuspended) return; // a dialog or menu of ours is up
            Log.Info($"Taskbar button: go to {key}");
            ShowWindow(key);
            var view = _focused ?? _v;
            if (view.Host?.Framed == true) { view.Host.BringBack(); WithView(view, TakeKeyboard); return; } // the canvas is in a window: that one comes forward
            if (_settings.TaskbarButtonsUncover) WithView(view, () => Uncover(key));
        }

        /// <summary>Its button while it's the active window: undo what going to it did, else minimize it, as Windows does.</summary>
        private void TaskbarButtonAgain(string key)
        {
            if (_uncovered is var (k, windows) && k == key)
            {
                _uncovered = null;
                var back = windows.Where(h => NativeMethods.IsWindow(h) && IsIconic(h)).ToList();
                if (back.Count > 0)
                {
                    Log.Info($"Taskbar button: {back.Count} program window(s) back");
                    UnfocusPlugins();
                    for (int i = back.Count - 1; i >= 0; i--) ShowWindowAsync(back[i], 9 /* SW_RESTORE */); // the topmost last, so it ends on top
                    return;
                }
            }
            var inst = LoadedWindow(key);
            if (inst == null) return;
            if (!inst.Minimized) MinimizeWindow(inst);
            UnfocusPlugins();
        }

        /// <summary>Minimizes the programs' windows over the window <paramref name="key"/>, where it will be once the view arrives.</summary>
        private void Uncover(string key)
        {
            var inst = LoadedWindow(key);
            if (_host == null) return;
            RECT host = _host.ScreenRect, target = host;
            if (inst != null && inst.Pinned) target = OnScreen(host, inst.PinX, inst.PinY, inst.PinW, inst.PinH, _dpiScale);
            else if (inst?.Item != null)
            {
                var (cx, cy) = _camera.Destination;
                target = OnScreen(host, inst.Item.X - cx, inst.Item.Y - cy, inst.Item.Width, inst.Item.Height, _dpiScale);
            }
            var windows = ProgramWindows().Where(w => Monitors.Overlap(w.bounds, target) > 0).Select(w => w.hwnd).ToList();
            var before = _uncovered is var (k, list) && k == key ? list : new List<IntPtr>();
            foreach (var h in windows) ShowWindowAsync(h, 7 /* SW_SHOWMINNOACTIVE */);
            if (windows.Count > 0) Log.Info($"Taskbar button: {windows.Count} program window(s) minimized to show it");
            _uncovered = windows.Count + before.Count == 0 ? ((string, List<IntPtr>)?)null : (key, windows.Concat(before.Where(h => !windows.Contains(h))).ToList());
        }

        internal static RECT OnScreen(RECT host, double x, double y, double w, double h, double scale)
        {
            var r = new RECT { Left = host.Left + (int)(x * scale), Top = host.Top + (int)(y * scale), Right = host.Left + (int)((x + w) * scale), Bottom = host.Top + (int)((y + h) * scale) };
            r.Left = Math.Max(r.Left, host.Left); r.Top = Math.Max(r.Top, host.Top); r.Right = Math.Min(r.Right, host.Right); r.Bottom = Math.Min(r.Bottom, host.Bottom);
            return r;
        }

        /// <summary>Other programs' ordinary windows that can be minimized, topmost first. Not always-on-top ones (meant to stay).</summary>
        private static List<(IntPtr hwnd, RECT bounds)> ProgramWindows()
        {
            var list = new List<(IntPtr, RECT)>();
            uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == self) return true;
                int ex = NativeMethods.GetExStyle(hwnd);
                if ((ex & (0x80 /* TOOLWINDOW */ | 0x8 /* TOPMOST */ | 0x20 /* TRANSPARENT */)) != 0) return true;
                if ((NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64() & 0x20000 /* WS_MINIMIZEBOX */) == 0) return true;
                if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
                if (LiveWindows.LiveNative.Bounds(hwnd) is RECT r && r.Width > 0 && r.Height > 0) list.Add((hwnd, r));
                return true;
            }, IntPtr.Zero);
            return list;
        }

        // ───────────────────────── The keyboard ─────────────────────────

        /// <summary>A canvas window got the keyboard: its stand-in becomes the active window, if ours was (never another program's turn).</summary>
        private void ButtonTakesKeyboard(HostedInstance inst)
        {
            if (!_buttonByInstance.TryGetValue(inst.Id, out var button)) return;
            IntPtr active = GetForegroundWindow();
            if (active == button.Handle || active != _controlWindow.Handle && !TaskbarButton.Is(active)) return;
            button.ActivateQuietly();
        }

        /// <summary>No canvas window has the keyboard: no stand-in stays active.</summary>
        private void ButtonsLeaveKeyboard()
        {
            if (_taskbarButtons.Count > 0 && TaskbarButton.Is(GetForegroundWindow())) SetForegroundWindow(_controlWindow.Handle);
        }

        // ───────────────────────── Pictures ─────────────────────────

        private void SupplyPicture(TaskbarButton button, int maxW, int maxH)
        {
            var inst = LoadedWindow(button.Key);
            var view = inst == null ? null : _views.FirstOrDefault(v => v.Scene == inst.Scene || v.PinnedPlugins.Contains(inst));
            IntPtr picture = IntPtr.Zero;
            try
            {
                if (view?.Surface?.RenderTarget != null) picture = view.Renderer.WindowPicture(view.Surface.RenderTarget, inst, maxW, maxH);
                else picture = IconCard(button.Key, maxW, maxH);
                if (picture != IntPtr.Zero) button.SetPicture(picture);
            }
            catch (Exception ex) { Log.Info("Taskbar button picture failed: " + ex.Message); }
            finally { if (picture != IntPtr.Zero) Rendering.CanvasRenderer.DeleteObject(picture); }
        }

        /// <summary>For a window on a desktop that isn't open: its plugin's icon.</summary>
        private IntPtr IconCard(string key, int maxW, int maxH)
        {
            var (desktop, id) = SplitKey(key);
            var entry = desktop != null && _windowIndex.TryGetValue(desktop, out var list) ? list.FirstOrDefault(w => w.Id == id) : null;
            var (w, h) = Rendering.CanvasRenderer.PictureSize(entry?.Width ?? 200, entry?.Height ?? 120, maxW, maxH);
            using (var bitmap = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(bitmap))
                {
                    g.Clear(System.Drawing.Color.FromArgb(28, 33, 43));
                    int size = Math.Max(16, Math.Min(64, Math.Min(w, h) / 2));
                    IntPtr icon = _renderer.PluginIconHandle(entry == null ? null : _plugins.Find(PluginIdentity.Current(entry.PluginId)), size);
                    if (icon != IntPtr.Zero)
                    {
                        using (var i = System.Drawing.Icon.FromHandle(icon)) g.DrawIcon(i, (w - size) / 2, (h - size) / 2);
                        DestroyIcon(icon);
                    }
                }
                return bitmap.GetHbitmap(System.Drawing.Color.FromArgb(255, 28, 33, 43));
            }
        }

        /// <summary>A window drew something new: a picture Windows holds of it is stale (told at most five times a second).</summary>
        private void ButtonContentChanged(HostedInstance inst)
        {
            if (_buttonByInstance.Count == 0 || !_buttonByInstance.TryGetValue(inst.Id, out var button) || !button.HasPicture || !_staleButtons.Add(button)) return;
            if (_buttonPictures == null)
                _buttonPictures = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (s, e) =>
                {
                    _buttonPictures.Stop();
                    foreach (var b in _staleButtons) b.PictureChanged();
                    _staleButtons.Clear();
                }, _dispatcher);
            if (!_buttonPictures.IsEnabled) _buttonPictures.Start();
        }

        [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32")] private static extern bool ShowWindowAsync(IntPtr hwnd, int cmd);
        [DllImport("user32")] private static extern bool DestroyIcon(IntPtr icon);
    }
}
