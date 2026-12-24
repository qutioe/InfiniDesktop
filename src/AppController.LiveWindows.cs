using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.LiveWindows;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// #12 (Phase 23, docs/phase23-live-windows-decisions.md): live pictures of this computer's windows on the canvas.
    ///   • Made from Add ▸ Live window ▸ on the canvas menu, or the Window list plugin's "live" button.
    ///   • Each is a plugin instance with no plugin behind it (it moves, resizes, pins and closes like one), showing the
    ///     window by Windows.Graphics.Capture (default) or a DWM thumbnail (chosen per picture, in its menu).
    ///   • The pointer goes into the window (decided): clicks and the wheel are posted to it where they land.
    ///   • Not saved (decided): a picture goes when its window closes, and with InfiniDesktop. Switching desktops keeps it
    ///     (it waits, paused, until its desktop is shown again).
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdLiveAdd = ShellContextMenu.FirstCustomId + 900,    // + index (up to 40)
                          CmdLiveFront = ShellContextMenu.FirstCustomId + 950,
                          CmdLiveCapture = ShellContextMenu.FirstCustomId + 951,
                          CmdLiveThumbnail = ShellContextMenu.FirstCustomId + 952,
                          CmdLiveRate = ShellContextMenu.FirstCustomId + 953,   // + index in LiveWindow.Rates
                          CmdLiveMove = ShellContextMenu.FirstCustomId + 960;   // + display index (up to 16)
        private const int MaxLiveMenu = 40;

        private List<(IntPtr hwnd, string title, string process)> _liveMenuWindows = new List<(IntPtr, string, string)>();
        /// <summary>Pictures of desktops not shown now, by desktop: they come back with it.</summary>
        private readonly Dictionary<string, List<(HostedInstance inst, CanvasRect rect)>> _parkedLive = new Dictionary<string, List<(HostedInstance, CanvasRect)>>(StringComparer.OrdinalIgnoreCase);
        private System.Windows.Threading.DispatcherTimer _liveTimer;
        private int _liveTicks;

        private IEnumerable<HostedInstance> LiveInstances => _plugins?.Instances.Where(i => i.Window != null) ?? Enumerable.Empty<HostedInstance>();

        // ───────────────────────── Menus ─────────────────────────

        /// <summary>The empty-canvas menu's Add ▸ Live window ▸: this computer's windows.</summary>
        private IEnumerable<MenuEntry> LiveWindowMenuEntries()
        {
            if (_source == null || _plugins == null) yield break;
            _liveMenuWindows = LiveNative.Windows().Take(MaxLiveMenu).ToList();
            var items = _liveMenuWindows.Select((w, i) => MenuEntry.Item(CmdLiveAdd + i, MenuEntry.Escape(Shorten(w.title, 60) + (w.process.Length > 0 ? "    (" + w.process + ")" : "")))).ToList();
            if (items.Count == 0) items.Add(MenuEntry.Item(0, "(no windows)", disabled: true));
            yield return MenuEntry.Sub("Live window", items.ToArray());
        }

        private static string Shorten(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        private bool RunLiveCommand(int id, double cx, double cy)
        {
            if (id < CmdLiveAdd || id >= CmdLiveAdd + MaxLiveMenu) return false;
            int i = id - CmdLiveAdd;
            if (i < _liveMenuWindows.Count) CreateLiveWindow(_liveMenuWindows[i].hwnd, cx, cy);
            return true;
        }

        /// <summary>The display holding most of a window (its centre), or null.</summary>
        private static Surface.MonitorInfo MonitorOf(IntPtr hwnd, List<Surface.MonitorInfo> displays)
        {
            if (!(LiveNative.Bounds(hwnd) is RECT b)) return null;
            int cx = b.Left + b.Width / 2, cy = b.Top + b.Height / 2;
            return displays.FirstOrDefault(m => cx >= m.Bounds.Left && cx < m.Bounds.Right && cy >= m.Bounds.Top && cy < m.Bounds.Bottom);
        }

        /// <summary>A live picture's own menu (instead of a plugin's).</summary>
        private void LiveContextMenu(HostedInstance inst, POINT pt, bool inPortal)
        {
            var lw = inst.Window;
            var entries = new List<MenuEntry>
            {
                MenuEntry.Item(CmdLiveFront, "Bring the window to the front"),
                MenuEntry.Separator,
                MenuEntry.Item(CmdLiveCapture, "Show by capture (follows the canvas everywhere)", lw.Mode == LiveMode.Capture),
                MenuEntry.Item(CmdLiveThumbnail, "Show by DWM thumbnail (no cost; drawn on top, canvas only)", lw.Mode == LiveMode.Thumbnail),
            };
            if (lw.Mode == LiveMode.Capture)
                entries.Add(MenuEntry.Sub("Frame rate", LiveWindow.Rates.Select((r, i) => MenuEntry.Item(CmdLiveRate + i, LiveWindow.RateName(r), lw.Fps == r)).ToArray()));
            // Phase 24: send the window to another display (a virtual one, out of the way), the ignored ones too.
            var displays = Surface.Monitors.All().OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).Take(16).ToList();
            var on = MonitorOf(lw.Hwnd, displays);
            if (displays.Count > 1)
                entries.Add(MenuEntry.Sub("Move the window to", displays.Select((m, i) => MenuEntry.Item(CmdLiveMove + i,
                    $"Display {i + 1} ({m.Bounds.Width}×{m.Bounds.Height}){(m.Primary ? ", main" : "")}{(IsIgnored(m) ? ", no canvas" : "")}", m == on, disabled: m == on)).ToArray()));
            entries.Add(MenuEntry.Separator);
            if (!inPortal) entries.Add(MenuEntry.Item(CmdPluginPin, "Pin to screen", inst.Pinned));
            entries.Add(MenuEntry.Item(CmdPluginClose, "Close this picture"));
            int id = TrackCustomOnlyMenu(_controlWindow.Handle, pt, entries);
            if (id >= CmdLiveMove && id < CmdLiveMove + displays.Count)
            {
                var to = displays[id - CmdLiveMove];
                Log.Info($"Live window {lw.Title}: moved to {to.Name}");
                LiveNative.MoveTo(lw.Hwnd, on, to);
                return;
            }
            if (id >= CmdLiveRate && id < CmdLiveRate + LiveWindow.Rates.Length)
            {
                lw.Fps = LiveWindow.Rates[id - CmdLiveRate];
                if (lw.Capture != null) { lw.Capture.MaxFps = lw.Fps; lw.Capture.ApplyRate(); }
                Log.Info($"Live window {lw.Title}: {lw.Fps} frames a second at most");
                return;
            }
            switch (id)
            {
                case CmdLiveFront: LiveNative.BringToFront(lw.Hwnd); break;
                case CmdLiveCapture: SetLiveMode(inst, LiveMode.Capture); break;
                case CmdLiveThumbnail: SetLiveMode(inst, LiveMode.Thumbnail); break;
                case CmdPluginPin: TogglePin(inst); break;
                case CmdPluginClose: ClosePluginInstance(inst); break;
            }
        }

        // ───────────────────────── Making and ending pictures ─────────────────────────

        /// <summary>A live picture of <paramref name="hwnd"/> at canvas point (cx, cy) on the shown desktop (one per window:
        /// asking again brings the existing one forward).</summary>
        private HostedInstance CreateLiveWindow(IntPtr hwnd, double cx, double cy)
        {
            if (_source == null || _plugins == null || !LiveNative.IsWindow(hwnd)) return null;
            var existing = LiveInstances.FirstOrDefault(i => i.Window.Hwnd == hwnd && i.Scene == _scene);
            if (existing != null)
            {
                if (existing.Item != null) _scene.BringToFront(existing.Item);
                Invalidate();
                return existing;
            }
            var lw = new LiveWindow { Hwnd = hwnd, Title = LiveNative.Title(hwnd) };
            double w = 480, h = 300;
            if (LiveNative.Bounds(hwnd) is RECT b && b.Width > 0 && b.Height > 0) h = Math.Max(120, Math.Min(900, w * b.Height / b.Width));
            var inst = new HostedInstance { PluginId = LiveWindow.PluginId, Scene = _scene, Window = lw };
            var item = new CanvasItem { Payload = inst };
            _scene.AddPlugin(item, cx, cy, w, h);
            inst.Item = item;
            _plugins.Register(inst);
            StartLive(inst); // capture, falling back to a DWM thumbnail if it fails (#61)
            Log.Info($"Live window: {lw.Title} at ({cx:0},{cy:0})");
            RefreshZoneMembership();
            EnsureLiveTimer();
            Invalidate();
            return inst;
        }

        /// <summary>Starts (or stops) the capture for the picture's mode.</summary>
        /// <param name="chosen">The user chose capture for this picture: if it fails, it says why (no fallback).</param>
        private void StartLive(HostedInstance inst, bool chosen = false)
        {
            var lw = inst.Window;
            lw.Error = null;
            lw.Capture?.Dispose();
            lw.Capture = null;
            if (lw.Mode != LiveMode.Capture) return;
            try
            {
                var cap = WindowCapture.Start(lw.Hwnd);
                cap.MaxFps = lw.Fps;
                cap.ApplyRate();
                // Redraws at most lw.Fps a second; a frame that comes sooner is shown when that time is up (never lost).
                int pending = 0, lastRedraw = Environment.TickCount - 1000;
                System.Windows.Threading.DispatcherTimer later = null;
                void Redraw()
                {
                    Interlocked.Exchange(ref pending, 0);
                    if (lw.Capture != cap) return;
                    if (cap.Closed) { Log.Info($"Live window closed: {lw.Title}"); RemoveLive(inst); return; }
                    int wait = 1000 / Math.Max(1, lw.Fps) - unchecked(Environment.TickCount - lastRedraw);
                    if (wait > 1)
                    {
                        Interlocked.Exchange(ref pending, 1);
                        if (later == null)
                            later = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render, _dispatcher);
                        later.Interval = TimeSpan.FromMilliseconds(wait);
                        later.Tick -= OnLater; later.Tick += OnLater;
                        later.Start();
                        return;
                    }
                    lastRedraw = Environment.TickCount;
                    OnPluginContentChanged(inst);
                }
                void OnLater(object s, EventArgs e) { later.Stop(); Redraw(); }
                cap.FrameReady += () =>
                {
                    if (Interlocked.Exchange(ref pending, 1) == 1) return; // one redraw queued at a time
                    _dispatcher.BeginInvoke(new Action(Redraw), System.Windows.Threading.DispatcherPriority.Render);
                };
                lw.Capture = cap;
            }
            catch (Exception ex)
            {
                Log.Info($"Live window {lw.Title}: {ex}");
                if (!chosen)
                {
                    // #61: a new picture falls back to a DWM thumbnail (Windows draws it; nothing to capture).
                    lw.Mode = LiveMode.Thumbnail;
                    lw.AutoThumbnail = true;
                    Log.Info($"Live window {lw.Title}: capture isn't available, so it's shown by DWM thumbnail");
                    return;
                }
                lw.Error = "This window can't be captured: " + ex.Message;
            }
        }

        private void SetLiveMode(HostedInstance inst, LiveMode mode)
        {
            if (inst.Window.Mode == mode) return;
            inst.Window.Mode = mode;
            Log.Info($"Live window {inst.Window.Title}: shown by {(mode == LiveMode.Capture ? "capture" : "DWM thumbnail")}");
            inst.Window.AutoThumbnail = false;
            StartLive(inst, chosen: mode == LiveMode.Capture);
            OnPluginContentChanged(inst);
            Invalidate();
        }

        /// <summary>Its window went (or the picture was closed): the capture stops.</summary>
        private static void StopLive(HostedInstance inst)
        {
            inst.Window.Capture?.Dispose();
            inst.Window.Capture = null;
        }

        /// <summary>The window closed: the picture goes, wherever it is (shown, or waiting with another desktop).</summary>
        private void RemoveLive(HostedInstance inst)
        {
            if (_plugins.Instances.Contains(inst)) { ClosePluginInstance(inst); return; }
            StopLive(inst);
            foreach (var list in _parkedLive.Values) list.RemoveAll(p => p.inst == inst);
        }

        /// <summary>Its desktop is going: the picture waits for it (not saved: only for this run).</summary>
        private void ParkLive(HostedInstance inst, CanvasScene scene)
        {
            string folder = _views.FirstOrDefault(v => v.Scene == scene)?.CurrentFolder;
            if (folder == null) { StopLive(inst); return; }
            var rect = inst.Pinned ? new CanvasRect(inst.PinX, inst.PinY, inst.PinW, inst.PinH) : inst.Item.Bounds;
            if (!_parkedLive.TryGetValue(folder, out var list)) _parkedLive[folder] = list = new List<(HostedInstance, CanvasRect)>();
            list.Add((inst, rect));
        }

        /// <summary>The desktop is shown again: its pictures come back where they were.</summary>
        private void RestoreLive(CanvasScene scene, string folder)
        {
            if (folder == null || !_parkedLive.TryGetValue(folder, out var list)) return;
            _parkedLive.Remove(folder);
            foreach (var (inst, rect) in list)
            {
                if (!LiveNative.IsWindow(inst.Window.Hwnd)) { StopLive(inst); continue; }
                inst.Scene = scene;
                if (inst.Pinned) { (inst.PinX, inst.PinY, inst.PinW, inst.PinH) = (rect.X, rect.Y, rect.Width, rect.Height); _pinnedPlugins.Add(inst); }
                else
                {
                    var item = new CanvasItem { Payload = inst };
                    scene.AddPlugin(item, rect.X, rect.Y, rect.Width, rect.Height);
                    inst.Item = item;
                }
                _plugins.Register(inst);
            }
        }

        // ───────────────────────── Keeping up with the windows ─────────────────────────

        private void EnsureLiveTimer()
        {
            if (_liveTimer != null) { _liveTimer.Start(); return; }
            _liveTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(500), System.Windows.Threading.DispatcherPriority.Background, (s, e) => CheckLiveWindows(), _dispatcher);
            _liveTimer.Start();
        }

        /// <summary>Twice a second: closed windows take their pictures with them; minimized and retitled ones show it; a
        /// capture nobody has drawn for a while pauses.</summary>
        private void CheckLiveWindows()
        {
            var all = LiveInstances.ToList();
            var parked = _parkedLive.Values.SelectMany(l => l.Select(p => p.inst)).ToList();
            if (all.Count == 0 && parked.Count == 0) { _liveTimer.Stop(); return; }
            int now = Environment.TickCount;
            foreach (var inst in all.Concat(parked))
            {
                var lw = inst.Window;
                if (!LiveNative.IsWindow(lw.Hwnd)) { Log.Info($"Live window closed: {lw.Title}"); RemoveLive(inst); continue; }
                bool min = LiveNative.IsIconic(lw.Hwnd);
                string title = LiveNative.Title(lw.Hwnd);
                if (min != lw.Minimized || (title.Length > 0 && title != lw.Title))
                {
                    lw.Minimized = min;
                    if (title.Length > 0) lw.Title = title;
                    if (all.Contains(inst)) OnPluginContentChanged(inst);
                }
                if (lw.Capture?.DeviceLost == true) { Log.Info($"Live window {lw.Title}: the graphics card was reset; capturing again"); StartLive(inst); }
                if (lw.Capture != null) lw.Capture.Wanted = all.Contains(inst) && unchecked(now - lw.LastDrawn) < 1500;
            }
            // #61: a DWM thumbnail sends no frames, so the maps ask for its picture again once a second.
            if (++_liveTicks % 2 == 0 && all.Any(i => i.Window.Mode == LiveMode.Thumbnail && i.Scene == _scene)) MapPluginsSoon();
        }

        // ───────────────────────── #61: on the maps ─────────────────────────

        private const int MapPictureWidth = 160;

        /// <summary>
        /// The picture's small copy for the maps (and its WPF drawing for the control surface's), made again at most once a
        /// second: from the capture, or, for a DWM thumbnail (which gives no pixels), drawn by the window itself. Null if
        /// neither works (the maps then show a panel).
        /// </summary>
        private System.Windows.Media.Drawing LiveMapPicture(HostedInstance inst)
        {
            var lw = inst.Window;
            int now = Environment.TickCount;
            if (lw.MapPixels == null || unchecked(now - lw.MapPixelsAt) >= 1000)
            {
                lw.MapPixelsAt = now;
                Shell.IconPixels px = null;
                try
                {
                    px = lw.Capture != null && lw.Capture.HasFrame ? lw.Capture.Snapshot(MapPictureWidth)
                       : lw.Mode == LiveMode.Thumbnail && !lw.Minimized ? LiveNative.PrintWindowPixels(lw.Hwnd, MapPictureWidth) : null;
                }
                catch (Exception ex) { Log.Info($"Live window map picture of {lw.Title}: {ex.Message}"); }
                if (px != null)
                {
                    lw.MapPixels = px;
                    lw.MapDrawing = MapDrawingOf(px, inst.Width, inst.Height);
                }
            }
            return lw.MapDrawing;
        }

        /// <summary>The pixels fitted into the picture's own size (keeping their shape), as a frozen WPF drawing.</summary>
        private static System.Windows.Media.Drawing MapDrawingOf(Shell.IconPixels px, double w, double h)
        {
            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(px.Width, px.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px.Bgra, px.Width * 4);
            bitmap.Freeze();
            double s = Math.Min(w / px.Width, h / px.Height), dw = px.Width * s, dh = px.Height * s;
            var group = new System.Windows.Media.DrawingGroup();
            group.Children.Add(new System.Windows.Media.GeometryDrawing(System.Windows.Media.Brushes.Transparent, null, new System.Windows.Media.RectangleGeometry(new System.Windows.Rect(0, 0, w, h))));
            group.Children.Add(new System.Windows.Media.ImageDrawing(bitmap, new System.Windows.Rect((w - dw) / 2, (h - dh) / 2, dw, dh)));
            group.Freeze();
            return group;
        }

        // ───────────────────────── The pointer, into the window ─────────────────────────

        /// <summary>
        /// A pointer event at (x, y) of the picture (its own DIPs) goes to the window at the matching spot. The picture shows
        /// the whole window fitted in, keeping its shape, so the spot is found the same way.
        /// </summary>
        private void LivePointer(HostedInstance inst, string kind, double x, double y, bool down, int delta = 0)
        {
            var lw = inst.Window;
            if (!(LiveNative.Bounds(lw.Hwnd) is RECT b)) return;
            if (LiveNative.MapToWindow(inst.Width, inst.Height, b, x, y) is var (sx, sy)) LiveNative.Post(lw.Hwnd, kind, sx, sy, down, delta);
        }

        // ───────────────────────── DWM thumbnails ─────────────────────────

        private int _thumbsPlacedAt;

        /// <summary>After each frame of a view: its DWM-thumbnail pictures are put where the canvas has them now (hidden
        /// during desktop transitions and in fisheye, where they can't follow).</summary>
        private void UpdateLiveThumbnails(bool transitioning)
        {
            if (_plugins == null || _host == null) return;
            var shown = LiveInstances.Where(i => i.Window.Mode == LiveMode.Thumbnail && (i.Pinned ? _pinnedPlugins.Contains(i) : i.Scene == _scene && i.Item != null)).ToList();
            if (shown.Count == 0 && _v.Thumbs == null) return;
            if (_v.Thumbs == null || _v.ThumbsHost != _host.Handle)
            {
                _v.Thumbs?.Dispose();
                _v.Thumbs = new ThumbnailOverlay(_host.Framed ? _host.Handle : IntPtr.Zero);
                _v.ThumbsHost = _host.Handle;
                _thumbsPlacedAt = 0;
            }
            if (shown.Count == 0 || transitioning || _host.Minimized || ViewMode == DisplayMode.Fisheye) { _v.Thumbs.HideAll(); return; }

            var screen = _host.ScreenRect;
            int now = Environment.TickCount;
            if (_thumbsPlacedAt == 0 || unchecked(now - _thumbsPlacedAt) > 500) // its place and Z-order, every half second
            {
                _v.Thumbs.Place(screen, _host.Framed ? IntPtr.Zero : NativeMethods.GetAncestor(_host.Handle, 2 /* GA_ROOT */));
                _thumbsPlacedAt = now;
            }
            double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
            var boxes = new List<(IntPtr, RECT)>();
            foreach (var inst in shown)
            {
                double x = inst.Pinned ? inst.PinX : inst.Item.X - camX, y = inst.Pinned ? inst.PinY : inst.Item.Y - camY;
                var box = new RECT
                {
                    Left = (int)Math.Round(x * _dpiScale), Top = (int)Math.Round(y * _dpiScale),
                    Right = (int)Math.Round((x + inst.Width) * _dpiScale), Bottom = (int)Math.Round((y + inst.Height) * _dpiScale),
                };
                if (box.Right <= 0 || box.Bottom <= 0 || box.Left >= screen.Width || box.Top >= screen.Height) continue; // off screen
                inst.Window.LastDrawn = now;
                boxes.Add((inst.Window.Hwnd, box));
            }
            _v.Thumbs.Show(boxes);
        }

        private void DisposeLiveWindows()
        {
            foreach (var inst in LiveInstances.ToList()) StopLive(inst);
            foreach (var list in _parkedLive.Values) foreach (var (inst, _) in list) StopLive(inst);
            _parkedLive.Clear();
            foreach (var view in _views) { view.Thumbs?.Dispose(); view.Thumbs = null; }
        }

        /// <summary>Test-only (INFINI_TEST_LIVE_WINDOW=title prefix): a live picture of that window at startup, at (300, 300).</summary>
        private void TestLiveWindowAtStart()
        {
            string prefix = Environment.GetEnvironmentVariable("INFINI_TEST_LIVE_WINDOW");
            if (string.IsNullOrEmpty(prefix)) return;
            var w = LiveNative.Windows().FirstOrDefault(x => x.title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            Log.Info($"TEST SWITCH INFINI_TEST_LIVE_WINDOW: {(w.hwnd == IntPtr.Zero ? "no window " + prefix : w.title)}");
            if (w.hwnd != IntPtr.Zero) CreateLiveWindow(w.hwnd, 300, 300);
        }

        // ───────────────────────── From the Window list plugin ─────────────────────────

        /// <summary>The Window list's "live" button (right after a press on it): a picture of that window beside the list.</summary>
        private void OnLiveWindowRequested(HostedInstance from, IntPtr hwnd)
        {
            if (DateTime.UtcNow - from.LastPress > TimeSpan.FromSeconds(3)) { Log.Info($"{from.Name}: asked for a live window without a press; ignored"); return; }
            var view = _views.FirstOrDefault(v => v.Scene == from.Scene && from.Item != null);
            if (view == null) { Log.Info($"{from.Name}: live windows open only beside it on a desktop"); return; }
            WithView(view, () => CreateLiveWindow(hwnd, from.Item.X + from.Item.Width + 24, from.Item.Y));
        }
    }
}
