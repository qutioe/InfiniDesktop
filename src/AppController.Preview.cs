using System;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Native;
using InfiniDesktop.Navigation;
using Vortice.Direct2D1;

namespace InfiniDesktop
{
    /// <summary>
    /// The next desktop's background preview with parallax (design doc §6, Phase 4 draft B1–B7), plus the display
    /// settings that switch it and the display modes on and off.
    /// </summary>
    internal sealed partial class AppController
    {
        private AppSettings _settings = new AppSettings();

        /// <summary>
        /// The active view's display mode (#14: per monitor). The main monitor's is the app setting, as before; another
        /// monitor follows it until given its own.
        /// </summary>
        private DisplayMode ViewMode
        {
            get => _v.Record?.DisplayMode != null && Enum.TryParse(_v.Record.DisplayMode, out DisplayMode m) ? m : _settings.Mode;
            set
            {
                if (_v.Record == null) { _settings.Mode = value; _settings.Save(); }
                else { _v.Record.DisplayMode = value.ToString(); ScheduleSettingsSave(); }
            }
        }

        private void SetDisplayMode(DisplayMode mode)
        {
            if (ViewMode == mode) return;
            Log.Info($"Display mode{(_v.Main ? "" : " on " + _v.Label)}: {mode}");
            AbandonDrag();
            ViewMode = mode;
            _renderer.Mode = mode;
            InvalidatePortalContent(); // #40: their edge dots come or go too
            Invalidate();
            NotifySurfaceState();
        }

        private void SetEdgeDotsNearest(bool on)
        {
            if (_settings.EdgeDotsNearest == on) return;
            Log.Info($"Edge dots: {(on ? "nearest edge point" : "direction from center")}");
            _settings.EdgeDotsNearest = on;
            _settings.Save();
            _renderer.EdgeDotsNearest = on;
            InvalidatePortalContent(); // #40
            Invalidate();
            NotifySurfaceState();
        }

        // ───────────────────────── Fisheye input rules (§6.7) ─────────────────────────

        /// <summary>The current fisheye mapping, or null when not in fisheye mode. Same camera snapping as the renderer.</summary>
        private Rendering.FisheyeView? CurrentFisheye()
        {
            if (_renderer.Mode != DisplayMode.Fisheye) return null;
            double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
            return new Rendering.FisheyeView(camX, camY, _camera.ViewWidth, _camera.ViewHeight, _settings.FisheyeFocus);
        }

        /// <summary>
        /// §6.7: no interaction with icons outside the 1:1 focus region (there, presses pan, and the wheel and right-click
        /// treat the point as empty canvas). Always true outside fisheye mode.
        /// </summary>
        private bool CanTouchCanvasAt(int sx, int sy)
        {
            if (!(CurrentFisheye() is Rendering.FisheyeView fe)) return true;
            var (x, y) = ToScreenDip(sx, sy);
            return fe.X.InFocus(x) && fe.Y.InFocus(y);
        }

        /// <summary>Fisheye: a dragged icon (or zone edge) stays at the 1:1 edge while the pointer is out in the periphery…</summary>
        private (int x, int y) ClampToFocus(int sx, int sy)
        {
            if (!(CurrentFisheye() is Rendering.FisheyeView fe) || _host == null) return (sx, sy);
            var f = fe.TouchRect;
            RECT host = _host.ScreenRect;
            int x0 = host.Left + (int)Math.Ceiling(f.X * _dpiScale), x1 = host.Left + (int)Math.Floor(f.Right * _dpiScale) - 1;
            int y0 = host.Top + (int)Math.Ceiling(f.Y * _dpiScale), y1 = host.Top + (int)Math.Floor(f.Bottom * _dpiScale) - 1;
            return (Math.Max(x0, Math.Min(x1, sx)), Math.Max(y0, Math.Min(y1, sy)));
        }

