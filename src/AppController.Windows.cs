using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;
using InfiniDesktop.Plugins;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 36 (#85, docs/phase36-decisions.md): plugin windows treated like programs' windows. Minimize folds a window to
    /// an icon where it sits; maximize fills the view (or its zone); a closed window can be opened again as it was; and the
    /// window lists (the control surface's Windows tab and the strip at the bottom of the canvas) show every plugin window
    /// on every desktop, with what it costs, and fly you to it.
    /// </summary>
    internal sealed partial class AppController
    {
        // ───────────────────────── Minimize, maximize, restore, title bar ─────────────────────────

        private void MinimizeWindow(HostedInstance inst)
        {
            if (inst.Minimized || inst.Scene == null) return;
            (inst.NormalW, inst.NormalH) = (inst.Width, inst.Height); // the content's size, to come back to
            inst.Minimized = true;
            SetFrameSize(inst, PluginChrome.IconTileWidth, PluginChrome.IconTileHeight);
            if (inst.Focused) { _plugins.SetFocus(inst, false); ButtonsLeaveKeyboard(); }
            _plugins.SetVisible(inst, false); // nothing to draw: it stops animating
            Log.Info($"Window minimized: {inst.Name}");
            WindowStateChanged(inst);
        }

        /// <summary>Back from minimized (to its size before), or from maximized (to its frame before).</summary>
        private void RestoreWindow(HostedInstance inst, bool focus = false)
        {
            if (inst.Scene == null) return;
            if (inst.Minimized)
            {
                inst.Minimized = false;
                SetFrameSize(inst, ClampSize(inst.NormalW), ClampSize(inst.NormalH) + inst.Top);
                Log.Info($"Window restored: {inst.Name}");
            }
            else if (inst.Maximized)
            {
                inst.Maximized = false;
                SetFrame(inst, inst.Restore);
                _plugins.SendResize(inst);
                Log.Info($"Window back to its size: {inst.Name}");
            }
            UpdatePluginVisibility();
            if (focus) BringWindowForward(inst);
            WindowStateChanged(inst);
        }

        /// <summary>Fills the view (a pinned window: the screen), or the zone it sits in; again: back to its frame before.</summary>
        private void ToggleMaximize(HostedInstance inst)
        {
            if (inst.Scene == null) return;
            if (inst.Maximized) { RestoreWindow(inst); return; }
            if (inst.Minimized) RestoreWindow(inst);
            var target = MaximizeTarget(inst);
            if (target == null) return;
            inst.Restore = FrameOf(inst);
            inst.Maximized = true;
            SetFrame(inst, target.Value);
            _plugins.SendResize(inst);
            BringWindowForward(inst);
            Log.Info($"Window maximized: {inst.Name}");
            WindowStateChanged(inst);
        }

        /// <summary>The zone a maximized window fills (the one its frame's top-left is in), or null.</summary>
        private Zone ZoneForMaximize(HostedInstance inst) =>
            inst.Pinned || inst.Item == null || inst.Scene != _scene ? null : _zones.ZoneAt(inst.Item.X + 1, inst.Item.Y + 1);

        private CanvasRect? MaximizeTarget(HostedInstance inst)
        {
            if (inst.Pinned) return new CanvasRect(0, 0, _camera.ViewWidth, _camera.ViewHeight);
            if (inst.Item == null) return null;
            if (ZoneForMaximize(inst) is Zone z && !z.Collapsed)
            {
                double top = string.IsNullOrEmpty(z.Name) ? 10 : 34; // below its name
                var b = z.Bounds;
                if (b.Width > 2 * PluginLimits.MinSize && b.Height > top + PluginLimits.MinSize + 10)
                    return new CanvasRect(b.X + 10, b.Y + top, b.Width - 20, b.Height - top - 10);
            }
            if (inst.Scene != _scene) return null; // a portal's desktop: no view of its own here
            double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
            return new CanvasRect(camX, camY, Math.Min(PluginLimits.MaxSize, _camera.ViewWidth), Math.Min(PluginLimits.MaxSize, _camera.ViewHeight));
        }

        /// <summary>Turns a window's permanent title bar on or off. The content stays where it is; the bar grows upwards.</summary>
        private void SetTitleBar(HostedInstance inst, bool on)
        {
            if (inst.Window != null || inst.ShowsTitleBar == on) return;
            double before = inst.Top;
            bool manifestDefault = inst.Manifest?.TitleBar ?? false;
            inst.TitleBarChoice = on == manifestDefault ? (bool?)null : on;
            if (!inst.Minimized)
            {
                double delta = inst.Top - before;
                var f = FrameOf(inst);
                SetFrame(inst, new CanvasRect(f.X, f.Y - delta, f.Width, f.Height + delta));
            }
            Log.Info($"Window {inst.Name}: title bar {(on ? "on" : "off")}");
            WindowStateChanged(inst);
        }

        /// <summary>
        /// Phase 39: nothing drawn around the window (or its frame back). A title bar it had goes away with the content
        /// staying put (and comes back above it); the plugin is told, so it can hide its own toolbars too.
        /// </summary>
        private void SetFrameless(HostedInstance inst, bool on)
        {
            if (inst.Window != null || inst.Frameless == on) return;
            double before = inst.Top;
            inst.Frameless = on;
            if (!inst.Minimized)
            {
                double delta = inst.Top - before;
                var f = FrameOf(inst);
                if (delta != 0) SetFrame(inst, new CanvasRect(f.X, f.Y - delta, f.Width, f.Height + delta));
            }
            _plugins.SendFrame(inst);
            Log.Info($"Window {inst.Name}: {(on ? "frameless" : "framed")}");
            WindowStateChanged(inst);
        }

        /// <summary>A double-click on a window's title bar (maximize or back) or on its icon (restore).</summary>
        private void WindowOpened(HostedInstance inst)
        {
            if (inst.Minimized) RestoreWindow(inst, focus: true);
            else ToggleMaximize(inst);
        }

        private (HostedInstance inst, long ticks) _lastBarPress;

        /// <summary>A pinned window's bar or icon pressed twice in quick succession: acted on as a double-click (true).</summary>
        private bool WindowDoubleClick(HostedInstance inst)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            bool twice = _lastBarPress.inst == inst && (now - _lastBarPress.ticks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < System.Windows.Forms.SystemInformation.DoubleClickTime;
            _lastBarPress = twice ? (null, 0) : (inst, now);
            if (twice) WindowOpened(inst);
            return twice;
        }

        private static CanvasRect FrameOf(HostedInstance inst) => inst.Pinned ? new CanvasRect(inst.PinX, inst.PinY, inst.PinW, inst.PinH) : inst.Item.Bounds;

        private void SetFrame(HostedInstance inst, CanvasRect f)
        {
            if (inst.Pinned)
            {
                (inst.PinX, inst.PinY, inst.PinW, inst.PinH) = (f.X, f.Y, f.Width, f.Height);
                ClampPinned(inst);
            }
            else if (inst.Item?.Owner is CanvasScene scene)
            {
                scene.MoveTo(inst.Item, f.X, f.Y);
                scene.Resize(inst.Item, f.Width, f.Height);
            }
        }

        /// <summary>A new frame size, its top-left staying put.</summary>
        private void SetFrameSize(HostedInstance inst, double w, double h)
        {
            var f = FrameOf(inst);
            SetFrame(inst, new CanvasRect(f.X, f.Y, w, h));
        }

        private void BringWindowForward(HostedInstance inst)
        {
            if (inst.Item?.Owner is CanvasScene scene) scene.BringToFront(inst.Item);
            else if (inst.Pinned && _pinnedPlugins.Remove(inst)) _pinnedPlugins.Add(inst);
            if (!inst.Minimized && inst.Live && inst.Window == null) FocusPlugin(inst);
        }

        private void WindowStateChanged(HostedInstance inst)
        {
            SavePluginInstances(inst.Scene);
            RefreshZoneMembership();
            OnPluginContentChanged(inst);
            Invalidate();
            WindowsChangedSoon();
        }

        // ───────────────────────── Closed windows come back ─────────────────────────

        /// <summary>A window closed this run: where it was and everything it was saved with, its state included.</summary>
        private sealed class ClosedWindow
        {
            public string Desktop, Name;
            public PluginRecord Record;
            public DateTime When;
        }

        private readonly List<ClosedWindow> _closed = new List<ClosedWindow>();
        public const int MaxClosedWindows = 10;

        private void RememberClosed(HostedInstance inst)
        {
            string desktop = DesktopPathOf(inst.Scene);
            if (desktop == null || inst.Item == null && !inst.Pinned) return;
            var rec = RecordOf(inst);
            _closed.RemoveAll(c => c.Record.Id == rec.Id);
            _closed.Insert(0, new ClosedWindow { Desktop = desktop, Name = inst.Caption, Record = rec, When = DateTime.Now });
            if (_closed.Count > MaxClosedWindows) _closed.RemoveAt(_closed.Count - 1);
            if (_settings.NoticeWhenWindowClosed) // Phase 42: optional
                Notices.Post($"Closed {inst.Name}. To open it again as it was: the control panel's Windows tab.");
        }

        /// <summary>Opens a closed window again, on its own desktop, where it was, with its state.</summary>
        private void ReopenWindow(int index)
        {
            if (index < 0 || index >= _closed.Count) return;
            var c = _closed[index];
            if (!NavigationModel.Same(c.Desktop, _currentFolder))
            {
                if (!DesktopExists(c.Desktop)) { Notices.Post($"{c.Name}: its desktop isn't there any more."); _closed.RemoveAt(index); WindowsChangedSoon(); return; }
                GoToView(c.Desktop, new CanvasRect(c.Record.X, c.Record.Y, c.Record.Width, c.Record.Height));
                if (!NavigationModel.Same(c.Desktop, _currentFolder)) return; // still on its way (mid-transition): try again then
            }
            _closed.RemoveAt(index);
            _source?.PluginsChanged(_source.SavedPlugins.Where(r => r.Id != c.Record.Id).Concat(new[] { c.Record }).ToList());
            int before = _plugins.Instances.Count;
            LoadPluginInstances(_source, _scene, live: true, mainDesktop: true, only: c.Record.Id);
            var inst = _plugins.Instances.Skip(before).FirstOrDefault();
            if (inst == null) return;
            Log.Info($"Window reopened: {inst.Name}");
            SavePluginInstances(_scene);
            RefreshZoneMembership();
            ShowWindowHere(inst);
        }

        // ───────────────────────── Flying to a window ─────────────────────────

        /// <summary>A window on the desktop shown here: opened if minimized, brought into view (a glide), given the keyboard.</summary>
        private void ShowWindowHere(HostedInstance inst)
        {
            if (inst.Minimized) RestoreWindow(inst);
            if (!inst.Pinned && inst.Item != null && inst.Scene == _scene)
            {
                var b = inst.Item.Bounds;
                var view = _camera.ViewRect;
                bool inView = b.X >= view.X && b.Y >= view.Y && b.Right <= view.Right && b.Bottom <= view.Bottom;
                if (!inView)
                {
                    // Its top-left corner in view if it's bigger than the view, else centred.
                    double x = b.Width > view.Width ? b.X - 24 : b.X + b.Width / 2 - view.Width / 2;
                    double y = b.Height > view.Height ? b.Y - 24 : b.Y + b.Height / 2 - view.Height / 2;
                    PanTo(x, y, animate: true);
                }
            }
            BringWindowForward(inst);
            Invalidate();
            WindowsChangedSoon();
        }

        /// <summary>A window from a window list, by key ("desktop|id"): on any desktop, open or not.</summary>
        private void ShowWindow(string key)
        {
            var (desktop, id) = SplitKey(key);
            if (desktop == null) return;
            // Shown on a monitor (its desktop, or pinned there): that view.
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v })
            {
                if (!NavigationModel.Same(view.CurrentFolder, desktop)) continue;
                var inst = _plugins?.Instances.FirstOrDefault(i => i.SavedId == id && (i.Scene == view.Scene || view.PinnedPlugins.Contains(i)));
                if (inst == null) continue;
                if (_views.Count > 1) FocusView(view);
                WithView(view, () => ShowWindowHere(inst));
                return;
            }
            // Another desktop: go there, looking at the window.
            var entry = _windowIndex.TryGetValue(desktop, out var list) ? list.FirstOrDefault(w => w.Id == id) : null;
            if (entry == null || !DesktopExists(desktop)) { Notices.Post("That window isn't there any more."); ForgetWindow(desktop, id); return; }
            GoToView(desktop, entry.Pinned ? _camera.ViewRect : new CanvasRect(entry.X, entry.Y, entry.Width, entry.Height));
            var arrived = _plugins?.Instances.FirstOrDefault(i => i.SavedId == id && i.Scene == _scene);
            if (arrived != null) ShowWindowHere(arrived);
        }

        private void MinimizeWindowByKey(string key)
        {
            var inst = LoadedWindow(key);
            if (inst == null) return;
            if (inst.Minimized) ShowWindow(key); else InViewOf(inst, () => MinimizeWindow(inst));
        }

        /// <summary>Phase 39: the Windows tab's frame button.</summary>
        private void ToggleFramelessByKey(string key)
        {
            var inst = LoadedWindow(key);
            if (inst != null) InViewOf(inst, () => SetFrameless(inst, !inst.Frameless));
        }

        private void CloseWindowByKey(string key)
        {
            var inst = LoadedWindow(key);
            if (inst != null) { InViewOf(inst, () => ClosePluginInstance(inst)); return; }
            // On a desktop not open now: taken out of its layout file through a short visit would be surprising; say so.
            Notices.Post("Open that window's desktop to close it (it's not shown now).");
        }

        private HostedInstance LoadedWindow(string key)
        {
            var (desktop, id) = SplitKey(key);
            if (desktop == null || _plugins == null) return null;
            return _plugins.Instances.FirstOrDefault(i => i.SavedId == id && i.Window == null && NavigationModel.Same(DesktopPathOf(i.Scene), desktop)
                                                          && _views.Any(v => v.Scene == i.Scene || v.PinnedPlugins.Contains(i)));
        }

        private static string KeyOf(string desktop, string id) => desktop + "|" + id;
        private static (string desktop, string id) SplitKey(string key)
        {
            int bar = key?.LastIndexOf('|') ?? -1;
            return bar <= 0 ? (null, null) : (key.Substring(0, bar), key.Substring(bar + 1));
        }

        /// <summary>The desktop (path) a scene belongs to: a monitor's, a portal's or a preview's; null if none.</summary>
        private string DesktopPathOf(CanvasScene scene)
        {
            if (scene == null) return null;
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v })
            {
                if (view.Scene == scene) return view.CurrentFolder;
                if (view.Portals.FirstOrDefault(p => p.Scene == scene) is Portals.Portal portal) return portal.Target;
                if (view.Preview?.Scene == scene) return view.Preview.Target;
            }
            return null;
        }

        private string DesktopPathOf(FolderCanvasSource source)
        {
            if (source == null) return null;
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v })
            {
                if (view.Source == source) return view.CurrentFolder;
                if (view.Portals.FirstOrDefault(p => p.Source == source) is Portals.Portal portal) return portal.Target;
                if (view.Preview?.Source == source) return view.Preview.Target;
            }
            return null;
        }

        // ───────────────────────── The window index: every desktop's windows ─────────────────────────

        /// <summary>One window as the lists know it while its desktop isn't open (from its layout, last time it was).</summary>
        [DataContract]
        internal sealed class IndexedWindow
        {
            [DataMember(Order = 0)] public string Id;
            [DataMember(Order = 1)] public string PluginId;
            [DataMember(Order = 2, EmitDefaultValue = false)] public string Title;
            [DataMember(Order = 3, EmitDefaultValue = false)] public bool Minimized;
            [DataMember(Order = 4, EmitDefaultValue = false)] public bool Pinned;
            [DataMember(Order = 5)] public double X;
            [DataMember(Order = 6)] public double Y;
            [DataMember(Order = 7)] public double Width;
            [DataMember(Order = 8)] public double Height;
        }

        [DataContract]
        internal sealed class WindowIndexFile
        {
            [DataMember(Order = 0)] public Dictionary<string, List<IndexedWindow>> Desktops = new Dictionary<string, List<IndexedWindow>>();
        }

        private Dictionary<string, List<IndexedWindow>> _windowIndex = new Dictionary<string, List<IndexedWindow>>(StringComparer.OrdinalIgnoreCase);
        private System.Windows.Threading.DispatcherTimer _windowIndexSave;

        /// <summary>This computer's list of every desktop's windows (it learns a desktop's when it's opened or changed).</summary>
        internal static string WindowIndexPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "windows.json");

        private void LoadWindowIndex()
        {
            try
            {
                if (!File.Exists(WindowIndexPath)) return;
                WindowIndexFile file;
                using (var stream = JsonFiles.OpenRead(WindowIndexPath))
                    file = (WindowIndexFile)new DataContractJsonSerializer(typeof(WindowIndexFile), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true }).ReadObject(stream);
                _windowIndex = new Dictionary<string, List<IndexedWindow>>(file?.Desktops ?? new Dictionary<string, List<IndexedWindow>>(), StringComparer.OrdinalIgnoreCase);
                foreach (var key in _windowIndex.Keys.ToList()) _windowIndex[key] = (_windowIndex[key] ?? new List<IndexedWindow>()).Where(w => w?.Id != null && w.PluginId != null).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException)
            {
                Log.Info("Window list unreadable (it fills again as desktops are opened): " + ex.Message);
            }
        }

        /// <summary>A desktop's windows were saved: the index follows (and is written a little later).</summary>
        private void RememberWindows(FolderCanvasSource source, IEnumerable<PluginRecord> records)
        {
            string desktop = DesktopPathOf(source);
            if (desktop == null) return;
            var list = records.Where(r => r?.Id != null && r.PluginId != null).Select(r => new IndexedWindow
            {
                Id = r.Id, PluginId = r.PluginId, Title = r.Title, Minimized = r.Minimized, Pinned = r.Pinned,
                X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
            }).ToList();
            if (list.Count == 0) { if (!_windowIndex.Remove(desktop)) return; }
            else _windowIndex[desktop] = list;
            SaveWindowIndexSoon();
            WindowsChangedSoon();
        }

        /// <summary>A desktop was opened: its windows as saved.</summary>
        private void RememberWindows(FolderCanvasSource source) => RememberWindows(source, source?.SavedPlugins ?? new List<PluginRecord>());

        private void ForgetWindow(string desktop, string id)
        {
            if (desktop == null || !_windowIndex.TryGetValue(desktop, out var list) || list.RemoveAll(w => w.Id == id) == 0) return;
            if (list.Count == 0) _windowIndex.Remove(desktop);
            SaveWindowIndexSoon();
            WindowsChangedSoon();
        }

        private void SaveWindowIndexSoon()
        {
            if (_windowIndexSave == null)
                _windowIndexSave = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(3), System.Windows.Threading.DispatcherPriority.Background,
                    (s, e) => { _windowIndexSave.Stop(); SaveWindowIndex(); }, _dispatcher);
            _windowIndexSave.Stop();
            _windowIndexSave.Start();
        }

        private void SaveWindowIndex()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(WindowIndexPath));
                using (var ms = new MemoryStream())
                {
                    new DataContractJsonSerializer(typeof(WindowIndexFile), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true })
                        .WriteObject(ms, new WindowIndexFile { Desktops = new Dictionary<string, List<IndexedWindow>>(_windowIndex) });
                    JsonFiles.WriteAtomically(WindowIndexPath, ms.ToArray());
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Info("Window list not saved: " + ex.Message); }
        }

        // ───────────────────────── The window lists ─────────────────────────

        private readonly Dictionary<PluginProcess, (DateTime wall, TimeSpan cpu, double percent)> _cpu = new Dictionary<PluginProcess, (DateTime, TimeSpan, double)>();

        /// <summary>A plugin program's share of the computer's CPU since it was last asked (at most every 1.5 s), or null.</summary>
        private double? CpuPercent(PluginProcess process)
        {
            if (process == null || !(process.CpuTime is TimeSpan cpu)) return null;
            var now = DateTime.UtcNow;
            if (!_cpu.TryGetValue(process, out var last)) { _cpu[process] = (now, cpu, double.NaN); return null; }
            if ((now - last.wall).TotalSeconds < 1.5) return double.IsNaN(last.percent) ? (double?)null : last.percent;
            double pct = Math.Max(0, (cpu - last.cpu).TotalMilliseconds / (now - last.wall).TotalMilliseconds * 100 / Environment.ProcessorCount);
            _cpu[process] = (now, cpu, pct);
            foreach (var gone in _cpu.Keys.Where(p => p.State != PluginState.Running && p != process).ToList()) _cpu.Remove(gone);
            return pct;
        }

        /// <summary>Every plugin window: those on desktops shown now (live), then the others from the index, then closed ones.</summary>
        private List<WindowInfo> WindowList()
        {
            var list = new List<WindowInfo>();
            if (_plugins == null) return list;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var shown = _views.Count > 0 ? _views.ToArray() : new[] { _v };
            foreach (var view in shown)
            {
                if (view.CurrentFolder == null) continue;
                foreach (var inst in _plugins.Instances.Where(i => i.Window == null && (i.Scene == view.Scene || view.PinnedPlugins.Contains(i))))
                {
                    string key = KeyOf(view.CurrentFolder, inst.SavedId);
                    if (!seen.Add(key)) continue;
                    int shared = inst.Process == null ? 1 : _plugins.Instances.Count(i => i.Process == inst.Process);
                    list.Add(new WindowInfo
                    {
                        Key = key, Name = inst.Name, Title = inst.Title, Desktop = view.CurrentFolder, DesktopLabel = _nav?.Label(view.CurrentFolder) ?? view.CurrentFolder,
                        Shown = true, Minimized = inst.Minimized, Maximized = inst.Maximized, Pinned = inst.Pinned, Focused = inst.Focused && inst.Live, Frameless = inst.Frameless,
                        Running = inst.IsRunning, Stopped = inst.HasCrashed || _plugins.IsBlocked(inst), Remote = inst.Manifest?.Remote != null,
                        Cpu = CpuPercent(inst.Process), SharedBy = shared, IconPath = inst.Manifest?.IconPath, Monitor = _views.Count > 1 ? view.Label : null,
                    });
                }
            }
            foreach (var kv in _windowIndex.OrderBy(kv => _nav?.Label(kv.Key) ?? kv.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                foreach (var w in kv.Value)
                {
                    string key = KeyOf(kv.Key, w.Id);
                    if (seen.Contains(key) || shown.Any(v => NavigationModel.Same(v.CurrentFolder, kv.Key))) continue; // shown: listed above as it is now
                    seen.Add(key);
                    var m = _plugins.Find(PluginIdentity.Current(w.PluginId));
                    list.Add(new WindowInfo
                    {
                        Key = key, Name = m?.Name ?? w.PluginId, Title = w.Title, Desktop = kv.Key, DesktopLabel = _nav?.Label(kv.Key) ?? kv.Key,
                        Minimized = w.Minimized, Pinned = w.Pinned, IconPath = m?.IconPath, Remote = RemoteHub.AddressOf(w.PluginId) != null,
                    });
                }
            }
            for (int i = 0; i < _closed.Count; i++)
            {
                var c = _closed[i];
                var m = _plugins.Find(PluginIdentity.Current(c.Record.PluginId));
                list.Add(new WindowInfo { Key = "closed:" + i, Name = c.Name, Desktop = c.Desktop, DesktopLabel = _nav?.Label(c.Desktop) ?? c.Desktop, Closed = true, ClosedIndex = i, IconPath = m?.IconPath, ClosedAt = c.When });
            }
            return list;
        }

        private System.Windows.Threading.DispatcherTimer _windowsChanged;

        /// <summary>The window lists catch up a moment later (many changes in a row make one update).</summary>
        private void WindowsChangedSoon()
        {
            if (_windowsChanged == null)
                _windowsChanged = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(150), System.Windows.Threading.DispatcherPriority.Background,
                    (s, e) => { _windowsChanged.Stop(); WindowsChanged?.Invoke(); StripContentChanged(); SyncTaskbarButtons(); }, _dispatcher);
            if (!_windowsChanged.IsEnabled) _windowsChanged.Start();
        }

        // ISurfaceHost (the Windows tab)
        public event Action WindowsChanged;
        IReadOnlyList<WindowInfo> ISurfaceHost.Windows => WindowList();
        void ISurfaceHost.ShowWindow(string key) => ShowWindow(key);
        void ISurfaceHost.MinimizeWindow(string key) => MinimizeWindowByKey(key);
        void ISurfaceHost.CloseWindow(string key) => CloseWindowByKey(key);
        void ISurfaceHost.ToggleFrameless(string key) => ToggleFramelessByKey(key);
        void ISurfaceHost.ReopenWindow(int index) => ReopenWindow(index);
    }
}
