using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// The control surface's side of the app (Phase 6, docs/phase6-control-surface-decisions.md): the state it shows,
    /// the commands it runs, and the per-desktop bookmarks and toolbar buttons (C1/C3), which are saved with each desktop.
    /// </summary>
    internal sealed partial class AppController : ISurfaceHost
    {
        private ControlSurfaceWindow _surfaceWindow;
        private GlobalHotkey _hotkey;

        public event Action StateChanged, ViewChanged, ContentChanged;

        /// <summary>#64: whether WPF reads touch as pointer input (Windows 10 1703+, with the switch set in Main), or null.</summary>
        private static bool? PointerStackEnabled()
        {
            try
            {
                var logic = typeof(System.Windows.Input.Stylus).Assembly.GetType("System.Windows.Input.StylusLogic");
                var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                return logic?.GetProperty("IsPointerStackEnabled", flags)?.GetValue(null) as bool?;
            }
            catch (Exception) { return null; }
        }

        private void InitSurface()
        {
            Log.Info($"Touch in WPF windows: {(PointerStackEnabled() is bool on ? on ? "pointer messages" : "WPF's older touch input (a finger on the surface moves the cursor)" : "unknown")}"); // #64
            _tray.AddSurfaceItem(() => _surfaceWindow?.IsVisible == true, ToggleSurface, () => _settings.SurfaceHotkey);
            _tray.AddSettingsItem(OpenSettings); // #57
            // Phase 24: the updater, if it sits next to InfiniDesktop (it closes this copy and starts the updated one).
            string updater = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "InfiniDesktop.Updater.exe");
            if (System.IO.File.Exists(updater))
                _tray.AddUpdateItem(() => { try { Process.Start(new ProcessStartInfo(updater) { UseShellExecute = false })?.Dispose(); } catch (Exception ex) { Log.Info("Updater didn't start: " + ex.Message); } });
            _tray.AddAboutItem(() => Surface.AboutWindow.ShowAbout(DiagnosticsReport)); // Phase 34: last before Exit
            _hotkey = new GlobalHotkey(_controlWindow.Handle);
            _controlWindow.AddHook(_hotkey.WndProc);
            _hotkey.Pressed += ToggleSurface;
            RegisterSurfaceHotkey();
            if (!SurfaceHotkeyWorks) Notices.Post($"{_settings.SurfaceHotkey} is taken by another program, so it can't open the control panel. Use the icon by the clock, or choose another shortcut in Settings.");
            if (_settings.SurfaceVisible) ShowSurface();
            HintsSettingChanged(); // Phase 42
        }

        private void RegisterSurfaceHotkey()
        {
            SurfaceHotkeyWorks = _hotkey.Register(_settings.SurfaceHotkey, out string error);
            if (!SurfaceHotkeyWorks) Log.Info($"Control surface hotkey '{_settings.SurfaceHotkey}' unavailable: {error}");
        }

        public bool SurfaceHotkeyWorks { get; private set; } = true;

        private void ToggleSurface()
        {
            if (_surfaceWindow?.IsVisible == true) HideSurface();
            else ShowSurface();
        }

        internal void ShowSurface()
        {
            if (_surfaceWindow == null)
            {
                _surfaceWindow = new ControlSurfaceWindow(this);
                _surfaceWindow.HideRequested += HideSurface;
                _surfaceWindow.ExitRequested += () => { Log.Info("Exit chosen on the control surface"); System.Windows.Application.Current.Shutdown(); };
                _surfaceWindow.Closed += (s, e) => _surfaceWindow = null; // app shutdown closes all windows
            }
            _surfaceWindow.ShowOnPreferredMonitor();
            OwnSurface();
            if (!_settings.SurfaceVisible) { _settings.SurfaceVisible = true; _settings.Save(); }
            SurfacePlacementChanged();
        }

        /// <summary>Phase 18: snap to grid from the Settings tab, as the canvas menu does it (on: the icons line up now).</summary>
        public void SetSnapToGrid(bool on)
        {
            if (_source == null || _source.SnapToGrid == on) return;
            _source.SnapToGrid = on;
            Log.Info($"Snap to grid: {on}");
            if (on) LineUp(_scene.Items);
            NotifySurfaceState();
        }

        /// <summary>#57: "Settings…" (canvas menu, tray): the control surface, shown if hidden, on its Settings tab.</summary>
        private void OpenSettings()
        {
            ShowSurface();
            _surfaceWindow?.ShowSettings();
        }

        private void HideSurface()
        {
            _surfaceWindow?.HideSurface();
            if (_settings.SurfaceVisible) { _settings.SurfaceVisible = false; _settings.Save(); }
            SurfacePlacementChanged();
        }

        /// <summary>A4: the canvas breadcrumb hides while the surface shows it on another monitor.</summary>
        public void SurfacePlacementChanged()
        {
            // #14: with several monitors, each canvas keeps its own breadcrumb (the surface shows only the focused one's).
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v })
                WithView(view, () =>
                {
                    bool elsewhere = _views.Count <= 1 && _surfaceWindow != null && _surfaceWindow.IsVisible && _host != null && !_surfaceWindow.Overlaps(_host.ScreenRect);
                    if (_renderer != null && _renderer.HideBreadcrumb != elsewhere)
                    {
                        _renderer.HideBreadcrumb = elsewhere;
                        Invalidate();
                    }
                });
        }

        // ───────────────────────── Notifications ─────────────────────────

        private void NotifySurfaceState()
        {
            _renderer.CornerMapBookmarks = MapBookmarks;
            _renderer.HasBookmarks = _bookmarks.Count > 0 || _globalBookmarks.Count > 0; // #17: the pill's star is filled
            _renderer.CanGoHome = _nav != null && _currentFolder != null && !NavigationModel.Same(_currentFolder, _nav.Home);
            if (_renderer.CornerMapOpen) Invalidate();
            if (ActiveIsFocused) StateChanged?.Invoke(); // #14: the surface shows the focused monitor's view
        }


        private void NotifySurfaceContent()
        {
            // The corner map takes its own snapshot, once per burst of changes (icons arrive in bursts).
            if (_renderer.CornerMapOpen && !_cornerMapSnapshotPending)
            {
                _cornerMapSnapshotPending = true;
                Later(() =>
                {
                    _cornerMapSnapshotPending = false;
                    if (!_renderer.CornerMapOpen) return;
                    _renderer.CornerMapContent = TakeMapSnapshot();
                    Invalidate();
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            if (ActiveIsFocused) ContentChanged?.Invoke();
        }

        // ───────────────────────── The corner map (F2) ─────────────────────────

        private void SetCornerMap(bool open)
        {
            // #14: the setting is the app's: every monitor's canvas shows its map, or none does.
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) WithView(view, () => ShowCornerMapHere(open));
            if (_settings.CornerMap != open) { _settings.CornerMap = open; _settings.Save(); }
            Invalidate();
        }

        private void ShowCornerMapHere(bool open)
        {
            if (_renderer == null) return;
            _renderer.CornerMapOpen = open;
            _renderer.CornerMapContent = open ? TakeMapSnapshot() : null;
            _renderer.CornerMapBookmarks = MapBookmarks;
        }

        private (double x, double y)? _cornerPress;     // screen DIPs inside the map, while a press on it lasts
        private bool _cornerDragging;
        private (double x, double y) _cornerGrab;

        /// <summary>The corner map's point (map units) under a screen point, or null if it isn't there.</summary>
        private (double x, double y)? CornerMapPoint(int sx, int sy)
        {
            if (!_renderer.CornerMapOpen || _renderer.HideBreadcrumb || _host == null || _renderer.CornerMapContent == null) return null;
            var (dx, dy) = ToScreenDip(sx, sy);
            var f = Rendering.CanvasRenderer.CornerMapFrame(_camera.ViewWidth, _camera.ViewHeight);
            return f.Contains(dx, dy) ? (dx - f.X, dy - f.Y) : ((double, double)?)null;
        }

        private bool CornerMapDown(int sx, int sy)
        {
            if (!(CornerMapPoint(sx, sy) is var (mx, my))) return false;
            var g = _renderer.CornerMapGeometry();
            _renderer.CornerMapFrozen = g; // hold the mapping still while the view moves under the pointer
            _cornerPress = (mx, my);
            _cornerDragging = false;
            var view = _camera.ViewRect;
            var (cx, cy) = g.ToCanvas(mx, my);
            _cornerGrab = view.Contains(cx, cy) ? (cx - view.X, cy - view.Y) : (view.Width / 2, view.Height / 2);
            return true;
        }

        private void CornerMapMove(int sx, int sy)
        {
            if (!(_cornerPress is var (px, py)) || !(_renderer.CornerMapFrozen is MinimapGeometry g)) return;
            var (dx, dy) = ToScreenDip(sx, sy);
            var f = Rendering.CanvasRenderer.CornerMapFrame(_camera.ViewWidth, _camera.ViewHeight);
            double mx = dx - f.X, my = dy - f.Y;
            if (!_cornerDragging && Math.Abs(mx - px) + Math.Abs(my - py) < 5) return;
            _cornerDragging = true;
            var (cx, cy) = g.ToCanvas(mx, my);
            PanTo(cx - _cornerGrab.x, cy - _cornerGrab.y, animate: false);
        }

        private void CornerMapUp(int sx, int sy)
        {
            if (!(_cornerPress is var (px, py)) || !(_renderer.CornerMapFrozen is MinimapGeometry g)) return;
            bool dragged = _cornerDragging;
            _cornerPress = null;
            _cornerDragging = false;
            _renderer.CornerMapFrozen = null;
            if (!dragged)
            {
                var (cx, cy) = g.ToCanvas(px, py);
                var view = _camera.ViewRect;
                var bm = MapBookmarks.LastOrDefault(b => b.Rect.Contains(cx, cy));
                if (bm != null) GoToBookmark(bm); // bookmarks first, even inside the view
                else if (view.Contains(cx, cy)) { }
                else PanTo(cx - view.Width / 2, cy - view.Height / 2, animate: true);
            }
            else _camera.SettleToPage(); // a paged desktop settles on a page after a live drag (Phase 11)
            Invalidate();
        }

        /// <summary>From the render loop, after a frame: tell the map if the camera moved.</summary>
        private void NotifySurfaceView()
        {
            // #14: the focused view, or another monitor's view of the same desktop (the map shows both).
            if (!ActiveIsFocused && (_focused?.Source == null || _focused.Source != _source)) return;
            if (_camera.X == _publishedCamX && _camera.Y == _publishedCamY) return;
            _publishedCamX = _camera.X;
            _publishedCamY = _camera.Y;
            ViewChanged?.Invoke();
        }

        // ───────────────────────── State ─────────────────────────

        public SurfaceState State
        {
            get
            {
                var s = new SurfaceState
                {
                    HasNavigation = _nav != null && _currentFolder != null,
                    CurrentFolder = _currentFolder,
                    Mode = ViewMode,
                    MonitorLabel = _views.Count > 1 ? _v.Label : null,
                    Displays = _views.Count > 1 ? _views.Select(v => v.Label).ToList() : (IReadOnlyList<string>)Array.Empty<string>(),
                    DisplayIndex = Math.Max(0, _views.IndexOf(_v)),
                    MainMonitor = _v.Main,
                    Preview = _settings.BackgroundPreview,
                    EdgeDotsNearest = _settings.EdgeDotsNearest,
                    EditZones = _zones?.EditMode == true,
                    SnapToGrid = _source?.SnapToGrid == true,
                    Bookmarks = _bookmarks.ToList(),
                    GlobalBookmarks = _globalBookmarks.ToList(),
                    Shortcuts = _shortcuts.Select(ToInfo).ToList(),
                    PanAxis = _camera.Policy.Axis,
                    PageFraction = _camera.Policy.PageFraction,
                };
                if (s.HasNavigation)
                {
                    s.Breadcrumb = _nav.Breadcrumb(_currentFolder);
                    s.CanBack = _history.CanGoBack;
                    s.CanForward = _history.CanGoForward;
                    s.CanUp = _nav.Parent(_currentFolder) != null;
                    s.AtHome = NavigationModel.Same(_currentFolder, _nav.Home);
                }
                return s;
            }
        }

        private ShortcutInfo ToInfo(ShortcutRecord r)
        {
            if (r.Kind == ShortcutInfo.Portal) // #30
                return new ShortcutInfo { Kind = r.Kind, Target = r.Target, Name = r.Name ?? _nav?.Label(r.Target) ?? r.Target, Missing = !DesktopExists(r.Target),
                                          Active = _portals.Any(p => NavigationModel.Same(p.Target, r.Target)) };
            if (r.Kind == ShortcutInfo.Plugin)
            {
                var m = _plugins?.Manifests.FirstOrDefault(p => string.Equals(p.Id, r.Target, StringComparison.OrdinalIgnoreCase));
                return new ShortcutInfo { Kind = r.Kind, Target = r.Target, Name = m?.Name ?? r.Name ?? r.Target, Missing = m == null };
            }
            bool exists = Folder.NetworkPaths.FileExists(r.Target) || Folder.NetworkPaths.DirectoryExists(r.Target);
            return new ShortcutInfo { Kind = ShortcutInfo.App, Target = r.Target, Name = r.Name ?? ShortcutName(r.Target), Missing = !exists };
        }

        private static string ShortcutName(string path)
        {
            string ext = Path.GetExtension(path);
            string name = Path.GetFileName(path.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) return path;
            return ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(name) : name;
        }

        public CanvasRect View => _camera.ViewRect;

        public IReadOnlyList<(CanvasRect view, string label)> OtherViews
        {
            get
            {
                var list = new List<(CanvasRect, string)>();
                foreach (var view in _views)
                    if (view != _v && view.Source != null && view.Source == _source && view.Camera != null) list.Add((view.Camera.ViewRect, view.Label));
                return list;
            }
        }

        public IReadOnlyList<(CanvasRect view, string label)> OtherComputers => OtherComputersHere(); // #49
        public bool ShowOtherComputersViews => !_settings.HideOtherComputersViews;
        void ISurfaceHost.SetShowOtherComputersViews(bool on) => SetShowOtherComputersViews(on);

        public IReadOnlyList<Bookmark> Bookmarks => MapBookmarks;

        public MapSnapshot TakeMapSnapshot()
        {
            var snap = new MapSnapshot();
            if (_scene == null) return snap;
            (snap.CanvasWidth, snap.CanvasHeight) = (_scene.Width, _scene.Height);
            foreach (var item in _scene.Items)
            {
                if (item.Hidden) continue;
                if (item.Kind == CanvasItemKind.Plugin)
                {
                    var r = new CanvasRect(item.X, item.Y, item.Width, item.Height);
                    snap.Plugins.Add(r);
                    if (item.Payload is Plugins.HostedInstance inst && !inst.Minimized) // Phase 36: a minimized one is just its panel
                    {
                        var content = Plugins.PluginChrome.Content(r, inst.Top); // under its title bar (Phase 36)
                        snap.PluginInstances.Add((content, inst));
                        if (PluginPicture(inst) is System.Windows.Media.Drawing picture) snap.PluginPictures.Add((content, picture, inst.Width, inst.Height));
                    }
                    snap.Include(r);
                }
                else
                {
                    snap.Dots.Add((item.X + item.Size / 2, item.Y + item.Size / 2, _renderer.ItemDotColor(item)));
                    snap.Include(item.SquareBounds);
                }
            }
            if (_zones != null)
                foreach (var z in _zones.Zones)
                {
                    snap.Zones.Add(z.Bounds);
                    if (z.Computer != null) snap.Machines.Add((z.Bounds, z.Name ?? z.Computer, MachineOnline(z)));
                    snap.Include(z.Bounds);
                }
            return snap;
        }

        // ───────────────────────── Navigation ─────────────────────────

        public void GoHome()
        {
            if (_nav == null || _currentFolder == null) return;
            // Back (receding) when Home is above us, as going up is; otherwise a forward move across the stack.
            bool under = _nav.RootOf(_currentFolder) is string root && NavigationModel.Same(root, _nav.Home);
            NavigateTo(_nav.Home, under ? TransitionKind.Back : TransitionKind.Forward);
        }


        /// <summary>
        /// Backlog #10 (health check, every 2 s): after the chosen minutes without any input (mouse, keyboard, touch, anywhere
        /// in the session), go back to Home, once per idle stretch. Not mid-transition, mid-gesture, in zone edit, or with a
        /// menu or rename box open.
        /// </summary>
        private void CheckIdleHome()
        {
            if (!_settings.IdleHome || _nav == null || _currentFolder == null) return;
            var info = new LASTINPUTINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            if (!GetLastInputInfo(ref info)) return;
            // Idle since the last input or the last change of desktop, whichever is later: starting up (or being navigated
            // by something else) on a machine that was already idle doesn't count as having waited.
            uint now = unchecked((uint)Environment.TickCount);
            uint idleMs = Math.Min(unchecked(now - info.dwTime), unchecked(now - _desktopOpenedTick));
            if (idleMs < _settings.IdleHomeMinutes * 60_000) { _idleHomeDone = false; return; }
            if (_idleHomeDone || _transition != null || _menuOpen || _renameOpen || _interaction.IsActive || _zones.EditMode) return;
            _idleHomeDone = true;
            if (NavigationModel.Same(_currentFolder, _nav.Home)) return;
            Log.Info($"No input for {idleMs / 60_000} min: going Home");
            GoHome();
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [System.Runtime.InteropServices.DllImport("user32")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

        void ISurfaceHost.GoHistory(int direction) => GoHistory(direction);

        public void GoUp()
        {
            if (_nav == null || _currentFolder == null || _zones.EditMode) return;
            NavigateTo(_nav.Parent(_currentFolder), TransitionKind.Back);
        }

        public void Navigate(string path)
        {
            if (_nav == null || _currentFolder == null || path == null) return;
            // Up the current path recedes (Back); anything else (down, sideways, another drive) moves forward.
            bool up = _nav.Breadcrumb(_currentFolder).Any(c => NavigationModel.Same(c.path, path));
            NavigateTo(path, up ? TransitionKind.Back : TransitionKind.Forward);
        }

        public IReadOnlyList<string> TopLevel => _nav?.TopLevel ?? Array.Empty<string>();

        public IReadOnlyList<string> Subfolders(string folder) => _nav?.Children(folder) ?? (IReadOnlyList<string>)Array.Empty<string>();

        public bool IsVirtual(string path) => Virtual.VirtualPaths.IsVirtual(path);
        public void NewVirtualDesktop() => CreateVirtualDesktop(null);
        void ISurfaceHost.AddToVirtual(string vpath, IReadOnlyList<string> paths) => AddToVirtual(vpath, paths);
        void ISurfaceHost.AddFilesToVirtual(string vpath) => AddFilesToVirtual(vpath);
        void ISurfaceHost.AddFolderToVirtual(string vpath) => AddFolderToVirtual(vpath);
        public void OpenRules(string vpath) => OpenRuleEditor(vpath);
        public void RenameVirtual(string vpath) => RenameVirtualDesktop(vpath);
        public void DeleteVirtual(string vpath) => DeleteVirtualDesktop(vpath);

        public string Label(string path) => _nav?.Label(path) ?? Path.GetFileName(path);

        public void MoveTopLevel(string path, int newIndex)
        {
            if (_nav == null) return;
            var stack = _nav.TopLevel.ToList();
            int from = stack.FindIndex(p => NavigationModel.Same(p, path));
            if (from <= 0) return; // Home (index 0) stays first
            newIndex = Math.Max(1, Math.Min(stack.Count - 1, newIndex));
            if (newIndex == from) return;
            var entry = stack[from];
            stack.RemoveAt(from);
            stack.Insert(newIndex, entry);
            _settings.TopLevelOrder = stack.Skip(1).ToList();
            _settings.Save();
            _nav.PreferredOrder = _settings.TopLevelOrder;
            Log.Info($"Top-level stack reordered: {string.Join(", ", _settings.TopLevelOrder)}");
            CreatePreview(); // the next desktop may have changed
            Invalidate();
            NotifySurfaceState();
        }

        // ───────────────────────── Display ─────────────────────────

        void ISurfaceHost.SetDisplayMode(DisplayMode mode) => SetDisplayMode(mode);
        void ISurfaceHost.SetPreview(bool on) => SetBackgroundPreview(on);
        void ISurfaceHost.SetEdgeDotsNearest(bool on) => SetEdgeDotsNearest(on);
        void ISurfaceHost.SetEditZones(bool on) => _tray.EditZonesChecked = on; // via the tray item so its check mark agrees

        public AppSettings Settings => _settings;

        private System.Windows.Threading.DispatcherTimer _settingsSave;

        /// <summary>Applied at once; saved half a second after the last change (a slider being dragged changes it constantly).</summary>
        public void SettingsEdited()
        {
            _settings.Sanitized();
            if (_settingsSave == null)
            {
                _settingsSave = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
                _settingsSave.Tick += (s, e) => { _settingsSave.Stop(); _settings.Save(); };
            }
            _settingsSave.Stop();
            _settingsSave.Start();
            _renderer.FisheyeFocus = _settings.FisheyeFocus;
            _renderer.LabelGlow = _settings.LabelGlow;
            _renderer.FisheyeLabelMinScale = _settings.FisheyeLabelMinScale;
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) if (view.Renderer != null) view.Renderer.OutlineActiveWindow = _settings.OutlineActiveWindow; // Phase 43: every monitor
            ApplyPreviewLook();
            TaskbarSettingsChanged(); // Phase 37: its edge or auto-hide may have changed
            SyncTaskbarButtons(); // Phase 44
            ComeBackSettingsChanged(); // Phase 40: start with Windows, start again after a crash
            HintsSettingChanged(); // Phase 42
            PublicDesktopSettingChanged(); // 0.5
            Invalidate();
        }

        public bool SetSurfaceHotkey(string text, out string error)
        {
            text = text?.Trim() ?? "";
            if (text.Length > 0 && !GlobalHotkey.TryParse(text, out _, out _)) { error = "That isn't a key combination (example: Win+Alt+Space)."; return false; }
            if (!_hotkey.Register(text, out error))
            {
                RegisterSurfaceHotkey(); // put the old one back
                error = "That combination " + error + ".";
                return false;
            }
            SurfaceHotkeyWorks = true;
            _settings.SurfaceHotkey = text;
            _settings.Save();
            Log.Info($"Control surface hotkey: {(text.Length == 0 ? "none" : text)}");
            return true;
        }

        public IReadOnlyList<(string id, string name)> ApprovedPlugins =>
            _plugins == null ? Array.Empty<(string, string)>()
            : _plugins.Trust.Approved.Select(a => (a.id, _plugins.Find(a.id)?.Name ?? a.id)).ToList();

        public void RevokePlugin(string id) => _plugins?.Trust.Revoke(id);

        public bool? ExplorerIconsVisible => Shell.ExplorerDesktopIcons.AreVisible();

        void ISurfaceHost.SetExplorerIconsVisible(bool visible) => SetExplorerIconsVisible(visible);

        // ───────────────────────── Camera ─────────────────────────

        public void PanTo(double x, double y, bool animate)
        {
            if (_transition != null) return;
            if (animate) _camera.AnimateTo(x, y);
            else _camera.MoveTo(x, y);
            Invalidate();
        }

        public void PanEnded() { _camera.SettleToPage(); Invalidate(); }

        // ───────────────────────── Toolbar buttons (C1) ─────────────────────────

        private void SaveShortcuts()
        {
            _source?.ShortcutsChanged(_shortcuts);
            NotifySurfaceState();
        }

        public void AddShortcut(string path)
        {
            if (_source == null || string.IsNullOrEmpty(path)) return;
            if (_shortcuts.Any(s => s.Kind == ShortcutInfo.App && string.Equals(s.Target, path, StringComparison.OrdinalIgnoreCase))) return;
            _shortcuts.Add(new ShortcutRecord { Kind = ShortcutInfo.App, Target = path });
            Log.Info($"Toolbar button added: {path}");
            SaveShortcuts();
        }

        public void AddPluginShortcut(string pluginId)
        {
            if (_source == null || string.IsNullOrEmpty(pluginId)) return;
            if (_shortcuts.Any(s => s.Kind == ShortcutInfo.Plugin && string.Equals(s.Target, pluginId, StringComparison.OrdinalIgnoreCase))) return;
            var m = _plugins?.Manifests.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            _shortcuts.Add(new ShortcutRecord { Kind = ShortcutInfo.Plugin, Target = pluginId, Name = m?.Name });
            SaveShortcuts();
        }

        public void RemoveShortcut(int index)
        {
            if (index < 0 || index >= _shortcuts.Count) return;
            _shortcuts.RemoveAt(index);
            SaveShortcuts();
        }

        public void MoveShortcut(int index, int newIndex)
        {
            if (index < 0 || index >= _shortcuts.Count) return;
            newIndex = Math.Max(0, Math.Min(_shortcuts.Count - 1, newIndex));
            if (newIndex == index) return;
            var s = _shortcuts[index];
            _shortcuts.RemoveAt(index);
            _shortcuts.Insert(newIndex, s);
            SaveShortcuts();
        }

        public void RunShortcut(int index)
        {
            if (index < 0 || index >= _shortcuts.Count) return;
            var s = _shortcuts[index];
            if (s.Kind == ShortcutInfo.Portal) { TogglePortalShortcut(s); return; } // #30
            if (s.Kind == ShortcutInfo.Plugin)
            {
                var m = _plugins?.Manifests.FirstOrDefault(p => string.Equals(p.Id, s.Target, StringComparison.OrdinalIgnoreCase));
                if (m == null) { Log.Info($"Toolbar: plugin {s.Target} isn't installed"); return; }
                // In the middle of the view, offset a little each time so several don't stack exactly.
                var v = _camera.ViewRect;
                int already = _plugins.Instances.Count(i => i.Scene == _scene);
                double off = (already % 6) * 24;
                CreatePluginInstance(m, v.X + v.Width / 2 - m.DefaultWidth / 2 + off, v.Y + v.Height / 2 - m.DefaultHeight / 2 + off);
                return;
            }
            Log.Info($"Toolbar: opening {s.Target}");
            try { Process.Start(new ProcessStartInfo(s.Target) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(s.Target) ?? "" })?.Dispose(); }
            catch (Exception ex) { Log.Info($"Open failed: {ex.Message}"); }
        }

        public IReadOnlyList<(string id, string name)> AvailablePlugins
        {
            get
            {
                if (_plugins == null) return Array.Empty<(string, string)>();
                _plugins.Refresh();
                return _plugins.Manifests.Select(m => (m.Id, m.Name)).ToList();
            }
        }
    }
}