        /// <summary>…and the lens scrolls toward it, faster the further out the pointer is (canvas units per second). An
        /// uncompressed side extends the 1:1 area to the screen edge, so there's nothing to scroll toward there.</summary>
        private (double vx, double vy) FisheyeEdgeScroll(int sx, int sy)
        {
            if (!(CurrentFisheye() is Rendering.FisheyeView fe)) return (0, 0);
            const double Gain = 8; // per second: 100 DIPs past the focus edge → 800 units/s
            var f = fe.TouchRect;
            var (x, y) = ToScreenDip(sx, sy);
            double ox = x < f.X ? x - f.X : x > f.Right ? x - f.Right : 0;
            double oy = y < f.Y ? y - f.Y : y > f.Bottom ? y - f.Bottom : 0;
            return (ox * Gain, oy * Gain);
        }

        /// <summary>
        /// Backlog #35: a click out in the periphery glides the lens there: the canvas point shown under the click (through
        /// the fisheye's compression) becomes the middle of the 1:1 area.
        /// </summary>
        private void FisheyeJumpTo(int sx, int sy)
        {
            if (!(CurrentFisheye() is Rendering.FisheyeView fe)) return;
            var (x, y) = ToScreenDip(sx, sy);
            double cx = fe.X.ToCanvas(x), cy = fe.Y.ToCanvas(y);
            Log.Info($"Fisheye: lens to ({cx:0},{cy:0})");
            _camera.AnimateTo(cx - _camera.ViewWidth / 2, cy - _camera.ViewHeight / 2, seconds: 0.45);
            Invalidate();
        }

        /// <summary>Backlog #7: the preview's look from the settings (also where a forward transition starts).</summary>
        private void ApplyPreviewLook()
        {
            bool blurChanged = BackgroundPreview.Blur != _settings.PreviewBlur;
            BackgroundPreview.Opacity = _settings.PreviewOpacity;
            BackgroundPreview.Blur = _settings.PreviewBlur;
            BackgroundPreview.Scale = _settings.PreviewScale;
            if (blurChanged) _preview?.DisposeLayers(); // its layers' resolutions follow the blur
            if (_preview != null) _preview.Stale = true;
        }

        private void SetBackgroundPreview(bool on)
        {
            if (_settings.BackgroundPreview == on) return;
            _settings.BackgroundPreview = on;
            _settings.Save();
            Log.Info($"Background preview {(on ? "on" : "off")}");
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) WithView(view, () => { if (on) CreatePreview(); else DisposePreview(); }); // every monitor
            Invalidate();
            NotifySurfaceState();
        }

        /// <summary>
        /// Sets up the preview of the desktop the wheel would go to next (Phase 3 draft D1/D7: the next sibling). Called
        /// whenever the current desktop changes, so the next preview is already live before it's needed (§5.3 pre-warming).
        /// </summary>
        private void CreatePreview()
        {
            DisposePreview();
            if (!_settings.BackgroundPreview || _nav == null || _currentFolder == null) return;
            string next = _nav.Sibling(_currentFolder, +1);
            if (next == null || NavigationModel.Same(next, _currentFolder) || !DesktopExists(next)) return;
            // #14: one live copy of a desktop: not when it's on a monitor, in a portal, or another monitor's preview.
            if (LiveElsewhere(next) || _views.Any(v => v != _v && v.Preview != null && NavigationModel.Same(v.Preview.Target, next))) return;

            BackgroundPreview p = null;
            try
            {
                p = new BackgroundPreview
                {
                    Target = NavigationModel.Normalize(next),
                    Scene = new CanvasScene { MeasureLabel = MeasureLabel },
                    Zones = new ZoneSet(),
                    AnchorX = _camera.X,
                    AnchorY = _camera.Y,
                };
                p.Source = CreateSource(p.Target, p.Scene, p.Zones);
                p.Source.LoadLayout();
                p.Zones.Load(p.Source.SavedZones);
                p.Zones.Wells.Load(p.Source.SavedWells); // Phase 13
                p.Source.ZoneAreas = () => p.Zones?.Zones.Select(z => z.Bounds).Concat(p.Zones.Wells.Groups.Select(g => g.Bounds)) ?? Enumerable.Empty<CanvasRect>(); // and wells (Phase 13)

                // Its resting view: where that desktop was last left, as if you had just navigated there.
                var rest = new KineticCamera();
                rest.SetViewport(_camera.ViewWidth, _camera.ViewHeight);
                rest.SetCanvas(p.Scene.Width, p.Scene.Height);
                p.Zones.SetCanvas(p.Scene.Width, p.Scene.Height);
                if (p.Source.SavedCameraX is double sx && p.Source.SavedCameraY is double sy) rest.MoveTo(sx, sy);
                else rest.CenterOn(p.Scene.Width / 2, p.Scene.Height / 2);
                (p.BaseX, p.BaseY) = (rest.X, rest.Y);
                p.Source.PlacementArea = () => new CanvasRect(p.BaseX, p.BaseY, _camera.ViewWidth, _camera.ViewHeight);

                var preview = p;
                p.SceneChangedHandler = () =>
                {
                    if (preview.Zones == null) return;
                    preview.Zones.UpdateMembership(preview.Scene.Items);
                    preview.Zones.Animate(1); // no hover in the preview: outlines at their resting opacity
                    preview.Stale = true;
                    Invalidate();
                };
                p.Source.SceneChanged += p.SceneChangedHandler;
                p.Source.Start();
                LoadPluginInstances(p.Source, p.Scene, live: false, mainDesktop: false); // last frames only, no processes (E5)
                _preview = p;
                Log.Info($"Background preview: {p.Target}");
                Invalidate();
            }
            catch (Exception ex)
            {
                Log.Info($"Background preview of {next} failed: {ex.Message}");
                if (p?.Scene != null) UnloadPluginInstances(p.Scene);
                p?.Dispose();
            }
        }


