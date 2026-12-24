using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Navigation;
using InfiniDesktop.Plugins;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// #14/15 (Phase 14, docs/phase14-menus-decisions.md): a view per monitor. The main monitor's is created at startup as
    /// before; the others follow the monitors Windows reports (checked at startup, on display changes and by the health
    /// check). A monitor seen for the first time shows the main monitor's desktop, its view beside the main one the way
    /// the monitors are arranged; after that it shows what it showed last.
    /// </summary>
    internal sealed partial class AppController
    {
        /// <summary>
        /// Test switch: INFINI_FAKE_MONITORS=2 splits the main monitor into a left and a right "monitor". It can also name a
        /// file holding "2" or "1", read at every check, to plug and unplug the pretend one while the app runs.
        /// </summary>
        private static bool FakeTwoMonitors
        {
            get
            {
                string v = Environment.GetEnvironmentVariable("INFINI_FAKE_MONITORS");
                if (v == "2") return true;
                try { return !string.IsNullOrEmpty(v) && System.IO.File.Exists(v) && System.IO.File.ReadAllText(v).Trim() == "2"; }
                catch { return false; }
            }
        }

        /// <summary>Test switch: INFINI_FAKE_SCALES=1.5,3 gives the two pretend monitors scales of their own (mixed DPI).</summary>
        private static (float left, float right) FakeScales(float real)
        {
            var parts = (Environment.GetEnvironmentVariable("INFINI_FAKE_SCALES") ?? "").Split(',');
            float Parse(int i) => parts.Length == 2 && float.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) && f >= 0.5f && f <= 5f ? f : real;
            return (Parse(0), Parse(1));
        }

        private static List<MonitorInfo> CurrentMonitors()
        {
            var all = Monitors.All();
            if (!FakeTwoMonitors) return all;
            var p = all.FirstOrDefault(m => m.Primary) ?? all.FirstOrDefault();
            if (p == null) return all;
            all.Remove(p);
            int mid = p.Bounds.Left + p.Bounds.Width / 2;
            var (scaleL, scaleR) = FakeScales(p.Scale);
            var left = new MonitorInfo { Primary = true, Scale = scaleL, Name = p.Name + "#L", Bounds = p.Bounds, WorkArea = p.WorkArea };
            var right = new MonitorInfo { Primary = false, Scale = scaleR, Name = p.Name + "#R", Bounds = p.Bounds, WorkArea = p.WorkArea };
            left.Bounds.Right = left.WorkArea.Right = mid;
            right.Bounds.Left = right.WorkArea.Left = mid;
            all.Insert(0, left);
            all.Insert(1, right);
            return all;
        }

        /// <summary>One canvas only: the debug popup, the placeholder scene.</summary>
        private bool OneViewOnly => _windowed || _options.Placeholders || _nav == null;

        /// <summary>"Display 2": the monitor's number in Windows' left-to-right, top-to-bottom order (as the surface's menu counts).</summary>
        private static string MonitorLabel(MonitorInfo m, IList<MonitorInfo> all)
        {
            var ordered = all.OrderBy(x => x.Bounds.Left).ThenBy(x => x.Bounds.Top).ToList();
            return $"Display {ordered.IndexOf(m) + 1}";
        }

        /// <summary>
        /// Makes the views match the monitors: one for each that has a canvas (Phase 24, 44: any of them can be turned off,
        /// the main one too), the main monitor's first. New ones open before old ones close, so a desktop shown on both
        /// stays open, and there is always one.
        /// </summary>
        private void SyncMonitors()
        {
            if (_views.Count == 0) return;
            var monitors = CurrentMonitors();
            var primary = monitors.FirstOrDefault(m => m.Primary);
            if (OneViewOnly)
            {
                _views[0].Monitor = primary;
                if (primary != null) _views[0].Label = MonitorLabel(primary, monitors) + " (main)";
                return;
            }
            var unknown = monitors.Where(NewWhileInAWindow).Select(m => m.Name).ToList();
            if (unknown.Count > 0)
            {
                Log.Info($"New monitor(s) {string.Join(", ", unknown)}: no canvas there while the canvas is in a window (Settings turns it on)");
                _settings.IgnoredMonitors.AddRange(unknown);
                ScheduleSettingsSave();
            }
            var wanted = WithCanvas(monitors, IsIgnored);
            if (wanted.Count == 0) return; // none reported (a display driver restarting): as it was

            string Label(MonitorInfo m) => MonitorLabel(m, monitors) + (m.Primary ? " (main)" : "");
            bool mainBefore = _views.Any(v => v.Main);
            var gone = new List<DeskView>();
            var have = new HashSet<string>();
            foreach (var view in _views)
            {
                // The main view follows whichever monitor is the main one; the others keep to theirs.
                var now = view.Main ? wanted.FirstOrDefault(m => m.Primary) : wanted.FirstOrDefault(m => !m.Primary && m.Name == view.Monitor?.Name);
                if (now == null) { gone.Add(view); continue; }
                view.Monitor = now; // its rectangle, work area or scale may have changed
                view.Label = Label(now);
                have.Add(now.Name);
            }
            foreach (var m in wanted)
                if (!have.Contains(m.Name)) OpenView(m, Label(m));
            foreach (var view in gone) CloseView(view);
            PublishSnapshots();
            if (mainBefore != _views.Any(v => v.Main)) // Phase 44: without a canvas the main monitor is Windows' own desktop, icons and all
            {
                if (mainBefore) ExplorerDesktopIcons.RestoreIfHiddenByUs();
                else EnforceExplorerIconsPreference();
            }
            if (gone.Count > 0 || have.Count < wanted.Count) WindowsChangedSoon(); // the taskbars and window lists say which monitor
        }

        /// <summary>The monitors that get a canvas: those not turned off; if that leaves none (the only one was unplugged), the main one.</summary>
        internal static List<MonitorInfo> WithCanvas(IList<MonitorInfo> monitors, Func<MonitorInfo, bool> ignored)
        {
            var on = monitors.Where(m => !ignored(m)).ToList();
            if (on.Count == 0 && monitors.Count > 0) on.Add(monitors.FirstOrDefault(m => m.Primary) ?? monitors[0]);
            return on;
        }

        private bool IsIgnored(MonitorInfo m) => _settings.IgnoredMonitors.Contains(m.Name, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 0.5: while the canvas is only a window on the main monitor (as at the first start), a monitor plugged in for the
        /// first time stays as it is, too, until its canvas is turned on.
        /// </summary>
        private bool NewWhileInAWindow(MonitorInfo m) =>
            !m.Primary && !IsIgnored(m) && _settings.WindowMode == nameof(CanvasWindowMode.Window) && !_settings.MonitorViews.Any(r => r.Monitor == m.Name);

        /// <summary>Phase 44: the main monitor shows Windows' own desktop, not a canvas.</summary>
        private bool MainCanvasOff
        {
            get
            {
                if (OneViewOnly) return false;
                var on = WithCanvas(CurrentMonitors(), IsIgnored);
                return on.Count > 0 && !on.Any(m => m.Primary);
            }
        }

        /// <summary>Phase 24, 44: every monitor, left to right, for the Settings tab: whether it has a canvas, and whether
        /// that can be changed (not for the last one that has it).</summary>
        public IReadOnlyList<(string name, string label, bool canvas, bool canChange)> CanvasMonitors
        {
            get
            {
                var all = CurrentMonitors();
                var on = WithCanvas(all, IsIgnored);
                return all.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top)
                          .Select(m => (m.Name, $"{MonitorLabel(m, all)}{(m.Primary ? ", main" : "")} ({m.Bounds.Width}×{m.Bounds.Height})", on.Contains(m), !on.Contains(m) || on.Count > 1)).ToList();
            }
        }

        /// <summary>Phase 44: does a canvas show on (most of) that monitor? For the control surface's own placement.</summary>
        public bool HasCanvas(MonitorInfo monitor) => WithCanvas(CurrentMonitors(), IsIgnored).Any(m => Monitors.Overlap(m.Bounds, monitor.Bounds) > 0);

        /// <summary>Phase 24: InfiniDesktop shows a canvas on that monitor, or leaves it to Windows' own desktop.</summary>
        public void SetMonitorIgnored(string name, bool ignored)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (ignored && CanvasMonitors.Any(m => m.name == name && m.canvas && !m.canChange)) { NotifySurfaceState(); return; } // the last canvas stays
            _settings.IgnoredMonitors.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (ignored) _settings.IgnoredMonitors.Add(name);
            else if (!_settings.MonitorViews.Any(r => r.Monitor == name) && CurrentMonitors().Any(m => m.Name == name && !m.Primary)) _settings.MonitorViews.Add(new MonitorRecord { Monitor = name });
            _settings.Save();
            Log.Info($"Monitor {name}: {(ignored ? "ignored (no canvas there)" : "shows a canvas")}");
            SyncMonitors();
            SurfacePlacementChanged();
            NotifySurfaceState();
        }

        /// <summary>
        /// Phase 44: the active view's scale. A canvas on the desktop is a child of Explorer's one window across all monitors,
        /// and Windows gives a child window its parent's DPI: every monitor would get the same scale. Its monitor's is right.
        /// </summary>
        private float ViewScale()
        {
            if (_host != null && !_host.Framed && !_windowed && _v.Monitor != null) return _v.Monitor.Scale;
            return GetDpiScale(_host?.Handle ?? IntPtr.Zero);
        }

        /// <summary>Phase 44: the scale a plugin draws its pictures for: the largest among the monitors it shows on.</summary>
        private double PluginScale(HostedInstance inst)
        {
            float scale = 0;
            foreach (var view in _views)
                if (view.Host != null && (view.Scene == inst.Scene || view.PinnedPlugins.Contains(inst) || view.Portals.Any(p => p.Scene == inst.Scene)))
                    scale = Math.Max(scale, view.DpiScale);
            return scale > 0 ? scale : _dpiScale;
        }

        /// <summary>Phase 44: a label's width, whichever views are open (a scene can outlive the view that opened it).</summary>
        private double MeasureLabel(string text, LabelPlacement placement)
        {
            var renderer = _views.FirstOrDefault(v => v.Renderer != null)?.Renderer ?? _renderer;
            return renderer.MeasureLabel(text, placement);
        }

        private string _mainDesktop; // Phase 44: what the main monitor showed when its canvas was turned off

        private void OpenView(MonitorInfo monitor, string label)
        {
            bool main = monitor.Primary; // Phase 44: turned back on; it has no record (its settings are the app's own)
            var rec = main ? null : _settings.MonitorViews.FirstOrDefault(r => r.Monitor == monitor.Name);
            bool firstTime = rec == null && !main;
            if (firstTime) { rec = new MonitorRecord { Monitor = monitor.Name }; _settings.MonitorViews.Add(rec); }
            string elsewhere = _views[0].CurrentFolder;
            var view = new DeskView { Monitor = monitor, Record = rec, Label = label, Main = main };
            _views.Insert(main ? 0 : _views.Count, view);
            Log.Info($"Monitor {label} ({monitor.Name}, {monitor.Bounds}): {(firstTime ? "first time" : "as last time")}");
            Folder.FolderCanvasSource opened = null;
            try { WithView(view, () =>
            {
                CreateViewRendering();
                string last = main ? _mainDesktop : rec.Desktop;
                string desktop = last != null && DesktopExists(last) ? last : main ? _nav.Home : elsewhere;
                var shared = ViewShowing(desktop, view);
                _scene = shared?.Scene ?? new CanvasScene { MeasureLabel = MeasureLabel };
                _zones = shared?.Zones ?? new ZoneSet();
                _renderer.Scene = _scene;
                _renderer.Zones = _zones;
                CreateInteraction();
                _camera.SetViewport(monitor.WorkArea.Width / monitor.Scale, monitor.WorkArea.Height / monitor.Scale);
                (double x, double y)? camera = null;
                if (rec?.CameraX is double cx && rec.CameraY is double cy && NavigationModel.Same(desktop, rec.Desktop)) camera = (cx, cy);
                else if (shared != null) camera = BesideView(shared, monitor);
                if (shared == null) ClaimDesktop(desktop); // a portal onto it, opened before this monitor's view was, is put away
                OpenFolder(desktop, shared?.Source, camera, sharing: shared != null);
                if (shared == null) opened = _source;
                if (OwnsDesktop(view)) LoadPortals();
                CreatePreview();
                Attach();
                if (_settings.CornerMap) ShowCornerMapHere(true);
                RememberCamera();
            }); }
            catch (Exception ex)
            {
                // A graphics driver restarting while the monitor is plugged in, say: without this view, and tried again at
                // the next check, rather than a half-made one failing at every frame.
                Log.Info($"Monitor {label}: its canvas couldn't be opened ({ex.Message}); trying again shortly");
                if (_views.Count > 1) _views.Remove(view);
                try
                {
                    WithView(view, () => { ClosePortals(); DisposePreview(); if (opened != null) UnloadPluginInstances(_scene); });
                    if (view.Source != null && view.SceneHandler != null) view.Source.SceneChanged -= view.SceneHandler;
                    opened?.Dispose();
                    if (_plugins != null && view.Renderer != null) _plugins.ImagesDropped -= view.Renderer.ForgetPluginImages;
                    view.Host?.Dispose();
                    view.Renderer?.Dispose();
                    view.Surface?.Dispose();
                }
                catch (Exception again) { Log.Info("Closing it failed: " + again.Message); }
                return;
            }
            UpdateHoverTracking();
            Invalidate();
        }

        /// <summary>Where a view on <paramref name="monitor"/> looks to continue <paramref name="other"/>'s, as the monitors sit.</summary>
        private static (double x, double y) BesideView(DeskView other, MonitorInfo monitor)
        {
            var o = other.Monitor?.Bounds ?? other.Host?.ScreenRect ?? default;
            float scale = other.DpiScale > 0 ? other.DpiScale : 1f;
            return (other.Camera.X + (monitor.Bounds.Left - o.Left) / scale, other.Camera.Y + (monitor.Bounds.Top - o.Top) / scale);
        }

        /// <summary>A monitor went away, or its canvas was turned off: its view is saved and closed (what it showed comes back with it).</summary>
        private void CloseView(DeskView view)
        {
            if (_views.Count <= 1) return; // there is always one
            if (view.Main) _mainDesktop = view.CurrentFolder;
            Log.Info($"Monitor {view.Label} ({view.Monitor?.Name}): closing its view (unplugged, or its canvas turned off)");
            if (_stripView == view) { _stripView = null; _stripShowing = false; }
            WithView(view, () =>
            {
                RememberCamera();
                AbortTransition();
                bool stillShown = SameDesktop(view).Count() > 1;
                if (stillShown) HandOverDesktop(view); // the other monitor keeps its portals and pinned plugins
                ClosePortals();
                DisposePreview();
                if (_source != null && view.SceneHandler != null) _source.SceneChanged -= view.SceneHandler;
                if (!stillShown)
                {
                    UnloadPluginInstances(_scene);
                    _source?.SaveNow();
                    _source?.Dispose();
                }
                _interaction?.Cancel();
                HideTitleStrip();
                _titleStrip?.Close();
                _titleStrip = null;
                _stripTimer?.Stop();
                ReleaseSurfaceFrom(_host);
                _host?.Dispose();
                _host = null;
                view.Thumbs?.Dispose(); // #12
                view.Thumbs = null;
                if (_plugins != null) _plugins.ImagesDropped -= _renderer.ForgetPluginImages;
                _renderer?.Dispose();
                _surface?.Dispose();
            });
            _views.Remove(view);
            if (_focused == view) FocusView(_views[0]);
            OwnSurface();
            PublishSnapshots();
            ScheduleSettingsSave();
        }

        /// <summary>The camera, a render surface and a renderer for the active view (its scene and zones are set after).</summary>
        private void CreateViewRendering()
        {
            _camera = new KineticCamera();
            // Fatal if this throws for the main monitor (no usable GPU path); Program shuts the app down rather than leave a zombie.
            _surface = new D2DImageSurface(_controlWindow.Handle);
            _renderer = new CanvasRenderer(_scene, _surface.DWriteFactory);
            _surface.RenderTargetCreated += _renderer.OnRenderTargetCreated;
            var surfaceForDevice = _surface;
            _renderer.RenderDevice = () => surfaceForDevice.Device; // Phase 23: live window frames
            _surface.RenderTargetCreated += Bound<Vortice.Direct2D1.ID2D1RenderTarget>(_ => AbortTransition()); // its off-screen layers belonged to the old device
            _surface.RenderTargetCreated += Bound<Vortice.Direct2D1.ID2D1RenderTarget>(_ => { foreach (var p in _portals) p.DisposeContent(); _preview?.DisposeLayers(); });
            _surface.FrontBufferRestored += Invalidate;
            _renderer.Backdrop = DrawPreviewBackdrop;
            _renderer.CustomIconPixels = IconPicture;
            _renderer.MachineStatus = MachineStatus; // Phase 16
            _renderer.LauncherFor = LauncherManifest; // Phase 37
            if (_iconLoader != null) _renderer.IconNeeded += (item, px) => _iconLoader.Request(item, px);
            if (_plugins != null) { _renderer.Plugins = _plugins; _plugins.ImagesDropped += _renderer.ForgetPluginImages; } // (the main one's are set in InitPlugins)
            var other = _views.FirstOrDefault(v => v.Renderer != null && v.Renderer != _renderer)?.Renderer;
            if (other != null) _renderer.CopyIconsFrom(other);
            ApplyRendererSettings();
        }

        /// <summary>The app-wide look on the active view's renderer (each monitor has its own renderer).</summary>
        private void ApplyRendererSettings()
        {
            _renderer.Mode = ViewMode;
            Rendering.SwapChainPresenter.CopyChangesOnly = _settings.CopyChangesOnly; // Phase 36 (a diagnostic switch)
            _renderer.EdgeDotsNearest = _settings.EdgeDotsNearest;
            _renderer.FisheyeFocus = _settings.FisheyeFocus;
            _renderer.LabelGlow = _settings.LabelGlow;
            _renderer.FisheyeLabelMinScale = _settings.FisheyeLabelMinScale;
            _renderer.OutlineActiveWindow = _settings.OutlineActiveWindow; // Phase 43
            _renderer.NoticeTexts = _v == (_focused ?? _v) ? Notices.Current().texts : null; // #75: on the monitor you work on
        }

        /// <summary>
        /// Where the active view looks, remembered: in its desktop's layout if it owns that desktop (the main monitor's, or
        /// the only one showing it), and for the other monitors also in their record, with the desktop.
        /// </summary>
        private void RememberCamera() => RememberCamera(Math.Round(_camera.X), Math.Round(_camera.Y));

        private void RememberCamera(double x, double y)
        {
            if (_source == null) return;
            if (OwnsDesktop(_v)) _source.CameraMoved(x, y, _camera.ViewWidth, _camera.ViewHeight);
            var rec = _v.Record;
            if (rec != null && (rec.CameraX != x || rec.CameraY != y || !NavigationModel.Same(rec.Desktop, _currentFolder)))
            {
                rec.Desktop = _currentFolder;
                rec.CameraX = x;
                rec.CameraY = y;
                ScheduleSettingsSave();
            }
        }

        /// <summary>The settings file, a moment later (several changes in a row are saved once).</summary>
        private void ScheduleSettingsSave()
        {
            if (_settingsSave == null)
            {
                _settingsSave = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
                _settingsSave.Tick += (s, e) => { _settingsSave.Stop(); _settings.Save(); };
            }
            _settingsSave.Stop();
            _settingsSave.Start();
        }

        /// <summary>Hover is tracked while any monitor's desktop has zones, wells or live plugins, or our taskbar (which comes
        /// out when the pointer rests at its edge).</summary>
        private void UpdateHoverTracking()
        {
            if (_mouse == null) return;
            bool any = false;
            foreach (var view in _views)
                any |= view.Zones != null && (view.Zones.Zones.Count > 0 || view.Zones.Wells.Groups.Count > 0) || view.PinnedPlugins.Count > 0
                    || view.Host != null && WithView(view, () => StripSide != TaskbarSide.Off) || _plugins != null && _plugins.Instances.Any(i => i.Live && i.Scene == view.Scene);
            if (_views.Count == 0) any = _zones != null && (_zones.Zones.Count > 0 || _zones.Wells.Groups.Count > 0) || _pinnedPlugins.Count > 0;
            _mouse.TrackHover = any || AnyLivePlugins;
        }

        /// <summary>Every view's snapshot, for the hook thread.</summary>
        private void PublishSnapshots()
        {
            var list = new List<ViewSnapshot>();
            foreach (var view in _views) if (view.Snapshot != null) list.Add(view.Snapshot);
            _snapshots = list.ToArray();
        }
    }
}
