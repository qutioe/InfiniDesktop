using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;
using InfiniDesktop.Native;
using InfiniDesktop.Portals;
using InfiniDesktop.Shell;
using Vortice.Direct2D1;

namespace InfiniDesktop
{
    /// <summary>
    /// Portals (design doc §6.5, Phase 3 draft P1–P8): live, screen-pinned windows onto other folders' desktops, owned by
    /// the desktop they sit on.
    /// </summary>
    internal sealed partial class AppController
    {

        private const int CmdOpenPortal = ShellContextMenu.FirstCustomId + 16;
        private const int CmdPortalGoTo = ShellContextMenu.FirstCustomId + 17, CmdPortalFullscreen = ShellContextMenu.FirstCustomId + 18,
                          CmdPortalClose = ShellContextMenu.FirstCustomId + 19, CmdPortalAnchor = ShellContextMenu.FirstCustomId + 20;

        // ───────────────────────── Lifecycle ─────────────────────────

        /// <summary>Opens the portals saved with the current desktop.</summary>
        private void LoadPortals()
        {
            if (_source == null) return;
            _v.SkippedPortals.Clear();
            foreach (var r in _source.SavedPortals.ToList())
            {
                // #14: a desktop live on a monitor (or in another portal) isn't opened twice; the portal stays in the layout.
                if (LiveElsewhere(r.Target)) { _v.SkippedPortals.Add(r); Log.Info($"Portal onto {r.Target} not opened: that desktop is already live"); continue; }
                var opened = OpenPortal(r.Target, r.X, r.Y, r.Width, r.Height, r.CameraX, r.CameraY, r.Fullscreen);
                if (opened != null && r.Anchored) { opened.Anchored = true; opened.AX = r.AX; opened.AY = r.AY; opened.FollowCanvas(_camera.X, _camera.Y); } // #34
            }
        }

        /// <summary>Closes all portals (e.g. leaving this desktop). Their state was saved as it changed.</summary>
        private void ClosePortals()
        {
            foreach (var p in _portals) { UnloadPluginInstances(p.Scene); p.Dispose(); }
            _portals.Clear();
            _activePortal = null;
        }

        private Portal OpenPortal(string target, double x, double y, double w, double h, double? camX = null, double? camY = null, bool fullscreen = false)
        {
            if (_portals.Any(p => NavigationModel.Same(p.Target, target))) { Log.Info($"Portal onto {target} is already open; skipped"); return null; }
            if (string.IsNullOrEmpty(target) || !DesktopExists(target))
            {
                Log.Info($"Portal target missing, skipped: {target}");
                return null;
            }
            var p = new Portal
            {
                Target = NavigationModel.Normalize(target),
                X = x, Y = y, Width = w, Height = h, Fullscreen = fullscreen,
                Scene = new CanvasScene { MeasureLabel = MeasureLabel },
                Zones = new ZoneSet(),
                Title = _nav?.Label(target) ?? System.IO.Path.GetFileName(target),
            };
            p.FitToView(_camera.ViewWidth, _camera.ViewHeight);
            p.SyncCameraViewport(_camera.ViewWidth, _camera.ViewHeight);

            p.Source = CreateSource(p.Target, p.Scene, p.Zones);
            p.Source.SceneChanged += () => RefreshPortal(p);
            p.Source.LoadLayout();
            p.Camera.SetCanvas(p.Scene.Width, p.Scene.Height); // #8: its own desktop's shape
            p.Zones.SetCanvas(p.Scene.Width, p.Scene.Height);
            p.Camera.Policy = p.Source.Pan; // Phase 11: the portal pans the way its desktop does (pages sized to the portal)
            p.Zones.Load(p.Source.SavedZones);
            p.Zones.Wells.Load(p.Source.SavedWells); // Phase 13
            p.Background = ResolveBackground(p.Source);
            p.Source.ZoneAreas = () => p.Zones.Zones.Select(z => z.Bounds).Concat(p.Zones.Wells.Groups.Select(g => g.Bounds)); // and wells (Phase 13)
            if (camX is double cx && camY is double cy) p.Camera.MoveTo(cx, cy);
            else if (p.Source.SavedCameraX is double sx && p.Source.SavedCameraY is double sy) p.Camera.MoveTo(sx, sy);
            else p.Camera.CenterOn(p.Scene.Width / 2, p.Scene.Height / 2);
            p.Camera.SnapToPageNow(); // a paged desktop shows a page
            p.Source.PlacementArea = () => p.Camera.ViewRect;
            p.Source.Start();
            LoadPluginInstances(p.Source, p.Scene, live: true, mainDesktop: false); // interactive inside portals (E5)
            RefreshPortal(p);

            _portals.Add(p);
            Log.Info($"Portal opened: {p.Target}");
            Invalidate();
            return p;
        }

