using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Input
{
    /// <summary>
    /// Left-button interaction on the canvas (UI thread). One press → one gesture, chosen by <see cref="InputBindings"/>.
    ///
    /// Normal mode:
    ///   Pan              drag moves the camera with momentum; a click without dragging clears the selection.
    ///   ItemPress        click selects (Ctrl toggles); dragging past the system drag threshold moves the selection,
    ///                    with magnetic snap inside grid zones (§9); a double-click opens the item.
    ///   RubberBandSelect drag a rectangle; Ctrl adds to the existing selection.
    ///   ZoneClick        the collapse button collapses a zone; clicking a collapsed zone's bundle expands it.
    /// Zone-edit mode (§9; the only place zone geometry changes):
    ///   CreateZone / MoveZone / ResizeZone with hard stops against neighbors; ZoneClick on a zone's chips cycles its
    ///   settings, × deletes it. Shift+drag pans.
    ///
    /// Positions are only changed on the canvas. No file is ever touched here.
    /// </summary>
    internal sealed class CanvasInteraction
    {
        private enum Mode { Idle, Pan, PendingItem, DragItems, RubberBand, ZoneClick, CreateZone, MoveZone, ResizeZone, Swallow, PendingWell, DragWell, DragWellGroup }

        // Phase 13: a press on a well (or a group's empty space), where the pointer grabbed the well, and the last clicked well.
        private WellGroup _wellGroup;
        private Well _well, _lastClickWell;
        private (double x, double y) _wellGrab, _wellGroupStart;

        /// <summary>Backlog #37: an Alt+drag zone began outside zone-edit mode (the app keeps Alt's release from opening a menu).</summary>
        public event Action AltZoneStarted;

        /// <summary>A well was double-clicked: open its folder (Phase 13).</summary>
        public event Action<Well> WellOpenRequested;
        /// <summary>Icons were dropped on a well: items, well, Ctrl held (copy). They stay where they were on the canvas.</summary>
        public event Action<IReadOnlyList<CanvasItem>, Well, bool> DroppedOnWell;
        /// <summary>Phase 16: files dropped on a machine area's header, to copy to its computer.</summary>
        public event Action<IReadOnlyList<CanvasItem>, Zone> DroppedOnMachine;
        /// <summary>Phase 16: the ✕ on a machine area's header: cancel its copy.</summary>
        public event Action<Zone> MachineCancelRequested;
        /// <summary>Phase 16: whether a machine area takes files now (its computer is online, not this one).</summary>
        public Func<Zone, bool> MachineAccepts;

        private readonly CanvasScene _scene;
        private readonly KineticCamera _camera;
        private readonly ZoneSet _zones;
        private readonly HashSet<CanvasItem> _selected = new HashSet<CanvasItem>();
        private readonly MagneticSnap _snap = new MagneticSnap();

        private Mode _mode;
        private double _startCanvasX, _startCanvasY;
        private int _startScreenX, _startScreenY, _lastScreenX, _lastScreenY;
        private double _lastEventTime;
        private bool _movedPastThreshold;
        private bool _pressInPeriphery;

        private CanvasItem _pressItem;
        private bool _toggleOnClick;
        private List<(CanvasItem item, double x, double y)> _dragOrigins;
        private (double x, double y) _primaryOrigin;
        private HashSet<CanvasItem> _bandBase;

        private ZoneHit _zoneHit;
        private CanvasRect _zoneStart;

        private CanvasItem _lastClickItem;
        private double _lastClickTime;   // press time of the last plain click (Windows measures double-clicks press-to-press)
        private double _pressTime;
        private int _lastClickX, _lastClickY;

        /// <summary>Converts a screen point (physical pixels) to canvas coordinates using the current camera.</summary>
        public Func<int, int, (double x, double y)> ScreenToCanvas;
        public Func<float> DpiScale;

        // Fisheye (§6.7). All optional; null = normal behavior.
        /// <summary>False where icons and zones can't be touched (the fisheye periphery): a press there just pans.</summary>
        public Func<int, int, bool> CanTouchItemsAt;
        /// <summary>Keeps the point that drives an icon drag or rubber band inside the touchable area.</summary>
        public Func<int, int, (int x, int y)> ClampPointer;
        /// <summary>Camera velocity (canvas units/s) while dragging icons with the pointer at a screen point.</summary>
        public Func<int, int, (double vx, double vy)> EdgeScroll;
        private bool _edgeScrolling;

        /// <summary>
        /// Something drawn above the canvas that takes dropped icons (a pinned plugin instance), at a screen point, or null.
        /// Checked before canvas items, since it covers them.
        /// </summary>
        public Func<int, int, object> OverlayDropTarget;
        /// <summary>The overlay target under a dragged selection right now, or null.</summary>
        public object OverlayTarget { get; private set; }
        /// <summary>Icons dropped onto an overlay target: items, target, Ctrl held. They stay where they were on the canvas.</summary>
        public event Action<IReadOnlyList<CanvasItem>, object, bool> DroppedOnOverlay;

        public event Action Changed;
        public event Action<IReadOnlyList<CanvasItem>> ItemsMoved;
        /// <summary>#72 (Phase 40): while <see cref="ItemsMoved"/> is raised, where the moved items were at the press.</summary>
        public IReadOnlyList<(CanvasItem item, double x, double y)> MoveOrigins =>
            (IReadOnlyList<(CanvasItem, double, double)>)_dragOrigins ?? Array.Empty<(CanvasItem, double, double)>();
        public event Action<CanvasItem> OpenRequested;
        /// <summary>Zone geometry/settings changed (persist + recompute membership).</summary>
        public event Action ZonesChanged;
        /// <summary>Backlog #4: icons outside zones snap to the canvas grid (the desktop's setting).</summary>
        public Func<bool> SnapToCanvasGrid;
        /// <summary>#89 (Phase 35): the canvas grid's step (0 = icon slots; see IconGrid.Steps).</summary>
        public Func<double> CanvasGridStep;
        /// <summary>Backlog #35: a click (no drag) in the fisheye periphery, at a screen point: the owner moves the lens there.</summary>
        public event Action<int, int> PeripheryClicked;
        /// <summary>The rule chip of a zone was clicked in zone-edit mode (Phase 7 B2).</summary>
        public event Action<Zone> RuleEditRequested;

        public bool IsActive => _mode != Mode.Idle;

        // ── Phase 20 (#11): an icon drag that leaves the canvas for another program ──

        /// <summary>Icons are being dragged (on the canvas, or parked while they're dragged out to another program).</summary>
        public bool DraggingItems => _mode == Mode.DragItems;
        public IReadOnlyList<CanvasItem> DraggedItems => _mode == Mode.DragItems ? _dragOrigins.Select(o => o.item).ToList() : new List<CanvasItem>();
        private bool _parked;

        /// <summary>
        /// The drag went out to another program: the icons go back where they started (Windows' drag image follows the
        /// pointer instead) until it comes back over the canvas, when the next move picks them up again.
        /// </summary>
        public void ParkDrag()
        {
            if (_mode != Mode.DragItems) return;
            _parked = true;
            foreach (var (item, x0, y0) in _dragOrigins) _scene.MoveTo(item, x0, y0);
            DropTarget = null;
            OverlayTarget = null;
            _zones.Wells.DropTarget = null;
            _zones.MachineDropTarget = null;
            Changed?.Invoke();
        }
        public bool IsAnimating => _mode == Mode.DragItems && (_snap.IsAnimating || _edgeScrolling);

        /// <summary>The rubber-band rectangle being dragged (canvas units), or null.</summary>
        public CanvasRect? RubberBand { get; private set; }
        /// <summary>The zone being drawn in edit mode (canvas units), or null.</summary>
        public CanvasRect? ZonePreview { get; private set; }

        /// <summary>Canvas point and time of the last plain click (not a drag): where Ctrl+V puts pasted items.</summary>
        public (double x, double y, double t)? LastClick { get; private set; }

        /// <summary>The folder icon currently under a dragged selection (drawn highlighted), or null.</summary>
        public CanvasItem DropTarget { get; private set; }

        /// <summary>Items were dropped onto a folder icon: the owner moves (or, with Ctrl, copies) the files into it.</summary>
        public event Action<IReadOnlyList<CanvasItem>, CanvasItem, bool> DroppedOnFolder; // items, folder, copy (Ctrl held at release)
        public IReadOnlyCollection<CanvasItem> Selection => _selected;
        public MagneticSnap Snap => _snap;

        public CanvasInteraction(CanvasScene scene, KineticCamera camera, ZoneSet zones = null)
        {
            _scene = scene;
            _camera = camera;
            _zones = zones ?? new ZoneSet();
            _snap.NearestGridPoint = (x, y) =>
            {
                double size = _pressItem?.Size ?? CanvasScene.SmallIconSize;
                var zone = _zones.ZoneAt(x + size / 2, y + size / 2);
                if (zone != null) return zone.NearestGridPoint(x, y, size);
                return SnapToCanvasGrid?.Invoke() == true && _pressItem?.Kind != CanvasItemKind.Plugin && _pressItem?.Kind != CanvasItemKind.Note ? IconGrid.Nearest(x, y, size, CanvasGridStep?.Invoke() ?? 0) : ((double, double)?)null; // backlog #4 (icons only), #89 its step
            };
        }

        /// <returns>False when a right-button press has nothing to do here (the owner shows the context menu instead).</returns>
        public bool Down(int sx, int sy, InputModifiers mods, double t, MouseButton button = MouseButton.Left)
        {
            Cancel();
            var (cx, cy) = ScreenToCanvas(sx, sy);
            _startCanvasX = cx; _startCanvasY = cy;
            _startScreenX = _lastScreenX = sx; _startScreenY = _lastScreenY = sy;
            _lastEventTime = _pressTime = t;
            _movedPastThreshold = false;
            _pressInPeriphery = false;

            if (CanTouchItemsAt != null && !CanTouchItemsAt(sx, sy))
            {
                if (button == MouseButton.Right) return false;
                _mode = Mode.Pan; // the fisheye periphery is context only: no icons, zones or edits there
                _pressInPeriphery = true; // …but a click there brings the lens to it (backlog #35)
                _camera.BeginDrag(t);
                Changed?.Invoke();
                return true;
            }

            bool edit = _zones.EditMode;
            _zoneHit = _zones.HitTest(cx, cy);
            CanvasItem hit = null;
            PointerTarget target;
            if (edit)
            {
                // Edit mode is about zones only; icons are just content.
                switch (_zoneHit.Part)
                {
                    case ZonePart.Edge: target = PointerTarget.ZoneEdge; break;
                    case ZonePart.Body: target = PointerTarget.ZoneBody; break;
                    case ZonePart.None: target = PointerTarget.Blank; break;
                    default: target = PointerTarget.ZoneChrome; break;
                }
            }
            else if (_zoneHit.Part == ZonePart.CollapseButton || _zoneHit.Part == ZonePart.Bundle || _zoneHit.Part == ZonePart.MachineCancel)
            {
                target = PointerTarget.ZoneChrome;
            }
            else
            {
                hit = _scene.HitTest(cx, cy);
                target = hit != null ? PointerTarget.Item : PointerTarget.Blank; // a zone's body is background for icons
            }

            // Phase 13: wells (under the icons, so an icon over a well wins). Not in zone-edit mode.
            if (!edit && hit == null && target == PointerTarget.Blank && _zones.Wells.HitTest(cx, cy) is var (wellGroup, well) && wellGroup != null)
            {
                if (button == MouseButton.Right) return false; // a right-press on wells is their menu, not a selection box
                _wellGroup = wellGroup;
                _well = well;
                if (well == null)
                {
                    _mode = Mode.DragWellGroup; // the empty space between wells moves the whole group
                    _wellGroupStart = (wellGroup.X, wellGroup.Y);
                }
                else if (well == _lastClickWell && t - _lastClickTime <= GetDoubleClickTime() / 1000.0 &&
                         Math.Abs(sx - _lastClickX) <= GetSystemMetrics(SM_CXDOUBLECLK) / 2 && Math.Abs(sy - _lastClickY) <= GetSystemMetrics(SM_CYDOUBLECLK) / 2)
                {
                    _lastClickWell = null;
                    _mode = Mode.Swallow;
                    WellOpenRequested?.Invoke(well); // double-click: its folder in Explorer
                    return true;
                }
                else
                {
                    _mode = Mode.PendingWell;
                    var r = WellSet.CellRect(wellGroup, well.Col, well.Row);
                    _wellGrab = (cx - r.X, cy - r.Y);
                }
                ClearSelection();
                Changed?.Invoke();
                return true;
            }

            if (button == MouseButton.Right)
            {
                if (InputBindings.GetActionForInput(MouseButton.Right, mods, target, edit) != CanvasAction.RubberBandSelect) return false;
                _mode = Mode.RubberBand;
                if ((mods & InputModifiers.Ctrl) == 0) ClearSelection();
                _bandBase = new HashSet<CanvasItem>(_selected);
                Changed?.Invoke();
                return true;
            }

            if (hit != null && hit == _lastClickItem && t - _lastClickTime <= GetDoubleClickTime() / 1000.0 &&
                Math.Abs(sx - _lastClickX) <= GetSystemMetrics(SM_CXDOUBLECLK) / 2 && Math.Abs(sy - _lastClickY) <= GetSystemMetrics(SM_CYDOUBLECLK) / 2)
            {
                _lastClickItem = null;
                _mode = Mode.Swallow; // the rest of this press belongs to the double-click
                OpenRequested?.Invoke(hit);
                return true;
            }

            switch (InputBindings.GetActionForInput(MouseButton.Left, mods, target, edit))
            {
                case CanvasAction.ItemPress:
                    _mode = Mode.PendingItem;
                    _pressItem = hit;
                    _toggleOnClick = (mods & InputModifiers.Ctrl) != 0;
                    if (!_toggleOnClick && !hit.IsSelected)
                    {
                        ClearSelection();
                        Select(hit, true);
                    }
                    break;

                case CanvasAction.RubberBandSelect:
                    _mode = Mode.RubberBand;
                    if ((mods & InputModifiers.Ctrl) == 0) ClearSelection();
                    _bandBase = new HashSet<CanvasItem>(_selected);
                    break;

                case CanvasAction.Pan:
                    _mode = Mode.Pan;
                    _camera.BeginDrag(t);
                    break;

                case CanvasAction.ZoneClick:
                    _mode = Mode.ZoneClick;
                    break;

                case CanvasAction.CreateZone:
                    _mode = Mode.CreateZone;
                    if (!edit) { ClearSelection(); AltZoneStarted?.Invoke(); } // #37: Alt+drag, outside zone-edit mode
                    break;

                case CanvasAction.MoveZone:
                    _mode = Mode.MoveZone;
                    _zoneStart = _zoneHit.Zone.Bounds;
                    _dragOrigins = _scene.Items.Where(i => i.Zone == _zoneHit.Zone).Select(i => (i, i.X, i.Y)).ToList();
                    break;

                case CanvasAction.ResizeZone:
                    _mode = Mode.ResizeZone;
                    _zoneStart = _zoneHit.Zone.Bounds;
                    break;

                default:
                    _mode = Mode.Swallow;
                    break;
            }
            Changed?.Invoke();
            return true;
        }

        /// <summary>A press that can only pan (a finger drag, Phase 6 E2): no item press, rubber band or zone edit.</summary>
        public void BeginPan(int sx, int sy, double t)
        {
            Cancel();
            var (cx, cy) = ScreenToCanvas(sx, sy);
            _startCanvasX = cx; _startCanvasY = cy;
            _startScreenX = _lastScreenX = sx; _startScreenY = _lastScreenY = sy;
            _lastEventTime = _pressTime = t;
            _movedPastThreshold = false;
            _pressInPeriphery = CanTouchItemsAt != null && !CanTouchItemsAt(sx, sy); // a finger tap there moves the lens too
            _mode = Mode.Pan;
            _camera.BeginDrag(t);
            Changed?.Invoke();
        }

        public void Move(int sx, int sy, double t)
        {
            _parked = false; // back on the canvas (#11)
            int dx = sx - _lastScreenX, dy = sy - _lastScreenY;
            double dt = t - _lastEventTime;
            _lastScreenX = sx; _lastScreenY = sy;
            _lastEventTime = t;
            if (!_movedPastThreshold &&
                (Math.Abs(sx - _startScreenX) > GetSystemMetrics(SM_CXDRAG) || Math.Abs(sy - _startScreenY) > GetSystemMetrics(SM_CYDRAG)))
                _movedPastThreshold = true;

            // Everything that places something on the canvas stays within the 1:1 area (fisheye), so the canvas point under
            // the pointer is where it's actually drawn. Only panning uses the raw pointer.
            var (ptrX, ptrY) = ClampPointer != null && _mode != Mode.Pan ? ClampPointer(sx, sy) : (sx, sy);
            var (cx, cy) = ScreenToCanvas(ptrX, ptrY);
            switch (_mode)
            {
                case Mode.Pan:
                    // Like a blank-space drag in Explorer, panning drops the selection, so nothing off-screen can be hit
                    // by a later Delete / Enter / Ctrl+X.
                    if (_movedPastThreshold && _selected.Count > 0) ClearSelection();
                    if (dx != 0 || dy != 0)
                    {
                        float scale = DpiScale();
                        _camera.DragBy(dx / scale, dy / scale, t);
                    }
                    break;

                case Mode.PendingItem:
                    if (!_movedPastThreshold) break;
                    if (!_pressItem.IsSelected) Select(_pressItem, true); // Ctrl-drag of an unselected item drags it too
                    _dragOrigins = _selected.Select(i => (i, i.X, i.Y)).ToList();
                    foreach (var (item, _, _) in _dragOrigins.OrderBy(o => o.item.Z)) _scene.BringToFront(item);
                    _primaryOrigin = (_pressItem.X, _pressItem.Y);
                    _snap.Reset(_pressItem.X, _pressItem.Y);
                    _mode = Mode.DragItems;
                    goto case Mode.DragItems;

                case Mode.DragItems:
                {
                    // The pressed item drives the drag (and the snap); the rest of the selection keeps its offsets.
                    _snap.SetTarget(_primaryOrigin.x + (cx - _startCanvasX), _primaryOrigin.y + (cy - _startCanvasY), dt);
                    // A folder icon under the pointer (that isn't itself being dragged) is a drop target: dropping there moves
                    // the files into it, like Explorer. Only real folders count.
                    var dragged = _dragOrigins.Select(o => o.item).ToList();
                    OverlayTarget = OverlayDropTarget?.Invoke(sx, sy);
                    DropTarget = OverlayTarget != null ? null : _scene.HitTestWhere(cx, cy, i => (i.IsFolder && i.Kind == CanvasItemKind.File || i.Kind == CanvasItemKind.Plugin || i.Kind == CanvasItemKind.VirtualDesktop
                        || i.Kind == CanvasItemKind.Launcher && dragged.Any(d => d.Kind == CanvasItemKind.File && d.Path != null) // Phase 37: files dropped on a launcher icon open in a new window of it
                        || i.Kind == CanvasItemKind.ShellFolder && i.Path == Shell.DesktopShellIcons.RecycleBin && dragged.Any(d => d.Kind == CanvasItemKind.File)) && !dragged.Contains(i)); // Phase 19: the Recycle Bin takes files
                    // Phase 13: a well under the pointer takes files (not plugin instances); one whose folder is gone doesn't.
                    var well = OverlayTarget == null && DropTarget == null && dragged.Any(i => i.Kind == CanvasItemKind.File && i.Path != null) ? _zones.Wells.WellAt(cx, cy) : null;
                    _zones.Wells.DropTarget = well != null && !well.Missing ? well : null;
                    // Phase 16: a machine area's header copies files to its computer (its body is just a zone).
                    var machine = OverlayTarget == null && DropTarget == null && _zones.Wells.DropTarget == null && dragged.Any(i => i.Kind == CanvasItemKind.File && i.Path != null)
                        ? _zones.MachineHeaderAt(cx, cy) : null;
                    _zones.MachineDropTarget = machine != null && MachineAccepts?.Invoke(machine) == true ? machine : null;
                    ApplyDrag();
                    break;
                }

                case Mode.PendingWell:
                    if (!_movedPastThreshold) break;
                    _mode = Mode.DragWell;
                    goto case Mode.DragWell;

                case Mode.DragWell:
                {
                    // The well follows the pointer from cell to cell of its own group (it only ever lands on a cell).
                    var (col, row) = WellSet.CellNear(_wellGroup, cx - _wellGrab.x, cy - _wellGrab.y);
                    _zones.Wells.Dragging = (_wellGroup, _well, Math.Max(0, col), row);
                    Changed?.Invoke();
                    break;
                }

                case Mode.DragWellGroup:
                    if (!_movedPastThreshold) break;
                    _zones.Wells.Moving = _wellGroup; // its outline stays shown while it moves
                    _zones.Wells.MoveGroup(_wellGroup, _wellGroupStart.x + (cx - _startCanvasX), _wellGroupStart.y + (cy - _startCanvasY));
                    Changed?.Invoke();
                    break;

                case Mode.RubberBand:
                {
                    var band = CanvasRect.FromCorners(_startCanvasX, _startCanvasY, cx, cy);
                    RubberBand = band;
                    var inBand = new List<CanvasItem>();
                    _scene.Query(band, inBand);
                    var want = new HashSet<CanvasItem>(_bandBase);
                    want.UnionWith(inBand);
                    foreach (var item in _selected.Where(i => !want.Contains(i)).ToList()) Select(item, false);
                    foreach (var item in want) Select(item, true);
                    Changed?.Invoke();
                    break;
                }

                case Mode.CreateZone:
                    if (!_movedPastThreshold) break;
                    ZonePreview = _zones.ConstrainCreate(_startCanvasX, _startCanvasY, cx, cy);
                    Changed?.Invoke();
                    break;

                case Mode.MoveZone:
                {
                    var r = _zones.ConstrainMove(_zoneHit.Zone, _zoneStart, cx - _startCanvasX, cy - _startCanvasY);
                    ZoneSet.SetBounds(_zoneHit.Zone, r);
                    double ox = r.X - _zoneStart.X, oy = r.Y - _zoneStart.Y; // members ride along with the zone
                    foreach (var (item, x0, y0) in _dragOrigins) _scene.MoveTo(item, x0 + ox, y0 + oy);
                    Changed?.Invoke();
                    break;
                }

                case Mode.ResizeZone:
                {
                    // Keep the grab offset: the edge moves by however much the pointer moved.
                    double ddx = cx - _startCanvasX, ddy = cy - _startCanvasY;
                    var e = _zoneHit.Edges;
                    double px = (e & ZoneEdges.Left) != 0 ? _zoneStart.X + ddx : _zoneStart.Right + ddx;
                    double py = (e & ZoneEdges.Top) != 0 ? _zoneStart.Y + ddy : _zoneStart.Bottom + ddy;
                    ZoneSet.SetBounds(_zoneHit.Zone, _zones.ConstrainResize(_zoneHit.Zone, _zoneStart, e, px, py));
                    Changed?.Invoke();
                    break;
                }
            }
        }

        /// <summary>Per-frame step (the snap's catch-up ease is time-based, not pointer-driven).</summary>
        public void Tick(double dt)
        {
            if (_parked) return; // #11: dragged out to another program
            if (_mode == Mode.DragItems && EdgeScroll != null)
            {
                // Fisheye: dragging an icon out toward the periphery scrolls the lens after it (§6.7), so the icon can be
                // carried anywhere without ever being dropped outside the 1:1 region.
                var (vx, vy) = EdgeScroll(_lastScreenX, _lastScreenY);
                dt = Math.Min(dt, 0.1); // after a stalled frame, don't jump the camera (and the dragged icon) far
                double camX = _camera.X, camY = _camera.Y;
                if (vx != 0 || vy != 0) _camera.MoveTo(camX + vx * dt, camY + vy * dt);
                // Clamped at the canvas edge: not moving, so not animating (or every frame would redraw for nothing).
                _edgeScrolling = _camera.X != camX || _camera.Y != camY;
                if (_edgeScrolling)
                {
                    Move(_lastScreenX, _lastScreenY, _lastEventTime + dt); // same pointer, new camera: the icon rides along
                    return;
                }
            }
            if (_mode != Mode.DragItems || !_snap.IsAnimating) return;
            _snap.Step(dt);
            ApplyDrag();
        }

        private void ApplyDrag()
        {
            double ox = _snap.X - _primaryOrigin.x, oy = _snap.Y - _primaryOrigin.y;
            foreach (var (item, x0, y0) in _dragOrigins) _scene.MoveTo(item, x0 + ox, y0 + oy);
            Changed?.Invoke();
        }

        public void Up(int sx, int sy, double t, InputModifiers modsAtRelease = InputModifiers.None)
        {
            Move(sx, sy, t);
            switch (_mode)
            {
                case Mode.Pan:
                    _camera.EndDrag(t);
                    if (!_movedPastThreshold && _pressInPeriphery) PeripheryClicked?.Invoke(sx, sy);
                    else if (!_movedPastThreshold)
                    {
                        ClearSelection(); // a plain click on blank canvas deselects
                        LastClick = (_startCanvasX, _startCanvasY, t);
                    }
                    break;

                case Mode.PendingWell:
                    _lastClickWell = _well; // the first click of a possible double-click
                    _lastClickItem = null;
                    _lastClickTime = _pressTime;
                    _lastClickX = sx; _lastClickY = sy;
                    break;

                case Mode.DragWell:
                    if (_zones.Wells.Dragging is var (_, _, col, row)) { _zones.Wells.Dragging = null; _zones.Wells.Place(_wellGroup, _well, col, row); }
                    break;

                case Mode.DragWellGroup:
                    if (_movedPastThreshold) _zones.Wells.NotifyChanged(); // saved where it was left
                    break;

                case Mode.PendingItem:
                    if (_toggleOnClick) Select(_pressItem, !_pressItem.IsSelected);
                    _lastClickWell = null;
                    _lastClickItem = _pressItem;
                    _lastClickTime = _pressTime;
                    _lastClickX = sx; _lastClickY = sy;
                    LastClick = (_startCanvasX, _startCanvasY, t);
                    break;

                case Mode.DragItems:
                    if (OverlayTarget != null)
                    {
                        foreach (var (item, x0, y0) in _dragOrigins) _scene.MoveTo(item, x0, y0);
                        DroppedOnOverlay?.Invoke(_dragOrigins.Select(o => o.item).ToList(), OverlayTarget, (modsAtRelease & InputModifiers.Ctrl) != 0);
                    }
                    else if (DropTarget != null)
                    {
                        // Dropped onto a folder: put the icons back where they started (if the move is cancelled or fails,
                        // nothing is displaced; if it succeeds, the folder watcher removes them) and hand the files over.
                        foreach (var (item, x0, y0) in _dragOrigins) _scene.MoveTo(item, x0, y0);
                        DroppedOnFolder?.Invoke(_dragOrigins.Select(o => o.item).ToList(), DropTarget, (modsAtRelease & InputModifiers.Ctrl) != 0);
                    }
                    else if (_zones.Wells.DropTarget is Well well)
                    {
                        // Dropped onto a well (Phase 13): as with a folder, the icons go back and the files are handed over.
                        foreach (var (item, x0, y0) in _dragOrigins) _scene.MoveTo(item, x0, y0);
                        DroppedOnWell?.Invoke(_dragOrigins.Select(o => o.item).ToList(), well, (modsAtRelease & InputModifiers.Ctrl) != 0);
                    }
                    else if (_zones.MachineDropTarget is Zone machine)
                    {
                        // Phase 16: copied to that computer; the icons go back where they were (the files stay here).
                        foreach (var (item, x0, y0) in _dragOrigins) _scene.MoveTo(item, x0, y0);
                        DroppedOnMachine?.Invoke(_dragOrigins.Select(o => o.item).ToList(), machine);
                    }
                    else FinishItemDrag();
                    break;

                case Mode.RubberBand:
                    RubberBand = null;
                    break;

                case Mode.ZoneClick:
                    if (_zones.HitTest(ScreenToCanvas(sx, sy).x, ScreenToCanvas(sx, sy).y).Part == _zoneHit.Part) ActivateZoneChrome(_zoneHit);
                    break;

                case Mode.CreateZone:
                    if (ZonePreview is CanvasRect rect && _zones.Create(rect) != null) ZonesChanged?.Invoke();
                    ZonePreview = null;
                    break;

                case Mode.MoveZone:
                    if (_dragOrigins.Count > 0) ItemsMoved?.Invoke(_dragOrigins.Select(o => o.item).ToList());
                    ZonesChanged?.Invoke();
                    break;

                case Mode.ResizeZone:
                    ZonesChanged?.Invoke();
                    break;
            }
            ResetGesture();
        }

        /// <summary>Drop: icons that land in a grid zone settle on its nearest grid point (snap-to-grid layout policy).</summary>
        private void FinishItemDrag()
        {
            foreach (var (item, _, _) in _dragOrigins)
            {
                var zone = _zones.ZoneOf(item);
                if (zone?.NearestGridPoint(item.X, item.Y, item.Size) is (double gx, double gy)) _scene.MoveTo(item, gx, gy);
                else if (zone == null && item.Kind != CanvasItemKind.Plugin && item.Kind != CanvasItemKind.Note && SnapToCanvasGrid?.Invoke() == true)
                {
                    var (cx, cy) = IconGrid.Nearest(item.X, item.Y, item.Size, CanvasGridStep?.Invoke() ?? 0);
                    _scene.MoveTo(item, cx, cy);
                }
            }
            ItemsMoved?.Invoke(_dragOrigins.Select(o => o.item).ToList());
        }

        private void ActivateZoneChrome(ZoneHit hit)
        {
            var z = hit.Zone;
            switch (hit.Part)
            {
                case ZonePart.LayoutChip: CycleLayout(z); break;
                case ZonePart.OutlineChip: z.OutlineMode = (ZoneOutlineMode)(((int)z.OutlineMode + 1) % 3); break;
                case ZonePart.StyleChip: z.OutlineStyle = z.OutlineStyle == ZoneOutlineStyle.Panel ? ZoneOutlineStyle.Border : ZoneOutlineStyle.Panel; break;
                case ZonePart.RuleChip: RuleEditRequested?.Invoke(z); return; // Phase 7 B2: the owner opens the rule editor
                case ZonePart.DeleteButton: _zones.Remove(z); break; // members simply stay where they are
                case ZonePart.CollapseButton: z.Collapsed = true; ClearSelection(); break;
                case ZonePart.Bundle: z.Collapsed = false; break;
                case ZonePart.MachineCancel: MachineCancelRequested?.Invoke(z); return;
                default: return;
            }
            ZonesChanged?.Invoke();
        }

        /// <summary>Layout chip presets: Free → small-icon grid → large-icon grid → square grid → Free.</summary>
        public static readonly (double w, double h)[] GridPresets = { (180, 32), (128, 96), (64, 64) };

        private static void CycleLayout(Zone z)
        {
            if (z.Layout == ZoneLayout.Free) { z.Layout = ZoneLayout.Grid; (z.GridWidth, z.GridHeight) = GridPresets[0]; return; }
            int i = Array.FindIndex(GridPresets, p => p.w == z.GridWidth && p.h == z.GridHeight);
            if (i < 0 || i == GridPresets.Length - 1) { z.Layout = ZoneLayout.Free; return; }
            (z.GridWidth, z.GridHeight) = GridPresets[i + 1];
        }

        /// <summary>Abandons the current gesture (lost button-up). Drags keep where they got to and are reported.</summary>
        public void Cancel()
        {
            if (_mode == Mode.Idle) return;
            if (_mode == Mode.Pan) _camera.EndDrag(double.MaxValue / 4); // late release → no fling
            if (_mode == Mode.DragItems) FinishItemDrag();
            if (_mode == Mode.DragWellGroup && _movedPastThreshold) _zones.Wells.NotifyChanged(); // a moved group keeps its place
            if (_mode == Mode.MoveZone || _mode == Mode.ResizeZone)
            {
                if (_mode == Mode.MoveZone && _dragOrigins.Count > 0) ItemsMoved?.Invoke(_dragOrigins.Select(o => o.item).ToList());
                ZonesChanged?.Invoke();
            }
            ResetGesture();
        }

        private void ResetGesture()
        {
            RubberBand = null;
            DropTarget = null;
            _zones.Wells.DropTarget = null; // Phase 13
            _parked = false; // Phase 20
            _zones.MachineDropTarget = null; // Phase 16
            _zones.Wells.Dragging = null; // an unfinished well drag puts the well back
            _zones.Wells.Moving = null;
            _wellGroup = null;
            _well = null;
            OverlayTarget = null;
            ZonePreview = null;
            _edgeScrolling = false;
            _mode = Mode.Idle;
            _pressItem = null;
            _dragOrigins = null;
            Changed?.Invoke();
        }

        public void SelectAll(IEnumerable<CanvasItem> items)
        {
            foreach (var item in items) Select(item, true);
            Changed?.Invoke();
        }

        /// <summary>Right-click on an unselected item: it becomes the only selection (like Explorer).</summary>
        public void SelectOnly(CanvasItem item)
        {
            ClearSelection();
            Select(item, true);
            Changed?.Invoke();
        }

        public void ClearSelection()
        {
            foreach (var item in _selected) item.IsSelected = false;
            _selected.Clear();
        }

        /// <summary>Drops items that are no longer selectable (deleted, or hidden inside a collapsed zone).</summary>
        public void PruneSelection(Func<CanvasItem, bool> stillPresent)
        {
            foreach (var item in _selected.Where(i => !stillPresent(i)).ToList()) Select(item, false);
        }

        private void Select(CanvasItem item, bool on)
        {
            item.IsSelected = on;
            if (on) _selected.Add(item); else _selected.Remove(item);
        }

        private const int SM_CXDOUBLECLK = 36, SM_CYDOUBLECLK = 37, SM_CXDRAG = 68, SM_CYDRAG = 69;
        [DllImport("user32")] private static extern uint GetDoubleClickTime();
        [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    }
}
