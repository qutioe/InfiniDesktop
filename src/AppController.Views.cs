using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Input;
using InfiniDesktop.Native;
using InfiniDesktop.Navigation;
using InfiniDesktop.Plugins;
using InfiniDesktop.Portals;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// #14/15 (Phase 14, docs/phase14-menus-decisions.md): each monitor shows a desktop of its own, through a view: its
    /// canvas window, render surface, camera, interaction, navigation history, transition, portals and so on. Monitors on
    /// the same desktop share its scene, folder watcher and zones (one layout, saved once) but keep their own cameras.
    ///
    /// The app's code works on "the" view: the fields below forward to <see cref="_v"/>, the active one. Input on a monitor
    /// makes its view active (and the control surface and keyboard follow it); each frame draws every view in turn.
    /// </summary>
    internal sealed partial class AppController
    {
        private sealed class DeskView
        {
            public bool Main;               // the main monitor's (its settings are the app's own, as before #14)
            public MonitorInfo Monitor;     // null: the main monitor, as Windows reports it
            public string Label = "Main display";
            public MonitorRecord Record;    // the other monitors' saved state (null for the main one)
            public bool ZoneRulesPending, ZoneRulesRunning, ZoneRulesAgain;
            public System.Action SceneHandler; // its desktop's SceneChanged subscription (bound to this view)
            /// <summary>Owns its desktop: keeps its saved view, portals and pinned plugins (one view per desktop does).</summary>
            public bool Owner = true;
            /// <summary>Its desktop's portals not opened because their desktop is live elsewhere (kept in its layout).</summary>
            public readonly List<PortalRecord> SkippedPortals = new List<PortalRecord>();
            public bool IdleHomeDone;
            public CanvasScene Scene;
            public KineticCamera Camera;
            public CanvasInteraction Interaction;
            public ZoneSet Zones;
            public FolderCanvasSource Source;   // null in placeholder mode
            public string CurrentFolder;        // the desktop being shown (normalized), null in placeholder mode
            public D2DImageSurface Surface;
            public CanvasRenderer Renderer;
            public DesktopHostWindow Host;
            public volatile ViewSnapshot Snapshot;
            public float DpiScale = 1f;
            public bool Dirty, CameraCentered;
            public System.Drawing.RectangleF? DirtyRegion;
            /// <summary>#77 (Phase 35): another program's window hides this monitor's canvas: nothing is drawn, its plugins pause.</summary>
            public bool Covered;

            public DesktopTransition Transition;
            public TransitionLayers Layers;
            public (string path, TransitionKind kind, bool fromHistory)? PendingNav;
            public readonly NavigationHistory History = new NavigationHistory();
            public int PendingHistory;
            public bool IncomingStale;
            public Vortice.Direct2D1.ID2D1Bitmap IncomingBlurred; // owned by Layers
            public long TransitionFrameTicks;
            public int TransitionFrames;

            public readonly List<Portal> Portals = new List<Portal>(); // drawing order: last = on top
            public Portal ActivePortal;
            public readonly List<HostedInstance> PinnedPlugins = new List<HostedInstance>(); // screen-pinned, this desktop only
            public BackgroundPreview Preview;
            public string PreviewGaveUpOn;
            public readonly List<Bookmark> Bookmarks = new List<Bookmark>();
            /// <summary>#29: where the camera goes on the desktop being navigated to (a global bookmark, a view link).</summary>
            public (string path, CanvasRect rect)? LookAt;
            /// <summary>#12: the window DWM-thumbnail pictures are shown in, over this canvas (and the canvas window it was made for).</summary>
            public LiveWindows.ThumbnailOverlay Thumbs;
            public IntPtr ThumbsHost;
            public readonly List<ShortcutRecord> Shortcuts = new List<ShortcutRecord>();
            public double PublishedCamX = double.NaN, PublishedCamY = double.NaN;
            public bool CornerMapSnapshotPending;
            public uint DesktopOpenedTick;

            public TitleStrip TitleStrip;
            public System.Windows.Threading.DispatcherTimer StripTimer;
            public long TopEdgeSince, StripAwaySince;
            public RECT ViewportRect;
        }

        /// <summary>The active view: the code below works on it. Outside a <see cref="WithView"/>, it is <see cref="_focused"/>.</summary>
        private DeskView _v = new DeskView { Main = true };
        private bool _idleHomeDone { get => _v.IdleHomeDone; set => _v.IdleHomeDone = value; }
        /// <summary>The view the control surface and the keyboard follow: the monitor last clicked or scrolled on.</summary>
        private DeskView _focused;
        /// <summary>One per monitor; [0] is the main monitor's.</summary>
        private readonly List<DeskView> _views = new List<DeskView>();
        /// <summary>For the hook thread: every view's latest snapshot (it must never read <see cref="_v"/>, which changes mid-frame).</summary>
        private volatile ViewSnapshot[] _snapshots = new ViewSnapshot[0];

        /// <summary>Runs <paramref name="action"/> with <paramref name="view"/> as the active view.</summary>
        private void WithView(DeskView view, System.Action action)
        {
            var previous = _v;
            var focused = _focused;
            _v = view;
            try { action(); }
            finally { _v = previous == focused ? _focused : previous; } // the focus may have moved meanwhile (a dialog's nested message loop)
        }

        private T WithView<T>(DeskView view, System.Func<T> f)
        {
            var previous = _v;
            var focused = _focused;
            _v = view;
            try { return f(); }
            finally { _v = previous == focused ? _focused : previous; }
        }

        /// <summary>
        /// <paramref name="action"/>, bound to the view active now: run later (an event, a timer, a dispatcher callback), it
        /// works on that view whichever is active then. Nothing happens if the view is gone (its monitor was unplugged).
        /// </summary>
        private System.Action Bound(System.Action action)
        {
            var view = _v;
            return () => { if (_views.Contains(view) || _views.Count == 0) WithView(view, action); };
        }

        private System.Action<T> Bound<T>(System.Action<T> action)
        {
            var view = _v;
            return arg => { if (_views.Contains(view) || _views.Count == 0) WithView(view, () => action(arg)); };
        }

        /// <summary>BeginInvoke for work on the active view.</summary>
        private void Later(System.Action action, System.Windows.Threading.DispatcherPriority priority = System.Windows.Threading.DispatcherPriority.Normal) =>
            _dispatcher.BeginInvoke(Bound(action), priority);

        /// <summary>Is the active view the one the surface follows? (Background views don't notify it.)</summary>
        private bool ActiveIsFocused => _focused == null || _v == _focused;

        /// <summary>The view whose monitor holds screen point (<paramref name="x"/>, <paramref name="y"/>), or null.</summary>
        private DeskView ViewAt(int x, int y)
        {
            // A canvas window first, if it's the window there (it can sit over another monitor's desktop canvas).
            IntPtr top = NativeMethods.WindowFromPoint(new POINT(x, y));
            foreach (var view in _views)
                if (view.Host != null && view.Host.Framed && !view.Host.Minimized && view.Host.ScreenRect.Contains(x, y)
                    && (top == view.Host.SurfaceHandle || NativeMethods.IsChild(view.Host.SurfaceHandle, top))) return view;
            foreach (var view in _views)
                if (view.Host != null && !view.Host.Framed && view.Host.ScreenRect.Contains(x, y)) return view;
            return null;
        }

        /// <summary>Input on another monitor: its view becomes the one the surface and keyboard follow.</summary>
        private void FocusView(DeskView view)
        {
            if (view == null || view == _focused || !_views.Contains(view)) return;
            _focused = view;
            _v = view;
            Log.Info($"Focus: {view.Label} ({view.CurrentFolder})");
            _publishedCamX = double.NaN; // the map shows this view now
            OwnSurface(); // the surface stays above the focused monitor's canvas window
            NotifySurfaceState();
            NotifySurfaceContent();
            NotifySurfaceView();
        }

        /// <summary>Phase 42: the control surface's display menu: it follows that monitor's view now.</summary>
        public void ShowDisplay(int index)
        {
            if (index >= 0 && index < _views.Count) FocusView(_views[index]);
        }

        /// <summary>Views showing the same desktop as <paramref name="view"/> (itself included).</summary>
        private IEnumerable<DeskView> SameDesktop(DeskView view)
        {
            foreach (var other in _views)
                if (other.Source != null && other.Source == view.Source) yield return other;
        }

        /// <summary>
        /// The first view on a desktop owns it: its saved camera, its portals and pinned plugins (screen-placed things are
        /// shown once). Other views on it just look.
        /// </summary>
        private bool OwnsDesktop(DeskView view) => view.Owner || view.Source == null;

        /// <summary>
        /// <paramref name="from"/> leaves its desktop while another monitor still shows it: if it owned the desktop, that
        /// monitor takes over its portals, pinned plugins, saved view and new-file placement.
        /// </summary>
        private void HandOverDesktop(DeskView from)
        {
            if (!from.Owner) return;
            DeskView heir = null;
            foreach (var other in _views)
                if (other != from && other.Source != null && other.Source == from.Source) { heir = other; break; }
            if (heir == null) return;
            heir.Portals.AddRange(from.Portals);
            from.Portals.Clear();
            from.ActivePortal = null;
            heir.PinnedPlugins.AddRange(from.PinnedPlugins);
            from.PinnedPlugins.Clear();
            heir.SkippedPortals.AddRange(from.SkippedPortals);
            from.SkippedPortals.Clear();
            heir.Owner = true;
            from.Owner = false;
            WithView(heir, () =>
            {
                BindSourceToView();
                foreach (var p in _portals) { p.FitToView(_camera.ViewWidth, _camera.ViewHeight); p.SyncCameraViewport(_camera.ViewWidth, _camera.ViewHeight); p.DisposeContent(); }
                foreach (var inst in _pinnedPlugins) FitPinned(inst);
            });
            Log.Info($"{heir.Label} takes over {heir.CurrentFolder}");
        }

        /// <summary>New files on the active view's desktop go where it looks, clear of its zones and wells.</summary>
        private void BindSourceToView()
        {
            var view = _v;
            if (view.Source == null) return;
            view.Source.PlacementArea = () => view.Camera.ViewRect;
            view.Source.ZoneAreas = () => view.Zones.Zones.Select(z => z.Bounds).Concat(view.Zones.Wells.Groups.Select(g => g.Bounds));
        }

        /// <summary>
        /// Is <paramref name="path"/> live somewhere already: on a monitor, or in a portal (other than <paramref name="except"/>)?
        /// One folder has one live desktop (two would each save its layout over the other's).
        /// </summary>
        private bool LiveElsewhere(string path, Portal except = null)
        {
            foreach (var view in _views)
            {
                if (NavigationModel.Same(view.CurrentFolder, path)) return true;
                foreach (var p in view.Portals) if (p != except && NavigationModel.Same(p.Target, path)) return true;
            }
            return false;
        }

        /// <summary>
        /// The active view is about to open <paramref name="path"/>: other monitors' previews of it are dropped (they're
        /// rebuilt later as needed) and portals onto it are put away for now (they stay in their desktop's layout).
        /// </summary>
        private void ClaimDesktop(string path)
        {
            foreach (var view in _views.ToArray())
            {
                if (view != _v && view.Preview != null && NavigationModel.Same(view.Preview.Target, path)) WithView(view, DisposePreview);
                foreach (var p in view.Portals.ToArray())
                {
                    if (!NavigationModel.Same(p.Target, path)) continue;
                    Log.Info($"Portal onto {path} put away: that desktop is now on a monitor");
                    view.Portals.Remove(p);
                    if (view.ActivePortal == p) view.ActivePortal = null;
                    view.SkippedPortals.Add(p.ToRecord());
                    UnloadPluginInstances(p.Scene);
                    p.Dispose();
                }
            }
        }

        /// <summary>A desktop already on another monitor (to share its scene, zones and folder watcher), or null.</summary>
        private DeskView ViewShowing(string path, DeskView except)
        {
            foreach (var other in _views)
                if (other != except && other.Source != null && other.Source != _staleSource && NavigationModel.Same(other.CurrentFolder, path)) return other;
            return null;
        }

        private CanvasScene _scene { get => _v.Scene; set => _v.Scene = value; }
        private KineticCamera _camera { get => _v.Camera; set => _v.Camera = value; }
        private CanvasInteraction _interaction { get => _v.Interaction; set => _v.Interaction = value; }
        private ZoneSet _zones { get => _v.Zones; set => _v.Zones = value; }
        private FolderCanvasSource _source { get => _v.Source; set => _v.Source = value; }
        private string _currentFolder { get => _v.CurrentFolder; set => _v.CurrentFolder = value; }
        private D2DImageSurface _surface { get => _v.Surface; set => _v.Surface = value; }
        private CanvasRenderer _renderer { get => _v.Renderer; set => _v.Renderer = value; }
        private DesktopHostWindow _host { get => _v.Host; set => _v.Host = value; }
        private ViewSnapshot _view { get => _v.Snapshot; set => _v.Snapshot = value; }
        private float _dpiScale { get => _v.DpiScale; set => _v.DpiScale = value; }
        private bool _dirty { get => _v.Dirty; set => _v.Dirty = value; }
        private bool _cameraCentered { get => _v.CameraCentered; set => _v.CameraCentered = value; }
        private System.Drawing.RectangleF? _dirtyRegion { get => _v.DirtyRegion; set => _v.DirtyRegion = value; }

        private DesktopTransition _transition { get => _v.Transition; set => _v.Transition = value; }
        private TransitionLayers _layers { get => _v.Layers; set => _v.Layers = value; }
        private (string path, TransitionKind kind, bool fromHistory)? _pendingNav { get => _v.PendingNav; set => _v.PendingNav = value; }
        private NavigationHistory _history => _v.History;
        private int _pendingHistory { get => _v.PendingHistory; set => _v.PendingHistory = value; }
        private bool _incomingStale { get => _v.IncomingStale; set => _v.IncomingStale = value; }
        private Vortice.Direct2D1.ID2D1Bitmap _incomingBlurred { get => _v.IncomingBlurred; set => _v.IncomingBlurred = value; }
        private long _transitionFrameTicks { get => _v.TransitionFrameTicks; set => _v.TransitionFrameTicks = value; }
        private int _transitionFrames { get => _v.TransitionFrames; set => _v.TransitionFrames = value; }

        private List<Portal> _portals => _v.Portals;
        private Portal _activePortal { get => _v.ActivePortal; set => _v.ActivePortal = value; }
        private List<HostedInstance> _pinnedPlugins => _v.PinnedPlugins;
        private BackgroundPreview _preview { get => _v.Preview; set => _v.Preview = value; }
        private string _previewGaveUpOn { get => _v.PreviewGaveUpOn; set => _v.PreviewGaveUpOn = value; }
        private List<Bookmark> _bookmarks => _v.Bookmarks;
        private (string path, CanvasRect rect)? _lookAt { get => _v.LookAt; set => _v.LookAt = value; }
        private List<ShortcutRecord> _shortcuts => _v.Shortcuts;
        private double _publishedCamX { get => _v.PublishedCamX; set => _v.PublishedCamX = value; }
        private double _publishedCamY { get => _v.PublishedCamY; set => _v.PublishedCamY = value; }
        private bool _cornerMapSnapshotPending { get => _v.CornerMapSnapshotPending; set => _v.CornerMapSnapshotPending = value; }
        private uint _desktopOpenedTick { get => _v.DesktopOpenedTick; set => _v.DesktopOpenedTick = value; }

        private TitleStrip _titleStrip { get => _v.TitleStrip; set => _v.TitleStrip = value; }
        private System.Windows.Threading.DispatcherTimer _stripTimer { get => _v.StripTimer; set => _v.StripTimer = value; }
        private long _topEdgeSince { get => _v.TopEdgeSince; set => _v.TopEdgeSince = value; }
        private long _stripAwaySince { get => _v.StripAwaySince; set => _v.StripAwaySince = value; }
        private RECT _viewportRect { get => _v.ViewportRect; set => _v.ViewportRect = value; }
    }
}