        private void RefreshPortal(Portal p)
        {
            p.Zones.UpdateMembership(p.Scene.Items);
            p.Zones.Animate(1); // portals don't hover: settle outline opacities straight to their resting state
            p.ContentStale = true;
            Invalidate();
        }

        /// <summary>"Open as portal" on a folder icon: top-left at the click point, default size, clamped to the screen.</summary>
        private void CreatePortal(string target, double dipX, double dipY)
        {
            if (NavigationModel.Same(target, _currentFolder)) return; // a window onto the desktop you're on is pointless
            // One portal per folder: two would load the same layout (and plugin instances) twice and overwrite each other's saves.
            if (_portals.FirstOrDefault(p => NavigationModel.Same(p.Target, target)) is Portal open) { BringToFront(open); Invalidate(); return; }
            if (LiveElsewhere(target)) { Log.Info($"No portal onto {target}: it's on another monitor"); return; } // #14: the same reason
            var p = OpenPortal(target, dipX, dipY, Portal.DefaultWidth, Portal.DefaultHeight);
            if (p == null) return;
            _activePortal = p;
            SavePortals();
        }

        private void ClosePortal(Portal p)
        {
            _portals.Remove(p);
            if (_activePortal == p) _activePortal = null;
            UnloadPluginInstances(p.Scene);
            p.Dispose();
            SavePortals();
            Invalidate();
        }

        private void SavePortals()
        {
            _source?.PortalsChanged(_portals.Select(p => p.ToRecord()).Concat(_v.SkippedPortals)); // skipped ones stay (#14)
            NotifySurfaceState(); // #30: portal buttons show whether theirs is open
        }

        private void BringToFront(Portal p)
        {
            _portals.Remove(p);
            _portals.Add(p);
            _activePortal = p;
        }

        private void SetPortalFullscreen(Portal p, bool on)
        {
            p.Fullscreen = on;
            if (on) BringToFront(p);
            p.SyncCameraViewport(_camera.ViewWidth, _camera.ViewHeight);
            Log.Info($"Portal {(on ? "fullscreen" : "windowed")}: {p.Target}");
            SavePortals();
            Invalidate();
        }

        /// <summary>Esc: leave a fullscreen portal. Returns true if there was one.</summary>
        private bool ExitFullscreenPortal()
        {
            var p = _portals.LastOrDefault(x => x.Fullscreen);
            if (p == null) return false;
            SetPortalFullscreen(p, false);
            return true;
        }

        // ───────────────────────── Rendering ─────────────────────────