        /// <summary>
        /// Health check: the next sibling can change while you stay put (a folder added, renamed or deleted next to this one).
        /// Rebuild the preview when it no longer shows the desktop the wheel would go to.
        /// </summary>
        private void CheckPreviewTarget()
        {
            if (!_settings.BackgroundPreview || _nav == null || _currentFolder == null || _transition != null) return;
            if (NavigationModel.Same(_previewGaveUpOn, _currentFolder)) return;
            string next = _nav.Sibling(_currentFolder, +1);
            bool wantNone = next == null || NavigationModel.Same(next, _currentFolder) || !DesktopExists(next)
                         || LiveElsewhere(next) || _views.Any(v => v != _v && v.Preview != null && NavigationModel.Same(v.Preview.Target, next)); // #14
            if (wantNone ? _preview == null : _preview != null && NavigationModel.Same(next, _preview.Target)) return;
            Log.Info("Next desktop changed; rebuilding the background preview");
            CreatePreview();
        }

        private void DisposePreview()
        {
            if (_preview?.Scene != null) UnloadPluginInstances(_preview.Scene);
            _preview?.Dispose();
            _preview = null;
        }

        /// <summary>
        /// Navigating to the previewed desktop: take over its live scene, zones and folder watcher instead of loading the
        /// folder again, and start from the camera position it was showing, so the transition continues from what was on
        /// screen. Returns null if <paramref name="path"/> isn't the previewed desktop.
        /// </summary>
        private (CanvasScene scene, ZoneSet zones, FolderCanvasSource source, (double x, double y) camera)? TakePreviewFor(string path)
        {
            var p = _preview;
            _preview = null;
            if (p == null) return null;
            if (p.Scene == null || p.Source == null || !NavigationModel.Same(path, p.Target)) { UnloadPluginInstances(p.Scene); p.Dispose(); return null; }
            // #88 (Phase 35): arrive where that desktop was left (its saved view), not where the parallax had drifted the
            // preview to while this desktop was panned (it can drift by many screens).
            var camera = (p.BaseX, p.BaseY);
            var adopted = (p.Scene, p.Zones, p.Source, camera);
            p.DetachForAdoption();
            Log.Info($"Adopting the background preview of {path}");
            return adopted;
        }

