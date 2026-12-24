using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// The current desktop's minimap (design doc §8.3 mode 1, Phase 6 decisions D1–D3):
    ///   • content: zones as tinted rectangles, plugins as flat rectangles, icons as amalgam-colour dots (D1);
    ///   • the camera's view as a bright outline, bookmarks as faint outlines with their names;
    ///   • extent: the content plus ~10 %, or (toggle) the whole canvas, which shows only the view and bookmarks (D2);
    ///   • press and drag (on the outline or anywhere) pans live; a click elsewhere glides there; a click on a bookmark
    ///     goes to it (D3); in draw mode, a drag draws a new bookmark (C3);
    ///   • #1 (Phase 21): the wheel zooms the map around the pointer, in or out (content mode; out as far as the whole
    ///     canvas, resting at the normal fit on the way). The zoomed map follows the view when it
    ///     would leave it, and goes back to the fit with a double-click, the Fit button, or on another desktop.
    /// The content is drawn into a cached drawing that only changes with the desktop; camera moves just redraw the outline.
    /// Mouse and touch both arrive as mouse events (WPF promotes touch).
    /// </summary>
    internal sealed class MinimapView : FrameworkElement, ITouchDrag, ITouchPinch
    {
        private readonly ISurfaceHost _host;
        private MapSnapshot _snapshot = new MapSnapshot();
        private DrawingGroup _content;
        private CanvasRect _extent, _targetExtent;
        private bool _haveExtent;
        private readonly DispatcherTimer _snapshotSoon;
        private readonly DispatcherTimer _ease;

        // Gesture state.
        private Point? _pressAt;
        private bool _dragging;
        private CanvasRect _pressView;         // the camera view when the press began
        private (double x, double y) _grabOffset; // canvas offset from the view's top-left to the grab point
        private MinimapGeometry _frozen;       // the mapping is held still during a gesture (it would chase the view)
        private Point? _drawEnd;

        private MapExtentMode _mode;
        private bool _drawMode;

        /// <summary>Phase 40: carrying a window, a note or the selected icons (middle button, or a finger held still first).</summary>
        private bool _carrying;
        private readonly DispatcherTimer _hold;
        private const double HoldSeconds = 0.5;

        /// <summary>#1: the canvas area a wheel zoom shows (null: the normal fit), and the desktop it was zoomed on.</summary>
        private CanvasRect? _zoom;
        private string _zoomDesktop;
        /// <summary>The smallest canvas width a zoom shows.</summary>
        private const double MinZoomWidth = 500;

        /// <summary>#1: the map was zoomed with the wheel, or went back to the fit (the Fit button follows).</summary>
        public event Action ZoomChanged;
        public bool Zoomed => _zoom != null;

        /// <summary>Raised when draw mode ends by itself (a bookmark was drawn), so the toggle button can follow.</summary>
        public event Action DrawModeEnded;

        public MinimapView(ISurfaceHost host)
        {
            _host = host;
            _mode = host.Settings.MapExtent == "WholeCanvas" ? MapExtentMode.WholeCanvas : MapExtentMode.Content;
            ClipToBounds = true;
            Focusable = false;
            Cursor = Cursors.Hand;
            System.Windows.Input.Stylus.SetIsPressAndHoldEnabled(this, false); // a held finger pans; it isn't a right-click here
            _snapshotSoon = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (s, e) => { _snapshotSoon.Stop(); TakeSnapshot(); }, Dispatcher);
            _snapshotSoon.Stop();
            _ease = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (s, e) => EaseExtent(), Dispatcher);
            _ease.Stop();
            _hold = new DispatcherTimer(TimeSpan.FromSeconds(HoldSeconds), DispatcherPriority.Input, (s, e) => HoldElapsed(), Dispatcher);
            _hold.Stop();
            Loaded += (s, e) => { _host.ContentChanged += OnContentChanged; _host.ViewChanged += OnViewChanged; _host.StateChanged += OnStateChanged; _host.MapDragChanged += OnMapDragChanged; TakeSnapshot(); };
            Unloaded += (s, e) => { _host.ContentChanged -= OnContentChanged; _host.ViewChanged -= OnViewChanged; _host.StateChanged -= OnStateChanged; _host.MapDragChanged -= OnMapDragChanged; };
            IsVisibleChanged += (s, e) => { if (IsVisible) TakeSnapshot(); };
        }

        public MapExtentMode ExtentMode
        {
            get => _mode;
            set
            {
                if (_mode == value) return;
                _mode = value;
                _host.Settings.MapExtent = value == MapExtentMode.WholeCanvas ? "WholeCanvas" : "Content";
                _host.SettingsEdited();
                _haveExtent = false; // a mode switch jumps; only content changes ease
                _ease.Stop();
                SetZoom(null);
                UpdateTargetExtent();
            }
        }

        /// <summary>#1: back to the normal fit (eased).</summary>
        public void ResetZoom()
        {
            if (_zoom == null) return;
            SetZoom(null);
            UpdateTargetExtent();
        }

        private void SetZoom(CanvasRect? zoom)
        {
            bool was = _zoom != null;
            _zoom = zoom;
            if (was != (zoom != null)) ZoomChanged?.Invoke();
        }

        /// <summary>Another desktop: its map starts at the normal fit.</summary>
        private void CheckDesktop()
        {
            string folder = _host.State.CurrentFolder;
            if (string.Equals(folder, _zoomDesktop, StringComparison.OrdinalIgnoreCase)) return;
            _zoomDesktop = folder;
            SetZoom(null);
        }

        public bool DrawMode
        {
            get => _drawMode;
            set { _drawMode = value; Cursor = value ? Cursors.Cross : Cursors.Hand; _drawEnd = null; InvalidateVisual(); }
        }

        private void OnContentChanged()
        {
            if (!IsVisible) return;
            if (!_snapshotSoon.IsEnabled) _snapshotSoon.Start(); // icons arrive in bursts: one snapshot per burst
        }

        private void OnViewChanged()
        {
            if (!IsVisible) return;
            UpdateTargetExtent();
            InvalidateVisual();
        }

        private void OnStateChanged()
        {
            if (!IsVisible) return;
            if (_zoom != null) { CheckDesktop(); UpdateTargetExtent(); }
            InvalidateVisual(); // bookmarks added or renamed
        }

        private void TakeSnapshot()
        {
            if (_zoom != null) CheckDesktop();
            _snapshot = _host.TakeMapSnapshot();
            UpdateTargetExtent();
            RebuildContent();
        }

        private void UpdateTargetExtent()
        {
            var target = _zoom is CanvasRect z ? (CanvasRect)(_zoom = MinimapGeometry.Follow(z, _host.View))
                       : MinimapGeometry.Extent(_mode, MinimapGeometry.WithOthers(_snapshot.ContentBounds, _host.OtherComputers), _host.View, _snapshot.CanvasWidth, _snapshot.CanvasHeight);
            if (!_haveExtent)
            {
                _extent = _targetExtent = target;
                _haveExtent = true;
                RebuildContent();
                return;
            }
            if (Same(target, _targetExtent)) return;
            _targetExtent = target;
            if (!_ease.IsEnabled) _ease.Start(); // it holds still while a finger is down
        }

        private static bool Same(CanvasRect a, CanvasRect b) =>
            Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5 && Math.Abs(a.Width - b.Width) < 0.5 && Math.Abs(a.Height - b.Height) < 0.5;

        /// <summary>The map eases toward a new extent (a quarter of the way per frame) instead of jumping.</summary>
        private void EaseExtent()
        {
            if (_pressAt != null || _carrying) return; // hold still under a finger
            _extent = MinimapGeometry.Lerp(_extent, _targetExtent, 0.25);
            if (Same(_extent, _targetExtent)) { _extent = _targetExtent; _ease.Stop(); }
            RebuildContent();
        }

        private MinimapGeometry Geometry => _pressAt != null || _carrying ? _frozen : new MinimapGeometry(_extent, ActualWidth, ActualHeight);

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            RebuildContent();
        }

        /// <summary>Re-draws the cached content layer for the current extent and size.</summary>
        private void RebuildContent()
        {
            _content = null;
            if (ActualWidth < 2 || ActualHeight < 2 || !_haveExtent) { InvalidateVisual(); return; }
            var g = new MinimapGeometry(_extent, ActualWidth, ActualHeight);
            var group = new DrawingGroup();
            using (var dc = group.Open())
            {
                // The canvas itself, and the void beyond its bounds.
                var (cx, cy, cw, ch) = g.ToMap(new CanvasRect(0, 0, _snapshot.CanvasWidth, _snapshot.CanvasHeight));
                dc.DrawRectangle(Fill(0xFF13161C), null, new Rect(cx, cy, cw, ch));
                bool whole = _mode == MapExtentMode.WholeCanvas;
                if (whole) dc.DrawRectangle(null, new Pen(Fill(0x40FFFFFF), 1), new Rect(cx + 0.5, cy + 0.5, Math.Max(0, cw - 1), Math.Max(0, ch - 1)));
                else dc.DrawRectangle(null, new Pen(Fill(0x307799EE), 1), new Rect(cx, cy, cw, ch)); // D2: the canvas edge, faint, where it's in range
                {
                    // #59 (Phase 18): the whole canvas shows its content too: zones and plugins as translucent panels (as on the
                    // canvas's corner map; outlines looked cluttered, Phase 20), plugins with their last frame, icons as dots of at
                    // least a pixel.
                    double px = 1 / Math.Max(1, VisualTreeHelper.GetDpi(this).DpiScaleX); // one device pixel, in map units
                    var zoneFill = Fill(0x2E5B8DEF);
                    var zoneEdge = whole ? null : new Pen(Fill(0x705B8DEF), 1);
                    foreach (var z in _snapshot.Zones)
                    {
                        var (x, y, w, h) = g.ToMap(z);
                        double round = Math.Min(3, Math.Min(w, h) / 6); // small (whole canvas): square, not a blob
                        dc.DrawRoundedRectangle(zoneFill, zoneEdge, new Rect(x, y, Math.Max(1, w), Math.Max(1, h)), round, round);
                    }
                    var pluginFill = Fill(0x50A0A8B8);
                    foreach (var p in _snapshot.Plugins)
                    {
                        var (x, y, w, h) = g.ToMap(p);
                        dc.DrawRectangle(pluginFill, null, new Rect(x, y, Math.Max(2, w), Math.Max(2, h)));
                    }
                    // Phase 20: each plugin's last frame, scaled into its panel (when it's big enough on the map to see).
                    foreach (var (rect, picture, pw, ph) in _snapshot.PluginPictures)
                    {
                        var (x, y, w, h) = g.ToMap(rect);
                        if (w < 6 || h < 4 || pw <= 0 || ph <= 0) continue;
                        dc.PushTransform(new MatrixTransform(w / pw, 0, 0, h / ph, x, y));
                        dc.DrawDrawing(picture);
                        dc.Pop();
                    }
                    // Dots: a little larger than a pixel, so the colour reads on a high-DPI touch screen (whole canvas: at least a pixel).
                    double r = whole ? Math.Max(px / 2, Math.Min(4, 16 * g.Scale)) : Math.Max(1.5, Math.Min(4, 16 * g.Scale));
                    var brushes = new Dictionary<uint, Brush>();
                    foreach (var (x, y, argb) in _snapshot.Dots)
                    {
                        if (!brushes.TryGetValue(argb | 0xFF000000, out var b)) brushes[argb | 0xFF000000] = b = Fill(argb | 0xFF000000);
                        var (mx, my) = g.ToMap(x, y);
                        dc.DrawRectangle(b, null, new Rect(mx - r, my - r, 2 * r, 2 * r));
                    }
                    foreach (var (rect, name, online) in _snapshot.Machines)
                    {
                        var (x, y, w, _) = g.ToMap(rect);
                        if (w < 24) continue; // too small to label
                        dc.DrawEllipse(Fill(online ? 0xFF5CD178u : 0xFF8C9199u), null, new Point(x + 5, y + 6), 3, 3);
                        var t = Text(name, 10, 0xE6FFFFFF);
                        t.MaxTextWidth = Math.Max(1, w - 12);
                        t.MaxLineCount = 1;
                        t.Trimming = TextTrimming.CharacterEllipsis;
                        dc.DrawText(t, new Point(x + 10, y));
                    }
                }
            }
            group.Freeze();
            _content = group;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Fill(0xFF0B0D11), null, new Rect(0, 0, ActualWidth, ActualHeight));
            if (_content == null) return;
            var g = Geometry;
            dc.DrawDrawing(_content);

            // Boxes with names: bookmarks (D1), other monitors' views (#14), other computers' views (#49). How they look is
            // the settings file's "MapLook" (Phase 28).
            var look = _host.Settings.MapLook;
            foreach (var b in _host.Bookmarks)
                DrawBox(dc, g, b.Rect, b.Global ? "★ " + b.Name : b.Name, look.Bookmarks); // #29: a global one is starred
            foreach (var (other, name) in _host.OtherViews) DrawBox(dc, g, other, name, look.OtherMonitors);
            foreach (var (other, name) in _host.OtherComputers) DrawBox(dc, g, other, name, look.OtherComputers);

            // The camera's view (D1: a bright outline).
            var (vx, vy, vw, vh) = g.ToMap(_host.View);
            var view = new Rect(vx, vy, Math.Max(4, vw), Math.Max(4, vh));
            dc.DrawRectangle(Fill(0x1873A6FF), new Pen(Fill(0xFF9CC2FF), 2), view);

            DrawCarried(dc, g);

            if (_drawMode && _pressAt is Point a && _drawEnd is Point e)
            {
                var r = new Rect(a, e);
                dc.DrawRectangle(Fill(0x30F0C060), new Pen(Fill(0xFFF0C060), 1.5), r);
            }
            else if (_drawMode)
            {
                var hint = Text("Drag to draw a bookmark", 12, 0xC0F0C060);
                dc.DrawText(hint, new Point((ActualWidth - hint.Width) / 2, ActualHeight - hint.Height - 8));
            }
        }

        /// <summary>Phase 40: what a map drag carries (from this map or the corner map): the old spot faded, the picture at the pointer.</summary>
        private void DrawCarried(DrawingContext dc, MinimapGeometry g)
        {
            if (!_host.MapCarrying) return;
            var carried = _host.MapCarried();
            var fade = Fill(0xA613161C);
            foreach (var (_, from, _) in carried)
            {
                var (x, y, w, h) = g.ToMap(from);
                dc.DrawRectangle(fade, null, new Rect(x, y, Math.Max(2, w), Math.Max(2, h)));
            }
            var edge = new Pen(Fill(0xD9FFFFFF), 1);
            foreach (var (item, _, to) in carried)
            {
                var (x, y, w, h) = g.ToMap(to);
                var rect = new Rect(x, y, Math.Max(2, w), Math.Max(2, h));
                if (item.Kind == CanvasItemKind.Plugin)
                {
                    dc.DrawRectangle(Fill(0x8CA0A8B8), edge, rect);
                    if (item.Payload is Plugins.HostedInstance inst && _host.MapPicture(item) is Drawing picture && inst.Width > 0 && inst.Height > 0)
                    {
                        var (px, py, pw, ph) = g.ToMap(Plugins.PluginChrome.Content(to, inst.Top));
                        if (pw >= 6 && ph >= 4)
                        {
                            dc.PushTransform(new MatrixTransform(pw / inst.Width, 0, 0, ph / inst.Height, px, py));
                            dc.DrawDrawing(picture);
                            dc.Pop();
                        }
                    }
                }
                else if (item.Kind == CanvasItemKind.Note) dc.DrawRectangle(Fill(0xE6FAE88C), edge, rect);
                else
                {
                    double r = Math.Max(2, Math.Min(4, 16 * g.Scale));
                    dc.DrawRectangle(Fill(_host.MapDotColor(item) | 0xFF000000), null, new Rect(x + w / 2 - r, y + h / 2 - r, 2 * r, 2 * r));
                }
            }
        }

        private void OnMapDragChanged() { if (IsVisible) InvalidateVisual(); }

        /// <summary>Phase 40: picks up what is under a map point (true: something is carried now).</summary>
        private bool PickUp(Point at)
        {
            if (_drawMode || _content == null || ActualWidth < 2) return false;
            _frozen = new MinimapGeometry(_extent, ActualWidth, ActualHeight);
            var (cx, cy) = _frozen.ToCanvas(at.X, at.Y);
            if (!_host.MapPickUp(cx, cy, 8 / Math.Max(1e-6, _frozen.Scale))) return false;
            _carrying = true;
            Cursor = Cursors.SizeAll;
            return true;
        }

        private void Carry(Point at)
        {
            var (cx, cy) = _frozen.ToCanvas(at.X, at.Y);
            _host.MapCarryTo(cx, cy);
        }

        private void Drop(Point at, bool cancel)
        {
            if (!_carrying) return;
            _carrying = false;
            Cursor = _drawMode ? Cursors.Cross : Cursors.Hand;
            if (cancel) _host.MapCancel();
            else
            {
                var (cx, cy) = _frozen.ToCanvas(at.X, at.Y);
                _host.MapDrop(cx, cy);
            }
            UpdateTargetExtent();
            InvalidateVisual();
        }

        /// <summary>A finger held still on a window or a note (or anywhere, with icons selected): it is picked up.</summary>
        private void HoldElapsed()
        {
            _hold.Stop();
            if (!(_pressAt is Point at) || _dragging || _carrying) return;
            if (!PickUp(at)) return;
            _pressAt = null; // the press is now a carry, not a pan
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.ChangedButton != MouseButton.Middle || e.Handled) return;
            e.Handled = true;
            if (_pressAt != null || _carrying) return;
            if (PickUp(e.GetPosition(this))) CaptureMouse();
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.ChangedButton != MouseButton.Middle || !_carrying) return;
            e.Handled = true;
            var at = e.GetPosition(this);
            bool wasCaptured = IsMouseCaptured;
            Drop(at, cancel: false); // dropped first: losing the capture below would cancel it
            if (wasCaptured) ReleaseMouseCapture();
        }

        // ───────────────────────── Input (D3, C3) ─────────────────────────

        private const double ClickSlop = 6;

        /// <summary>#1: the wheel zooms around the pointer (forward = closer). Not in whole-canvas mode, nor mid-gesture.</summary>
        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            e.Handled = true;
            if (_pressAt != null) return;
            ZoomAt(e.GetPosition(this), Math.Pow(0.8, e.Delta / 120.0));
        }

        /// <summary>#1: zooms the map around a point (factor below 1 zooms in), from the wheel or two fingers (#64).</summary>
        private void ZoomAt(Point p, double factor)
        {
            if (_mode == MapExtentMode.WholeCanvas || !_haveExtent || ActualWidth < 2 || ActualHeight < 2) return;
            CheckDesktop();
            var g = new MinimapGeometry(_extent, ActualWidth, ActualHeight);
            var (cx, cy) = g.ToCanvas(p.X, p.Y);
            var fit = new MinimapGeometry(MinimapGeometry.Extent(_mode, MinimapGeometry.WithOthers(_snapshot.ContentBounds, _host.OtherComputers), _host.View, _snapshot.CanvasWidth, _snapshot.CanvasHeight), ActualWidth, ActualHeight).World;
            var whole = new MinimapGeometry(new CanvasRect(0, 0, _snapshot.CanvasWidth, _snapshot.CanvasHeight), ActualWidth, ActualHeight).World;
            var zoomed = MinimapGeometry.ZoomAround(g.World, cx, cy, factor, MinZoomWidth, fit.Width, whole.Width);
            SetZoom(zoomed);
            if (zoomed is CanvasRect z) { _extent = _targetExtent = z; _ease.Stop(); RebuildContent(); } // the wheel answers at once
            else UpdateTargetExtent();                                                                  // out past the fit: ease back to it
        }

        // #64: two fingers on the map zoom it, as the wheel does. The first finger's press is dropped (no pan, no jump).
        void ITouchPinch.Begin()
        {
            _hold.Stop();
            if (_carrying) Drop(default, cancel: true);
            if (_pressAt == null) return;
            _pressAt = null;
            if (_dragging && !_drawMode) _host.PanEnded();
            _dragging = false;
            _drawEnd = null;
            InvalidateVisual();
        }
        void ITouchPinch.Pinch(Point center, double scale) { if (scale > 0) ZoomAt(center, 1 / scale); }
        void ITouchPinch.End() { }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (_content == null) return;
            if (e.ClickCount == 2 && _zoom != null && !_drawMode) { ResetZoom(); e.Handled = true; return; } // #1
            Press(e.GetPosition(this));
            CaptureMouse();
            e.Handled = true;
        }

        private void Press(Point at)
        {
            _frozen = new MinimapGeometry(_extent, ActualWidth, ActualHeight);
            _pressAt = at;
            _dragging = false;
            _drawEnd = null;
            _pressView = _host.View;
            var (cx, cy) = _frozen.ToCanvas(_pressAt.Value.X, _pressAt.Value.Y);
            // Grabbed inside the outline: keep the grab point under the finger. Elsewhere: the view centres on it once dragging.
            _grabOffset = _pressView.Contains(cx, cy) ? (cx - _pressView.X, cy - _pressView.Y) : (_pressView.Width / 2, _pressView.Height / 2);
        }

        // #64: a finger, through SurfaceTouch (no mouse involved, so no capture either).
        bool ITouchDrag.Down(Point at) { if (_content == null) return false; Press(at); if (!_drawMode) _hold.Start(); return true; }
        void ITouchDrag.Move(Point at) { if (_carrying) Carry(at); else Drag(at); }
        void ITouchDrag.Up(Point at) { _hold.Stop(); if (_carrying) Drop(at, cancel: false); else Release(at); }
        void ITouchDrag.DoubleTap(Point at) { if (_zoom != null && !_drawMode) ResetZoom(); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_carrying && IsMouseCaptured) { Carry(e.GetPosition(this)); return; }
            if (_pressAt == null || !IsMouseCaptured) return;
            Drag(e.GetPosition(this));
        }

        private void Drag(Point p)
        {
            if (_pressAt is not Point start) return;
            if (!_dragging && (p - start).Length < ClickSlop) return;
            _hold.Stop(); // it moved: a pan, not a hold
            _dragging = true;
            if (_drawMode) { _drawEnd = p; InvalidateVisual(); return; }
            var (cx, cy) = _frozen.ToCanvas(p.X, p.Y);
            _host.PanTo(cx - _grabOffset.x, cy - _grabOffset.y, animate: false);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_pressAt == null) return;
            e.Handled = true;
            var p = e.GetPosition(this);
            Release(p);
        }

        private void Release(Point p)
        {
            if (_pressAt is not Point start) return;
            var g = _frozen;
            bool dragged = _dragging;
            _pressAt = null;
            _dragging = false;
            if (IsMouseCaptured) ReleaseMouseCapture();

            if (_drawMode)
            {
                if (dragged && _drawEnd is Point end)
                {
                    var (x0, y0) = g.ToCanvas(start.X, start.Y);
                    var (x1, y1) = g.ToCanvas(end.X, end.Y);
                    var r = CanvasRect.FromCorners(x0, y0, x1, y1);
                    if (r.Width >= 50 && r.Height >= 50) _host.AddBookmark(r);
                    DrawMode = false;
                    DrawModeEnded?.Invoke();
                }
                _drawEnd = null;
                UpdateTargetExtent();
                InvalidateVisual();
                return;
            }
            if (!dragged)
            {
                var (cx, cy) = g.ToCanvas(p.X, p.Y);
                var view = _host.View;
                if (BookmarkAt(g, p) is Bookmark b) _host.GoToBookmark(b);      // bookmarks first, even inside the view
                else if (view.Contains(cx, cy)) { }                          // a tap on the view itself: nothing to do
                else _host.PanTo(cx - view.Width / 2, cy - view.Height / 2, animate: true);
            }
            else _host.PanEnded(); // a paged desktop settles on a page after a live drag (Phase 11)
            UpdateTargetExtent();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (_carrying) { Drop(default, cancel: true); return; }
            if (_pressAt == null) return;
            _pressAt = null;
            if (_dragging && !_drawMode) _host.PanEnded();
            _dragging = false;
            _drawEnd = null;
            UpdateTargetExtent();
            InvalidateVisual();
        }

        /// <summary>The topmost (last drawn) bookmark whose outline contains a map point, or null.</summary>
        private Bookmark BookmarkAt(MinimapGeometry g, Point p)
        {
            var list = _host.Bookmarks;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var (x, y, w, h) = g.ToMap(list[i].Rect);
                if (new Rect(x - 4, y - 4, Math.Max(4, w) + 8, Math.Max(4, h) + 8).Contains(p)) return list[i];
            }
            return null;
        }

        private static Brush Fill(uint argb)
        {
            var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            b.Freeze();
            return b;
        }

        /// <summary>A box on the map with its name inside, cut to the box's width (Phase 28: its look from the settings file).</summary>
        private void DrawBox(DrawingContext dc, MinimapGeometry g, CanvasRect r, string name, BoxLook look)
        {
            var (x, y, w, h) = g.ToMap(r);
            var rect = new Rect(x, y, Math.Max(4, w), Math.Max(4, h));
            Pen pen = null;
            if (look.HasOutline)
            {
                pen = new Pen(Fill(look.OutlineArgb), 1.2);
                if (look.Dashes is double[] dashes) pen.DashStyle = new DashStyle(dashes, 0);
            }
            dc.DrawRectangle(Fill(look.FillArgb), pen, rect);
            if (!look.HasLabel || string.IsNullOrEmpty(name) || rect.Width < 16 || rect.Height < 10) return;
            var t = Text(name, 10, look.LabelArgb);
            t.MaxTextWidth = rect.Width - 6;
            t.MaxLineCount = 1;
            t.Trimming = TextTrimming.CharacterEllipsis;
            dc.PushClip(new RectangleGeometry(rect));
            dc.DrawText(t, new Point(rect.X + 3, rect.Y + 2));
            dc.Pop();
        }

        private FormattedText Text(string s, double size, uint argb) =>
            new FormattedText(s ?? "", System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                              new Typeface("Segoe UI"), size, Fill(argb), VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