        /// <summary>Draws all portals onto <paramref name="rt"/> (screen space), re-rendering only stale content.</summary>
        private void DrawPortals(ID2D1RenderTarget rt)
        {
            var device = _surface.RenderTarget;
            if (device == null) return;
            double vw = _camera.ViewWidth, vh = _camera.ViewHeight;
            foreach (var p in _portals)
            {
                p.FollowCanvas(_camera.X, _camera.Y); // #34: anchored ones move with the canvas
                p.SyncCameraViewport(vw, vh);
                var c = Portal.ContentRect(p.Frame(vw, vh));
                if (p.Content != null && (Math.Abs(p.Content.Size.Width - c.Width) > 0.5 || Math.Abs(p.Content.Size.Height - c.Height) > 0.5))
                    p.DisposeContent();
                if (p.Content == null)
                {
                    var px = new System.Drawing.Size(Math.Max(1, (int)Math.Round(c.Width * _dpiScale)), Math.Max(1, (int)Math.Round(c.Height * _dpiScale)));
                    p.Content = device.CreateCompatibleRenderTarget(new System.Drawing.SizeF((float)c.Width, (float)c.Height), px, null, CompatibleRenderTargetOptions.None);
                    p.ContentStale = true;
                }
                // A screen-fixed background shows the part behind the portal (B8b): moving the portal changes it.
                if (p.Background?.HasImage == true && p.Background.Settings.Parallax <= 0.001 && (p.DrawnAt.x != c.X || p.DrawnAt.y != c.Y)) p.ContentStale = true;
                if (p.ContentStale)
                {
                    p.ContentStale = false;
                    p.DrawnAt = (c.X, c.Y);
                    p.Content.BeginDraw();
                    _renderer.DrawDesktopInto(p.Content, p.Scene, p.Zones, p.Camera.X, p.Camera.Y, c.Width, c.Height, _dpiScale,
                                              background: p.Background ?? ResolveBackground(p.Source), screenFrame: (c.X, c.Y, vw, vh),
                                              edgeDots: ViewMode == DisplayMode.EdgeDots); // #40
                    p.Content.EndDraw();
                }
                _renderer.DrawPortal(rt, p, p.Content.Bitmap, vw, vh, p == _activePortal);
            }
        }

        /// <summary>Per frame: portal cameras coast. Returns true if any portal needs drawing or is still moving.</summary>
        private bool StepPortals(double dt)
        {
            bool busy = false;
            foreach (var p in _portals)
            {
                if (p.Camera.Step(dt)) p.ContentStale = true;
                busy |= p.ContentStale || p.Camera.IsCoasting || p.Camera.IsDragging;
            }
            return busy;
        }

        /// <summary>Marks portal content for redrawing: the portal showing <paramref name="scene"/>, or all of them (null).</summary>
        private void InvalidatePortalContent(CanvasScene scene = null)
        {
            foreach (var p in _portals) if (scene == null || p.Scene == scene) p.ContentStale = true;
        }

        // ───────────────────────── Input ─────────────────────────

        private (double x, double y) ToScreenDip(int sx, int sy)
        {
            RECT host = _host?.ScreenRect ?? default;
            return ((sx - host.Left) / _dpiScale, (sy - host.Top) / _dpiScale);
        }

        /// <summary>The topmost portal (and which part of it) under a screen point.</summary>
        private (Portal portal, PortalPart part) PortalAt(int sx, int sy)
        {
            var (x, y) = ToScreenDip(sx, sy);
            for (int i = _portals.Count - 1; i >= 0; i--)
            {
                _portals[i].FollowCanvas(_camera.X, _camera.Y); // #34
                var part = _portals[i].HitTest(x, y, _camera.ViewWidth, _camera.ViewHeight);
                if (part != PortalPart.None) return (_portals[i], part);
            }
            return (null, PortalPart.None);
        }

        /// <summary>The item under a screen point inside a portal's content, in that portal's scene.</summary>
        private CanvasItem PortalItemAt(Portal p, int sx, int sy)
        {
            var (x, y) = ToScreenDip(sx, sy);
            var c = Portal.ContentRect(p.Frame(_camera.ViewWidth, _camera.ViewHeight));
            return p.Scene.HitTest(p.Camera.X + (x - c.X), p.Camera.Y + (y - c.Y));
        }

        private sealed class PortalGesture
        {
            public Portal Portal;
            public PortalPart Part;
            public double StartX, StartY, LastX, LastY;
            public double FrameX, FrameY, FrameW, FrameH;
            public bool Moved;
            public CanvasItem Item;
            // #39: dragging icons of this portal (its selection), inside it or out of it
            public bool Dragging;
            public List<(CanvasItem item, double x, double y)> Origins;
            public double GrabX, GrabY; // the press, in the portal's canvas units
            public int LastSx, LastSy;
            public bool Outside; // the pointer is outside this portal's content: a ghost follows it
            public bool WasSelected; // already selected at the press (Ctrl-click then deselects it)
        }