        /// <summary>Renderer backdrop: the preview layer at its parallax position (screen space, under the grid and icons).</summary>
        private void DrawPreviewBackdrop(ID2D1RenderTarget rt, double viewWidth, double viewHeight)
        {
            var p = _preview;
            var device = _surface.RenderTarget;
            if (p?.Scene == null || device == null) return;
            var (px, py) = p.CameraFor(_camera.X, _camera.Y, _settings.ParallaxFactor, viewWidth, viewHeight);
            if (p.RenderDpi != _dpiScale) p.Stale = true; // moved to a monitor with a different DPI
            try
            {
                if (p.NeedsRender(px, py, viewWidth, viewHeight)) RenderPreview(device, p, px, py, viewWidth, viewHeight);
                p.Failures = 0;
            }
            catch (Exception ex)
            {
                Log.Info("Rendering the background preview failed: " + ex.Message);
                p.DisposeLayers();
                if (++p.Failures >= 3)
                {
                    // Don't retry (and log) every frame: drop it, and don't recreate it for this desktop until navigation.
                    Log.Info("Background preview disabled for this desktop after repeated failures");
                    _previewGaveUpOn = _currentFolder;
                    Later(DisposePreview); // not mid-frame: we're inside its draw
                }
                return;
            }

            var region = p.Region.Value;
            // The enlarged visible area, drawn over the whole screen: the preview at its scale, edge to edge.
            var v = BackgroundPreview.VisibleRect(px, py, viewWidth, viewHeight);
            var src = new Vortice.RawRectF((float)(v.X - region.X), (float)(v.Y - region.Y), (float)(v.Right - region.X), (float)(v.Bottom - region.Y));
            rt.DrawBitmap(p.BlurQuarter.Bitmap, new Vortice.RawRectF(0, 0, (float)viewWidth, (float)viewHeight),
                          (float)BackgroundPreview.Opacity, BitmapInterpolationMode.Linear, src);
        }

        /// <summary>
        /// Renders the region around the preview camera at reduced resolution, then halves it twice: the same cheap blur
        /// as the transition's (Phase 3 draft D9), so the preview and a transition's starting frame look the same.
        /// </summary>
        private void RenderPreview(ID2D1RenderTarget device, BackgroundPreview p, double px, double py, double viewWidth, double viewHeight)
        {
            var region = BackgroundPreview.RegionAround(px, py, viewWidth, viewHeight);
            var dipSize = new System.Drawing.SizeF((float)region.Width, (float)region.Height);
            if (p.Render == null || Math.Abs(p.Render.Size.Width - dipSize.Width) > 0.5 || Math.Abs(p.Render.Size.Height - dipSize.Height) > 0.5)
            {
                p.DisposeLayers();
                System.Drawing.Size Pixels(double resolution) => new System.Drawing.Size(
                    Math.Max(1, (int)(region.Width * _dpiScale * resolution)), Math.Max(1, (int)(region.Height * _dpiScale * resolution)));
                p.Render = device.CreateCompatibleRenderTarget(dipSize, Pixels(BackgroundPreview.RenderResolution), null, CompatibleRenderTargetOptions.None);
                p.BlurHalf = device.CreateCompatibleRenderTarget(dipSize, Pixels(BackgroundPreview.HalfResolution), null, CompatibleRenderTargetOptions.None);
                p.BlurQuarter = device.CreateCompatibleRenderTarget(dipSize, Pixels(BackgroundPreview.BlurResolution), null, CompatibleRenderTargetOptions.None);
            }

            p.Render.BeginDraw();
            _renderer.DrawDesktopInto(p.Render, p.Scene, p.Zones, region.X, region.Y, region.Width, region.Height,
                                      _dpiScale * (float)BackgroundPreview.RenderResolution, iconDpiScale: _dpiScale);
            p.Render.EndDraw();

            var full = new Vortice.RawRectF(0, 0, dipSize.Width, dipSize.Height);
            var source = p.Render.Bitmap;
            foreach (var level in new[] { p.BlurHalf, p.BlurQuarter })
            {
                level.BeginDraw();
                level.Clear(new Vortice.Mathematics.Color4(0f, 0f, 0f, 0f));
                level.DrawBitmap(source, full, 1f, BitmapInterpolationMode.Linear, null);
                level.EndDraw();
                source = level.Bitmap;
            }
            p.Region = region;
            p.RenderDpi = _dpiScale;
            p.Stale = false;
        }
    }
}
