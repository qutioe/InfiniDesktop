using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Input;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;
using InfiniDesktop.Navigation;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop
{
    /// <summary>
    /// Owns the app's pieces and the render-on-demand loop (design doc §1.3):
    /// <see cref="CompositionTarget.Rendering"/> is subscribed only while something is dirty, a drag is in progress,
    /// or momentum is coasting. Once everything settles it unsubscribes, and an idle canvas does no per-frame work.
    /// </summary>
    internal sealed partial class AppController : IDisposable
    {
        /// <summary>What the hook thread needs to hit-test, published atomically after each frame/attach.</summary>
        private sealed class ViewSnapshot
        {
            public IntPtr HostHwnd;
            public IntPtr SurfaceHwnd; // the WPF window showing the canvas
            public bool Framed;        // #5: in a window of its own (only that window counts as canvas)
            public RECT HostRect;
            public double CameraX, CameraY, Scale;
        }

        private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(2);
        private static readonly double TicksPerSecond = Stopwatch.Frequency;

        private readonly AppOptions _options;
        private bool _windowed => _options.Windowed;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

        private ShellIconLoader _iconLoader;  // null in placeholder mode
        private NavigationModel _nav;         // null in placeholder mode
        private HwndSource _controlWindow;
        private DesktopMouseHook _mouse;
        private DesktopIconHitTester _iconHitTester;
        private DispatcherTimer _healthTimer;
        private TrayIcon _tray;
        private uint _taskbarCreatedMsg;
        private int _hookCallbacksAtLastCheck;
        private POINT _cursorAtLastCheck;


        private bool _renderLoopActive;
        private long _lastTickTimestamp;
        private TimeSpan _lastRenderingTime;
        private int _framesThisBurst;

        public AppController(AppOptions options) { _options = options; }

        public void Start()
        {
            Log.Info($"Starting ({_options}); OS {Environment.OSVersion.Version}");
            _views.Add(_v); // the main monitor's view (#14: the others follow in SyncMonitors)
            _focused = _v;
            _scene = new CanvasScene();

            // Hidden top-level window: D3D9 focus window + receives broadcasts that child windows never see
            // (TaskbarCreated = explorer restarted, display/work-area changes).
            _controlWindow = new HwndSource(new HwndSourceParameters("InfiniDesktop Control")
            {
                WindowStyle = WS_POPUP,
                ExtendedWindowStyle = WS_EX_TOOLWINDOW,
                Width = 0,
                Height = 0,
            });
            _controlWindow.AddHook(ControlWndProc);
            _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
            _settings = AppSettings.Load();
            bool welcome = _settings.FirstStart && !_windowed && !_options.Placeholders;
            if (welcome)
            {
                _settings.StartInAWindow(CurrentMonitors().Where(m => !m.Primary).Select(m => m.Name));
                _settings.Save();
                Log.Info("First start: the canvas opens in a window");
            }
            Canvas.NoteLook.Measure = Rendering.NoteText.Measure; // #70: notes sized by DirectWrite
            Folder.FolderCanvasSource.ShowDotFiles = _settings.ShowDotFiles; // #84
            Folder.FolderCanvasSource.HistoryDays = _settings.LayoutHistoryDays; // #73
            ReshapeDefaultBackground();

            // Tray first: whatever goes wrong after this, the user can still exit.
            _tray = new TrayIcon(onReattach: () => { Log.Info("Manual re-attach"); Attach(); }, onExit: () => Application.Current.Shutdown(),
                                 onEditZones: SetZoneEditMode,
                                 explorerIconsVisible: ExplorerDesktopIcons.AreVisible, setExplorerIconsVisible: SetExplorerIconsVisible);
            _tray.AddDisplayMenu(() => (_settings.BackgroundPreview, ViewMode, _settings.EdgeDotsNearest), SetBackgroundPreview, SetDisplayMode, SetEdgeDotsNearest);

            CreateViewRendering(); // camera, render surface, renderer
            _scene.MeasureLabel = MeasureLabel;
            WellSet.MeasureLabel = text => MeasureLabel(text, LabelPlacement.Right); // wells' labels, as they're drawn
            ApplyPreviewLook();

            _zones = new ZoneSet();
            _renderer.Zones = _zones;
            CreateInteraction();

            if (_options.Placeholders)
            {
                _scene.AddPlaceholders();
            }
            else
            {
                _iconLoader = new ShellIconLoader();
                _iconLoader.Completed += r => _dispatcher.BeginInvoke(new Action(() => OnIconLoaded(r)));
                _renderer.IconNeeded += (item, px) => _iconLoader.Request(item, px);
                _nav = new NavigationModel(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)) { PreferredOrder = _settings.TopLevelOrder };
                InitPlugins();
                InitRemote(); // Phase 12: plugins on other computers
                InitMachines(); // Phase 16: machine areas, sending files
                InitVirtualDesktops();
                InitPinned(); // Phase 17: pinned folders, Send to for virtual desktops
                InitShellIcons(); // Phase 19: This PC, Recycle Bin… (before the first desktop is read)
                InitBookmarks(); // Phase 21: global bookmarks, view links
                OpenFolder(_options.Folder);
                LoadPortals();
                CreatePreview();
            }

            _iconHitTester = new DesktopIconHitTester();
            InstallMouseHook();
            RefreshZoneMembership();
            _hideExplorerIcons = LoadHidePreference();
            EnforceExplorerIconsPreference();

            if (!_windowed) _v.Monitor = CurrentMonitors().FirstOrDefault(m => m.Primary); // #14: the main view's monitor (its work area)
            if (!MainCanvasOff) Attach(); // never throws; failures are retried by the health check (Phase 44: not where the canvas is off)
            SyncMonitors(); // #14: the other monitors' views
            if (_options.EditZones) _tray.EditZonesChecked = true; // goes through the menu item so its check mark matches
            InitSurface();
            StartNotices(); // #75
            if (_settings.ShowWelcome) ShowWelcome(); // from the first start until it's closed
            StartCoverWatch(); // #77
            StartUpdateWatch(); // Phase 35: a newer package is offered
            if (_nav != null) StartOtherViewsPolling(); // #49
            if (_nav != null) StartRuleClock();
            if (_nav != null) InitTouch();
            if (_settings.CornerMap && _nav != null) SetCornerMap(true);
            if (_nav != null && _options.ViewLink != null) Later(() => FollowViewLink(_options.ViewLink)); // #28: started from a view link
            if (_nav != null) Later(TestLiveWindowAtStart, DispatcherPriority.ApplicationIdle); // #12: test-only switch

            _healthTimer = new DispatcherTimer(HealthCheckInterval, DispatcherPriority.Background, (s, e) => HealthCheck(), _dispatcher);
            _healthTimer.Start();
            StartComeBack(); // #76 (Phase 40): the watcher, start with Windows
        }

        /// <summary>Interaction is bound to one scene + zone set, so each desktop gets a fresh one.</summary>
        private void CreateInteraction()
        {
            _interaction?.Cancel();
            _interaction = new CanvasInteraction(_scene, _camera, _zones)
            {
                ScreenToCanvas = ScreenToCanvas,
                DpiScale = () => _dpiScale,
                CanTouchItemsAt = CanTouchCanvasAt,
                ClampPointer = ClampToFocus,
                EdgeScroll = FisheyeEdgeScroll,
                SnapToCanvasGrid = () => _source?.SnapToGrid == true,
                CanvasGridStep = () => _source?.SnapStep ?? 0, // #89
            };
            _interaction.Changed += Invalidate;
            _interaction.PeripheryClicked += FisheyeJumpTo;
            HookWells(); // Phase 13
            HookMachines(); // Phase 16
            _interaction.OpenRequested += Open;
            _interaction.RuleEditRequested += z => Later(() => OpenZoneRuleEditor(z)); // a modal dialog: not from inside the frame
            _interaction.DroppedOnFolder += OnDroppedOnFolder;
            _interaction.OverlayDropTarget = (sx, sy) =>
                _surfaceWindow?.VirtualDesktopAt(sx, sy) is string vd ? new VirtualDropTarget(vd) // Phase 7 A4: onto its entry on the control surface
                : PortalAt(sx, sy).portal is Portals.Portal pt && Virtual.VirtualPaths.IsVirtual(pt.Target) ? new VirtualDropTarget(pt.Target) // …or into a portal of it
                : PortalAt(sx, sy) is var (pf, part) && pf != null && part == Portals.PortalPart.Content ? new PortalDropTarget(pf) // #11: into a folder's portal
                : _pinnedPlugins.Count == 0 ? null : PluginAt(sx, sy) is var hit && hit != null && hit.Inst.Pinned ? hit.Inst : (object)null;
            _interaction.DroppedOnOverlay += (items, target, ctrl) =>
            {
                if (target is Plugins.HostedInstance inst) DropOntoPlugin(inst, items, _lastUpPoint.x, _lastUpPoint.y, ctrl);
                else if (target is VirtualDropTarget vt) AddToVirtual(vt.Path, items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null).Select(i => i.Path).ToList());
                else if (target is PortalDropTarget pd) DropIntoPortal(pd.Portal, items, ctrl); // #11
            };
            _interaction.ItemsMoved += items =>
            {
                RecordMoves(_interaction.MoveOrigins.Where(o => items.Contains(o.item))); // #72 (Phase 40)
                foreach (var i in items) if (i.Payload is Plugins.HostedInstance moved && moved.Maximized) moved.Maximized = false; // #85: dragged away, it keeps its size
                if (items.Any(i => i.Kind == CanvasItemKind.Plugin)) SavePluginInstances(_scene);
                foreach (var item in items) _source?.ItemMoved(item);
                RefreshZoneMembership(); // an icon dropped into a collapsed zone disappears into its bundle
            };
            _interaction.ZonesChanged += () =>
            {
                var zonesBefore = ZonesForUndo(); // #72
                RefreshZoneMembership();
                _source?.ZonesChanged(_zones.Zones);
                RecordZones(zonesBefore);
            };
            // #37: Alt released on its own makes the program with the focus open its menu bar (the canvas never takes the
            // focus). A keystroke of the unassigned key 0xE8 while Alt is down tells Windows Alt was part of a combination.
            _interaction.AltZoneStarted += () =>
            {
                keybd_event(0xE8, 0, 0, UIntPtr.Zero);
                keybd_event(0xE8, 0, 0x0002 /* KEYUP */, UIntPtr.Zero);
            };
        }

        /// <summary>
        /// Makes <paramref name="folder"/> the current desktop: its items, zones, file watcher and saved view. Used at
        /// startup and for every navigation. The previous folder must already be closed.
        /// </summary>
        /// <param name="adopted">The folder's source when it is already live (the background preview's, matching
        /// <see cref="_scene"/> and <see cref="_zones"/>), or null to load it.</param>
        /// <param name="camera">Start from this camera position instead of the saved one.</param>
        /// <param name="sharing">#14: <paramref name="adopted"/> is another monitor's desktop, shown there too (its zones,
        /// wells and plugin instances are already loaded).</param>
        private void OpenFolder(string folder, FolderCanvasSource adopted = null, (double x, double y)? camera = null, bool sharing = false)
        {
            _currentFolder = NavigationModel.Normalize(folder);
            _desktopOpenedTick = unchecked((uint)Environment.TickCount); // the idle clock for going Home (#10) starts over
            _source = adopted ?? CreateSource(_currentFolder, _scene, _zones);
            _v.SceneHandler = Bound(() => { RefreshZoneMembership(); ScheduleZoneRules(); });
            _source.SceneChanged += _v.SceneHandler;
            _v.Owner = !sharing; // #14: on a desktop another monitor shows, that one keeps owning it

            // Position the camera before items are placed: new items go where the user is looking.
            _source.LoadLayout();
            _camera.SetCanvas(_scene.Width, _scene.Height); // #8: this desktop's shape
            _zones.SetCanvas(_scene.Width, _scene.Height);
            ApplyPanPolicy(); // Phase 11: this desktop's pan mode
            if (adopted == null) { _zones.Load(_source.SavedZones); _zones.Wells.Load(_source.SavedWells); }
            var wellsSource = _source; // Phase 13: wells are saved with this desktop
            var wells = _zones.Wells;
            if (!sharing) wells.Changed += () => wellsSource.WellsChanged(wells.Groups);

            if (_camera.ViewWidth <= 0)
            {
                RECT screen = GetDesiredScreenRect();
                float dpi = _v.Monitor?.Scale ?? GetDpiScale(IntPtr.Zero);
                _camera.SetViewport(screen.Width / dpi, screen.Height / dpi);
            }
            if (camera is var (cx, cy)) _camera.MoveTo(cx, cy);
            else if (_source.SavedCameraX is double sx && _source.SavedCameraY is double sy) _camera.MoveTo(sx, sy);
            else _camera.CenterOn(_scene.Width / 2, _scene.Height / 2);
            _cameraCentered = true;
            _camera.SnapToPageNow(); // a paged desktop opens on a page (the preview's parallax position needn't be one)
            if (!sharing) BindSourceToView(); // new files go where this view looks, clear of zones and wells

            _source.Start();
            if (!sharing)
            {
                UnloadPluginInstances(_scene); // an adopted preview scene held them as non-interactive previews
                LoadPluginInstances(_source, _scene, live: true, mainDesktop: true);
                RestoreLive(_scene, _currentFolder); // #12: its live window pictures, if it had any this run
            }
            _renderer.Breadcrumb = _nav.Breadcrumb(_currentFolder).Select(c => c.label).ToList();
            _renderer.History = (_history.CanGoBack, _history.CanGoForward);
            LoadBookmarksAndShortcuts();
            WindowsChangedSoon(); // Phase 44: this desktop's windows on the taskbars and lists
            ScheduleZoneRules();
            ApplyBackgrounds();
            NotifySurfaceState();
            NotifySurfaceContent();
        }

        // ───────────────────────── Desktop layer attach / re-hook ─────────────────────────

        private void Attach()
        {
            ReleaseSurfaceFrom(_host); // it would be destroyed with a window that owns it
            _host?.Dispose();
            _host = null;
            _view = null;

            var target = _windowed ? new DesktopLayerTarget { Mode = DesktopLayerMode.Windowed } : InWindow ? FramedTarget() : DesktopLayer.Find();
            if (target == null)
            {
                Log.Info("Attach failed; will retry on next health check");
                return;
            }
            Log.Info($"Attaching: {target}");

            try
            {
                bool framed = target.Mode == DesktopLayerMode.Framed;
                _host = new DesktopHostWindow(target, CreateContent(), framed ? SavedWindowBounds() : GetDesiredScreenRect(), framed && WindowBorderlessSetting);
                _host.AddHook(TouchWndProc);

                if (framed) HookFrame(_host);
            }
            catch (Exception ex)
            {
                // e.g. Explorer tore the parent down between Find() and here, mid-restart.
                Log.Info($"Creating the host window failed ({ex.Message}); will retry on next health check");
                _host = null;
                return;
            }

            // Open Explorer's process for icon hit-testing now, not inside the first (time-limited) hook callback.
            IntPtr defView = target.DefView;
            if (defView != IntPtr.Zero) _mouse.Post(() => _iconHitTester.Prime(defView));

            UpdateViewport();
            if (!_cameraCentered) // placeholder mode; folder mode positions the camera in Start()
            {
                _camera.CenterOn(_scene.Width / 2, _scene.Height / 2);
                _cameraCentered = true;
            }
            PublishView();
            Invalidate();
            UpdateStripTimer();
            OwnSurface();
        }

        /// <summary>A fresh Image per host window (a visual can't be root of two HwndSources); the D3DImage itself is shared.</summary>
        private UIElement CreateContent()
        {
            var image = new Image { Source = _surface.Image, Stretch = Stretch.Fill };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
            return image;
        }

        private RECT GetDesiredScreenRect()
        {
            RECT work = _v.Monitor?.WorkArea ?? GetPrimaryWorkArea(); // #14: the active view's monitor
            if (!_windowed) return work;
            // Debug window: 1280x800 centered in the work area.
            int w = Math.Min(1280, work.Width), h = Math.Min(800, work.Height);
            int x = work.Left + (work.Width - w) / 2, y = work.Top + (work.Height - h) / 2;
            return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }

        /// <summary>
        /// #63 (Phase 29): the canvas reaches the screen through a swap chain, unless the settings say WPF, or ("Auto") over
        /// Remote Desktop (no GPU to speak of; WPF's path falls back to software there) or before Windows 8.1 (no frame-latency wait).
        /// </summary>
        private bool UseSwapChain
        {
            get
            {
                if (_settings.Renderer == "WPF") return false;
                if (_settings.Renderer == "SwapChain") return true;
                const int SM_REMOTESESSION = 0x1000;
                return GetSystemMetrics(SM_REMOTESESSION) == 0 && Environment.OSVersion.Version >= new Version(6, 3);
            }
        }

        [System.Runtime.InteropServices.DllImport("user32")] private static extern int GetSystemMetrics(int index);

        private void UpdateViewport()
        {
            var rect = _host.ScreenRect;
            _viewportRect = rect;
            _dpiScale = ViewScale(); // Phase 44: this monitor's own
            _surface.Resize(rect.Width, rect.Height, 96f * _dpiScale);
            _surface.PresentIn(UseSwapChain || !_surface.WpfPathWorks ? _host.SurfaceHandle : IntPtr.Zero); // #63
            _camera.SetViewport(rect.Width / _dpiScale, rect.Height / _dpiScale);
            _camera.SnapToPageNow(); // page length is a share of the view (Phase 11)
            foreach (var p in _portals) { p.FitToView(_camera.ViewWidth, _camera.ViewHeight); p.DisposeContent(); }
            foreach (var inst in _pinnedPlugins) FitPinned(inst);
            if (_plugins != null) foreach (var inst in _plugins.Instances.Where(i => i.Live)) _plugins.SendResize(inst); // the pixel scale may have changed
        }

        private void InstallMouseHook()
        {
            _mouse?.Dispose();
            _mouse = new DesktopMouseHook { IsCanvasPoint = IsCanvasPoint };

            _mouse.DragStarted += WakeFromHookThread;
            _mouse.DragEnded += WakeFromHookThread;
            _mouse.Hover += OnHookHover;
            UpdateHoverTracking();
            _mouse.ClaimSideButtons = _nav != null && !_zones.EditMode;
            _hookCallbacksAtLastCheck = _mouse.CallbackCount;
            GetCursorPos(out _cursorAtLastCheck);
        }

        /// <summary>
        /// Windows silently removes a low-level hook whose callbacks exceed LowLevelHooksTimeout (e.g. after a long system
        /// stall), and panning would just stop working. If the cursor moved since the last check but the hook saw nothing,
        /// reinstall it.
        /// </summary>
        private void CheckMouseHook()
        {
            int callbacks = _mouse.CallbackCount;
            bool cursorMoved = GetCursorPos(out POINT cursor) && (cursor.X != _cursorAtLastCheck.X || cursor.Y != _cursorAtLastCheck.Y);
            if (cursorMoved && callbacks == _hookCallbacksAtLastCheck)
            {
                Log.Info("Mouse hook appears dead (cursor moved, no callbacks); reinstalling");
                InstallMouseHook();
                if (GestureUnderway()) AbandonDrag(); // its button-up went to the dead hook
                return;
            }
            _hookCallbacksAtLastCheck = callbacks;
            _cursorAtLastCheck = cursor;
        }

        private void HealthCheck()
        {
            CheckMouseHook();
            SyncMonitors();                        // #14: monitors came or went
            foreach (var view in _views.ToArray()) WithView(view, HealthCheckView);
            UpdateMachines();                      // Phase 16: health lines for the machine areas on screen
            CheckPinnedFolders();                  // Phase 17: a pinned folder came or went
            CheckShellIcons();                     // Phase 19: Windows' icon settings, the Recycle Bin full or empty
            EnforceExplorerIconsPreference();      // Explorer shows its icons again after a restart or view refresh
        }

        /// <summary>The active view's part of the health check: its window, its place, its desktop.</summary>
        private void HealthCheckView()
        {
            if (_host == null) { Attach(); return; }

            string problem = DesktopLayer.Diagnose(_host.Target, _host.Handle);
            if (problem != null)
            {
                Log.Info($"Re-hook: {problem}");
                Attach();
                return;
            }

            // Compare against where the window *actually* is on screen, not where we last put it. E.g. plugging in a monitor
            // left of the primary moves the virtual-screen origin, so our parent-relative position lands somewhere else.
            RECT desired = GetDesiredScreenRect();
            float dpi = ViewScale();
            GetWindowRect(_host.Handle, out RECT actual);
            if (_host.Framed) OnFrameChanged();
            else if (!desired.Equals(actual) || !desired.Equals(_host.ScreenRect) || dpi != _dpiScale)
            {
                Log.Info($"Work area/position/DPI changed: want {desired} @ {dpi}x, window at {actual}");
                _host.Place(desired);
                UpdateViewport();
                PublishView();
                Invalidate();
                SurfacePlacementChanged();
            }

            if (!_surface.IsHealthy) Invalidate(); // lets Render() retry GPU recovery (it throttles itself)
            CheckPreviewTarget();                  // a sibling folder added/renamed/deleted changes what "next" is
            CheckIdleHome();                       // backlog #10
            CheckWellFolders();                    // Phase 13: a well's folder came or went
        }

        private IntPtr ControlWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // While a shell menu is up, its handler draws and fills submenus (Send to, Open with, New) through the owner.
            if (ShellContextMenu.Active != null && ShellContextMenu.Active.HandleOwnerMessage(msg, wParam, lParam, out IntPtr menuResult))
            {
                handled = true;
                return menuResult;
            }
            return ControlWndProcCore(msg, wParam, lParam, ref handled);
        }

        private IntPtr ControlWndProcCore(int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == 0x004A /* WM_COPYDATA */ && (HandleAddToMessage(lParam) || HandleViewMessage(lParam))) { handled = true; return (IntPtr)1; } // Phase 17: Send to
            const int WM_CLOSE = 0x0010, WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
            const int WM_KEYUP = 0x0101, WM_CHAR = 0x0102, WM_SYSKEYUP = 0x0105;
            if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYUP || msg == WM_CHAR) &&
                PluginKey(msg, (int)wParam.ToInt64(), msg == WM_CHAR ? ((char)wParam.ToInt64()).ToString() : null))
            {
                handled = true; // E4: a focused plugin instance gets the keyboard
                return IntPtr.Zero;
            }
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                bool repeat = (lParam.ToInt64() & (1L << 30)) != 0; // auto-repeat: never re-fire Delete/Enter/F2
                if (HandleKey((int)wParam.ToInt64(), alt: msg == WM_SYSKEYDOWN, repeat)) { handled = true; return IntPtr.Zero; }
            }
            if (msg == WM_CLOSE)
            {
                // "taskkill /IM InfiniDesktop.exe" (without /F) and similar polite requests: shut down cleanly so the
                // layout is saved and anything we changed (Explorer's icons) is put back.
                Log.Info("WM_CLOSE received; shutting down");
                _dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown()));
                handled = true; // don't let DefWindowProc destroy the window before the clean shutdown runs
                return IntPtr.Zero;
            }
            if (msg == (int)_taskbarCreatedMsg && _taskbarCreatedMsg != 0)
            {
                Log.Info("TaskbarCreated: explorer restarted; checking the hook shortly");
                // Give explorer a moment to rebuild Progman/DefView before poking it. The health check re-attaches
                // only if needed (the periodic check may already have caught the restart).
                var t = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromSeconds(1.5) };
                t.Tick += (s, e) => { t.Stop(); HealthCheck(); };
                t.Start();
            }
            else if ((msg == WM_SETTINGCHANGE && (uint)wParam.ToInt64() == 0x0014 /* SPI_SETDESKWALLPAPER */) || msg == 0x0015 /* WM_SYSCOLORCHANGE: the desktop colour */)
            {
                _dispatcher.BeginInvoke(new Action(OnWindowsWallpaperChanged), DispatcherPriority.Background);
            }
            else if (msg == WM_DISPLAYCHANGE || (msg == WM_SETTINGCHANGE && (uint)wParam.ToInt64() == SPI_SETWORKAREA))
            {
                _dispatcher.BeginInvoke(new Action(HealthCheck), DispatcherPriority.Background);
            }
            return IntPtr.Zero;
        }

        // ───────────────────────── Render-on-demand loop ─────────────────────────

        /// <summary>Marks the canvas dirty and makes sure exactly one more frame (at least) gets drawn.</summary>
        private void Invalidate()
        {
            // #14: every monitor's view. Most changes are to things they may share (a desktop, plugin frames, settings);
            // a view that doesn't need it redraws once for nothing.
            foreach (var view in _views)
            {
                view.Dirty = true;
                if (view.Transition != null) view.IncomingStale = true; // something in the incoming desktop changed
            }
            if (_views.Count == 0) { _dirty = true; if (_transition != null) _incomingStale = true; }
            EnsureRenderLoop();
        }

        /// <summary>
        /// Only this screen rectangle (DIPs) of the active view changed (e.g. a plugin's new frame): redraw just it, unless a
        /// full frame is due anyway. Review 2.6 (Phase 35): per view; the caller asks each monitor's view in turn (before,
        /// with two monitors every plugin frame redrew both monitors whole).
        /// </summary>
        private void InvalidateRegion(System.Drawing.RectangleF rect)
        {
            rect.Intersect(new System.Drawing.RectangleF(0, 0, (float)_camera.ViewWidth, (float)_camera.ViewHeight));
            if (rect.Width <= 0 || rect.Height <= 0) return;
            _dirtyRegion = _dirtyRegion is System.Drawing.RectangleF r ? System.Drawing.RectangleF.Union(r, rect) : rect;
            EnsureRenderLoop();
        }

        /// <summary>Review 2.6: the active view only needs a whole frame (other monitors aren't touched).</summary>
        private void InvalidateThisView()
        {
            if (_views.Count == 0) { Invalidate(); return; }
            _v.Dirty = true;
            if (_v.Transition != null) _v.IncomingStale = true;
            EnsureRenderLoop();
        }

        private void WakeFromHookThread() => _dispatcher.BeginInvoke(new Action(EnsureRenderLoop), DispatcherPriority.Send);

        private void EnsureRenderLoop()
        {
            if (!_renderLoopActive)
            {
                _renderLoopActive = true;
                _lastTickTimestamp = Stopwatch.GetTimestamp();
                _framesThisBurst = 0;
                CompositionTarget.Rendering += OnRendering;
            }
            RequestFrameNow();
        }

        /// <summary>
        /// Review 2.2 (Phase 35): something changed (a plugin's new frame, a press, a move): draw it now, not at WPF's next
        /// tick. WPF ticks with the main monitor (every 33 ms at 30 Hz), so waiting for it added up to a whole refresh. Only
        /// with a swap chain, which still holds drawing back until the screen can take the frame. Requests in one burst
        /// make one frame.
        /// </summary>
        private void RequestFrameNow()
        {
            if (_frameNowPosted || !FrameNow || !_views.Any(v => v.Surface?.UsingSwapChain == true)) return;
            _frameNowPosted = true;
            _dispatcher.BeginInvoke(new Action(() => { _frameNowPosted = false; FrameWhenReady(); }), DispatcherPriority.Render);
        }

        private bool _frameNowPosted;
        // Off by default: measured with DualProbe (Phase 35), it made no difference to the delay (Windows composes the canvas
        // on the screen's own clock). INFINI_FRAME_NOW=1 turns it on, for measuring.
        private static readonly bool FrameNow = Environment.GetEnvironmentVariable("INFINI_FRAME_NOW") == "1";

        private void StopRenderLoop()
        {
            if (!_renderLoopActive) return;
            CompositionTarget.Rendering -= OnRendering;
            _renderLoopActive = false;
            if (_framesThisBurst > 1) // single redraws (an icon arriving, a selection change) aren't worth a log line
                Log.Info($"Render loop idle after {_framesThisBurst} frame(s); {_renderer.LastVisibleCount} icons visible; camera ({_camera.X:0},{_camera.Y:0})");
            foreach (var view in _views.ToArray()) WithView(view, RememberCamera); // remembered per folder (debounced save), and per monitor
        }

        private Action _frameWhenReady;

        /// <summary>#63: a frame as soon as a swap chain can show one (between WPF's ticks; see ViewFrame).</summary>
        private void FrameWhenReady()
        {
            if (_renderLoopActive) OnRendering(this, EventArgs.Empty);
        }

        private void OnRendering(object sender, EventArgs e)
        {
            // Rendering can fire more than once per composition frame; only act once per frame.
            if (e is RenderingEventArgs re)
            {
                if (re.RenderingTime == _lastRenderingTime) return;
                _lastRenderingTime = re.RenderingTime;
            }

            long now = Stopwatch.GetTimestamp();
            double dt = (now - _lastTickTimestamp) / TicksPerSecond;
            _lastTickTimestamp = now;

            bool moved = DrainPointerEvents(); // into the focused view (a press on another monitor focuses it first)
            RecoverLostButtonUp();
            var focused = _v;
            bool busy = false;
            foreach (var view in _views.ToArray()) // #14: every monitor's view, in turn
                busy |= WithView(view, () => ViewFrame(dt, view == focused && moved));
            UpdatePluginVisibilitySoon(); // #77: plugins scrolled into or out of view
            PublishMiddleAreas(); // Phase 40: where the middle button is taken (the corner maps)

            // A plugin press draws nothing itself, but its moves must reach the plugin as they happen: keep draining input.
            if (!busy && _pendingDeletes.Count == 0 && _pluginGesture == null && _cornerPress == null && _mapDrag == null && _touch?.IsActive != true && _mouse.Events.IsEmpty)
                StopRenderLoop();
        }

        /// <summary>One frame of the active view: animations step, and it is drawn if anything changed. True while it needs more frames.</summary>
        private bool ViewFrame(double dt, bool moved)
        {
            if (_v.Covered && _transition == null) return false; // #77: hidden by another window: nothing to draw (redrawn when it shows again)
            moved |= _camera.Step(dt);
            _interaction.Tick(dt);                 // magnetic-snap catch-up ease
            // Zone outline / collapse-button cross-fades. Monitors on one desktop share its zones: the first steps them.
            bool fading = _zones.Animate(OwnsDesktop(_v) ? dt : 0);
            moved |= fading || _interaction.IsAnimating;
            bool portalsBusy = StepPortals(dt);    // portal cameras coast; stale portal content needs a frame
            moved |= portalsBusy;

            if (_pendingDeletes.Count > 0) _dirty = true; // a delete countdown's ring is turning (#9)
            bool transitioning = _transition != null;
            if (transitioning) _transition.Advance(dt);

            bool regionOnly = !moved && !_dirty && !transitioning && _dirtyRegion != null;
            bool wantsFrame = (moved || _dirty || transitioning || regionOnly) && _host != null && !_host.Minimized;
            if (wantsFrame && !_surface.ReadyForFrame)
            {
                // #63: with a swap chain the screen paces the drawing. Not now: a later tick draws it, with whatever changed
                // meanwhile (a moved camera or a transition needs a whole frame then; a pending region stays pending).
                if (moved || transitioning) _dirty = true;
                wantsFrame = false;
                // …and that later tick comes the moment the screen frees a buffer, not at WPF's next tick (which isn't in
                // step with the screen): every frame then reaches the screen the same time after it was drawn.
                _surface.CallWhenReady(_frameWhenReady ??= () => _dispatcher.BeginInvoke(new Action(FrameWhenReady), DispatcherPriority.Render));
            }
            if (wantsFrame)
            {
                var clip = regionOnly ? _dirtyRegion : null;
                _dirty = false;
                _dirtyRegion = null;
                ApplyRendererSettings();
                _renderer.RubberBand = _interaction.RubberBand;
                _renderer.ZonePreview = _interaction.ZonePreview;
                _renderer.DropTarget = _interaction.DropTarget;
                _renderer.Clip = clip; // review 2.5: a region frame looks only inside it
                bool drawn = transitioning
                    ? TimedTransitionRender()
                    : _surface.Render(DrawFrame, clip);
                _renderer.Clip = null; // Phase 36: never left over for a picture drawn outside a frame (a snapshot, a preview)
                if (drawn) _framesThisBurst++;
                else if (!transitioning && _surface.UsingSwapChain && _surface.IsHealthy) _dirty = true; // Phase 36: drawn but not shown: the next frame is whole (a region alone would leave the rest stale)
                UpdateLiveThumbnails(transitioning); // #12: DWM-thumbnail pictures follow the canvas
                if (_renderer.NeedsAnotherFrame) { _renderer.NeedsAnotherFrame = false; _dirty = true; } // #54: a shared picture caught mid-write
                PublishView();
                if (ActiveIsFocused) NotifySurfaceView();
            }
            if (transitioning && _transition.IsDone) FinishTransition();
            if (_host == null || _host.Minimized) return false; // drawn when it's back (OnFrameChanged)
            return _dirty || _dirtyRegion != null || _transition != null || portalsBusy || _interaction.IsActive || _camera.IsCoasting || fading;
        }

        // ───────────────────────── Navigation between desktops (design doc §5) ─────────────────────────


        /// <summary>
        /// Back (−1) or forward (+1) through the navigation history: Alt+←/→, the mouse side buttons, the browser keys,
        /// or the arrows on the breadcrumb (Phase 3 draft D12). Steps pressed mid-transition add up and are taken one per
        /// transition, each resolved against the history only when it runs, so three quick Backs go back three folders.
        /// </summary>
        private void GoHistory(int dir)
        {
            if (_nav == null || _source == null) return;
            if (_transition != null) { _pendingHistory += dir; _pendingNav = null; return; }
            string target = dir < 0 ? _history.Back(_currentFolder) : _history.Forward(_currentFolder);
            _renderer.History = (_history.CanGoBack, _history.CanGoForward); // even if every entry turned out to be gone
            if (target == null) { Invalidate(); NotifySurfaceState(); return; }
            NavigateTo(target, dir < 0 ? TransitionKind.Back : TransitionKind.Forward, fromHistory: true);
        }

        /// <summary>
        /// Switches the canvas to another folder: snapshot the current desktop, close its folder (saving layout and view),
        /// open the new one, then animate between them (§5.3). Requests arriving mid-transition are queued; only the latest
        /// is kept (Phase 3 draft D8).
        /// </summary>
        /// <param name="fromHistory">A back/forward step: the history was already updated by <see cref="GoHistory"/>.</param>
        /// <param name="reload">Phase 32: open the current desktop again from its files (its layout changed on another computer):
        /// no animation, no history entry, and the view stays where it is.</param>
        private void NavigateTo(string path, TransitionKind kind, bool fromHistory = false, bool reload = false)
        {
            if (_source == null || _nav == null || path == null) return;
            if (_transition != null) { if (!reload) { _pendingNav = (path, kind, fromHistory); _pendingHistory = 0; } return; }
            path = NavigationModel.Normalize(path);
            if (NavigationModel.Same(path, _currentFolder) != reload) return;
            if (!DesktopExists(path)) { Log.Info($"Can't navigate to missing desktop {path}"); return; }
            Log.Info(reload ? $"Reloading {path}: its layout changed outside this program" : $"Navigate ({kind}{(fromHistory ? ", history" : "")}): {_currentFolder} → {path}");
            if (!fromHistory && !reload) _history.Visited(_currentFolder);
            _previewGaveUpOn = null;

            // 1. Snapshot the outgoing desktop (without the screen overlays, which shouldn't scale and fade with it).
            TransitionLayers layers = null;
            try
            {
                var rt = _surface.RenderTarget;
                if (rt != null && _host != null && !reload)
                {
                    layers = new TransitionLayers(rt, BackgroundPreview.BlurHalvings); // blurred like the preview (#7)
                    layers.Outgoing.BeginDraw();
                    // Without the preview backdrop: when going to the previewed desktop, the incoming layer starts as that same
                    // blurred image, and having it in both layers would flash it brighter during the cross-fade.
                    var backdrop = _renderer.Backdrop;
                    _renderer.Backdrop = null;
                    try { _renderer.Draw(layers.Outgoing, _camera.X, _camera.Y, _camera.ViewWidth, _camera.ViewHeight, _dpiScale, screenOverlays: false); }
                    finally { _renderer.Backdrop = backdrop; }
                    DrawPortals(layers.Outgoing); // portals are part of their desktop and animate with it
                    DrawPinnedPlugins(layers.Outgoing);
                    layers.Outgoing.EndDraw();
                }
            }
            catch (Exception ex)
            {
                Log.Info("Transition snapshot failed (navigating without animation): " + ex.Message);
                layers?.Dispose();
                layers = null;
            }

            // 2. Close the current folder.
            AbandonDrag();
            _interaction.ClearSelection();
            var (restX, restY) = _camera.Destination; // mid page-settle: where it was going, not the overshoot
            _camera.StopMomentum();
            RememberCamera(Math.Round(restX), Math.Round(restY));
            bool stillShown = SameDesktop(_v).Count() > 1; // #14: on another monitor too, it stays open there
            if (stillShown && !reload) HandOverDesktop(_v); // …which takes over its portals and pinned plugins (a reload: every monitor on it follows at once, Phase 32)
            ClosePortals(); // saved as they changed; they belong to the desktop being left (P7)
            _v.SkippedPortals.Clear();
            _pluginGesture = null;
            if (_v.SceneHandler != null) _source.SceneChanged -= _v.SceneHandler;
            if (!stillShown || (reload && _v.Owner)) UnloadPluginInstances(_scene); // its plugin instances detach (and their processes linger, D1)
            if (!stillShown) _source.Dispose();
            _source = null;

            // 3. Open the new one with fresh per-desktop state, or the background preview's if that's where we're going.
            var shared = ViewShowing(path, _v); // #14: already on another monitor: the same live desktop, not a second copy
            if (shared == null) ClaimDesktop(path); // nor a second copy in a portal or another monitor's preview
            var adopted = shared == null ? TakePreviewFor(path) : null;
            bool editMode = _zones.EditMode;
            _scene = shared?.Scene ?? adopted?.scene ?? new CanvasScene { MeasureLabel = MeasureLabel };
            _renderer.Scene = _scene;
            _zones = shared?.Zones ?? adopted?.zones ?? new ZoneSet();
            _zones.EditMode = editMode;
            _renderer.Zones = _zones;
            CreateInteraction();
            // On a desktop another monitor shows, this one continues that monitor's view (as on a monitor's first use).
            var camera = reload ? ((double, double)?)(restX, restY) // a reload keeps looking where it was
                       : LookAtFor(path) ?? adopted?.camera ?? (shared != null && _v.Monitor != null ? BesideView(shared, _v.Monitor) : ((double, double)?)null);
            OpenFolder(path, shared?.Source ?? adopted?.source, camera, sharing: shared != null);
            if (shared != null && _plugins != null) foreach (var inst in _plugins.Instances.Where(i => i.Live && i.Scene == _scene)) _plugins.SendResize(inst); // Phase 44: it may need sharper pictures here
            if (OwnsDesktop(_v)) LoadPortals();
            RefreshZoneMembership();
            CreatePreview(); // the new next desktop, live before it's needed (§5.3 pre-warming)

            // 4. Animate.
            if (layers != null)
            {
                _layers = layers;
                _transition = new DesktopTransition(kind, BackgroundPreview.Scale, BackgroundPreview.Opacity);
                _incomingStale = true;
                // Opening the folder and snapshotting took real time; don't let the next frame count it as animation time.
                _lastTickTimestamp = Stopwatch.GetTimestamp();
                _transitionFrames = 0;
                _transitionFrameTicks = 0;
            }
            Invalidate();
        }

        /// <summary>A normal frame: the desktop, its portals (pinned, screen space), then the screen overlays on top.</summary>
        private void DrawFrame(Vortice.Direct2D1.ID2D1RenderTarget rt)
        {
            _renderer.CornerMapView = _camera.ViewRect;
            _renderer.CornerMapOtherComputers = _renderer.CornerMapOpen ? OtherComputersHere() : null; // #49
            _renderer.CornerMapLook = _settings.MapLook; // Phase 28
            _renderer.Draw(rt, _camera.X, _camera.Y, _camera.ViewWidth, _camera.ViewHeight, _dpiScale, screenOverlays: false);
            DrawPortals(rt);
            DrawPinnedPlugins(rt);
            DrawDeleteCountdowns(rt); // backlog #9
            _renderer.DrawScreenOverlays(rt, _camera.ViewWidth, _camera.ViewHeight);
            DrawStrip(rt); // #85
            DrawPluginDragGhost(rt);
            DrawPortalDragGhost(rt); // #39
        }

        private void DrawTransitionFrame(Vortice.Direct2D1.ID2D1RenderTarget rt)
        {
            // The incoming desktop (and its blurred copy) is only re-rendered when something in it changed (an icon finished
            // loading, the folder changed). Every other frame just re-composites cached bitmaps: a 4K redraw + blur chain
            // per frame cut the animation to ~17 fps.
            if (_incomingStale)
            {
                _incomingStale = false;
                _layers.Incoming.BeginDraw();
                _renderer.Draw(_layers.Incoming, _camera.X, _camera.Y, _camera.ViewWidth, _camera.ViewHeight, _dpiScale, screenOverlays: false);
                DrawPortals(_layers.Incoming);
                DrawPinnedPlugins(_layers.Incoming);
                _layers.Incoming.EndDraw();
                _incomingBlurred = _layers.BlurIncoming();
            }
            var blurred = _transition.IncomingBlur > 0.01 ? _incomingBlurred : null;
            _renderer.DrawTransition(rt, _layers.Outgoing.Bitmap, _layers.Incoming.Bitmap, blurred, _transition, _camera.ViewWidth, _camera.ViewHeight);
            _renderer.DrawScreenOverlays(rt, _camera.ViewWidth, _camera.ViewHeight);
        }

        /// <summary>One transition frame, timed end to end (drawing + GPU sync + hand-off to WPF) for the log.</summary>
        private bool TimedTransitionRender()
        {
            long started = Stopwatch.GetTimestamp();
            bool drawn = _surface.Render(DrawTransitionFrame);
            _transitionFrameTicks += Stopwatch.GetTimestamp() - started;
            _transitionFrames++;
            return drawn;
        }


        private void FinishTransition()
        {
            if (_transitionFrames > 0)
                Log.Info($"Transition: {_transitionFrames} frames, {_transitionFrameTicks * 1000.0 / Stopwatch.Frequency / _transitionFrames:0.0} ms per frame (draw + GPU sync)");
            try { _layers?.Dispose(); } catch { }
            _incomingBlurred = null;
            _layers = null;
            _transition = null;
            Invalidate(); // one normal frame at full sharpness
            ScheduleZoneRules(); // skipped while the transition ran
            if (_pendingNav is var (path, kind, fromHistory))
            {
                _pendingNav = null;
                NavigateTo(path, kind, fromHistory);
            }
            else if (_pendingHistory != 0)
            {
                int remaining = _pendingHistory;
                _pendingHistory = 0;
                while (remaining != 0)
                {
                    int step = Math.Sign(remaining);
                    remaining -= step;
                    GoHistory(step);
                    if (_transition != null) { _pendingHistory = remaining; break; } // the rest waits for this transition
                }
            }
        }

        /// <summary>The GPU device was replaced: transition surfaces made from the old one are useless.</summary>
        private void AbortTransition()
        {
            if (_layers == null) return;
            try { _layers.Dispose(); } catch { }
            _layers = null;
            _transition = null;
            _pendingNav = null;
            _pendingHistory = 0;
        }

        private double _wheelAccum, _lastWheelTime;

        /// <summary>
        /// Wheel grammar (§5.2, Phase 3 draft D1/D2; forward = away from you):
        ///   over a folder icon: forward enters it · over any icon: back goes up to the parent ·
        ///   over blank canvas: forward/back = next/previous sibling (wrapping).
        /// One step per wheel notch (120 units, so smooth-scrolling touchpads add up to notches).
        /// </summary>
        private void HandleWheel(PointerEvent ev, double t)
        {
            if (_source == null || _zones.EditMode) return;
            if (PluginWheel(ev)) return; // E4: the wheel over a plugin instance belongs to it
            if (PortalAt(ev.X, ev.Y).portal != null) return; // the wheel never navigates through a portal (P5)
            if (t - _lastWheelTime > 0.5) _wheelAccum = 0; // stale touchpad remainder
            _lastWheelTime = t;
            _wheelAccum += ev.Delta;
            while (Math.Abs(_wheelAccum) >= 120)
            {
                int dir = Math.Sign(_wheelAccum);
                _wheelAccum -= dir * 120;
                WheelStep(dir, ev.X, ev.Y);
            }
        }

        private void WheelStep(int dir, int sx, int sy)
        {
            var (cx, cy) = ScreenToCanvas(sx, sy);
            var item = CanTouchCanvasAt(sx, sy) ? _scene.HitTest(cx, cy) : null;
            if (item != null)
            {
                if (dir > 0 && (item.Kind == CanvasItemKind.File && item.IsFolder || item.Kind == CanvasItemKind.VirtualDesktop)) NavigateTo(item.Path, TransitionKind.Forward);
                else if (dir < 0) NavigateTo(_nav.Parent(_currentFolder), TransitionKind.Back);
                return;
            }
            NavigateTo(WheelTarget(dir), dir > 0 ? TransitionKind.Forward : TransitionKind.Back);
        }

        private int _crumbPressed = -1;

        /// <summary>Breadcrumb hit at a screen point (physical pixels), or −1.</summary>
        private int BreadcrumbAt(int sx, int sy)
        {
            if (_host == null || _nav == null) return -1;
            RECT host = _host.ScreenRect;
            return _renderer.HitBreadcrumb((sx - host.Left) / _dpiScale, (sy - host.Top) / _dpiScale);
        }

        private bool _rightDrag, _rightDragMenu; // a right-button drag is under way; it falls back to the menu on release

        /// <summary>Feeds queued hook events to the interaction state machine. Returns true if anything happened.</summary>
        private bool DrainPointerEvents()
        {
            bool any = false;
            while (_mouse.Events.TryDequeue(out var ev))
            {
                double t = ev.Timestamp / TicksPerSecond;
                // #14: a press or the wheel on another monitor makes its view the one input, the surface and keys go to.
                // Not mid-gesture: a drag that crosses monitors stays with the one it started on.
                if ((ev.Kind == PointerEventKind.Down || ev.Kind == PointerEventKind.RightDown || ev.Kind == PointerEventKind.MiddleDown || ev.Kind == PointerEventKind.Wheel || ev.Kind == PointerEventKind.History)
                    && _views.Count > 1 && !GestureUnderway())
                    FocusView(ViewAt(ev.X, ev.Y));
                if (ev.FromTouch && TouchFromHook(ev, t)) { any = true; continue; } // a finger: through the gesture recognizer
                switch (ev.Kind)
                {
                    case PointerEventKind.Down:
                        TakeKeyboard(); // keyboard follows the click, like the real desktop
                        if (CornerMapDown(ev.X, ev.Y)) break; // the corner map (Phase 6 F2) sits above everything
                        if (StripDown(ev.X, ev.Y, ev.Modifiers)) break; // #85: the taskbar, over the canvas
                        _crumbPressed = BreadcrumbAt(ev.X, ev.Y);
                        if (_crumbPressed != -1) break; // the breadcrumb overlay owns this press (incl. its "…")
                        if (CountdownDown(ev.X, ev.Y)) { _countdownPress = true; break; } // a delete countdown's buttons (#9), under the overlays
                        if (PluginDown(ev.X, ev.Y, ev.Modifiers, portalOnly: false)) break; // a plugin instance (pinned ones sit above portals)
                        if (PluginDown(ev.X, ev.Y, ev.Modifiers, portalOnly: true)) break;  // a plugin inside a portal (E5)
                        if (PortalDown(ev.X, ev.Y, t)) break; // a portal owns presses inside its frame
                        if (ev.PanOnly) _interaction.BeginPan(ev.X, ev.Y, t);
                        else _interaction.Down(ev.X, ev.Y, ev.Modifiers, t);
                        break;
                    case PointerEventKind.RightDown:
                        // Backlog #21: a right-button drag on blank canvas draws a selection box. Anywhere else (an icon, a
                        // portal, a plugin, the overlays) it stays what it was: the context menu, on release.
                        TakeKeyboard();
                        if (PluginRightDown(ev.X, ev.Y, ev.Modifiers)) break; // Phase 38: a plugin that takes the right button
                        _rightDrag = true;
                        _rightDragMenu = _zones.EditMode || CornerMapPoint(ev.X, ev.Y) != null || BreadcrumbAt(ev.X, ev.Y) != -1 ||
                                         PluginAt(ev.X, ev.Y) != null || StripAt(ev.X, ev.Y) != null || PortalAt(ev.X, ev.Y).portal != null ||
                                         !_interaction.Down(ev.X, ev.Y, ev.Modifiers, t, MouseButton.Right);
                        break;
                    case PointerEventKind.MiddleDown: // Phase 40: on a corner map, pick up a window, a note or the selected icons
                        if (!CornerMapPickUp(ev.X, ev.Y) && !_holdOnCornerMap) _mouse.CancelDrag(); // nothing there to carry (a finger: the hold just ends)
                        break;
                    case PointerEventKind.MiddleUp:
                        CornerMapDrop(ev.X, ev.Y, ev.Cancelled);
                        break;
                    case PointerEventKind.Wheel:
                        HandleWheel(ev, t);
                        break;
                    case PointerEventKind.History:
                        if (!_zones.EditMode) GoHistory(ev.Delta);
                        break;
                    case PointerEventKind.ContextMenu:
                        // A popup menu runs a modal loop: never start one from inside the render callback.
                        if (PluginRightClick(ev.X, ev.Y, ev.Modifiers)) break; // Phase 38: its own context menu, not ours
                        var cm = ev;
                        Later(() => ShowContextMenu(cm.X, cm.Y, cm.Modifiers), DispatcherPriority.Input);
                        break;
                    case PointerEventKind.Move:
                        if (_countdownPress) break;
                        else if (_mapDrag != null) CornerMapCarry(ev.X, ev.Y); // Phase 40
                        else if (_cornerPress != null) CornerMapMove(ev.X, ev.Y);
                        else if (_pluginGesture != null) PluginMove(ev.X, ev.Y);
                        else if (_portalGesture != null) PortalMove(ev.X, ev.Y, t);
                        else if (_crumbPressed == -1 && !DragOutMove(ev)) _interaction.Move(ev.X, ev.Y, t); // #11: or out to another program
                        break;
                    case PointerEventKind.Up:
                        if (StripUp(ev.X, ev.Y)) break; // #85: a press on the window strip
                        if (_dragOutActive) break; // #11: Windows' drag-and-drop drops it (the hook nudged it at the release)
                        if (_countdownPress) { _countdownPress = false; break; }
                        if (_cornerPress != null) { CornerMapUp(ev.X, ev.Y); break; }
                        if (_crumbPressed != -1)
                        {
                            // Click on an earlier breadcrumb segment (released on the same one): jump up to it.
                            int pressed = _crumbPressed;
                            _crumbPressed = -1;
                            if (pressed == CanvasRenderer.CrumbBack || pressed == CanvasRenderer.CrumbForward)
                            {
                                if (BreadcrumbAt(ev.X, ev.Y) == pressed) GoHistory(pressed == CanvasRenderer.CrumbBack ? -1 : +1);
                                break;
                            }
                            if (pressed == CanvasRenderer.CrumbHome || pressed == CanvasRenderer.CrumbMap || pressed == CanvasRenderer.CrumbBookmarks)
                            {
                                if (BreadcrumbAt(ev.X, ev.Y) != pressed) break;
                                if (pressed == CanvasRenderer.CrumbHome) { if (!_zones.EditMode) GoHome(); }
                                else if (pressed == CanvasRenderer.CrumbBookmarks) { var at = ev; Later(() => ShowBookmarkMenu(at.X, at.Y), DispatcherPriority.Input); } // #17
                                else SetCornerMap(!_renderer.CornerMapOpen);
                                break;
                            }
                            var crumbs = _nav.Breadcrumb(_currentFolder);
                            if (pressed >= 0 && BreadcrumbAt(ev.X, ev.Y) == pressed && pressed < crumbs.Count - 1)
                                NavigateTo(crumbs[pressed].path, TransitionKind.Back);
                            break;
                        }
                        if (_pluginGesture != null) { PluginUp(ev.X, ev.Y, ev.Modifiers); break; }
                        if (_portalGesture != null) { PortalUp(ev.X, ev.Y, t, ev.Modifiers); break; }
                        _lastUpPoint = (ev.X, ev.Y); // where a drop onto a plugin instance lands
                        _interaction.Up(ev.X, ev.Y, t, ev.Modifiers);
                        if (_rightDrag)
                        {
                            _rightDrag = false;
                            if (_rightDragMenu && !ev.Cancelled) // not when the left button cut it short
                            {
                                var rm = ev;
                                Later(() => ShowContextMenu(rm.X, rm.Y, rm.Modifiers), DispatcherPriority.Input);
                            }
                        }
                        // Hover isn't reported while a button is down, so re-evaluate it where the pointer was released.
                        Interlocked.Exchange(ref _hoverPoint, ((long)ev.X << 32) | (uint)ev.Y);
                        ProcessHover();
                        break;
                }
                any = true;
            }
            return any;
        }

        /// <summary>
        /// If input switches to the secure desktop mid-gesture (UAC, Ctrl+Alt+Del, lock), the hook never sees the
        /// button-up. End the gesture right away, or the canvas would follow the hovering cursor afterwards and the render
        /// loop would never go idle. (A later button-down also ends a stale drag, in the hook.)
        /// </summary>
        private bool GestureUnderway() =>
            _interaction.IsActive || _rightDrag || _countdownPress || _cornerPress != null || _pluginGesture != null || _portalGesture != null || _crumbPressed != -1 || _touch?.IsActive == true || _mapDrag != null || _stripPressed != -3;

        private void RecoverLostButtonUp()
        {
            if (!GestureUnderway() || IsInputDesktopAccessible()) return;
            Log.Info("Input moved to the secure desktop mid-drag; ending the drag");
            AbandonDrag();
        }

        private void AbandonDrag()
        {
            _mouse.CancelDrag();
            while (_mouse.Events.TryDequeue(out _)) { }
            _interaction.Cancel();
            _rightDrag = false;
            _countdownPress = false;
            if (_pluginGesture is PluginGesture g)
            {
                _pluginGesture = null;
                // The plugin saw the press: it must see it end, or it goes on as if the button were held.
                if (g.Part == PluginPart.Content && g.DragPaths == null)
                {
                    var (x, y) = g.ToSpace(g.LastSx, g.LastSy);
                    var r = CurrentRect(g.Inst, g.StartRect);
                    if (g.Inst.Window != null) LivePointer(g.Inst, "up", x - r.X, y - r.Y, false);
                    else if (g.Inst.IsRunning) _plugins.SendPointer(g.Inst, "up", x - r.X, y - r.Y, g.Button, PluginSdk.Modifiers.None);
                }
            }
            _portalGesture = null;
            _crumbPressed = -1;
            _stripPressed = -3;
            if (_cornerPress != null) { _cornerPress = null; _renderer.CornerMapFrozen = null; }
            if (_mapDrag != null) { MapCancel(); _renderer.CornerMapFrozen = null; } // Phase 40
            ResetTouch();
        }

        // ───────────────────────── Zones ─────────────────────────

        /// <summary>Recompute zone membership/visibility after items or zones changed, then redraw.</summary>
        private void RefreshZoneMembership()
        {
            _zones.UpdateMembership(_scene.Items);
            _interaction.PruneSelection(item => item.Owner != null && !item.Hidden); // deleted, or tucked into a collapsed zone
            if (_mouse != null)
            {
                UpdateHoverTracking(); // zone and well outlines, plugin frames (on any monitor, #14)
                _mouse.ClaimSideButtons = _nav != null && !_zones.EditMode;
            }
            Invalidate();
            NotifySurfaceContent();
        }

        private void SetZoneEditMode(bool on)
        {
            if (_zones.EditMode == on) return;
            Log.Info(on ? "Zone edit mode on" : "Zone edit mode off");
            AbandonDrag();
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) // #14: on every monitor
            {
                view.Interaction?.ClearSelection();
                if (view.Zones != null) view.Zones.EditMode = on;
            }
            _mouse.ClaimSideButtons = _nav != null && !on;
            Invalidate();
            NotifySurfaceState();
        }

        // Hover (zone outline reveal + collapse button). The hook reports every button-up move while zones exist; we keep
        // only the latest point and have at most one UI-thread update pending, so a fast mouse costs one hit test per
        // dispatcher turn, and a redraw only when the hover state actually changes.
        private const long NoHover = long.MinValue;
        private long _hoverPoint = NoHover;
        private int _hoverPending;
        private bool _hoverWasInside; // hook thread only

        private void OnHookHover(POINT pt)
        {
            bool inside = SnapshotAt(pt) != null; // #14: any monitor's canvas
            if (!inside && !_hoverWasInside) return; // nowhere near the canvas: nothing to do
            _hoverWasInside = inside;
            Interlocked.Exchange(ref _hoverPoint, inside ? ((long)pt.X << 32) | (uint)pt.Y : NoHover);
            if (Interlocked.Exchange(ref _hoverPending, 1) == 0)
                _dispatcher.BeginInvoke(new Action(ProcessHover), DispatcherPriority.Input);
        }

        private void ProcessHover()
        {
            Interlocked.Exchange(ref _hoverPending, 0);
            long packed = Interlocked.Read(ref _hoverPoint);
            // #14: each monitor's view sees the pointer if it's over that monitor, else none.
            var at = packed == NoHover ? null : ViewAt((int)(packed >> 32), (int)packed);
            if (_views.Count <= 1 || at == null) { ProcessHoverIn(at == null ? NoHover : packed); if (at == null) { ClearOtherHover(null); StripHoverElsewhere(null); } return; }
            WithView(at, () => ProcessHoverIn(packed));
            ClearOtherHover(at);
            StripHoverElsewhere(at);
        }

        /// <summary>Zone hover goes on monitors other than <paramref name="at"/> (not on one sharing its zones).</summary>
        private void ClearOtherHover(DeskView at)
        {
            foreach (var view in _views.ToArray())
                if (view != at && view != _v && view.Zones != null && view.Zones != at?.Zones && view.Zones.SetPointer(null, null)) Invalidate();
        }

        private void ProcessHoverIn(long packed)
        {
            bool changed;
            if (packed == NoHover || _interaction.IsActive)
            {
                changed = _zones.SetPointer(null, null);
                UpdatePluginHover(null);
                UpdateStripHover(null); // #85
            }
            else
            {
                var pt = new POINT((int)(packed >> 32), (int)packed);
                bool onDesktop = _view != null && _view.HostRect.Contains(pt.X, pt.Y) && IsDesktopSurface(_view, pt);
                UpdatePluginHover(onDesktop ? pt : (POINT?)null);
                UpdateStripHover(onDesktop ? pt : (POINT?)null); // #85
                if (!onDesktop || !CanTouchCanvasAt(pt.X, pt.Y)) changed = _zones.SetPointer(null, null); // another window on top, or the fisheye periphery
                else
                {
                    var (cx, cy) = ScreenToCanvas(pt.X, pt.Y);
                    changed = _zones.SetPointer(cx, cy);
                }
            }
            if (changed) Invalidate();
        }

        // ───────────────────────── Context menus, rename, Explorer's icons ─────────────────────────

        private bool _menuOpen;
        private const int CmdEditZones = ShellContextMenu.FirstCustomId, CmdExplorerIcons = CmdEditZones + 1,
                          CmdDisplaySettings = CmdEditZones + 2, CmdPersonalize = CmdEditZones + 3,
                          CmdPreview = CmdEditZones + 4, CmdEdgeDots = CmdEditZones + 5, CmdFisheye = CmdEditZones + 6,
                          CmdEdgeDotsNearest = CmdEditZones + 7, CmdBackground = CmdEditZones + 8, CmdSettings = CmdEditZones + 9;
        private bool _hideExplorerIcons;

        /// <summary>
        /// Right-click on the canvas. On an item: Windows' own menu for the selection (Open with, Cut/Copy, Delete,
        /// Properties, Send to, extensions…) plus Rename. On empty canvas: the shown folder's background menu (New, Paste…)
        /// plus our own entries. Edit mode has no menu.
        /// </summary>
        private void ShowContextMenu(int sx, int sy, InputModifiers mods)
        {
            // One menu at a time: TrackPopupMenuEx's modal loop dispatches our queued messages, so a second right-click in
            // the same frame would otherwise open a nested menu and reset state the first one depends on.
            if (_menuOpen || _zones.EditMode || _host == null) return;
            var (cx, cy) = ScreenToCanvas(sx, sy);
            var pt = new POINT(sx, sy);
            bool shift = (mods & InputModifiers.Shift) != 0, ctrl = (mods & InputModifiers.Ctrl) != 0;
            IntPtr owner = _controlWindow.Handle;
            var item = CanTouchCanvasAt(sx, sy) ? _scene.HitTest(cx, cy) : null;

            _menuOpen = true;
            _claimsSuspended = true; // let the clicks that dismiss the menu reach Windows
            try
            {
                if (StripContextMenu(sx, sy, pt)) return; // #85: a window on the strip
                if (PluginContextMenu(sx, sy, pt)) return; // right-click on a plugin instance
                if (item != null && item.Kind == CanvasItemKind.Note) { _interaction.SelectOnly(item); ShowNoteMenu(item, pt); return; } // #70
                if (item != null && item.Kind == CanvasItemKind.Launcher) { _interaction.SelectOnly(item); ShowLauncherMenu(item, pt); return; } // Phase 37
                if (PortalContextMenu(sx, sy, pt, shift, ctrl)) return; // right-click inside a portal
                if (item == null && CanTouchCanvasAt(sx, sy) && WellContextMenu(cx, cy, pt)) return; // a well or its group (Phase 13)
                if (item != null && item.Kind == CanvasItemKind.VirtualDesktop) { _interaction.SelectOnly(item); ShowVirtualIconMenu(item, pt); return; }
                if (item != null && item.Kind == CanvasItemKind.ShellFolder) { ShowShellIconMenu(item, pt, shift, ctrl); return; } // Phase 19
                if (item != null && item.Missing) { _interaction.SelectOnly(item); ShowMissingItemMenu(item, pt); return; }
                if (item != null && item.Kind == CanvasItemKind.File)
                {
                    if (!item.IsSelected) _interaction.SelectOnly(item);
                    var selection = _interaction.Selection.Where(i => i.Kind == CanvasItemKind.File && i.Path != null && !i.Missing).ToList();
                    var paths = selection.Select(i => i.Path).ToList();
                    if (!ShellVerbs.SameFolder(paths)) { ShowMixedMenu(selection, paths, pt, cx, cy, shift); return; }
                    using (var menu = ShellContextMenu.ForItems(owner, paths, extendedVerbs: shift))
                    {
                        if (menu == null) return;
                        var virtualItems = VirtualItemMenuItems(selection);
                        if (virtualItems.Count > 0) menu.AddCustomItems(virtualItems, atTop: true);
                        var pinItems = PinItemMenuItems(selection); // Phase 17
                        if (pinItems.Count > 0) menu.AddCustomItems(pinItems, atTop: true);
                        menu.AddCustomEntries(IconMenuEntries(selection)); // backlog #38, #3
                        if (item.IsFolder && paths.Count == 1 && _nav != null && !NavigationModel.Same(item.Path, _currentFolder))
                            menu.AddCustomItems(new[] { (CmdOpenPortal, "Open as portal", false) }, atTop: true);
                        if (paths.Count == 1 && ShowWithMenuItems(item.Path) is var showWith && showWith.Count > 0) menu.AddCustomItems(showWith, atTop: true);
                        var (id, verb) = menu.Track(pt);
                        Log.Info($"Item menu: id={id} verb={verb ?? "-"} ({paths.Count} item(s))");
                        if (id <= 0) return;
                        if (RunPluginCommand(id, cx, cy, item)) return;
                        if (RunVirtualCommand(id, cx, cy, selection)) return;
                        if (RunPinnedCommand(id, cx, cy, selection)) return;
                        if (RunIconCommand(id, cx, cy, selection)) return;
                        if (id == CmdOpenPortal)
                        {
                            var (dx, dy) = ToScreenDip(sx, sy);
                            CreatePortal(item.Path, dx, dy);
                            return;
                        }
                        if (string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase)) { BeginRename(item); return; }
                        // Windows' Delete on a virtual desktop deletes the real file on purpose: the reference goes with it
                        // (rather than staying as a "missing" icon), once the file is actually gone.
                        if (string.Equals(verb, "delete", StringComparison.OrdinalIgnoreCase)) CurrentVirtual?.ExpectDeletion(paths);
                        menu.Invoke(id, pt, shift, ctrl);
                    }
                }
                else
                {
                    _interaction.ClearSelection();
                    Invalidate();
                    using (var menu = _source?.Folder != null ? ShellContextMenu.ForFolderBackground(owner, _source.Folder, extendedVerbs: shift) : null)
                    {
                        int id;
                        var entries = BlankCanvasMenuEntries(cx, cy); // grouped into submenus (#46)
                        if (menu != null)
                        {
                            menu.AddCustomEntries(entries);
                            string verb;
                            (id, verb) = menu.Track(pt);
                            Log.Info($"Background menu: id={id} verb={verb ?? "-"}");
                            if (id > 0 && id < ShellContextMenu.FirstCustomId)
                            {
                                _source?.SuggestNextPlacement(cx, cy); // whatever New/Paste creates appears where the user right-clicked
                                menu.Invoke(id, pt, shift, ctrl);
                                return;
                            }
                        }
                        else
                        {
                            id = TrackCustomOnlyMenu(owner, pt, entries);
                        }
                        if (!RunUndoCommand(id) && !RunRestoreCommand(id) && !RunNoteCommand(id, cx, cy) && !RunLauncherCommand(id, cx, cy) && !RunPluginCommand(id, cx, cy, null) && !RunVirtualCommand(id, cx, cy, Array.Empty<CanvasItem>()) && !RunIconCommand(id, cx, cy, Array.Empty<CanvasItem>()) && !RunPanCommand(id) && !RunWellCommand(id, null, null, cx, cy, pt) && !RunMachineCommand(id, cx, cy) && !RunPinnedCommand(id, cx, cy, Array.Empty<CanvasItem>()) && !RunShellIconCommand(id, cx, cy) && !RunPortalSetCommand(id) && !RunBookmarkCommand(id, cx, cy) && !RunLiveCommand(id, cx, cy)) RunCustomCommand(id);
                    }
                }
            }
            finally
            {
                _menuOpen = false;
                if (!_renameOpen) _claimsSuspended = false;
            }
        }

        /// <summary>
        /// Icons dropped onto a folder icon: move the files into it (Ctrl held at the drop: copy), through the shell so the
        /// usual progress, conflict prompts and Ctrl+Z undo apply. The folder watcher updates the canvas when it's done.
        /// </summary>
        private (int x, int y) _lastUpPoint;

        private void OnDroppedOnFolder(IReadOnlyList<CanvasItem> items, CanvasItem folder, bool copy)
        {
            if (folder.Kind == CanvasItemKind.Plugin && folder.Payload is Plugins.HostedInstance target) { DropOntoPlugin(target, items, _lastUpPoint.x, _lastUpPoint.y, copy); return; }
            if (folder.Kind == CanvasItemKind.VirtualDesktop) { DropOntoVirtualIcon(folder, items); return; } // Phase 7 A4
            if (folder.Kind == CanvasItemKind.Launcher) { DropOntoLauncher(folder, items); return; } // Phase 37
            if (folder.Kind == CanvasItemKind.ShellFolder) { DropOntoRecycleBin(items); return; } // Phase 19
            var paths = items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null && i != folder).Select(i => i.Path).ToList();
            if (paths.Count == 0 || folder.Path == null) return;
            Log.Info($"Drop of {paths.Count} item(s) on folder '{folder.Name}' ({(copy ? "copy" : "move")})");
            ShellFileOperations.MoveOrCopyAsync(paths, folder.Path, copy);
        }

        // ───────────────────────── Keyboard (design doc §4 parity) ─────────────────────────

        /// <summary>
        /// Keys reach us because a click on the canvas makes our (hidden) control window the foreground window, just as
        /// clicking Explorer's desktop makes Explorer foreground. Clicking any other window takes focus away as usual.
        ///   F2 rename · Del delete (Shift+Del: the shell's permanent delete, which asks first) · Enter open ·
        ///   Alt+Enter properties · Ctrl+A select all · Ctrl+C/X copy/cut · Ctrl+V paste · Esc clear selection.
        /// </summary>
        private bool HandleKey(int vk, bool alt, bool repeat)
        {
            // Alt+F4 on the real desktop opens Windows' Shut Down dialog. The control window is foreground after a canvas
            // click, so without this Alt+F4 would close *us* (even in edit mode).
            const int VK_F4 = 0x73;
            if (vk == VK_F4 && alt) { if (!repeat) { if (_host?.Framed == true) ConfirmCloseWindow(); else ShowShutdownDialog(); } return true; }
            const int VK_F11 = 0x7A;
            if (vk == VK_F11 && _host?.Framed == true) { if (!repeat) ToggleBorderless(); return true; } // #5
            // #72 (Phase 40): undo for arranging (also while editing zones).
            const int VK_Y = 0x59, VK_Z = 0x5A;
            if (!_renameOpen && !alt && (vk == VK_Z || vk == VK_Y) && (GetAsyncKeyState(0x11) & 0x8000) != 0)
            {
                bool redo = vk == VK_Y || (GetAsyncKeyState(0x10) & 0x8000) != 0;
                if (repeat || UndoArranging(redo)) return true; // nothing to undo: let it go on (Ctrl+Z also undoes file operations in Explorer)
            }
            if (_zones.EditMode || _renameOpen) return false;
            const int VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_DELETE = 0x2E, VK_F2 = 0x71, VK_A = 0x41, VK_C = 0x43, VK_V = 0x56, VK_X = 0x58;
            bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0, shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
            var selected = _interaction.Selection.Where(i => i.Kind == CanvasItemKind.File && i.Path != null).ToList();

            // Phase 7: a virtual desktop's icon renames / deletes the virtual desktop; on a virtual desktop, Delete only
            // drops the references (A5); deleting real files stays in Windows' menu.
            // Phase 19: Windows' special icons: Delete takes them off this desktop, Enter opens them (files selected with them go on as usual).
            var shellIcons = _interaction.Selection.Where(i => i.Kind == CanvasItemKind.ShellFolder).ToList();
            if (shellIcons.Count > 0 && !repeat && (vk == VK_DELETE || vk == VK_RETURN && !alt))
            {
                if (vk == VK_DELETE) RemoveShellIcons(shellIcons); else shellIcons.ForEach(OpenShellIcon);
                if (selected.Count == 0) return true;
            }
            // #70: notes and labels: Delete removes them, F2 or Enter edits one (files selected with them go on as usual).
            var notes = _interaction.Selection.Where(i => i.Kind == CanvasItemKind.Note).ToList();
            if (notes.Count > 0 && !repeat && (vk == VK_DELETE || (vk == VK_F2 || vk == VK_RETURN && !alt) && notes.Count == 1 && selected.Count == 0))
            {
                if (vk == VK_DELETE) DeleteNotes(notes); else EditNote(notes[0]);
                if (selected.Count == 0) return true;
            }
            // Phase 37: launcher icons: Delete removes them (no question: nothing is lost), Enter opens one.
            var launchers = _interaction.Selection.Where(i => i.Kind == CanvasItemKind.Launcher).ToList();
            if (launchers.Count > 0 && !repeat && (vk == VK_DELETE || vk == VK_RETURN && !alt && launchers.Count == 1 && selected.Count == 0))
            {
                if (vk == VK_DELETE) RemoveLaunchers(launchers); else OpenLauncher(launchers[0]);
                if (selected.Count == 0) return true;
            }
            var vdIcon = _interaction.Selection.Count == 1 ? _interaction.Selection.First() : null;
            if (vdIcon?.Kind == CanvasItemKind.VirtualDesktop && !repeat)
            {
                if (vk == VK_F2) { RenameVirtualDesktop(vdIcon.Path); return true; }
                if (vk == VK_DELETE) { DeleteVirtualDesktop(vdIcon.Path); return true; }
                if (vk == VK_RETURN) { Open(vdIcon); return true; }
            }
            if (vk == VK_DELETE && CurrentVirtual != null && selected.Count > 0)
            {
                if (!repeat) CurrentVirtual.RemoveMembers(selected.Select(i => i.Path).ToList());
                return true;
            }

            if (!alt && !ctrl && PanKey(vk)) return true; // Phase 11: paging by keyboard

            switch (vk)
            {
                case VK_F2 when selected.Count == 1: if (!repeat) BeginRename(selected[0]); return true;
                case VK_DELETE when selected.Count > 0:
                    if (repeat) return true;
                    if (!shift && _settings.DeleteCountdown) BeginDeleteCountdown(selected); // backlog #9
                    else RunVerb(selected, "delete", shift);
                    return true;
                case VK_RETURN when alt && selected.Count > 0: if (!repeat) RunVerb(selected, "properties"); return true;
                case VK_RETURN when selected.Count > 0: if (!repeat) foreach (var item in selected) Open(item); return true;
                case VK_ESCAPE:
                    if (CancelLatestDelete()) return true; // backlog #9
                    if (ExitFullscreenPortal()) return true;
                    if (_host?.Framed == true && _host.Borderless && _interaction.Selection.Count == 0) { ToggleBorderless(); return true; } // #5
                    _interaction.ClearSelection(); Invalidate(); return true;
                case 0x08 /* Backspace */ when _nav != null: NavigateTo(_nav.Parent(_currentFolder), TransitionKind.Back); return true;
                case 0x26 /* Up */ when alt && _nav != null: NavigateTo(_nav.Parent(_currentFolder), TransitionKind.Back); return true;
                case 0x25 /* Left */ when alt: GoHistory(-1); return true;
                case 0x27 /* Right */ when alt: GoHistory(+1); return true;
                case 0xA6 /* Browser Back */: GoHistory(-1); return true;
                case 0xA7 /* Browser Forward */: GoHistory(+1); return true;
                case VK_A when ctrl: _interaction.SelectAll(_scene.Items.Where(i => !i.Hidden)); return true;
                case VK_C when ctrl && selected.Count > 0: RunVerb(selected, "copy"); return true;
                case VK_X when ctrl && selected.Count > 0: RunVerb(selected, "cut"); return true;
                case VK_V when ctrl && _source?.Folder != null:
                    using (var bg = ShellContextMenu.ForFolderBackground(_controlWindow.Handle, _source.Folder, extendedVerbs: false))
                    {
                        // Pasted items land where you last clicked (a plain click within the last minute, not a pan).
                        if (_interaction.LastClick is var (px, py, at) && Stopwatch.GetTimestamp() / TicksPerSecond - at < 60) _source.SuggestNextPlacement(px, py);
                        bg?.InvokeVerb("paste");
                    }
                    return true;
            }
            return false;
        }

        private const int CmdMixedOpen = ShellContextMenu.FirstCustomId + 412, CmdMixedCut = CmdMixedOpen + 1, CmdMixedCopy = CmdMixedOpen + 2,
                          CmdMixedDelete = CmdMixedOpen + 3, CmdMixedProperties = CmdMixedOpen + 4;

        /// <summary>Right-click on a selection whose files are in different folders: Windows' menu can't take them together
        /// (<see cref="ShellVerbs"/>), so this one has what makes sense for them all.</summary>
        private void ShowMixedMenu(List<CanvasItem> selection, List<string> paths, POINT pt, double cx, double cy, bool shift)
        {
            var entries = VirtualItemMenuItems(selection).Concat(PinItemMenuItems(selection)).Select(e => (MenuEntry)e).ToList();
            if (entries.Count > 0) entries.Add(MenuEntry.Separator);
            entries.Add(MenuEntry.Item(CmdMixedOpen, "Open"));
            entries.AddRange(IconMenuEntries(selection));
            entries.AddRange(new[] { MenuEntry.Separator, MenuEntry.Item(CmdMixedCut, "Cut"), MenuEntry.Item(CmdMixedCopy, "Copy"), MenuEntry.Item(CmdMixedDelete, "Delete"),
                                     MenuEntry.Separator, MenuEntry.Item(CmdMixedProperties, "Properties") });
            int id = TrackCustomOnlyMenu(_controlWindow.Handle, pt, entries);
            Log.Info($"Item menu (different folders): id={id} ({paths.Count} item(s))");
            if (id <= 0 || RunVirtualCommand(id, cx, cy, selection) || RunPinnedCommand(id, cx, cy, selection) || RunIconCommand(id, cx, cy, selection)) return;
            switch (id)
            {
                case CmdMixedOpen: foreach (var i in selection) Open(i); break;
                case CmdMixedCut: RunVerb(selection, "cut"); break;
                case CmdMixedCopy: RunVerb(selection, "copy"); break;
                case CmdMixedDelete: CurrentVirtual?.ExpectDeletion(paths); RunVerb(selection, "delete", shift); break;
                case CmdMixedProperties: RunVerb(selection, "properties"); break;
            }
        }

        /// <summary>Windows' own "Shut Down Windows" dialog (Shell.Application.ShutdownWindows), as Alt+F4 on the desktop shows.</summary>
        private static void ShowShutdownDialog()
        {
            try
            {
                var shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                shell.GetType().InvokeMember("ShutdownWindows", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
            catch (Exception ex) { Log.Info("Shut Down dialog unavailable: " + ex.Message); }
        }

        private void RunVerb(List<CanvasItem> items, string verb, bool shift = false)
        {
            Log.Info($"Key verb '{verb}'{(shift ? " +shift" : "")} on {items.Count} item(s)");
            _shellBusy = true; // a delete countdown running out waits for this (its dialogs are a modal loop)
            try
            {
                ShellVerbs.Run(_controlWindow.Handle, items.Select(i => i.Path).ToList(), verb, shift);
            }
            finally { _shellBusy = false; }
        }


        // Async (live) state on purpose: a modifier pressed before our window got focus never reaches GetKeyState.
        [System.Runtime.InteropServices.DllImport("user32")] private static extern short GetAsyncKeyState(int vk);
        [System.Runtime.InteropServices.DllImport("user32")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        /// <summary>Placeholder mode has no folder: just our own entries.</summary>
        private static int TrackCustomOnlyMenu(IntPtr owner, POINT pt, List<(int id, string text, bool isChecked)> items) =>
            TrackCustomOnlyMenu(owner, pt, items.Select(i => (MenuEntry)i).ToList());

        private static int TrackCustomOnlyMenu(IntPtr owner, POINT pt, List<MenuEntry> entries)
        {
            IntPtr hmenu = ShellComNative.CreatePopupMenu();
            try
            {
                foreach (var e in entries) MenuEntry.Append(hmenu, e);
                ShellContextMenu.ForceForeground(owner);
                int chosen = ShellComNative.TrackPopupMenuEx(hmenu, ShellComNative.TPM_RETURNCMD | ShellComNative.TPM_RIGHTBUTTON, pt.X, pt.Y, owner, IntPtr.Zero);
                ShellComNative.PostMessage(owner, ShellComNative.WM_NULL, IntPtr.Zero, IntPtr.Zero);
                return chosen;
            }
            finally { ShellComNative.DestroyMenu(hmenu); }
        }

        private void RunCustomCommand(int id)
        {
            switch (id)
            {
                case CmdEditZones: _tray.EditZonesChecked = !_zones.EditMode; break; // via the tray item so its check mark agrees
                case CmdExplorerIcons: SetExplorerIconsVisible(ExplorerDesktopIcons.AreVisible() == false); break;
                case CmdDisplaySettings: StartShell("ms-settings:display"); break;
                case CmdPersonalize: StartShell("ms-settings:personalization"); break;
                case CmdSettings: OpenSettings(); break; // #57
                case CmdBackground: EditBackground(global: false); break;
                case CmdPreview: SetBackgroundPreview(!_settings.BackgroundPreview); break;
                case CmdEdgeDots: SetDisplayMode(ViewMode == DisplayMode.EdgeDots ? DisplayMode.Normal : DisplayMode.EdgeDots); break;
                case CmdEdgeDotsNearest: SetEdgeDotsNearest(!_settings.EdgeDotsNearest); break;
                case CmdFisheye: SetDisplayMode(ViewMode == DisplayMode.Fisheye ? DisplayMode.Normal : DisplayMode.Fisheye); break;
            }
        }

        /// <summary>The user's choice (tray / canvas menu): keep Explorer's own icons hidden while the app runs.</summary>
        private void SetExplorerIconsVisible(bool visible)
        {
            _hideExplorerIcons = !visible;
            SaveHidePreference(_hideExplorerIcons);
            ExplorerDesktopIcons.SetVisible(visible);
        }

        /// <summary>Applies the preference: at startup, and from the health check (Explorer re-shows its icons on restart/refresh).</summary>
        private void EnforceExplorerIconsPreference()
        {
            if (MainCanvasOff) return; // Phase 44: the main monitor is Windows' own desktop
            var main = _views.FirstOrDefault(v => v.Main);
            if (main != null ? WithView(main, () => InWindow) : InWindow) return; // #5: …as it is while the main canvas is in a window
            if (_hideExplorerIcons && ExplorerDesktopIcons.AreVisible() == true) ExplorerDesktopIcons.SetVisible(false);
        }

        // Remembered across runs: an empty file whose presence means "hide Explorer's icons while I'm running".
        private static readonly string HidePreferenceFile =
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "hide-explorer-icons");

        private static bool LoadHidePreference() => System.IO.File.Exists(HidePreferenceFile);

        private static void SaveHidePreference(bool hide)
        {
            try
            {
                if (hide) { System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(HidePreferenceFile)); System.IO.File.WriteAllText(HidePreferenceFile, ""); }
                else if (System.IO.File.Exists(HidePreferenceFile)) System.IO.File.Delete(HidePreferenceFile);
            }
            catch (Exception ex) { Log.Info("Saving preference failed: " + ex.Message); }
        }

        private static void StartShell(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { Log.Info($"Couldn't open {target}: {ex.Message}"); }
        }

        private bool _renameOpen;

        /// <summary>Explorer-style in-place rename over the item's label, committed through the shell.</summary>
        private void BeginRename(CanvasItem item)
        {
            string path = item.Path;
            string editName = ShellContextMenu.GetEditName(path) ?? item.Label;
            bool isFolder = System.IO.Directory.Exists(path);

            // Label rectangle → screen pixels (Phase 44: monitors can have different scales, so WPF's DIPs won't do).
            double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
            RECT host = _host.ScreenRect;
            double lx, ly, lw, lh;
            if (item.Placement == LabelPlacement.Right)
            {
                lh = Math.Max(item.Size, CanvasScene.LabelHeightRight);
                lx = item.X + item.Size + CanvasScene.LabelGap; ly = item.Y + (item.Size - lh) / 2; lw = CanvasScene.LabelWidthRight;
            }
            else
            {
                lx = item.X + item.Size / 2 - CanvasScene.LabelWidthBelow / 2; ly = item.Y + item.Size + CanvasScene.LabelGap;
                lw = CanvasScene.LabelWidthBelow; lh = 22;
            }
            var at = new POINT((int)Math.Round(host.Left + (lx - camX) * _dpiScale), (int)Math.Round(host.Top + (ly - camY) * _dpiScale));

            _renameOpen = true;
            _claimsSuspended = true; // a click on the desktop must reach Windows so the box loses focus and commits
            var box = RenameBox.Begin(at, lw, lh, editName, isFolder, newName =>
            {
                Log.Info($"Rename '{editName}' → '{newName}'");
                ShellContextMenu.Rename(_controlWindow.Handle, path, newName); // the folder watcher picks up the result
            });
            box.Closed += (s, e) => { _renameOpen = false; _claimsSuspended = false; };
        }

        // ───────────────────────── Items ─────────────────────────

        private (double x, double y) ScreenToCanvas(int sx, int sy)
        {
            RECT host = _host?.ScreenRect ?? default;
            double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
            return (camX + (sx - host.Left) / _dpiScale, camY + (sy - host.Top) / _dpiScale);
        }

        private void OnIconLoaded(IconResult r)
        {
            if (r.Pixels != null) foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) view.Renderer?.AddIconPixels(r.IconIndex, r.PixelSize, r.Pixels); // #14: every monitor's renderer
            r.Item.IconIndex = r.IconIndex;
            // The item may live in a portal's scene, or a preview's, on any monitor.
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v })
            {
                foreach (var p in view.Portals) if (r.Item.Owner == null || p.Scene == r.Item.Owner) p.ContentStale = true;
                if (view.Preview != null && (r.Item.Owner == view.Preview.Scene || r.Item.Owner == null)) view.Preview.Stale = true; // a null owner: a well's icon (Phase 13), maybe in the preview
            }
            if (r.DisplayName != null && r.Item.Chat == null) r.Item.Owner?.SetLabel(r.Item, r.DisplayName); // the main scene's item, a portal's or the preview's
            Invalidate();
            if (r.Item.Owner == _scene) NotifySurfaceContent(); // its map dot takes the icon's colour
        }

        /// <summary>#84 (Phase 33): a chat archive file opens at its web address, in the default browser.</summary>
        private static void OpenChat(Folder.ChatFile chat)
        {
            Log.Info($"Opening chat {chat.Url}");
            try { Process.Start(new ProcessStartInfo(chat.Url) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { Log.Info($"Open failed: {ex.Message}"); }
        }

        /// <summary>Double-click: open the item exactly as Explorer would (default verb).</summary>
        private void Open(CanvasItem item)
        {
            if (item.Kind == CanvasItemKind.VirtualDesktop) { NavigateTo(item.Path, TransitionKind.Forward); return; } // Phase 7 A1
            if (item.Kind == CanvasItemKind.ShellFolder) { OpenShellIcon(item); return; } // Phase 19
            if (item.Kind == CanvasItemKind.Note) { EditNote(item); return; } // #70
            if (item.Kind == CanvasItemKind.Launcher) { OpenLauncher(item); return; } // Phase 37
            if (item.Kind == CanvasItemKind.Plugin && item.Payload is Plugins.HostedInstance window) { WindowOpened(window); return; } // #85: its icon or title bar
            if (item.Kind != CanvasItemKind.File) return;
            if (item.Missing) { Locate(item); return; }
            if (item.IsNew) AcknowledgeNew(new[] { item }); // C1: opening it means it's been seen
            if (ViewLink.Is(item.Path)) { FollowViewLink(item.Path); return; } // #28: a view link goes to its view
            if (Folder.ChatFile.For(item.Path) is Folder.ChatFile chat) { OpenChat(chat); return; } // #84: the chat itself, not its .md (right-click ▸ Open still opens the file)
            Log.Info($"Opening {item.Path}");
            try
            {
                Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true, WorkingDirectory = _source?.Folder ?? "" })?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Info($"Open failed: {ex.Message}");
            }
        }

        // ───────────────────────── Input routing (hook thread) ─────────────────────────

        private void PublishView()
        {
            if (_host == null || _host.Minimized) { _view = null; PublishSnapshots(); return; }
            _view = new ViewSnapshot
            {
                HostHwnd = _host.Handle,
                SurfaceHwnd = _host.SurfaceHandle,
                Framed = _host.Framed,
                HostRect = _host.ScreenRect,
                CameraX = Math.Round(_camera.X * _dpiScale) / _dpiScale,
                CameraY = Math.Round(_camera.Y * _dpiScale) / _dpiScale,
                Scale = _dpiScale,
            };
            PublishSnapshots();
        }

        /// <summary>
        /// Called on the hook thread for every left-button press. True = the press belongs to the canvas (pan, item
        /// press or rubber band; <see cref="CanvasInteraction"/> sorts out which on the UI thread).
        /// That means: inside our window's rect, the topmost window there is the desktop itself (or us), and the point
        /// isn't on a real Explorer desktop icon.
        /// </summary>
        /// <summary>
        /// While true (a canvas menu or the rename box is open), no press is claimed: clicks must reach Windows so that
        /// clicking elsewhere dismisses the menu or commits the rename. Lives here, not on the hook, so a hook reinstall
        /// (watchdog) can't reset it.
        /// </summary>
        private volatile bool _claimsSuspendedNow;

        private bool _claimsSuspended
        {
            get => _claimsSuspendedNow;
            set
            {
                if (_claimsSuspendedNow == value) return;
                _claimsSuspendedNow = value;
                KeepOnTop(!value); // #5: a dialog or menu must not open behind an always-on-top canvas
            }
        }

        private bool IsCanvasPoint(POINT pt)
        {
            if (_claimsSuspended) return false;
            var view = SnapshotAt(pt, onTop: true); // #14: any monitor's canvas, if it's what's at the point
            if (view == null) return false; // nothing of ours, or some other app's window is on top

            IntPtr hwnd = WindowFromPoint(pt);
            if (GetClassName(hwnd) == "SysListView32" && _iconHitTester.IsOverIcon(hwnd, pt)) return false; // a real desktop icon
            return true;
        }

        /// <summary>The snapshot of the view whose canvas covers <paramref name="pt"/> (any thread), or null.</summary>
        /// <param name="onTop">Only one whose canvas is the topmost window there.</param>
        private ViewSnapshot SnapshotAt(POINT pt, bool onTop = false)
        {
            var all = _snapshots;
            // Canvas windows first: one can sit over another monitor's desktop canvas.
            foreach (var s in all) if (s.Framed && s.HostRect.Contains(pt.X, pt.Y) && (!onTop || IsDesktopSurface(s, pt))) return s;
            foreach (var s in all) if (!s.Framed && s.HostRect.Contains(pt.X, pt.Y) && (!onTop || IsDesktopSurface(s, pt))) return s;
            return null;
        }

        /// <summary>True if the topmost window at <paramref name="pt"/> is the desktop itself (Progman/WorkerW tree) or us.</summary>
        private static bool IsDesktopSurface(ViewSnapshot view, POINT pt)
        {
            IntPtr hwnd = WindowFromPoint(pt);
            if (view.Framed) return hwnd == view.SurfaceHwnd || IsChild(view.SurfaceHwnd, hwnd); // not its frame, nor what covers it
            if (hwnd == view.HostHwnd || IsChild(view.HostHwnd, hwnd)) return true;
            string rootClass = GetClassName(GetAncestor(hwnd, GA_ROOT));
            return rootClass == "Progman" || rootClass == "WorkerW";
        }

        private const uint GA_ROOT = 2;

        private static float GetDpiScale(IntPtr hwnd)
        {
            try
            {
                uint dpi = GetDpiForWindow(hwnd); // Windows 10 1607+
                if (dpi > 0) return dpi / 96f;
            }
            catch (EntryPointNotFoundException) { }
            using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; // Win7/8 fallback: system DPI
        }

        [System.Runtime.InteropServices.DllImport("user32")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        private bool _disposed;

        public void Dispose()
        {
            Log.Info("Shutting down");
            _disposed = true;
            // First, and on its own: whatever else fails during shutdown, Explorer's icons must come back.
            try { ExplorerDesktopIcons.RestoreIfHiddenByUs(); } catch (Exception ex) { Log.Info("Restoring Explorer icons failed: " + ex.Message); }
            _healthTimer?.Stop();
            StopCoverWatch(); // #77
            try { DisposeTaskbarButtons(); } catch (Exception ex) { Log.Info("Removing the taskbar buttons failed: " + ex.Message); } // Phase 44
            _updateTimer?.Stop();
            _noticeTimer?.Stop(); // #75
            try { StopHints(); } catch (Exception ex) { Log.Info("Closing the hints failed: " + ex.Message); } // Phase 42
            CancelAllDeletes(); // nothing is deleted on the way out (#9)
            if (_settingsSave?.IsEnabled == true) { _settingsSave.Stop(); _settings.Save(); } // a pending slider change
            try { _surfaceWindow?.CloseForShutdown(); _hotkey?.Dispose(); } catch (Exception ex) { Log.Info("Closing the control surface failed: " + ex.Message); }
            try { DisposeLiveWindows(); } catch (Exception ex) { Log.Info("Stopping live windows failed: " + ex.Message); } // #12
            try { _plugins?.Dispose(); } catch (Exception ex) { Log.Info("Stopping plugins failed: " + ex.Message); }
            try { _remote?.Dispose(); } catch (Exception ex) { Log.Info("Stopping remote plugins failed: " + ex.Message); }
            _mouse?.Dispose();
            _iconHitTester?.Dispose();
            StopRenderLoop(); // (remembers each view's camera, which may ask for a settings save: flushed below)
            // Phase 32: every monitor's view, not just the active one. A desktop on two monitors is one source: closed once.
            var closed = new HashSet<Folder.FolderCanvasSource>();
            foreach (var view in _views.ToArray())
                WithView(view, () =>
                {
                    try
                    {
                        ClosePortals();
                        DisposePreview();
                        if (_source != null && closed.Add(_source)) _source.Dispose(); // flushes a pending layout save
                    }
                    catch (Exception ex) { Log.Info("Closing a desktop failed: " + ex.Message); }
                });
            if (_windowIndexSave?.IsEnabled == true) { _windowIndexSave.Stop(); SaveWindowIndex(); }
            if (_settingsSave?.IsEnabled == true) { _settingsSave.Stop(); _settings.Save(); } // last: what the steps above changed
            _iconLoader?.Dispose();
            foreach (var view in _views.ToArray())
                WithView(view, () =>
                {
                    _host?.Dispose();
                    _renderer?.Dispose();
                    _surface?.Dispose();
                });
            _tray?.Dispose();
            _controlWindow?.Dispose();
        }
    }
}