        private PortalGesture _portalGesture;
        private (Portal portal, CanvasItem item, double t)? _portalLastClick;

        /// <summary>Returns true if the press landed on a portal (the portal owns the whole press).</summary>
        private bool PortalDown(int sx, int sy, double t)
        {
            var (p, part) = PortalAt(sx, sy);
            if (p == null) return false;
            BringToFront(p);
            var (x, y) = ToScreenDip(sx, sy);
            _portalGesture = new PortalGesture
            {
                Portal = p, Part = part, StartX = x, StartY = y, LastX = x, LastY = y,
                FrameX = p.X, FrameY = p.Y, FrameW = p.Width, FrameH = p.Height,
            };
            if (part == PortalPart.Content)
            {
                var item = PortalItemAt(p, sx, sy);
                _portalGesture.Item = item;
                if (item == null) { ClearPortalSelection(p); p.Camera.BeginDrag(t); }
                else
                {
                    var c = Portal.ContentRect(p.Frame(_camera.ViewWidth, _camera.ViewHeight));
                    (_portalGesture.GrabX, _portalGesture.GrabY) = (p.Camera.X + (x - c.X), p.Camera.Y + (y - c.Y));
                    _portalGesture.WasSelected = item.IsSelected;
                    // #39: a press selects it (keeping the selection if it's already in it); Ctrl-click adds or removes, on release.
                    if (!item.IsSelected && (GetAsyncKeyState(0x11) & 0x8000) == 0) { ClearPortalSelection(p); item.IsSelected = true; p.ContentStale = true; }
                }
            }
            Invalidate();
            return true;
        }

        private void PortalMove(int sx, int sy, double t)
        {
            var g = _portalGesture;
            var p = g.Portal;
            var (x, y) = ToScreenDip(sx, sy);
            double dx = x - g.StartX, dy = y - g.StartY;
            if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4) g.Moved = true;
            switch (g.Part)
            {
                case PortalPart.TitleBar when !p.Fullscreen:
                    p.X = g.FrameX + dx; p.Y = g.FrameY + dy;
                    p.ClampToView(_camera.ViewWidth, _camera.ViewHeight);
                    if (p.Anchored) { p.AX = p.X + _camera.X; p.AY = p.Y + _camera.Y; } // #34: it stays put on the canvas where it's dropped
                    break;
                case PortalPart.ResizeGrip:
                    p.Width = g.FrameW + dx; p.Height = g.FrameH + dy;
                    p.ClampToView(_camera.ViewWidth, _camera.ViewHeight);
                    p.SyncCameraViewport(_camera.ViewWidth, _camera.ViewHeight);
                    break;
                case PortalPart.Content when g.Item == null:
                    p.Camera.DragBy(x - g.LastX, y - g.LastY, t); // canvas units are DIPs
                    p.ContentStale = true;
                    break;
                case PortalPart.Content when g.Moved:
                    PortalItemDrag(g, x, y);
                    break;
            }
            g.LastX = x; g.LastY = y;
            g.LastSx = sx; g.LastSy = sy;
            Invalidate();
        }

        // ───────────────────────── #39: icons dragged in, out of and between portals ─────────────────────────

        /// <summary>Clears the selection of a portal's icons (a portal keeps its own, apart from the canvas's).</summary>
        private static void ClearPortalSelection(Portal p)
        {
            bool any = false;
            foreach (var i in p.Scene.Items) if (i.IsSelected) { i.IsSelected = false; any = true; }
            if (any) p.ContentStale = true;
        }

