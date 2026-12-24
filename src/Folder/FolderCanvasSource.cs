using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Folder
{
    /// <summary>
    /// Keeps a <see cref="CanvasScene"/> in sync with one real folder (Phase 2 draft, docs/phase2-draft-spec.md §2A):
    /// enumerates entries, restores saved positions from the folder's layout file, auto-places new items, follows
    /// create/delete/rename through a FileSystemWatcher plus a periodic reconcile (watchers can drop events, design doc §3),
    /// and saves layout changes with a short debounce.
    ///
    /// Never modifies the folder's contents. Its only write is the layout file.
    /// All public members are UI-thread only; watcher events are marshaled through the dispatcher.
    /// </summary>
    internal class FolderCanvasSource : IDisposable
    {
        private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan ReconcileDelay = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan PeriodicReconcile = TimeSpan.FromSeconds(30);

        // Auto-placement grid: one small icon + label per slot.
        private const double SlotWidth = 180, SlotHeight = 32;

        protected readonly CanvasScene _scene;
        protected readonly Dispatcher _dispatcher;
        protected readonly Dictionary<string, CanvasItem> _items = new Dictionary<string, CanvasItem>(StringComparer.OrdinalIgnoreCase);
        protected readonly Dictionary<string, ItemRecord> _records = new Dictionary<string, ItemRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly DispatcherTimer _saveTimer, _reconcileSoon, _reconcilePeriodic;
        private FileSystemWatcher _watcher;
        protected FolderLayout _layout;
        private bool _dirty;
        private bool _hasLayoutFile;  // a saved layout exists (in the folder or the fallback store)
        private bool _changedHere, _userDirty;
        /// <summary>
        /// The user moved something or edited zones in this folder (ever; setting it also marks what's unsaved as the user's).
        /// What isn't the user's (a spot found for a new file, a deleted file's record) follows from the folder's contents:
        /// it's saved too, but never over another computer's version of the layout.
        /// </summary>
        private bool _userChanged { get => _changedHere; set { _changedHere = value; _userDirty |= value; } }
        private readonly bool _onNetwork; // the folder is on a share: the regular re-reads happen off the UI thread
        private bool _listing;

        // Phase 32 (docs/phase32-data-safety-decisions.md): the layout file is the user's, and may be changed by another
        // computer through a sync tool.
        private bool _layoutUnreadable;                    // it was there but couldn't be opened: nothing is saved over it
        private (DateTime written, long length)? _stamp;   // the file as this source last read or wrote it

        /// <summary>
        /// Raised (UI thread) when the layout file isn't the one this source holds any more: another computer's version
        /// arrived, or a file that couldn't be opened now can. The owner reopens the desktop to show it; it's raised again
        /// at each check (every 30 s, and when the file changes) until that happens. Not raised while there are unsaved
        /// changes here: the next save then keeps the other version aside (".conflict-…") and writes this one.
        /// </summary>
        public event Action LayoutChangedOutside;

        /// <summary>Changes the user made here that aren't in the file yet.</summary>
        public bool HasUnsavedChanges => _dirty && _userDirty;

        /// <summary>The real folder shown, or null for a virtual desktop (Phase 7), which has no folder of its own.</summary>
        public string Folder { get; }

        /// <summary>What navigation calls this desktop: the folder's path, or a virtual desktop's "vd:" path.</summary>
        public string DesktopId { get; }

        /// <summary>
        /// The virtual desktops living in a folder (Phase 7 decision A1), shown there as icons: (their "vd:" path, name).
        /// Set once by the app; every folder source (main desktop, portals, preview) asks it.
        /// </summary>
        public static Func<string, IEnumerable<(string path, string name)>> VirtualChildrenOf = _ => Enumerable.Empty<(string, string)>();

        /// <summary>
        /// 0.5: the folder whose entries are shown with this one's, or null. Windows' desktop is two folders: the user's own
        /// and the Public Desktop, where installers put the shortcuts every user of the computer gets. Set by the app.
        /// </summary>
        public static Func<string, string> PublicFolderFor = _ => null;

        public string PublicFolder => Folder == null ? null : PublicFolderFor(Folder);

        /// <summary>An entry of the Public Desktop is "public:NAME" in the layout (no file's name has a colon): the user's own
        /// folder may hold one with the same name, and both are shown, as on Windows' desktop.</summary>
        internal const string PublicPrefix = "public:";
        internal static bool IsPublicKey(string key) => key != null && key.StartsWith(PublicPrefix, StringComparison.OrdinalIgnoreCase);

        private volatile Dictionary<string, string> _publicEntries = new Dictionary<string, string>(); // as last listed
        private FileSystemWatcher _publicWatcher;
        private string _publicWatched;

        /// <summary>Raised (UI thread) when items were added/removed/relabeled, so the owner can redraw.</summary>
        public event Action SceneChanged;

        /// <summary>Where this computer last looked (#47), or the layout's own view for a desktop it hasn't shown yet.</summary>
        public double? SavedCameraX => _view?.CameraX ?? _layout?.CameraX;
        public double? SavedCameraY => _view?.CameraY ?? _layout?.CameraY;

        /// <summary>#47: this computer's view of the desktop, kept out of the (possibly synced) layout.</summary>
        private FolderView _view;
        private DispatcherTimer _viewSaveTimer;
        private bool _viewDirty;

        public FolderCanvasSource(string folder, CanvasScene scene, Dispatcher dispatcher)
            : this(Path.GetFullPath(folder), Path.GetFullPath(folder), scene, dispatcher) { }

        protected FolderCanvasSource(string desktopId, string folder, CanvasScene scene, Dispatcher dispatcher)
        {
            DesktopId = desktopId;
            Folder = folder;
            _scene = scene;
            _dispatcher = dispatcher;
            PlacementArea = () => new CanvasRect(_scene.Width / 2 - 800, _scene.Height / 2 - 450, 1600, 900);
            _saveTimer = OneShot(SaveDelay, SaveNow);
            _viewSaveTimer = OneShot(SaveDelay, SaveViewNow);
            _reconcileSoon = OneShot(ReconcileDelay, () => ReconcileFromTimer(andLayout: false));
            _reconcilePeriodic = new DispatcherTimer(PeriodicReconcile, DispatcherPriority.Background, (s, e) => ReconcileFromTimer(andLayout: true), dispatcher);
            _onNetwork = NetworkPaths.IsNetwork(folder);
        }

        /// <summary>Reads the folder's layout file (saved camera + positions). Call before <see cref="Start"/> to position the camera first.</summary>
        public void LoadLayout()
        {
            if (_layout != null) return;
            _layout = ReadLayout(out _hasLayoutFile);
            _view = ReadView();
            _layout.Items = _layout.Items ?? new List<ItemRecord>();
            int version = _layout.Version;
            _stamp = LayoutStamp();
            if (_layout.Reshape(CanvasShape.Default) && _hasLayoutFile && !_layoutUnreadable) // (never a save over a file that couldn't be read)
            {
                // Saved right away: from now on this desktop keeps its shape, whatever monitors come and go (#8).
                Log.Info($"Canvas of {DesktopId}: {_layout.CanvasWidth:0} x {_layout.CanvasHeight:0}{(version < 2 ? " (was the 20,000 square)" : "")}");
                ScheduleSave();
            }
            _scene.SetSize(_layout.CanvasWidth, _layout.CanvasHeight);
            foreach (var rec in _layout.Items.Where(r => r != null && !string.IsNullOrEmpty(r.Name)))
                _records[rec.Name] = rec;
        }

        /// <summary>This desktop's canvas size (#8). Valid after <see cref="LoadLayout"/>.</summary>
        public double CanvasWidth => _scene.Width;
        public double CanvasHeight => _scene.Height;

        /// <summary>Loads the folder and starts watching it. Safe to call again (an adopted, already running source).</summary>
        public void Start()
        {
            if (_started) return;
            _started = true;
            LoadLayout();
            Reconcile();
            LoadNotes(); // #70
            LoadLaunchers(); // Phase 37
            Log.Info($"Desktop canvas: {DesktopId} ({_items.Count} item(s))");
            StartWatching();
            _reconcilePeriodic.Start();
        }

        private bool _started;

        protected bool IsDisposed { get; private set; }

        // ───────────────────────── What differs between a folder and a virtual desktop ─────────────────────────

        protected virtual FolderLayout ReadLayout(out bool exists)
        {
            var layout = FolderLayoutStore.Load(Folder, out var result);
            exists = result != FolderLayoutStore.LoadResult.Missing;
            _layoutUnreadable = result == FolderLayoutStore.LoadResult.Unreadable;
            return layout;
        }

        /// <summary>The layout file as it is on disk now (when written, how long), or null: none, or not a file (a virtual desktop).</summary>
        protected virtual (DateTime written, long length)? LayoutStamp() =>
            FolderLayoutStore.CurrentPathFor(Folder) is string path ? JsonFiles.Stamp(path) : null;

        protected virtual void WriteLayout(FolderLayout layout) => FolderLayoutStore.Save(Folder, layout);

        /// <summary>Phase 40 (#73): the layout as it's stored now (before a save changes it), or null if there's none.</summary>
        protected virtual byte[] StoredLayoutBytes() => FolderLayoutStore.BytesOnDisk(Folder);

        /// <summary>Phase 40 (#73): puts a layout from the history in place of the stored one (the desktop is reopened after).</summary>
        protected virtual void ReplaceStoredLayout(byte[] json) => FolderLayoutStore.SaveBytes(Folder, json);

        /// <summary>#73: how many days of layout history to keep (settings.json, LayoutHistoryDays; 0: none).</summary>
        public static int HistoryDays; // set from the settings at start (0 until then: tests keep no history unless they ask)

        /// <summary>#73: restores a copy from the layout history: saves what's unsaved, keeps the current layout (so this can be
        /// undone), and writes the copy in its place. The caller reopens the desktop. False if the copy can't be read.</summary>
        public bool RestoreLayout(string copyPath, out string error)
        {
            error = null;
            byte[] json;
            try { json = JsonFiles.ReadAllBytes(copyPath); FolderLayoutStore.Parse(json); }
            catch (Exception ex) { error = ex.Message; return false; }
            SaveNow();
            LayoutHistory.KeepBeforeRestore(DesktopId, StoredLayoutBytes(), DateTime.Now);
            ReplaceStoredLayout(json);
            _hasLayoutFile = true;
            Log.Info($"Layout of {DesktopId} restored from {copyPath}");
            return true;
        }

        /// <summary>
        /// #47: this computer's view, in the folder next to its layout (a synced folder carries each computer's own file),
        /// or in this computer's store when the layout lives there too (the folder can't hold files).
        /// </summary>
        protected virtual FolderView ReadView() =>
            FolderViewStore.Load(FolderViewStore.InFolderPath(Folder)) ?? FolderViewStore.Load(FolderViewStore.LocalPath(DesktopId));

        /// <summary>#88: this computer's own store (no file in the folder).</summary>
        protected void WriteViewLocally(FolderView view)
        {
            try { Directory.CreateDirectory(FolderViewStore.LocalDirectory); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return; }
            FolderViewStore.Save(FolderViewStore.LocalPath(DesktopId), view, hiddenDirectory: false);
        }

        protected virtual void WriteView(FolderView view)
        {
            bool layoutInFolder = !File.Exists(FolderLayoutStore.FallbackPathFor(Folder));
            if (layoutInFolder && FolderViewStore.Save(FolderViewStore.InFolderPath(Folder), view, hiddenDirectory: true)) return;
            Directory.CreateDirectory(FolderViewStore.LocalDirectory);
            FolderViewStore.Save(FolderViewStore.LocalPath(DesktopId), view, hiddenDirectory: false);
        }

        /// <summary>
        /// What should be on the canvas now: key (the layout's name for it) → full path. Throws if it can't be listed right
        /// now; the canvas then keeps what it has. A folder: its visible entries, plus the virtual desktops living in it.
        /// </summary>
        /// <summary>#84 (Phase 33): show files and folders whose names start with a dot (settings.json "ShowDotFiles"; off by default).</summary>
        public static bool ShowDotFiles;

        protected virtual Dictionary<string, string> Enumerate() => WithVirtualChildren(ListFolder());

        private Dictionary<string, string> WithVirtualChildren(Dictionary<string, string> present)
        {
            foreach (var (vpath, _) in VirtualChildrenOf(Folder)) present[vpath] = vpath;
            return present;
        }

        /// <summary>The folder's visible entries. Any thread.</summary>
        private Dictionary<string, string> ListFolder()
        {
            var present = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ListInto(present, Folder, "");
            if (PublicFolder is string shared)
            {
                // Out of reach for a moment: what was there last stays, rather than losing the icons (or the whole desktop).
                try { var found = new Dictionary<string, string>(); if (Directory.Exists(shared)) ListInto(found, shared, PublicPrefix); _publicEntries = found; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Info("The Public Desktop couldn't be read: " + ex.Message); }
                foreach (var kv in _publicEntries) present[kv.Key] = kv.Value;
            }
            return present;
        }

        private static void ListInto(Dictionary<string, string> present, string folder, string prefix)
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                // Hidden/system entries are hidden on Explorer's desktop by default (desktop.ini, our own layout file, ...).
                if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                if (IsOwnFile(entry.Name)) continue; // #49: also when a sync tool didn't carry the hidden attribute across
                if (!ShowDotFiles && entry.Name.StartsWith(".", StringComparison.Ordinal)) continue; // #84: .chatindex.json and the like (settings.json "ShowDotFiles")
                present[prefix + entry.Name] = entry.FullName;
            }
        }

        /// <summary>Watches the Public Desktop while its entries are shown (called with every reconcile: the setting may have changed).</summary>
        private void WatchPublicFolder()
        {
            string wanted = _started && !IsDisposed && PublicFolder is string p && Directory.Exists(p) ? p : null;
            if (wanted == _publicWatched && (wanted == null || _publicWatcher != null)) return;
            _publicWatcher?.Dispose();
            _publicWatcher = wanted == null ? null : Watch(wanted, PublicPrefix);
            _publicWatched = wanted;
        }

        /// <summary>A new canvas item for an entry (its kind, folder flag; the label comes from <see cref="LabelFor"/>).</summary>
        protected virtual CanvasItem MakeItem(string key, string path)
        {
            if (Virtual.VirtualPaths.IsVirtual(path))
                return new CanvasItem { Kind = CanvasItemKind.VirtualDesktop, Name = key, Path = path, ColorArgb = 0xFF4A6FB5 };
            return new CanvasItem
            {
                Kind = CanvasItemKind.File,
                IsFolder = Directory.Exists(path),
                Name = key,
                Path = path,
                ColorArgb = 0xFF5A6270, // neutral square until the real icon arrives
            };
        }

        protected virtual string LabelFor(string key, string path) =>
            Virtual.VirtualPaths.IsVirtual(path) ? VirtualChildrenOf(Folder).Where(v => string.Equals(v.path, path, StringComparison.OrdinalIgnoreCase)).Select(v => v.name).FirstOrDefault() ?? "Virtual desktop"
            : DefaultLabel(Path.GetFileName(path.TrimEnd('\\')));

        /// <summary>Where a new entry with no saved position goes.</summary>
        protected virtual (double x, double y) PlaceNew(string key, string path) => FindFreeSlot();

        /// <summary>After a reconcile: refresh per-item state on everything present (labels that changed, flags). True if anything changed.</summary>
        protected virtual bool AfterReconcile()
        {
            bool changed = false;
            foreach (var item in _items.Values.Where(i => i.Kind == CanvasItemKind.VirtualDesktop))
            {
                string label = LabelFor(item.Name, item.Path);
                if (label != item.Label) { _scene.SetLabel(item, label); changed = true; } // a renamed virtual desktop
            }
            return changed;
        }

        protected virtual void StartWatching()
        {
            // Not every folder can be watched (some network and virtual-machine shares can't): the re-check every 30 s then
            // keeps it up to date by itself. On a share, setting a watch can block for long: off the UI thread.
            if (!_onNetwork) { _watcher = Watch(Folder, ""); return; }
            System.Threading.Tasks.Task.Run(() =>
            {
                var watcher = Watch(Folder, "");
                if (watcher == null) return;
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || _watcher != null) watcher.Dispose();
                    else _watcher = watcher;
                }));
            });
        }

        /// <param name="prefix">What its entries' keys start with ("" for this desktop's own folder).</param>
        private FileSystemWatcher Watch(string folder, string prefix)
        {
            FileSystemWatcher w = null;
            try
            {
                w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes,
                    InternalBufferSize = 64 * 1024,
                };
                w.Created += (s, e) => OnWatcherEvent(e.Name);
                w.Deleted += (s, e) => OnWatcherEvent(e.Name);
                w.Changed += (s, e) => OnWatcherEvent(e.Name); // attribute changes (hidden on/off)
                w.Renamed += (s, e) => _dispatcher.BeginInvoke(new Action(() => { if (!IsDisposed) OnRenamed(prefix + e.OldName, prefix + e.Name); }));
                w.Error += (s, e) =>
                {
                    Log.Info("Folder watcher error: " + e.GetException().Message);
                    OnWatcherEvent(null);
                    // Too many changes at once: it goes on. Anything else (the drive or the network went away) ended it.
                    if (!(e.GetException() is InternalBufferOverflowException)) _dispatcher.BeginInvoke(new Action(() => { if (IsDisposed) return; if (prefix.Length == 0) StopWatching(); else { _publicWatcher?.Dispose(); _publicWatcher = null; } }));
                };
                w.EnableRaisingEvents = true;
                return w;
            }
            catch (Exception ex) // whatever the file system throws; the desktop opens all the same
            {
                Log.Info($"{folder} can't be watched ({ex.Message}); it's looked at every 30 seconds");
                w?.Dispose();
                return null;
            }
        }

        protected virtual void StopWatching()
        {
            if (_watcher != null) { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); _watcher = null; }
        }

        /// <summary>Re-reads the desktop soon (a watched folder changed; a member or rule was edited).</summary>
        public void ReconcileSoon() => _dispatcher.BeginInvoke(new Action(() => { _reconcileSoon.Stop(); _reconcileSoon.Start(); }));

        // ───────────────────────── Layout edits (from interaction) ─────────────────────────

        /// <summary>Call after the user moved an item; records its new position for saving.</summary>
        public void ItemMoved(CanvasItem item)
        {
            _userChanged = true;
            if (item.Kind == CanvasItemKind.Note && item.Payload is NoteRecord moved) { moved.X = item.X; moved.Y = item.Y; ScheduleSave(); return; } // #70
            if (item.Kind == CanvasItemKind.Launcher && item.Payload is LauncherRecord launcher) { launcher.X = item.X; launcher.Y = item.Y; ScheduleSave(); return; } // Phase 37
            if (item.Kind == CanvasItemKind.Plugin || item.Name == null) return;
            var rec = RecordFor(item.Name);
            rec.X = item.X;
            rec.Y = item.Y;
            ScheduleSave();
        }

        /// <summary>Backlog #38: an icon's size changed (null = back to the default small size).</summary>
        public void ItemResized(CanvasItem item, double? size)
        {
            _userChanged = true;
            if (item.Kind == CanvasItemKind.Plugin || item.Name == null) return;
            var rec = RecordFor(item.Name);
            rec.X = item.X; rec.Y = item.Y;
            rec.Size = size;
            ScheduleSave();
        }

        /// <summary>Backlog #38: an icon's own picture (a file name in the icon store), or null for its usual icon.</summary>
        public void ItemIconChanged(CanvasItem item, string icon)
        {
            _userChanged = true;
            if (item.Kind == CanvasItemKind.Plugin || item.Name == null) return;
            var rec = RecordFor(item.Name);
            rec.X = item.X; rec.Y = item.Y;
            rec.Icon = icon;
            item.CustomIcon = icon;
            ScheduleSave();
        }

        public bool SnapToGrid
        {
            get => _layout?.SnapToGrid == true;
            set { if (_layout == null || _layout.SnapToGrid == value) return; _layout.SnapToGrid = value; _userChanged = true; ScheduleSave(); }
        }

        /// <summary>#89 (Phase 35): the grid icons snap to (see <see cref="Canvas.IconGrid.Steps"/>): 0 = icon slots.</summary>
        public double SnapStep
        {
            get => _layout?.SnapStep is double s && s >= 4 && s <= 512 ? s : 0; // a hand-edited value out of range: icon slots
            set { if (_layout == null || _layout.SnapStep == value) return; _layout.SnapStep = value; _userChanged = true; ScheduleSave(); }
        }

        /// <summary>Phase 11: this desktop's pan mode (a copy; set it to change and save it).</summary>
        public PanPolicy Pan
        {
            get
            {
                if (_layout == null || !Enum.TryParse(_layout.PanAxis, out PanAxis axis) || !Enum.IsDefined(typeof(PanAxis), axis) || axis == PanAxis.Free)
                    return PanPolicy.Free;
                double fraction = double.IsNaN(_layout.PageFraction) ? 0 : Math.Max(0, Math.Min(2, _layout.PageFraction));
                return new PanPolicy { Axis = axis, PageFraction = fraction, OriginX = Finite(_layout.PageOriginX), OriginY = Finite(_layout.PageOriginY) };
            }
            set
            {
                if (_layout == null) return;
                var p = value ?? PanPolicy.Free;
                _layout.PanAxis = p.Axis == PanAxis.Free ? null : p.Axis.ToString();
                _layout.PageFraction = p.Axis == PanAxis.Free ? 0 : p.PageFraction;
                _layout.PageOriginX = p.Paged ? p.OriginX : 0;
                _layout.PageOriginY = p.Paged ? p.OriginY : 0;
                _userChanged = true;
                ScheduleSave();
            }
        }

        private static double Finite(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0 : v;

        /// <summary>Phase 13: the desktop's well groups (empty if none).</summary>
        public IEnumerable<WellGroup> SavedWells => (_layout?.Wells ?? new List<WellGroupRecord>()).Where(r => r != null).Select(r => r.ToGroup());

        public void WellsChanged(IEnumerable<WellGroup> groups)
        {
            _userChanged = true;
            if (_layout == null) return;
            var list = groups.Select(WellGroupRecord.From).ToList();
            _layout.Wells = list.Count == 0 ? null : list;
            ScheduleSave();
        }

        /// <summary>Zones saved with this folder (empty if none).</summary>
        /// <summary>#72 (Phase 40): the zones as saved now (a copy of the list; the records are replaced, never changed, on save).</summary>
        public List<ZoneRecord> ZoneRecords => _layout == null ? null : new List<ZoneRecord>(_layout.Zones ?? new List<ZoneRecord>());

        public IEnumerable<Zone> SavedZones => (_layout?.Zones ?? new List<ZoneRecord>()).Select(r => r.ToZone());

        public void ZonesChanged(IEnumerable<Zone> zones)
        {
            _userChanged = true;
            if (_layout == null) return;
            _layout.Zones = zones.Select(ZoneRecord.From).ToList();
            ScheduleSave();
        }

        /// <summary>Portals saved with this desktop (empty if none).</summary>
        /// <summary>The portals, each showing where this computer last looked inside it (#47).</summary>
        public IEnumerable<PortalRecord> SavedPortals =>
            (_layout?.Portals ?? new List<PortalRecord>()).Where(r => r != null).Select(r => _view?.PortalFor(r.Target) is PortalView v
                ? new PortalRecord { Target = r.Target, X = r.X, Y = r.Y, Width = r.Width, Height = r.Height, Fullscreen = r.Fullscreen, CameraX = v.CameraX, CameraY = v.CameraY, Anchored = r.Anchored, AX = r.AX, AY = r.AY }
                : r);

        public void PortalsChanged(IEnumerable<PortalRecord> portals)
        {
            _userChanged = true;
            if (_layout == null) return;
            var list = portals.Where(p => p != null).ToList();
            // Where this computer looks inside each portal: its own view file.
            var views = list.Where(p => p.CameraX.HasValue && p.CameraY.HasValue)
                            .Select(p => new PortalView { Target = p.Target, CameraX = Math.Round(p.CameraX.Value), CameraY = Math.Round(p.CameraY.Value) }).ToList();
            _view = _view ?? new FolderView();
            _view.Portals = views.Count > 0 ? views : null;
            ScheduleViewSave();
            // The layout: the portals themselves (target, place, size, full screen), with the views the layout already had,
            // so panning inside a portal never changes a synced layout.
            var old = _layout.Portals ?? new List<PortalRecord>();
            var shared = list.Select(p =>
            {
                var before = old.FirstOrDefault(o => o != null && string.Equals(o.Target, p.Target, StringComparison.OrdinalIgnoreCase));
                return new PortalRecord { Target = p.Target, X = p.X, Y = p.Y, Width = p.Width, Height = p.Height, Fullscreen = p.Fullscreen, CameraX = before != null ? before.CameraX : p.CameraX, CameraY = before != null ? before.CameraY : p.CameraY, Anchored = p.Anchored, AX = p.AX, AY = p.AY }; // a new portal: its first view, for computers that haven't looked yet
            }).ToList();
            if (SamePortals(old, shared)) return;
            _layout.Portals = shared.Count > 0 ? shared : null;
            ScheduleSave();
        }

        private static bool SamePortals(List<PortalRecord> a, List<PortalRecord> b)
        {
            string Key(PortalRecord p) => p == null ? "" : $"{p.Target}|{p.X}|{p.Y}|{p.Width}|{p.Height}|{p.Fullscreen}|{p.CameraX}|{p.CameraY}|{p.Anchored}|{p.AX}|{p.AY}";
            return a.Count == b.Count && a.Select(Key).SequenceEqual(b.Select(Key));
        }

        /// <summary>Plugin instances saved with this desktop (empty if none).</summary>
        public IEnumerable<PluginRecord> SavedPlugins => _layout?.Plugins ?? new List<PluginRecord>();

        public void PluginsChanged(IEnumerable<PluginRecord> plugins)
        {
            _userChanged = true;
            if (_layout == null) return;
            var list = plugins.ToList();
            _layout.Plugins = list.Count > 0 ? list : null;
            ScheduleSave();
        }

        /// <summary>Bookmarks saved with this desktop (empty if none).</summary>
        public IReadOnlyList<BookmarkRecord> SavedBookmarks => _layout?.Bookmarks ?? new List<BookmarkRecord>();

        public void BookmarksChanged(IEnumerable<BookmarkRecord> bookmarks)
        {
            _userChanged = true;
            if (_layout == null) return;
            var list = bookmarks.ToList();
            _layout.Bookmarks = list.Count > 0 ? list : null;
            ScheduleSave();
        }

        /// <summary>This desktop's toolbar buttons (empty if none).</summary>
        /// <summary>#30: this desktop's portal sets.</summary>
        public IReadOnlyList<PortalSetRecord> SavedPortalSets => _layout?.PortalSets ?? new List<PortalSetRecord>();

        public void PortalSetsChanged(IEnumerable<PortalSetRecord> sets)
        {
            _userChanged = true;
            if (_layout == null) return;
            var list = sets.Where(s => s != null && !string.IsNullOrWhiteSpace(s.Name)).ToList();
            _layout.PortalSets = list.Count > 0 ? list : null;
            ScheduleSave();
        }

        public IReadOnlyList<ShortcutRecord> SavedShortcuts => _layout?.Shortcuts ?? new List<ShortcutRecord>();

        public void ShortcutsChanged(IEnumerable<ShortcutRecord> shortcuts)
        {
            _userChanged = true;
            if (_layout == null) return;
            var list = shortcuts.ToList();
            _layout.Shortcuts = list.Count > 0 ? list : null;
            ScheduleSave();
        }

        /// <summary>This desktop's own background (Phase 8), or null for the global default.</summary>
        public Backgrounds.BackgroundRecord SavedBackground => _layout?.Background;

        public void BackgroundChanged(Backgrounds.BackgroundRecord background)
        {
            _userChanged = true;
            if (_layout == null) return;
            _layout.Background = background;
            ScheduleSave();
        }

        /// <summary>Zones to keep new items out of (so new files don't vanish into a collapsed zone or clutter a bin).</summary>
        public Func<IEnumerable<CanvasRect>> ZoneAreas = () => Enumerable.Empty<CanvasRect>();

        /// <summary>#47: where this computer looks is its own (the view file), not the layout's; #49: with the view's size.</summary>
        public void CameraMoved(double x, double y, double? width = null, double? height = null)
        {
            if (_layout == null) return;
            _view = _view ?? new FolderView();
            double? w = width is double ww && ww > 0 ? Math.Round(ww) : _view.ViewWidth;
            double? h = height is double hh && hh > 0 ? Math.Round(hh) : _view.ViewHeight;
            if (_view.CameraX == x && _view.CameraY == y && _view.ViewWidth == w && _view.ViewHeight == h) return;
            _view.CameraX = x;
            _view.CameraY = y;
            _view.ViewWidth = w;
            _view.ViewHeight = h;
            ScheduleViewSave();
        }

        // ───────────────────────── #49: other computers' views ─────────────────────────

        /// <summary>Where another computer looks on this desktop, read from its view file (a synced folder carries it).</summary>
        public sealed class OtherView
        {
            public string Computer;
            public CanvasRect Rect;
            /// <summary>When it last moved there (the file's time; Resilio Sync keeps it).</summary>
            public DateTime WrittenUtc;
            /// <summary>An older file without the size: drawn with this computer's view size instead.</summary>
            public bool SizeGuessed;
        }

        private readonly Dictionary<string, (DateTime written, OtherView view)> _otherViews =
            new Dictionary<string, (DateTime, OtherView)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The views as last read (a list kept until something changes, so it's cheap to ask for every frame).</summary>
        public IReadOnlyList<OtherView> OtherViews { get; private set; } = Array.Empty<OtherView>();

        /// <summary>
        /// Rereads the other computers' view files that changed (by time), dropping ones that are gone. True if anything
        /// changed. A desktop that can't hold its own files (virtual, or a read-only folder) has none.
        /// </summary>
        public virtual bool RefreshOtherViews(double fallbackWidth, double fallbackHeight)
        {
            bool changed = false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in FolderViewStore.OtherComputersFiles(Folder))
            {
                seen.Add(file);
                DateTime written;
                try { written = File.GetLastWriteTimeUtc(file); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { continue; }
                if (_otherViews.TryGetValue(file, out var known) && known.written == written) continue;
                var fv = FolderViewStore.Load(file);
                OtherView ov = null;
                if (fv?.CameraX is double x && fv.CameraY is double y)
                {
                    bool guessed = fv.ViewWidth == null || fv.ViewHeight == null;
                    ov = new OtherView
                    {
                        Computer = string.IsNullOrWhiteSpace(fv.Computer) ? Path.GetFileNameWithoutExtension(file) : fv.Computer,
                        Rect = new CanvasRect(x, y, fv.ViewWidth ?? fallbackWidth, fv.ViewHeight ?? fallbackHeight),
                        WrittenUtc = written,
                        SizeGuessed = guessed,
                    };
                }
                _otherViews[file] = (written, ov);
                changed = true;
            }
            foreach (string gone in _otherViews.Keys.Where(k => !seen.Contains(k)).ToList()) { _otherViews.Remove(gone); changed = true; }
            if (changed)
                OtherViews = _otherViews.Values.Select(v => v.view).Where(v => v != null)
                    .OrderBy(v => v.Computer, StringComparer.OrdinalIgnoreCase).ToList();
            return changed;
        }

        private void ScheduleViewSave()
        {
            _viewDirty = true;
            _viewSaveTimer.Stop();
            _viewSaveTimer.Start();
        }

        public void SaveViewNow()
        {
            _viewSaveTimer.Stop();
            if (!_viewDirty || _view == null) return;
            _viewDirty = false;
            _view.Computer = FolderViewStore.Computer;
            // Like the layout: just looking at a folder doesn't create files in it; the first real change does. Until then,
            // where this computer looks is kept in its own store, so the desktop still reopens there (#88, Phase 35).
            if (!_hasLayoutFile && !_userChanged) { WriteViewLocally(_view); return; }
            WriteView(_view);
        }

        public void SaveNow()
        {
            _saveTimer.Stop();
            if (!_dirty || _layout == null) return;
            // Phase 3 draft D3: just looking at a folder doesn't create a layout file; the first real change does.
            if (!_hasLayoutFile && !_userChanged) { _dirty = false; return; }
            _dirty = false;
            if (_layoutUnreadable)
            {
                // The real layout couldn't be read, so what's in memory is a stand-in: writing it would wipe the user's zones,
                // portals and bookmarks (and a sync tool would spread that). Changes made meanwhile aren't kept.
                Log.Info($"Not saving the layout of {DesktopId}: its file couldn't be read when the desktop opened");
                return;
            }
            var onDisk = LayoutStamp();
            bool changedElsewhere = onDisk != null && !Nullable.Equals(onDisk, _stamp);
            if (changedElsewhere && !_userDirty)
            {
                // Nothing of the user's is unsaved (just spots found for files that arrived, say): the other version wins.
                Log.Info($"The layout of {DesktopId} changed elsewhere; only automatic changes here, so that one is used");
                if (!IsDisposed) LayoutChangedOutside?.Invoke();
                return;
            }
            _userDirty = false;
            if (changedElsewhere && FolderLayoutStore.CurrentPathFor(Folder) is string theirs)
            {
                // Another computer's version arrived while there were changes here. Ours is written (it's what's on screen);
                // theirs is kept beside it, so nothing is lost for good.
                string kept = JsonFiles.KeepAside(theirs, "conflict", hidden: true);
                Log.Info($"The layout of {DesktopId} changed elsewhere while it was being changed here; the other version is kept as {kept ?? "(no copy could be made)"}");
                Notices.Post($"'{Path.GetFileName(Folder.TrimEnd(Path.DirectorySeparatorChar))}' was changed on another computer while you changed it here. Your arrangement is kept; the other one is saved as {(kept == null ? "(no copy could be made)" : Path.GetFileName(kept))}."); // #75
            }
            // Persist records only for items that still exist, so the file doesn't grow forever with deleted files.
            // For a while they're kept, though: on a synced folder the layout often arrives before the (bigger) files it
            // places, and a file restored from the Recycle Bin should find its spot again.
            foreach (var r in _records.Values) r.GoneSince = _items.ContainsKey(r.Name) ? null : r.GoneSince ?? Today();
            _layout.Items = _records.Values.Where(r => !(r.GoneSince is int day) || Today() - day <= (IsPublicKey(r.Name) ? KeepPublicDays : KeepGoneDays)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            LayoutHistory.KeepDaily(DesktopId, StoredLayoutBytes, HistoryDays, DateTime.Now); // #73: before the first save of the day
            WriteLayout(_layout);
            _hasLayoutFile = true;
            _stamp = LayoutStamp();
        }

        /// <summary>How long a file that's gone keeps its place in the layout.</summary>
        internal const int KeepGoneDays = 14;
        /// <summary>…and an icon of the Public Desktop: a synced desktop keeps the places of another computer's, which aren't here at all.</summary>
        internal const int KeepPublicDays = 365;
        internal static Func<int> Today = () => (int)(DateTime.UtcNow - new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalDays; // (overridable for tests)

        /// <summary>
        /// Is the layout file still the one this source read or wrote? If not (and nothing here is unsaved), says so
        /// (<see cref="LayoutChangedOutside"/>). Called when the file changes and every 30 seconds.
        /// </summary>
        public void CheckLayoutFile()
        {
            if (IsDisposed || _layout == null) return;
            if (_layoutUnreadable)
            {
                // Can it be opened now? Then the owner reopens the desktop with the real layout.
                try { if (FolderLayoutStore.CurrentPathFor(Folder) is string path) JsonFiles.ReadAllBytes(path); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return; }
                LayoutChangedOutside?.Invoke();
                return;
            }
            if (HasUnsavedChanges || Nullable.Equals(LayoutStamp(), _stamp)) return;
            LayoutChangedOutside?.Invoke();
        }

        // ───────────────────────── Sync with the file system ─────────────────────────

        protected void OnWatcherEvent(string name)
        {
            if (name != null && IsOwnFile(name))
            {
                // Our own saves, or a sync tool bringing another computer's layout (Phase 32): the stamp tells which.
                if (IsLayoutFile(name)) _dispatcher.BeginInvoke(new Action(CheckLayoutFile));
                return;
            }
            _dispatcher.BeginInvoke(new Action(() => { _reconcileSoon.Stop(); _reconcileSoon.Start(); }));
        }

        private static bool IsLayoutFile(string name) => string.Equals(name, FolderLayoutStore.FileName, StringComparison.OrdinalIgnoreCase);

        private void OnRenamed(string oldName, string newName)
        {
            if (IsOwnFile(newName) || IsOwnFile(oldName))
            {
                if (IsLayoutFile(newName)) CheckLayoutFile(); // a sync tool's temp file renamed into place
                return;
            }
            // Keep the icon where it was: carry the layout record over to the new name.
            if (_records.TryGetValue(oldName, out var rec) && !_records.ContainsKey(newName))
            {
                _records.Remove(oldName);
                rec.Name = newName;
                _records[newName] = rec;
                ScheduleSave();
            }
            if (_items.TryGetValue(oldName, out var item) && !_items.ContainsKey(newName))
            {
                _items.Remove(oldName);
                item.Name = newName;
                item.Path = IsPublicKey(newName) ? Path.Combine(PublicFolder ?? Path.GetDirectoryName(item.Path), newName.Substring(PublicPrefix.Length)) : Path.Combine(Folder, newName);
                _items[newName] = item;
                var chat = ChatFor(item);
                _scene.SetChat(item, chat, chat?.Title ?? LabelFor(newName, item.Path));
                // The icon and display name may change with the extension: make the renderer fetch them again.
                item.IconIndex = -1;
                item.RequestedIconPixels = 0;
            }
            Reconcile(); // covers renames into/out of hidden, collisions, etc.
        }

        // ───────────────────────── Windows' special icons (Phase 19, #56) ─────────────────────────

        /// <summary>The special icons Windows itself shows on <paramref name="folder"/>'s desktop: Home only. Set by the app.</summary>
        public static Func<string, IEnumerable<string>> AutoShellIcons = _ => Enumerable.Empty<string>();

        /// <summary>This desktop's special icons: those added here, plus Windows' own on Home unless removed here.</summary>
        public IEnumerable<string> ShellIcons()
        {
            if (_layout == null) return Enumerable.Empty<string>();
            var removed = _layout.ShellIconsRemoved ?? new List<string>();
            return (_layout.ShellIcons ?? new List<string>())
                .Concat(AutoShellIcons(Folder ?? DesktopId).Where(k => !removed.Contains(k, StringComparer.OrdinalIgnoreCase)))
                .Where(Shell.DesktopShellIcons.IsShellKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool HasShellIcon(string key) => ShellIcons().Contains(key, StringComparer.OrdinalIgnoreCase);

        /// <summary>Adds one (Add ▸ Windows icons), at <paramref name="at"/> if given.</summary>
        public void AddShellIcon(string key, (double x, double y)? at)
        {
            if (_layout == null || HasShellIcon(key)) return;
            _layout.ShellIconsRemoved?.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (!AutoShellIcons(Folder ?? DesktopId).Contains(key, StringComparer.OrdinalIgnoreCase))
                (_layout.ShellIcons = _layout.ShellIcons ?? new List<string>()).Add(key);
            if (at is var (x, y)) { var rec = RecordFor(key); rec.X = x; rec.Y = y; }
            _userChanged = true;
            ScheduleSave();
            Reconcile();
        }

        /// <summary>Removes one from this desktop only (decided: nothing real, and Windows' own settings, are touched).</summary>
        public void RemoveShellIcon(string key)
        {
            if (_layout == null) return;
            _layout.ShellIcons?.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (_layout.ShellIcons?.Count == 0) _layout.ShellIcons = null;
            if (AutoShellIcons(Folder ?? DesktopId).Contains(key, StringComparer.OrdinalIgnoreCase) && !(_layout.ShellIconsRemoved?.Contains(key, StringComparer.OrdinalIgnoreCase) ?? false))
                (_layout.ShellIconsRemoved = _layout.ShellIconsRemoved ?? new List<string>()).Add(key);
            _userChanged = true;
            ScheduleSave();
            Reconcile();
        }

        /// <summary>The special icons on the canvas now (the Recycle Bin's picture follows whether it's empty).</summary>
        public IEnumerable<CanvasItem> ShellItems => _items.Values.Where(i => i.Kind == CanvasItemKind.ShellFolder).ToList();

        /// <summary>
        /// The regular re-read (a change was seen, or 30 seconds went by). A folder on a share is listed on another thread:
        /// while the other computer is off, asking can block for 20 seconds.
        /// </summary>
        private void ReconcileFromTimer(bool andLayout)
        {
            if (!_onNetwork)
            {
                if (_watcher == null && Folder != null) StartWatching(); // it ended, or couldn't start: try again
                Reconcile();
                if (andLayout) CheckLayoutFile();
                return;
            }
            if (_listing) return; // the last one is still being answered
            _listing = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                Dictionary<string, string> files = null;
                try { files = ListFolder(); } catch (Exception ex) { Log.Info($"Enumerating {DesktopId} failed: {ex.Message}"); }
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    _listing = false;
                    if (IsDisposed || files == null) return; // out of reach: keep what's shown
                    if (_watcher == null) StartWatching();
                    Reconcile(files);
                    if (andLayout) CheckLayoutFile();
                }));
            });
        }

        /// <summary>Brings the scene in line with the folder's current contents.</summary>
        public void Reconcile() => Reconcile(null);

        private void Reconcile(Dictionary<string, string> listed)
        {
            _reconcileSoon.Stop();
            WatchPublicFolder();
            Dictionary<string, string> present; // key → full path
            try { present = listed != null ? WithVirtualChildren(listed) : Enumerate(); }
            catch (Exception ex)
            {
                Log.Info($"Enumerating {DesktopId} failed: {ex.Message}");
                return; // keep what we have rather than wiping the canvas on a transient error
            }
            foreach (var key in ShellIcons()) present[key] = key; // Phase 19: This PC, Recycle Bin… (no file behind them)

            bool changed = false;
            foreach (var name in _items.Keys.Where(n => !present.ContainsKey(n)).ToList())
            {
                _scene.Remove(_items[name]);
                _items.Remove(name);
                // Keep the record: if the file comes back (restored from the Recycle Bin, undo) it returns to the same
                // spot. The saved file drops it after a while (SaveNow).
                ScheduleSave();
                changed = true;
            }

            foreach (var kv in present.OrderBy(kv => IsPublicKey(kv.Key)).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (_items.ContainsKey(kv.Key)) continue;
                var item = Shell.DesktopShellIcons.IsShellKey(kv.Key)
                    ? new CanvasItem { Kind = CanvasItemKind.ShellFolder, Name = kv.Key, Path = kv.Key, IsFolder = true, ColorArgb = 0xFF5A6270 }
                    : MakeItem(kv.Key, kv.Value);
                item.Chat = ChatFor(item); // #84: before it's added, so its footprint is a tile's from the start
                double size = CanvasScene.SmallIconSize;
                double x, y;
                if (_records.TryGetValue(kv.Key, out var rec))
                {
                    x = rec.X; y = rec.Y;
                    if (rec.Size.HasValue && rec.Size.Value > 0) size = Math.Min(256, rec.Size.Value);
                    item.CustomIcon = rec.Icon;
                }
                else
                {
                    (x, y) = PlaceNew(kv.Key, kv.Value);
                    var newRec = RecordFor(kv.Key);
                    newRec.X = x; newRec.Y = y;
                    ScheduleSave();
                }
                _scene.Add(item, x, y, size, Shell.DesktopShellIcons.IsShellKey(kv.Key) ? Shell.DesktopShellIcons.NameOf(kv.Key) : item.Chat?.Title ?? LabelFor(kv.Key, kv.Value));
                _items[kv.Key] = item;
                changed = true;
            }
            changed |= RefreshChats();
            changed |= AfterReconcile();

            if (changed) SceneChanged?.Invoke();
        }

        /// <summary>
        /// Where new items should go: the area the user is looking at. Defaults to a screen-sized area at the canvas center.
        /// </summary>
        public Func<CanvasRect> PlacementArea;

        /// <summary>
        /// Free slot for a new item (Phase 2 draft §2A.4). Like Explorer: fill the visible area column by column from its
        /// top-left, so a new file appears where the user is looking. If that's full, spiral outward from it.
        /// </summary>
        private (double x, double y, DateTime expires)? _placementHint;

        /// <summary>
        /// New items in the next few seconds should appear at this canvas point: the user just ran New or Paste there.
        /// Several items (a multi-file paste) stack down a column from it. Short-lived, so an unrelated download a minute
        /// later still goes to the normal place.
        /// </summary>
        public void SuggestNextPlacement(double x, double y) => _placementHint = (x, y, DateTime.UtcNow.AddSeconds(10));

        /// <summary>
        /// Phase 20: these files are about to arrive (dropped here from a portal or the canvas): they appear at (x, y), down a
        /// column, even if they were on this desktop before (a remembered spot would otherwise win).
        /// </summary>
        public void ExpectArrivals(IEnumerable<string> names, double x, double y)
        {
            int n = 0;
            _userChanged = true; // the user put them there
            foreach (var name in names.Where(s => !string.IsNullOrEmpty(s)))
            {
                var rec = RecordFor(name);
                rec.X = x;
                rec.Y = y + n++ * SlotHeight;
            }
            SuggestNextPlacement(x, y + n * SlotHeight);
        }

        protected (double x, double y) FindFreeSlot()
        {
            if (_placementHint is var (hx, hy, expires) && DateTime.UtcNow < expires)
            {
                for (int r = 0; r < 24; r++)
                    if (IsFree(hx, hy + r * SlotHeight))
                    {
                        _placementHint = (hx, hy + (r + 1) * SlotHeight, expires); // the next one goes below
                        return (hx, hy + r * SlotHeight);
                    }
            }

            const double Margin = 24;
            var area = PlacementArea();
            int cols = Math.Max(1, (int)((area.Width - 2 * Margin) / SlotWidth));
            int rows = Math.Max(1, (int)((area.Height - 2 * Margin) / SlotHeight));
            double x0 = area.X + Margin, y0 = area.Y + Margin;
            for (int c = 0; c < cols; c++)
                for (int r = 0; r < rows; r++)
                {
                    double x = x0 + c * SlotWidth, y = y0 + r * SlotHeight;
                    if (IsFree(x, y)) return (x, y);
                }

            double cx = x0, cy = y0;
            for (int ring = 0; ring < 400; ring++)
            {
                // Walk the square ring at Chebyshev distance `ring`, column-major so new items stack like a desktop.
                for (int dx = -ring; dx <= ring; dx++)
                    for (int dy = -ring; dy <= ring; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != ring) continue;
                        double x = cx + dx * SlotWidth, y = cy + dy * SlotHeight;
                        if (IsFree(x, y)) return (x, y);
                    }
            }
            return (cx, cy); // canvas absurdly full; overlap rather than fail
        }

        protected bool IsFree(double x, double y)
        {
            if (x < 0 || y < 0 || x > _scene.Width - SlotWidth || y > _scene.Height - SlotHeight) return false;
            var slot = new CanvasRect(x, y, SlotWidth - 8, SlotHeight - 8);
            return !_scene.AnyIntersecting(slot) && !ZoneAreas().Any(z => z.Intersects(slot));
        }



        // ───────────────────────── #70 (Phase 35): notes and labels ─────────────────────────

        private readonly Dictionary<string, CanvasItem> _notes = new Dictionary<string, CanvasItem>();

        /// <summary>The notes and labels on this desktop (their canvas items; Payload is the NoteRecord).</summary>
        public IReadOnlyCollection<CanvasItem> Notes => _notes.Values;

        private void LoadNotes()
        {
            foreach (var note in _layout?.Notes ?? new List<NoteRecord>())
                if (note != null && !_notes.ContainsKey(note.Sanitized().Id)) ShowNote(note);
        }

        private CanvasItem ShowNote(NoteRecord note)
        {
            var (w, h) = NoteLook.SizeOf(note);
            var item = new CanvasItem { Name = null, Payload = note, Label = note.Text };
            _scene.AddNote(item, note.X, note.Y, w, h);
            _notes[note.Id] = item;
            return item;
        }

        /// <summary>A new note or label; saved with the layout (which it creates if there's none yet).</summary>
        public CanvasItem AddNote(NoteRecord note)
        {
            if (_layout == null) return null;
            (_layout.Notes = _layout.Notes ?? new List<NoteRecord>()).Add(note.Sanitized());
            var item = ShowNote(note);
            (note.X, note.Y) = (item.X, item.Y); // kept on the canvas
            _userChanged = true;
            ScheduleSave();
            return item;
        }

        /// <summary>A note's text or look changed: its footprint follows, and it's saved.</summary>
        public void NoteChanged(CanvasItem item)
        {
            if (!(item?.Payload is NoteRecord note)) return;
            note.Sanitized();
            var (w, h) = NoteLook.SizeOf(note);
            item.Label = note.Text;
            _scene.Resize(item, w, h);
            _userChanged = true;
            ScheduleSave();
        }

        public void RemoveNote(CanvasItem item)
        {
            if (!(item?.Payload is NoteRecord note)) return;
            _layout?.Notes?.RemoveAll(n => n.Id == note.Id);
            _notes.Remove(note.Id);
            _scene.Remove(item);
            _userChanged = true;
            ScheduleSave();
        }

        /// <summary>The renderer measured text for real: every note's footprint is worked out again.</summary>
        public void RemeasureNotes()
        {
            foreach (var item in _notes.Values)
                if (item.Payload is NoteRecord note) { var (w, h) = NoteLook.SizeOf(note); _scene.Resize(item, w, h); }
        }

        // ───────────────────────── Phase 37: launcher icons and this desktop's taskbar pins ─────────────────────────

        private readonly Dictionary<string, CanvasItem> _launchers = new Dictionary<string, CanvasItem>();

        /// <summary>The launcher icons on this desktop (their canvas items; Payload is the LauncherRecord).</summary>
        public IReadOnlyCollection<CanvasItem> Launchers => _launchers.Values;

        private void LoadLaunchers()
        {
            foreach (var l in _layout?.Launchers ?? new List<LauncherRecord>())
                if (l != null && !_launchers.ContainsKey(l.Sanitized().Id)) ShowLauncher(l);
        }

        private CanvasItem ShowLauncher(LauncherRecord l)
        {
            var item = new CanvasItem { Name = null, Payload = l, Kind = CanvasItemKind.Launcher, ColorArgb = 0xFF6F8FD8 };
            _scene.Add(item, l.X, l.Y, CanvasScene.LargeIconSize, l.Name);
            _launchers[l.Id] = item;
            return item;
        }

        /// <summary>A new launcher icon; saved with the layout.</summary>
        public CanvasItem AddLauncher(LauncherRecord l)
        {
            if (_layout == null) return null;
            (_layout.Launchers = _layout.Launchers ?? new List<LauncherRecord>()).Add(l.Sanitized());
            var item = ShowLauncher(l);
            (l.X, l.Y) = (item.X, item.Y);
            _userChanged = true;
            ScheduleSave();
            return item;
        }

        public void RemoveLauncher(CanvasItem item)
        {
            if (!(item?.Payload is LauncherRecord l)) return;
            _layout?.Launchers?.RemoveAll(r => r.Id == l.Id);
            _launchers.Remove(l.Id);
            _scene.Remove(item);
            _userChanged = true;
            ScheduleSave();
        }

        /// <summary>Plugins pinned to the taskbar on this desktop only (PluginKeys).</summary>
        public IReadOnlyList<string> TaskbarPins => (IReadOnlyList<string>)_layout?.TaskbarPins ?? Array.Empty<string>();

        public void SetTaskbarPin(string key, bool pinned)
        {
            if (_layout == null || string.IsNullOrEmpty(key)) return;
            var pins = _layout.TaskbarPins = _layout.TaskbarPins ?? new List<string>();
            pins.RemoveAll(k => PluginKeys.Same(k, key));
            if (pinned) pins.Add(key);
            if (pins.Count == 0) _layout.TaskbarPins = null;
            _userChanged = true;
            ScheduleSave();
        }
        // ───────────────────────── #84 (Phase 33): chat archive files ─────────────────────────

        /// <summary>The chat a file item holds (see <see cref="ChatFile"/>), or null.</summary>
        protected static ChatFile ChatFor(CanvasItem item) =>
            item.Kind == CanvasItemKind.File && !item.IsFolder && !item.Missing ? ChatFile.For(item.Path) : null;

        /// <summary>
        /// Chat files rewritten since they were shown (a new title or gist from the converter): their tiles follow. Costs a
        /// look at each .md file's time and size; only changed ones are read again.
        /// </summary>
        private bool RefreshChats()
        {
            bool changed = false;
            foreach (var item in _items.Values)
            {
                if (item.Kind != CanvasItemKind.File || item.Path == null || !item.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
                var chat = ChatFor(item);
                if (ReferenceEquals(chat, item.Chat)) continue;
                _scene.SetChat(item, chat, chat?.Title ?? LabelFor(item.Name, item.Path));
                if (chat == null) { item.IconIndex = -1; item.RequestedIconPixels = 0; } // back to a file: its shell name and icon again
                changed = true;
            }
            return changed;
        }
        /// <summary>Until the shell reports the display name: file name, minus the extensions Explorer always hides.</summary>
        protected static string DefaultLabel(string name)
        {
            string ext = Path.GetExtension(name);
            return ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(name)
                : name;
        }

        private static bool IsOwnFile(string name) =>
            name != null && (name.StartsWith(FolderLayoutStore.FileName, StringComparison.OrdinalIgnoreCase) // also .tmp/.bad
                          || name.StartsWith(FolderViewStore.DirectoryName, StringComparison.OrdinalIgnoreCase)); // the computers' views (#47)

        protected ItemRecord RecordFor(string name)
        {
            if (!_records.TryGetValue(name, out var rec)) _records[name] = rec = new ItemRecord { Name = name };
            return rec;
        }

        protected void ScheduleSave()
        {
            _dirty = true;
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        private DispatcherTimer OneShot(TimeSpan delay, Action action)
        {
            var t = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = delay };
            t.Tick += (s, e) => { t.Stop(); action(); };
            return t;
        }

        public void Dispose()
        {
            _reconcilePeriodic.Stop();
            _reconcileSoon.Stop();
            IsDisposed = true;
            StopWatching();
            _publicWatcher?.Dispose();
            _publicWatcher = null;
            SaveNow();
            SaveViewNow();
        }
    }
}