        /// <summary>
        /// Inside its own portal the selected icons follow the pointer (they're placed there on release). Outside it they go
        /// back to their places and a label follows the pointer: released over the canvas or another portal, the files go there.
        /// </summary>
        private void PortalItemDrag(PortalGesture g, double x, double y)
        {
            var p = g.Portal;
            if (!g.Dragging)
            {
                g.Dragging = true;
                g.Origins = p.Scene.Items.Where(i => i.IsSelected && !i.Hidden).Select(i => (i, i.X, i.Y)).ToList();
                if (g.Origins.Count == 0) g.Origins.Add((g.Item, g.Item.X, g.Item.Y));
                foreach (var (item, _, _) in g.Origins) p.Scene.BringToFront(item);
            }
            var c = Portal.ContentRect(p.Frame(_camera.ViewWidth, _camera.ViewHeight));
            g.Outside = !c.Contains(x, y);
            double ox = g.Outside ? 0 : p.Camera.X + (x - c.X) - g.GrabX, oy = g.Outside ? 0 : p.Camera.Y + (y - c.Y) - g.GrabY;
            foreach (var (item, x0, y0) in g.Origins) p.Scene.MoveTo(item, x0 + ox, y0 + oy);
            p.ContentStale = true;
        }

        /// <summary>The label following the pointer while portal icons are dragged outside their portal.</summary>
        private void DrawPortalDragGhost(ID2D1RenderTarget rt)
        {
            var g = _portalGesture;
            if (g == null || !g.Dragging || !g.Outside) return;
            var paths = g.Origins.Where(o => o.item.Kind == CanvasItemKind.File && o.item.Path != null).Select(o => o.item.Path).ToList();
            if (paths.Count == 0) return;
            var (dx, dy) = ToScreenDip(g.LastSx, g.LastSy);
            _renderer.DrawDragGhost(rt, dx, dy, DragGhostText(paths));
        }

        /// <summary>
        /// The release of a portal icon drag. Inside its own portal: placed there. Over another folder's portal: moved into
        /// that folder. Over the canvas: moved into this desktop's folder at that spot (on a virtual desktop: added as
        /// references, the files stay). Ctrl copies. Elsewhere (another program, our panels): nothing.
        /// </summary>
        private void PortalItemDrop(PortalGesture g, int sx, int sy, bool copy)
        {
            var p = g.Portal;
            if (!g.Outside)
            {
                foreach (var (item, _, _) in g.Origins) p.Source?.ItemMoved(item);
                RefreshPortal(p);
                return;
            }
            var paths = g.Origins.Where(o => o.item.Kind == CanvasItemKind.File && o.item.Path != null && !o.item.Missing).Select(o => o.item.Path).ToList();
            if (paths.Count == 0) return;
            var (x, y) = ToScreenDip(sx, sy);
            var (other, part) = PortalAt(sx, sy);
            if (other != null && other != p && part == PortalPart.Content)
            {
                _lastUpPoint = (sx, sy);
                if (Virtual.VirtualPaths.IsVirtual(other.Target)) AddToVirtual(other.Target, paths);
                else DropIntoPortal(other, g.Origins.Select(o => o.item).ToList(), copy);
                return;
            }
            if (other != null || !IsCanvasPoint(new POINT { X = sx, Y = sy }) || _source == null) { Log.Info("Portal drag dropped outside the canvas: nothing to do"); return; }
            var (cx, cy) = (_camera.X + x, _camera.Y + y);
            if (CurrentVirtual != null) { AddToVirtual(_currentFolder, paths, (cx, cy)); return; }
            if (_source.Folder == null || paths.All(path => NavigationModel.Same(System.IO.Path.GetDirectoryName(path), _source.Folder))) return;
            _source.ExpectArrivals(paths.Select(System.IO.Path.GetFileName), cx, cy); // where they were dropped, even if they were here before
            Log.Info($"Drag of {paths.Count} item(s) from the portal onto {p.Target} to this desktop ({(copy ? "copy" : "move")})");
            ShellFileOperations.MoveOrCopyAsync(paths, _source.Folder, copy);
        }

        private void PortalUp(int sx, int sy, double t, Input.InputModifiers mods = Input.InputModifiers.None)
        {
            var g = _portalGesture;
            if (g == null) return;
            PortalMove(sx, sy, t);   // final position first (it reads the gesture)
            _portalGesture = null;
            var p = g.Portal;
            var hitNow = PortalAt(sx, sy);
            var now = hitNow.portal == p ? hitNow.part : PortalPart.None; // buttons act only if released over them
            switch (g.Part)
            {
                case PortalPart.TitleBar:
                case PortalPart.ResizeGrip:
                    if (g.Moved) SavePortals();
                    break;
                case PortalPart.CloseButton when now == PortalPart.CloseButton:
                    ClosePortal(p);
                    break;
                case PortalPart.FullscreenButton when now == PortalPart.FullscreenButton:
                    SetPortalFullscreen(p, !p.Fullscreen);
                    break;
                case PortalPart.Content when g.Item == null:
                    p.Camera.EndDrag(t);
                    if (g.Moved) SavePortals(); // remember where the portal was looking
                    break;
                case PortalPart.Content when g.Dragging:
                    PortalItemDrop(g, sx, sy, (mods & Input.InputModifiers.Ctrl) != 0); // #39
                    break;
                case PortalPart.Content when !g.Moved && (mods & Input.InputModifiers.Ctrl) != 0:
                    if (g.WasSelected) { g.Item.IsSelected = false; p.ContentStale = true; } // #39: Ctrl-click takes it out of the selection
                    else { g.Item.IsSelected = true; p.ContentStale = true; }
                    break;
                case PortalPart.Content when !g.Moved:
                    // Double-click opens the item through the shell (same rules as the main canvas).
                    if (_portalLastClick is var (lp, li, lt) && lp == p && li == g.Item && t - lt <= GetDoubleClickTime() / 1000.0)
                    {
                        _portalLastClick = null;
                        Open(g.Item);
                    }
                    else _portalLastClick = (p, g.Item, t);
                    break;
            }
            Invalidate();
        }

        /// <summary>Right-click inside a portal. Returns true if handled (the main canvas menu must not open).</summary>
        private bool PortalContextMenu(int sx, int sy, POINT pt, bool shift, bool ctrl)
        {
            var (p, part) = PortalAt(sx, sy);
            if (p == null) return false;
            BringToFront(p);
            Invalidate();
            IntPtr owner = _controlWindow.Handle;

            var item = part == PortalPart.Content ? PortalItemAt(p, sx, sy) : null;
            if (item != null && item.Kind == CanvasItemKind.File)
            {
                using (var menu = ShellContextMenu.ForItems(owner, new[] { item.Path }, extendedVerbs: shift))
                {
                    if (menu == null) return true;
                    var (id, verb) = menu.Track(pt);
                    if (id > 0 && !string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase)) menu.Invoke(id, pt, shift, ctrl);
                }
                return true;
            }

            var custom = new List<(int, string, bool)>
            {
                (CmdPortalGoTo, $"Go to {p.Title}", false),
                (CmdPortalFullscreen, "Fullscreen", p.Fullscreen),
                (CmdPortalAnchor, "Pan with the canvas", p.Anchored), // #34
                (CmdPortalToolbar, "Add a toolbar button for it", false), // #30
                (CmdPortalClose, "Close portal", false),
            };
            switch (TrackCustomOnlyMenu(owner, pt, custom))
            {
                case CmdPortalGoTo: NavigateTo(p.Target, TransitionKind.Forward); break;
                case CmdPortalFullscreen: SetPortalFullscreen(p, !p.Fullscreen); break;
                case CmdPortalToolbar: AddPortalShortcut(p); break; // #30
                case CmdPortalAnchor:
                    p.SetAnchored(!p.Anchored, _camera.X, _camera.Y);
                    if (!p.Anchored) p.ClampToView(_camera.ViewWidth, _camera.ViewHeight);
                    Log.Info($"Portal onto {p.Target}: {(p.Anchored ? "pans with the canvas" : "stays on the screen")}");
                    SavePortals();
                    Invalidate();
                    break;
                case CmdPortalClose: ClosePortal(p); break;
            }
            return true;
        }

        [System.Runtime.InteropServices.DllImport("user32")] private static extern uint GetDoubleClickTime();
    }
}
