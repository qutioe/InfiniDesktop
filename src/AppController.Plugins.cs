using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Input;
using InfiniDesktop.Native;
using InfiniDesktop.Navigation;
using InfiniDesktop.PluginSdk;
using InfiniDesktop.Plugins;
using InfiniDesktop.Portals;
using InfiniDesktop.Shell;
using Vortice.Direct2D1;

namespace InfiniDesktop
{
    /// <summary>
    /// Plugin instances on desktops (Phase 5; decisions in docs/phase5-plugin-decisions.md): loading and saving them with
    /// their desktop (D3), creating them (E2), the hover frame (E3), input routing (E4, also inside portals per E5),
    /// pinning (E1) and drag-and-drop between plugins and the canvas (D4).
    /// </summary>
    internal sealed partial class AppController
    {
        private PluginHost _plugins;

        private const int CmdAddPlugin = ShellContextMenu.FirstCustomId + 1200; // + plugin index (Phase 36: up to MaxAddPlugin; was 32, up to 16)
        private const int MaxAddPlugin = 100;
        private const int CmdShowWith = ShellContextMenu.FirstCustomId + 48;    // + plugin index (up to 16)
        private const int CmdPluginPin = ShellContextMenu.FirstCustomId + 64, CmdPluginClose = ShellContextMenu.FirstCustomId + 65,
                          CmdPluginRestart = ShellContextMenu.FirstCustomId + 66;
        // Phase 36 (#85): window commands (ids checked free: see the other partials' Cmd constants).
        private const int CmdWindowMinimize = ShellContextMenu.FirstCustomId + 1100, CmdWindowMaximize = ShellContextMenu.FirstCustomId + 1101,
                          CmdWindowTitleBar = ShellContextMenu.FirstCustomId + 1102,
                          CmdWindowFrameless = ShellContextMenu.FirstCustomId + 1103; // Phase 39

        private void InitPlugins()
        {
            var trust = new PluginTrust
            {
                Ask = m =>
                {
                    bool suspended = _claimsSuspended;
                    _claimsSuspended = true; // clicks on the dialog must reach it
                    try
                    {
                        ShellContextMenu.ForceForeground(_controlWindow.Handle);
                        return MessageBox.Show(
                            $"Allow the plugin “{m.Name}” to run?\n\n{m.ExecutablePath}\n\nPlugins run as you, with the same access to your files as any " +
                            "program you install. Only allow plugins you trust.",
                            "InfiniDesktop", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
                    }
                    finally { _claimsSuspended = suspended; }
                },
            };
            _plugins = new PluginHost(_dispatcher, trust)
            {
                MeasureText = t => _renderer.MeasurePluginText(t),
                HitTestText = (t, x, y) => _renderer.HitTestPluginText(t, x, y),
                Scale = PluginScale,
            };
            if (Environment.GetEnvironmentVariable("INFINI_TRUST_ALL_PLUGINS") == "1") Log.Info("TEST SWITCH INFINI_TRUST_ALL_PLUGINS: every plugin runs without asking (nothing is saved as approved)");
            Log.Info($"Plugins installed: {(_plugins.Manifests.Count == 0 ? "none" : string.Join(", ", _plugins.Manifests.Select(m => $"{m.Name} ({m.Id})")))}");
            _renderer.Plugins = _plugins;
            _plugins.ContentChanged += OnPluginContentChanged;
            _plugins.StateSaved += inst => InViewOf(inst, () => SavePluginInstances(inst.Scene));
            _plugins.ResizeRequested += (inst, w, h) => InViewOf(inst, () => { ResizePlugin(inst, w, h); SavePluginInstances(inst.Scene); });
            // A plugin may take the keyboard only right after the user pressed on it (not steal it at any time).
            _plugins.FocusRequested += inst => { if (inst.Live && DateTime.UtcNow - inst.LastPress < TimeSpan.FromSeconds(2)) FocusPlugin(inst); };
            _plugins.ImagesDropped += _renderer.ForgetPluginImages;
            LoadWindowIndex(); // Phase 36: every desktop's windows, for the window lists
            _plugins.OpenFileRequested += OpenPath;
            _plugins.OpenPluginRequested += OnOpenPluginRequested;
            _plugins.LiveWindowRequested += OnLiveWindowRequested; // #12
            _plugins.DragRequested += OnPluginDragRequested;
            _plugins.TitleChanged += inst => { OnPluginContentChanged(inst); WindowsChangedSoon(); }; // Phase 36 (#85)
            _plugins.FramelessRequested += (inst, on) => InViewOf(inst, () => SetFrameless(inst, on)); // Phase 39
            _plugins.CloseRequested += inst => { if (_plugins.Instances.Contains(inst)) InViewOf(inst, () => ClosePluginInstance(inst)); }; // Phase 39
        }

        // ───────────────────────── Loading / saving with their desktop (D3) ─────────────────────────

        /// <summary>
        /// Creates the instances saved with a desktop. <paramref name="live"/>: shown and interactive (the current desktop or a
        /// portal), so their plugins run (D1); the background preview only shows their last frames. Pinned instances exist
        /// only on the current desktop.
        /// </summary>
        private void LoadPluginInstances(FolderCanvasSource source, CanvasScene scene, bool live, bool mainDesktop, string only = null)
        {
            if (_plugins == null || source == null) return;
            var seen = new HashSet<string>();
            foreach (var rec in source.SavedPlugins.ToList())
            {
                if (!string.IsNullOrEmpty(rec.Id) && !seen.Add(rec.Id)) { Log.Info($"{source.DesktopId}: window {rec.Id} was saved twice; opened once"); continue; } // (layouts saved before 0.5)
                if (string.IsNullOrEmpty(rec.PluginId) || (rec.Pinned && !mainDesktop) || only != null && rec.Id != only) continue; // only: one window opened again (Phase 36)
                // #48: another computer's plugin runs locally on that computer, and through the agent of the computer with
                // that name elsewhere (whatever its address is now). It's saved back as it was (its address updated).
                string savedId = PluginIdentity.Current(rec.PluginId); // Phase 22: a Text viewer opens as the Document viewer
                string run = PluginIdentity.Resolve(savedId, rec.Computer, _remote?.Agents.Select(a => (a.address, a.computer)));
                string computer = rec.Computer ?? (RemoteHub.AddressOf(savedId) is string addr ? KnownComputerName(addr) : null);
                var inst = new HostedInstance
                {
                    PluginId = run, State = rec.State, Scene = scene,
                    SavedPluginId = RemoteHub.AddressOf(run) != null ? run : savedId,
                    SavedComputer = computer,
                    Link = rec.Link,
                };
                if (run != rec.PluginId) Log.Info($"Plugin {rec.PluginId} ({computer ?? "?"}) runs as {run}");
                if (!string.IsNullOrEmpty(rec.Id)) inst.SavedId = rec.Id;
                _plugins.Register(inst); // its manifest first: whether it has a title bar (Phase 36)
                // Phase 36 (#85): its title bar, title, and minimized or maximized state.
                inst.TitleBarChoice = rec.TitleBar;
                inst.Frameless = rec.Frameless; // Phase 39
                inst.Title = rec.Title;
                double w = ClampSize(rec.Width), h = ClampSize(rec.Height);
                inst.Minimized = rec.Minimized;
                (inst.NormalW, inst.NormalH) = (w, h);
                if (rec.Maximized && rec.RestoreW > 0 && rec.RestoreH > 0 && !rec.Minimized)
                {
                    inst.Maximized = true;
                    inst.Restore = new CanvasRect(rec.RestoreX, rec.RestoreY, rec.RestoreW, rec.RestoreH);
                }
                var (fw, fh) = inst.Minimized ? (PluginChrome.IconTileWidth, PluginChrome.IconTileHeight) : (w, h + inst.Top);
                if (rec.Pinned)
                {
                    inst.Pinned = true;
                    (inst.PinX, inst.PinY, inst.PinW, inst.PinH) = (rec.X, rec.Y, fw, fh);
                    FitPinned(inst);
                    _pinnedPlugins.Add(inst);
                }
                else
                {
                    var item = new CanvasItem { Payload = inst };
                    scene.AddPlugin(item, rec.X, rec.Y, fw, fh);
                    inst.Item = item;
                }
                _plugins.SetLive(inst, live);
                if (inst.Minimized) _plugins.SetVisible(inst, false); // folded away: nothing to draw
            }
            if (only == null && live) RememberWindows(source); // Phase 36: the window lists learn this desktop's windows
        }

        /// <summary>The desktop is going away (navigation, portal closed, preview replaced): detach its instances.</summary>
        private void UnloadPluginInstances(CanvasScene scene)
        {
            if (_plugins == null || scene == null) return;
            foreach (var inst in _plugins.Instances.Where(i => i.Scene == scene).ToList())
            {
                if (inst.Window != null) ParkLive(inst, scene); // #12: waits for its desktop (before its item goes)
                _plugins.Unregister(inst);
                _pinnedPlugins.Remove(inst);
                if (inst.Item != null) scene.Remove(inst.Item);
                if (_pluginGesture?.Inst == inst) _pluginGesture = null;
                if (_renderer.HoverPlugin == inst) _renderer.HoverPlugin = null;
            }
        }

        /// <summary>Writes a desktop's instances into its layout file (placement, pin, the plugin's state string).</summary>
        private void SavePluginInstances(CanvasScene scene)
        {
            var source = SourceFor(scene);
            if (_plugins == null || source == null) return;
            var records = _plugins.Instances.Where(i => i.Scene == scene && i.Window == null).Select(RecordOf).ToList(); // #12: live pictures aren't saved
            // Pinned instances aren't loaded inside portals or the preview: keep their records as they were.
            // (Not on another monitor's desktop: there they're loaded, and in the list already.)
            if (scene != _scene && !_views.Any(v => v.Scene == scene)) records.AddRange(source.SavedPlugins.Where(r => r.Pinned));
            source.PluginsChanged(records);
            RememberWindows(source, records); // Phase 36: the window lists know this desktop's windows
        }

        /// <summary>How an instance is saved in its desktop's layout (Phase 36: with its title bar and window state).</summary>
        private static PluginRecord RecordOf(HostedInstance i) => RecordOf(i, i.Pinned ? i.PinPlace.Wanted(PinnedRect(i)) : i.Item.Bounds);

        private static PluginRecord RecordOf(HostedInstance i, CanvasRect at) => new PluginRecord
        {
            Id = i.SavedId, PluginId = i.SavedPluginId ?? i.PluginId, Computer = i.SavedComputer, Link = i.Link, Pinned = i.Pinned, State = i.State,
            X = at.X, Y = at.Y, Width = i.Minimized ? i.NormalW : at.Width, Height = i.Minimized ? i.NormalH : at.Height - i.Top,
            TitleBar = i.TitleBarChoice, Title = i.Title, Minimized = i.Minimized, Frameless = i.Frameless,
            Maximized = i.Maximized, RestoreX = i.Maximized ? i.Restore.X : 0, RestoreY = i.Maximized ? i.Restore.Y : 0,
            RestoreW = i.Maximized ? i.Restore.Width : 0, RestoreH = i.Maximized ? i.Restore.Height : 0,
        };

        /// <summary>
        /// Phase 15: a plugin asks to open another one next to it (the window list opening a VNC view of one window). Only
        /// right after you pressed on it, only a plugin installed on this computer, and one per link (pressing again shows
        /// the one already open).
        /// </summary>
        private void OnOpenPluginRequested(HostedInstance from, string pluginId, string state, string link)
        {
            if (DateTime.UtcNow - from.LastPress > TimeSpan.FromSeconds(3)) { Log.Info($"{from.Name}: asked to open {pluginId} without a press; ignored"); return; }
            var view = _views.FirstOrDefault(v => v.Scene == from.Scene && from.Item != null);
            if (view == null) { Log.Info($"{from.Name}: opens {pluginId} only on a desktop, not in a portal or pinned"); return; }
            _plugins.Refresh();
            var m = _plugins.Manifests.FirstOrDefault(x => x.Remote == null && string.Equals(x.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (m == null) { Log.Info($"{from.Name}: asked for {pluginId}, which isn't installed here"); return; }
            WithView(view, () =>
            {
                if (link != null && _plugins.Instances.FirstOrDefault(i => i.Link == link && i.Scene == _scene && i.Item != null) is HostedInstance open)
                {
                    _scene.BringToFront(open.Item);
                    Invalidate();
                    return;
                }
                // To the right of the asking instance, tops aligned.
                var inst = CreatePluginInstance(m, from.Item.X + from.Item.Width + 24, from.Item.Y, state: state, link: link);
                if (inst != null) Log.Info($"{from.Name} opened {m.Name}{(link != null ? " (linked)" : "")}");
            });
        }

        private FolderCanvasSource SourceFor(CanvasScene scene)
        {
            if (scene == null) return null;
            if (scene == _scene) return _source;
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) // #14: any monitor's desktop, portals, preview
            {
                if (view.Scene == scene) return view.Source;
                if (view.Portals.FirstOrDefault(p => p.Scene == scene) is Portal portal) return portal.Source;
                if (view.Preview?.Scene == scene) return view.Preview.Source;
            }
            return null;
        }

        private static double ClampSize(double v) => Math.Max(PluginLimits.MinSize, Math.Min(PluginLimits.MaxSize, double.IsNaN(v) || v <= 0 ? 300 : v));

        /// <summary>
        /// A pinned window kept on screen after the view changed (a smaller window, another monitor): only for as long as
        /// the view is that small. Where the user put it is remembered, and is what's saved.
        /// </summary>
        private void FitPinned(HostedInstance inst)
        {
            if (inst.Maximized && _camera.ViewWidth > 0)
            {
                (inst.PinX, inst.PinY, inst.PinW, inst.PinH) = (0, 0, _camera.ViewWidth, _camera.ViewHeight); // it fills the view, whatever its size
                return;
            }
            var wanted = inst.PinPlace.Wanted(PinnedRect(inst));
            (inst.PinX, inst.PinY, inst.PinW, inst.PinH) = (wanted.X, wanted.Y, wanted.Width, wanted.Height);
            ClampPinned(inst);
            inst.PinPlace.Fitted(wanted, PinnedRect(inst));
        }

        /// <summary>The view an instance belongs to: the monitor showing its desktop (the owning one, or the one it's pinned
        /// on), or whose portal or preview does; null if none.</summary>
        private DeskView ViewOf(HostedInstance inst)
        {
            return _views.FirstOrDefault(v => v.PinnedPlugins.Contains(inst))
                ?? _views.FirstOrDefault(v => v.Scene == inst.Scene && v == _v) ?? _views.FirstOrDefault(v => v.Scene == inst.Scene && v.Owner)
                ?? _views.FirstOrDefault(v => v.Scene == inst.Scene)
                ?? _views.FirstOrDefault(v => v.Portals.Any(p => p.Scene == inst.Scene) || v.Preview?.Scene == inst.Scene);
        }

        /// <summary>Something about one plugin window (its own request, a command from a list): done in its monitor's view.</summary>
        private void InViewOf(HostedInstance inst, Action action)
        {
            var view = ViewOf(inst);
            if (view == null || view == _v) action(); else WithView(view, action);
        }

        private void ClampPinned(HostedInstance inst)
        {
            double vw = _camera.ViewWidth, vh = _camera.ViewHeight;
            if (vw <= 0) return;
            inst.PinW = Math.Min(inst.PinW, vw); inst.PinH = Math.Min(inst.PinH, vh);
            inst.PinX = Math.Max(0, Math.Min(vw - inst.PinW, inst.PinX));
            inst.PinY = Math.Max(0, Math.Min(vh - inst.PinH, inst.PinY));
        }

        // ───────────────────────── Creating, closing, pinning (E1, E2) ─────────────────────────

        private HostedInstance CreatePluginInstance(PluginManifest m, double cx, double cy, List<string> open = null, string state = null, string link = null)
        {
            if (_source == null) return null;
            var inst = new HostedInstance { PluginId = m.Id, Manifest = m, Scene = _scene, PendingDrop = open, SavedComputer = m.Remote?.Computer, State = state, Link = link };
            var item = new CanvasItem { Payload = inst };
            _scene.AddPlugin(item, cx, cy, m.DefaultWidth, m.DefaultHeight + inst.Top); // its title bar on top of the content (Phase 36)
            inst.Item = item;
            _plugins.Register(inst);
            _plugins.SetLive(inst, true);
            Log.Info($"Plugin instance created: {m.Name} at ({cx:0},{cy:0}){(open != null ? " for " + string.Join(", ", open) : "")}");
            SavePluginInstances(_scene);
            RefreshZoneMembership();
            return inst;
        }

        private void ClosePluginInstance(HostedInstance inst)
        {
            Log.Info($"Plugin instance closed: {inst.Name}");
            if (inst.Window != null) StopLive(inst); // #12
            else RememberClosed(inst); // Phase 36: it can be opened again, as it was
            var scene = inst.Scene;
            _plugins.Unregister(inst);
            _pinnedPlugins.Remove(inst);
            if (inst.Item != null) scene.Remove(inst.Item);
            if (_renderer.HoverPlugin == inst) _renderer.HoverPlugin = null;
            SavePluginInstances(scene);
            RefreshZoneMembership();
            Invalidate();
        }

        /// <summary>E1: canvas-anchored ↔ pinned to the screen, keeping its place on screen.</summary>
        private void TogglePin(HostedInstance inst)
        {
            if (inst.Scene != _scene) return;
            if (inst.Maximized) RestoreWindow(inst); // Phase 36: its normal size goes with it
            double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
            if (inst.Pinned)
            {
                var item = new CanvasItem { Payload = inst };
                _scene.AddPlugin(item, inst.PinX + camX, inst.PinY + camY, inst.PinW, inst.PinH);
                inst.Item = item;
                inst.Pinned = false;
                _pinnedPlugins.Remove(inst);
            }
            else
            {
                (inst.PinX, inst.PinY, inst.PinW, inst.PinH) = (inst.Item.X - camX, inst.Item.Y - camY, inst.Item.Width, inst.Item.Height);
                _scene.Remove(inst.Item);
                inst.Item = null;
                inst.Pinned = true;
                ClampPinned(inst);
                _pinnedPlugins.Add(inst);
            }
            Log.Info($"Plugin {inst.Name} {(inst.Pinned ? "pinned to the screen" : "put back on the canvas")}");
            SavePluginInstances(_scene);
            RefreshZoneMembership();
            Invalidate();
        }

        /// <summary>Resizes the content to <paramref name="w"/>×<paramref name="h"/> (its title bar comes on top, Phase 36).</summary>
        private void ResizePlugin(HostedInstance inst, double w, double h)
        {
            w = ClampSize(w); h = ClampSize(h);
            if (inst.Minimized) { (inst.NormalW, inst.NormalH) = (w, h); _plugins.SendResize(inst); return; } // its size when it comes back
            if (inst.Pinned) { inst.PinW = w; inst.PinH = h + inst.Top; ClampPinned(inst); }
            else inst.Item.Owner?.Resize(inst.Item, w, h + inst.Top);
            _plugins.SendResize(inst);
            OnPluginContentChanged(inst);
            Invalidate();
        }

        // ───────────────────────── Drawing ─────────────────────────

        private void DrawPinnedPlugins(ID2D1RenderTarget rt)
        {
            if (_pinnedPlugins.Count == 0) return;
            var saved = rt.Transform;
            rt.Transform = System.Numerics.Matrix3x2.Identity;
            foreach (var inst in _pinnedPlugins)
                _renderer.DrawPluginInstance(rt, inst, PinnedRect(inst), false, _dpiScale);
            rt.Transform = saved;
        }

        private static CanvasRect PinnedRect(HostedInstance inst) => new CanvasRect(inst.PinX, inst.PinY, inst.PinW, inst.PinH);

        // ───────────────────────── Phase 20: plugins' pictures on the map ─────────────────────────

        /// <summary>Each instance's map picture and the frame (display list) it was made from.</summary>
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<HostedInstance, Tuple<List<DrawOp>, System.Windows.Media.Drawing>> _mapPictures =
            new System.Runtime.CompilerServices.ConditionalWeakTable<HostedInstance, Tuple<List<DrawOp>, System.Windows.Media.Drawing>>();
        private System.Windows.Threading.DispatcherTimer _mapPictureTimer;

        /// <summary>
        /// The instance's last frame as a small picture for the control surface's map, made again only when the frame
        /// changed. Made while its images still exist (they go when the plugin stops), so the map keeps how it last looked.
        /// </summary>
        private System.Windows.Media.Drawing PluginPicture(HostedInstance inst)
        {
            if (inst.Window != null) return LiveMapPicture(inst); // #61: a live window's small picture
            return PluginFramePicture(inst);
        }

        private System.Windows.Media.Drawing PluginFramePicture(HostedInstance inst)
        {
            var ops = inst.Ops;
            _mapPictures.TryGetValue(inst, out var cached);
            if (ops == null || ops.Count == 0) return cached?.Item2;
            if (cached != null && ReferenceEquals(cached.Item1, ops)) return cached.Item2;
            if (cached != null && inst.Process == null) return cached.Item2; // stopped: its images are gone; the old picture is better
            System.Windows.Media.Drawing picture;
            try { picture = Surface.PluginMapPicture.Build(ops, id => _plugins?.MapImage(inst.Process, id), inst.Width, inst.Height); } // #54: shared pictures too
            catch (Exception ex) { Log.Info($"Map picture of {inst.Name} failed: {ex.Message}"); return cached?.Item2; }
            _mapPictures.Remove(inst);
            _mapPictures.Add(inst, Tuple.Create(ops, picture));
            return picture;
        }

        /// <summary>A plugin on the shown desktop drew something new: the maps catch up at most once a second.</summary>
        private void MapPluginsSoon()
        {
            if (_mapPictureTimer == null)
                _mapPictureTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background,
                    (s, e) => { _mapPictureTimer.Stop(); NotifySurfaceContent(); }, _dispatcher);
            if (!_mapPictureTimer.IsEnabled) _mapPictureTimer.Start();
        }

        /// <summary>New content from a plugin: redraw only where it is (main desktop), or refresh the portal/preview showing it.</summary>
        private void OnPluginContentChanged(HostedInstance inst)
        {
            if (inst.Scene == null) return;
            ButtonContentChanged(inst); // Phase 44: its picture on Windows' taskbar
            if (!inst.Pinned && _views.Any(v => v.Scene == inst.Scene) || inst.Scene == _scene) MapPluginsSoon(); // Phase 20
            if (_views.Count > 1) { foreach (var view in _views.ToArray()) WithView(view, () => OnPluginContentChangedHere(inst)); return; }
            OnPluginContentChangedHere(inst);
        }

        private void OnPluginContentChangedHere(HostedInstance inst)
        {
            if (inst.Scene == _scene)
            {
                if (inst.Pinned || _transition != null || _renderer.Mode == DisplayMode.Fisheye) { InvalidateThisView(); return; }
                double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
                var r = new System.Drawing.RectangleF((float)(inst.Item.X - camX) - 3, (float)(inst.Item.Y - camY) - 3, (float)inst.Item.Width + 6, (float)inst.Item.Height + 6);
                // Portals and pinned plugins sit on top of the canvas: a full frame keeps them right if they overlap.
                bool overlapsOverlay = _portals.Any(p => Intersects(r, p.Frame(_camera.ViewWidth, _camera.ViewHeight)))
                                    || _pinnedPlugins.Any(p => Intersects(r, PinnedRect(p)));
                if (overlapsOverlay) InvalidateThisView(); else InvalidateRegion(r);
            }
            else if (_portals.FirstOrDefault(p => p.Scene == inst.Scene) is Portal portal) { portal.ContentStale = true; InvalidateThisView(); }
            else if (_preview?.Scene == inst.Scene) { _preview.Stale = true; InvalidateThisView(); }
        }

        private static bool Intersects(System.Drawing.RectangleF a, CanvasRect b) =>
            a.Left < b.Right && b.X < a.Right && a.Top < b.Bottom && b.Y < a.Bottom;

        // ───────────────────────── Input (E3, E4, E5) ─────────────────────────

        /// <summary>A plugin instance under the pointer, with a mapping from screen pixels into its space.</summary>
        private sealed class PluginHit
        {
            public HostedInstance Inst;
            public PluginPart Part;
            public CanvasRect Rect;                           // its content, in its space (Phase 36: below its title bar)
            public CanvasRect Frame;                          // the whole window (title bar and content; the icon while minimized)
            public Func<int, int, (double x, double y)> ToSpace; // screen pixels → its space (canvas units, screen DIPs, or portal canvas)
            public Portal Portal;                             // set when it's inside a portal
        }

        /// <summary>Which part of a window's frame is at a point (Phase 36: title bars and minimized icons).</summary>
        private PluginPart PartAt(HostedInstance inst, CanvasRect frame, double x, double y)
        {
            if (inst.Frameless && !inst.Minimized && frame.Contains(x, y))
            {
                // Phase 39: all content; with Alt held, a move handle (a resize grip in its bottom-right corner).
                if ((GetAsyncKeyState(0x12) & 0x8000) == 0) return PluginPart.Content;
                double grip = Math.Min(40, Math.Min(frame.Width, frame.Height) / 4);
                return x >= frame.Right - grip && y >= frame.Bottom - grip ? PluginPart.ResizeGrip : PluginPart.Bar;
            }
            return PluginChrome.HitTest(frame, x, y, inst == _renderer.HoverPlugin, inst.ShowsTitleBar, inst.Minimized);
        }

        private static PluginHit Hit(HostedInstance inst, PluginPart part, CanvasRect frame, Func<int, int, (double, double)> toSpace, Portal portal = null) =>
            new PluginHit { Inst = inst, Part = part, Frame = frame, Rect = PluginChrome.Content(frame, inst.Top), ToSpace = toSpace, Portal = portal };

        /// <summary>Pinned instances, then canvas instances of the current desktop. Not portals (see <see cref="PortalPluginAt"/>).</summary>
        private PluginHit PluginAt(int sx, int sy)
        {
            if (_plugins == null || _zones.EditMode) return null;
            var (dx, dy) = ToScreenDip(sx, sy);
            for (int i = _pinnedPlugins.Count - 1; i >= 0; i--)
            {
                var inst = _pinnedPlugins[i];
                var r = PinnedRect(inst);
                var part = PartAt(inst, r, dx, dy);
                if (part != PluginPart.None) return Hit(inst, part, r, ToScreenDip);
            }
            if (PortalAt(sx, sy).portal != null || !CanTouchCanvasAt(sx, sy)) return null;
            var (cx, cy) = ScreenToCanvas(sx, sy);
            var item = _scene.HitTest(cx, cy);
            if (item?.Kind != CanvasItemKind.Plugin || !(item.Payload is HostedInstance ci)) return null;
            return Hit(ci, PartAt(ci, item.Bounds, cx, cy), item.Bounds, ScreenToCanvas);
        }

        /// <summary>E5: plugins inside portals are interactive (content only; no frame there).</summary>
        private PluginHit PortalPluginAt(int sx, int sy)
        {
            var (p, part) = PortalAt(sx, sy);
            if (p == null || part != PortalPart.Content) return null;
            var item = PortalItemAt(p, sx, sy);
            if (item?.Kind != CanvasItemKind.Plugin || !(item.Payload is HostedInstance inst) || inst.Minimized) return null;
            (double, double) ToPortal(int x, int y)
            {
                var (dx, dy) = ToScreenDip(x, y);
                var c = Portal.ContentRect(p.Frame(_camera.ViewWidth, _camera.ViewHeight));
                return (p.Camera.X + (dx - c.X), p.Camera.Y + (dy - c.Y));
            }
            var hit = Hit(inst, PluginPart.Content, item.Bounds, ToPortal, p);
            var (px, py) = ToPortal(sx, sy);
            if (!hit.Rect.Contains(px, py)) hit.Part = PluginPart.Bar; // its title bar: nothing to do inside a portal
            return hit;
        }

        private sealed class PluginGesture
        {
            public HostedInstance Inst;
            public PluginPart Part;
            public Func<int, int, (double x, double y)> ToSpace;
            public CanvasRect StartRect, StartFrame; // its content and its whole frame at the press
            public double StartX, StartY;
            public bool Moved;
            public List<string> DragPaths; // set once the plugin started dragging files out (D4)
            public int DragStartSx, DragStartSy; // pointer when the drag started: it must really move before anything is dropped
            public int LastSx, LastSy;
            public int Button = 1; // Phase 38: 2 for a right-drag given to a plugin with "rightClick"
        }

        private PluginGesture _pluginGesture;

        private static Modifiers ToSdk(InputModifiers m) =>
            ((m & InputModifiers.Shift) != 0 ? Modifiers.Shift : 0) | ((m & InputModifiers.Ctrl) != 0 ? Modifiers.Ctrl : 0) | ((m & InputModifiers.Alt) != 0 ? Modifiers.Alt : 0);

        private static Modifiers CurrentModifiers() =>
            ((GetAsyncKeyState(0x10) & 0x8000) != 0 ? Modifiers.Shift : 0) | ((GetAsyncKeyState(0x11) & 0x8000) != 0 ? Modifiers.Ctrl : 0) |
            ((GetAsyncKeyState(0x12) & 0x8000) != 0 ? Modifiers.Alt : 0);

        /// <summary>
        /// A left press. Returns true if a plugin instance took it. The frame's bar on a canvas instance is left to the normal
        /// item interaction (select, drag to move, with zones' snapping), so it returns false there.
        /// </summary>
        private bool PluginDown(int sx, int sy, InputModifiers mods, bool portalOnly)
        {
            var hit = portalOnly ? PortalPluginAt(sx, sy) : PluginAt(sx, sy);
            if (hit == null)
            {
                if (!portalOnly) UnfocusPlugins(); // a click anywhere else gives the keyboard back to the canvas
                return false;
            }
            var inst = hit.Inst;
            // The bar (and a minimized icon) of a canvas window is left to the item interaction: select, drag, double-click.
            // Phase 39: not a frameless window's Alt+drag (Alt+drag there would draw a zone): it moves it here.
            bool framelessMove = inst.Frameless && hit.Part == PluginPart.Bar;
            // Phase 42: a press on a window's bar makes it the active window (it gets the keyboard), as in Windows.
            bool activates = hit.Part == PluginPart.Bar && TakesKeyboard(inst);
            if ((hit.Part == PluginPart.Bar || hit.Part == PluginPart.Icon) && !inst.Pinned && !framelessMove)
            {
                if (activates) FocusPlugin(inst, keepSelection: true); else UnfocusPlugins();
                return false;
            }
            if ((hit.Part == PluginPart.Bar || hit.Part == PluginPart.Icon) && WindowDoubleClick(inst)) return true; // a pinned one (Phase 36)
            if (activates) FocusPlugin(inst);

            var (x, y) = hit.ToSpace(sx, sy);
            inst.LastPress = DateTime.UtcNow;
            Log.Info($"Plugin press: {inst.Name} {hit.Part}{(inst.IsRunning ? "" : " (not running)")}");
            _pluginGesture = new PluginGesture
            {
                Inst = inst, Part = hit.Part, ToSpace = hit.ToSpace, StartRect = hit.Rect, StartFrame = hit.Frame, StartX = x, StartY = y, LastSx = sx, LastSy = sy,
            };
            if (hit.Part == PluginPart.Content && inst.Window != null) // #12: into the live window (no keyboard focus here)
            {
                LivePointer(inst, "down", x - hit.Rect.X, y - hit.Rect.Y, true);
                return true;
            }
            if (hit.Part == PluginPart.Content)
            {
                if (inst.Manifest == null || inst.HasCrashed || _plugins.IsBlocked(inst) || !inst.IsRunning) return true; // acted on at release
                FocusPlugin(inst);
                _plugins.SendPointer(inst, "down", x - hit.Rect.X, y - hit.Rect.Y, 1, ToSdk(mods));
            }
            Invalidate();
            return true;
        }

        private void PluginMove(int sx, int sy)
        {
            var g = _pluginGesture;
            var (x, y) = g.ToSpace(sx, sy);
            g.LastSx = sx; g.LastSy = sy;
            if (Math.Abs(x - g.StartX) > 3 || Math.Abs(y - g.StartY) > 3) g.Moved = true;
            switch (g.Part)
            {
                case PluginPart.Bar when g.Inst.Frameless && !g.Inst.Pinned: // Phase 39: Alt+drag on a frameless window
                    SetFrame(g.Inst, new CanvasRect(g.StartFrame.X + (x - g.StartX), g.StartFrame.Y + (y - g.StartY), g.StartFrame.Width, g.StartFrame.Height));
                    Invalidate();
                    break;
                case PluginPart.Bar when g.Inst.Pinned: // canvas instances move through the item interaction
                case PluginPart.Icon when g.Inst.Pinned:
                    if (g.Inst.Maximized && g.Moved) { g.Inst.Maximized = false; } // dragged away: it keeps its size (Phase 36)
                    g.Inst.PinX = g.StartFrame.X + (x - g.StartX);
                    g.Inst.PinY = g.StartFrame.Y + (y - g.StartY);
                    ClampPinned(g.Inst);
                    Invalidate();
                    break;
                case PluginPart.ResizeGrip:
                    ResizePlugin(g.Inst, g.StartRect.Width + (x - g.StartX), g.StartRect.Height + (y - g.StartY));
                    break;
                case PluginPart.Content when g.DragPaths != null:
                    Invalidate(); // the drag ghost follows the pointer
                    break;
                case PluginPart.Content when g.Inst.Window != null: // #12
                {
                    var lr = CurrentRect(g.Inst, g.StartRect);
                    LivePointer(g.Inst, "move", x - lr.X, y - lr.Y, true);
                    break;
                }
                case PluginPart.Content when g.Inst.IsRunning:
                    var r = CurrentRect(g.Inst, g.StartRect);
                    _plugins.SendPointer(g.Inst, "move", x - r.X, y - r.Y, 0, CurrentModifiers());
                    break;
            }
        }

        private void PluginUp(int sx, int sy, InputModifiers mods)
        {
            var g = _pluginGesture;
            _pluginGesture = null;
            if (g == null) return;
            var (x, y) = g.ToSpace(sx, sy);
            var inst = g.Inst;
            var r = CurrentRect(inst, g.StartRect);
            bool overSame(PluginPart part) { var h = PluginAt(sx, sy); return h?.Inst == inst && h.Part == part; }
            switch (g.Part)
            {
                case PluginPart.CloseButton when overSame(PluginPart.CloseButton): ClosePluginInstance(inst); break;
                case PluginPart.PinButton when overSame(PluginPart.PinButton): TogglePin(inst); break;
                case PluginPart.MinimizeButton when overSame(PluginPart.MinimizeButton): MinimizeWindow(inst); break; // Phase 36 (#85)
                case PluginPart.MaximizeButton when overSame(PluginPart.MaximizeButton): ToggleMaximize(inst); break;
                case PluginPart.Bar when inst.Frameless && !inst.Pinned && g.Moved: WindowStateChanged(inst); break; // Phase 39
                case PluginPart.Bar when inst.Pinned && g.Moved:
                case PluginPart.Icon when inst.Pinned && g.Moved:
                    SavePluginInstances(inst.Scene); break;
                case PluginPart.ResizeGrip when g.Moved: if (inst.Maximized) inst.Maximized = false; SavePluginInstances(inst.Scene); RecordResize(inst, g.StartRect); break;
                case PluginPart.Content when g.DragPaths != null: FinishDragOut(g, sx, sy, mods); break;
                case PluginPart.Content when inst.Window != null: LivePointer(inst, "up", x - r.X, y - r.Y, false); break; // #12
                case PluginPart.Content when inst.IsRunning: _plugins.SendPointer(inst, "up", x - r.X, y - r.Y, g.Button, ToSdk(mods)); break;
                case PluginPart.Content when !g.Moved && (inst.HasCrashed || _plugins.IsBlocked(inst) || (inst.Manifest != null && !inst.IsRunning && inst.Process?.State != PluginState.Starting)):
                    _plugins.Restart(inst);
                    break;
            }
            Invalidate();
        }

        /// <summary>
        /// Phase 38: the plugin whose content is under a right press, if it asked for the right button ("rightClick" in
        /// plugin.json) and is running. Shift keeps the window menu, as do its frame and title bar (not Content).
        /// </summary>
        private PluginHit RightButtonPlugin(int sx, int sy, InputModifiers mods)
        {
            if (_plugins == null || (mods & InputModifiers.Shift) != 0) return null;
            var hit = PluginAt(sx, sy) ?? PortalPluginAt(sx, sy);
            if (hit == null || hit.Part != PluginPart.Content) return null;
            var inst = hit.Inst;
            if (inst.Window != null || inst.Minimized || inst.Manifest?.RightClick != true || !inst.IsRunning || inst.HasCrashed || _plugins.IsBlocked(inst)) return null;
            return hit;
        }

        /// <summary>Phase 38: a right-click (no drag) on such a plugin: down and up with button 2. Returns true if it took it.</summary>
        private bool PluginRightClick(int sx, int sy, InputModifiers mods)
        {
            var hit = RightButtonPlugin(sx, sy, mods);
            if (hit == null) return false;
            var inst = hit.Inst;
            var (x, y) = hit.ToSpace(sx, sy);
            inst.LastPress = DateTime.UtcNow;
            Log.Info($"Plugin right-click: {inst.Name}");
            FocusPlugin(inst);
            _plugins.SendPointer(inst, "down", x - hit.Rect.X, y - hit.Rect.Y, 2, ToSdk(mods));
            _plugins.SendPointer(inst, "up", x - hit.Rect.X, y - hit.Rect.Y, 2, ToSdk(mods));
            return true;
        }

        /// <summary>Phase 38: a right-drag starting on such a plugin becomes its gesture with button 2 (moves and the up follow).</summary>
        private bool PluginRightDown(int sx, int sy, InputModifiers mods)
        {
            var hit = RightButtonPlugin(sx, sy, mods);
            if (hit == null) return false;
            var inst = hit.Inst;
            var (x, y) = hit.ToSpace(sx, sy);
            inst.LastPress = DateTime.UtcNow;
            _pluginGesture = new PluginGesture
            {
                Inst = inst, Part = PluginPart.Content, ToSpace = hit.ToSpace, StartRect = hit.Rect, StartFrame = hit.Frame, StartX = x, StartY = y,
                LastSx = sx, LastSy = sy, Button = 2,
            };
            FocusPlugin(inst);
            _plugins.SendPointer(inst, "down", x - hit.Rect.X, y - hit.Rect.Y, 2, ToSdk(mods));
            return true;
        }

        /// <summary>The instance's rectangle now, in the gesture's space (it may have been resized or moved meanwhile).</summary>
        private static CanvasRect CurrentRect(HostedInstance inst, CanvasRect fallback) =>
            PluginChrome.Content(inst.Pinned ? PinnedRect(inst) : inst.Item != null ? inst.Item.Bounds : fallback, inst.Pinned || inst.Item != null ? inst.Top : 0);

        /// <summary>E4: the wheel over a plugin instance goes to it (also inside portals, E5). Returns true if it did.</summary>
        private bool PluginWheel(PointerEvent ev)
        {
            if (_plugins == null) return false;
            var hit = PluginAt(ev.X, ev.Y) ?? PortalPluginAt(ev.X, ev.Y);
            if (hit == null || hit.Part != PluginPart.Content) return hit != null; // over its frame: swallow, don't navigate
            var (x, y) = hit.ToSpace(ev.X, ev.Y);
            if (hit.Inst.Window != null) LivePointer(hit.Inst, "wheel", x - hit.Rect.X, y - hit.Rect.Y, false, ev.Delta); // #12
            else _plugins.SendWheel(hit.Inst, x - hit.Rect.X, y - hit.Rect.Y, ev.Delta, ToSdk(ev.Modifiers));
            return true;
        }

        private void FocusPlugin(HostedInstance inst, bool keepSelection = false)
        {
            foreach (var other in _plugins.Instances.Where(i => i.Focused && i != inst).ToList()) _plugins.SetFocus(other, false);
            _plugins.SetFocus(inst, true);
            ButtonTakesKeyboard(inst); // Phase 44: its button on Windows' taskbar lights up
            if (!keepSelection) _interaction.ClearSelection(); // (a bar press goes on to select and drag the window itself)
            Invalidate();
        }

        /// <summary>Phase 42: can a press on its bar give it the keyboard? A running plugin window (not a live window, not minimized).</summary>
        private bool TakesKeyboard(HostedInstance inst) =>
            inst.Live && inst.Window == null && !inst.Minimized && inst.IsRunning && inst.Manifest != null && !inst.HasCrashed && !_plugins.IsBlocked(inst);

        private void UnfocusPlugins()
        {
            if (_plugins == null) return;
            foreach (var inst in _plugins.Instances.Where(i => i.Focused).ToList()) { _plugins.SetFocus(inst, false); Invalidate(); }
            ButtonsLeaveKeyboard(); // Phase 44
        }

        private HostedInstance FocusedPlugin => _plugins?.Instances.FirstOrDefault(i => i.Focused && i.Live);

        /// <summary>
        /// E4: while an instance has focus, keys and typed characters go to it. Esc gives focus back to the canvas.
        /// Returns true if consumed.
        /// </summary>
        private bool PluginKey(int msg, int vk, string chars)
        {
            var inst = FocusedPlugin;
            if (inst == null) return false;
            const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_CHAR = 0x0102, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105, VK_ESCAPE = 0x1B, VK_F4 = 0x73;
            if (msg == WM_CHAR) { if (chars != null && chars[0] >= ' ') _plugins.SendChar(inst, chars); return true; }
            bool down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            if (!down && msg != WM_KEYUP && msg != WM_SYSKEYUP) return false;
            if (vk == VK_F4 && msg == WM_SYSKEYDOWN) return false; // Alt+F4 stays Windows' shut-down dialog
            if (vk == VK_ESCAPE && inst.Manifest?.AllKeys != true) { if (down) UnfocusPlugins(); return true; } // Phase 39: "allKeys" plugins get Esc
            _plugins.SendKey(inst, vk, down, CurrentModifiers());
            return true;
        }

        // ───────────────────────── Hover: frame and pointer moves ─────────────────────────

        private HostedInstance _hoverContent; // instance receiving hover moves (to send it "leave")

        /// <summary>Called from hover processing with the pointer's screen point (or null when it left the canvas).</summary>
        private void UpdatePluginHover(POINT? pt)
        {
            if (_plugins == null) return;
            PluginHit hit = null;
            if (pt is POINT p && _pluginGesture == null)
            {
                // The frame is drawn for the instance under the pointer, so hit-test as if it were shown.
                var prev = _renderer.HoverPlugin;
                hit = PluginAt(p.X, p.Y);
                if (hit != null && hit.Inst != prev)
                {
                    _renderer.HoverPlugin = hit.Inst;
                    hit = PluginAt(p.X, p.Y);
                }
            }
            var hover = hit?.Inst;
            if (_renderer.HoverPlugin != hover) { _renderer.HoverPlugin = hover; Invalidate(); }

            // Hover moves go to the plugin over its whole rectangle, its frame's bar included, so it can show hover-only
            // details exactly while its frame is shown (and gets "leave" when the frame goes away).
            // Phase 36: a window with a title bar gets them only over its content, and a minimized one none.
            bool overContent = hit != null && !hover.Minimized && (!hover.ShowsTitleBar || hit.Part == PluginPart.Content || hit.Part == PluginPart.ResizeGrip);
            var content = overContent && (hover.IsRunning || hover.Window != null && hit.Part == PluginPart.Content) ? hover : null;
            if (_hoverContent != null && _hoverContent != content && _hoverContent.IsRunning)
                _plugins.SendPointer(_hoverContent, "leave", 0, 0, 0, Modifiers.None);
            _hoverContent = content;
            if (content != null)
            {
                var (x, y) = hit.ToSpace(((POINT)pt).X, ((POINT)pt).Y);
                if (content.Window != null) LivePointer(content, "move", x - hit.Rect.X, y - hit.Rect.Y, false); // #12: hover effects there too
                else _plugins.SendPointer(content, "move", x - hit.Rect.X, y - hit.Rect.Y, 0, CurrentModifiers());
            }
        }

        // ───────────────────────── Context menu ─────────────────────────

        /// <summary>Right-click on a plugin instance: pin/unpin, restart, close. Returns true if it was on one.</summary>
        private bool PluginContextMenu(int sx, int sy, POINT pt)
        {
            if (_plugins == null) return false;
            var hit = PluginAt(sx, sy) ?? PortalPluginAt(sx, sy);
            if (hit == null) return false;
            var inst = hit.Inst;
            if (inst.Window != null) { LiveContextMenu(inst, pt, hit.Portal != null); return true; } // #12
            var items = new List<(int, string, bool)>();
            if (hit.Portal == null)
            {
                // Phase 36 (#85): window commands.
                items.Add((CmdWindowMinimize, inst.Minimized ? "Restore" : "Minimize", false));
                if (!inst.Minimized) items.Add((CmdWindowMaximize, inst.Maximized ? "Restore size" : ZoneForMaximize(inst) != null ? "Maximize (fill its zone)" : "Maximize", false));
                if (!inst.Frameless) items.Add((CmdWindowTitleBar, "Title bar", inst.ShowsTitleBar));
                items.Add((CmdWindowFrameless, "Frameless (Alt+drag moves it)", inst.Frameless)); // Phase 39
                items.Add((CmdPluginPin, "Pin to screen", inst.Pinned));
            }
            // Phase 37: ways to open it again later.
            string key = inst.Manifest?.Key;
            bool pinnedEverywhere = key != null && _settings.TaskbarPins?.Any(k => PluginKeys.Same(k, key)) == true;
            if (key != null)
            {
                items.Add((CmdKeyPinEverywhere, "Pin to taskbar", pinnedEverywhere));
                if (_source != null) items.Add((CmdKeyMakeLauncher, "Launcher icon on the canvas", false));
            }
            if (inst.HasCrashed || _plugins.IsBlocked(inst)) items.Add((CmdPluginRestart, "Restart plugin", false));
            items.Add((CmdPluginClose, $"Close {inst.Name}", false));
            switch (TrackCustomOnlyMenu(_controlWindow.Handle, pt, items))
            {
                case CmdKeyPinEverywhere: SetPinEverywhere(key, !pinnedEverywhere); break;
                case CmdKeyMakeLauncher:
                    if (inst.Item != null && inst.Scene == _scene) AddLauncherIcon(key, inst.Item.X - CanvasScene.LargeIconSize - 40, inst.Item.Y);
                    else AddLauncherIcon(key, null, null);
                    break;
                case CmdPluginPin: TogglePin(inst); break;
                case CmdPluginRestart: _plugins.Restart(inst); break;
                case CmdPluginClose: ClosePluginInstance(inst); break;
                case CmdWindowMinimize: if (inst.Minimized) RestoreWindow(inst, focus: true); else MinimizeWindow(inst); break;
                case CmdWindowMaximize: ToggleMaximize(inst); break;
                case CmdWindowTitleBar: SetTitleBar(inst, !inst.ShowsTitleBar); break;
                case CmdWindowFrameless: SetFrameless(inst, !inst.Frameless); break;
            }
            return true;
        }

        /// <summary>
        /// E2: "Add <name>" entries for the empty-canvas menu. Phase 36: with other computers' plugins offered, one submenu
        /// per computer (this one first, as "This computer"), the plugins under their own names; with only this computer's,
        /// the plain list as before.
        /// </summary>
        private IEnumerable<MenuEntry> AddPluginMenuItems(double cx, double cy)
        {
            if (_plugins == null || _source == null) yield break;
            _plugins.Refresh();
            var shown = Enumerable.Range(0, Math.Min(MaxAddPlugin, _plugins.Manifests.Count))
                .Where(i => !(_plugins.Manifests[i].Remote is Plugins.RemoteOrigin r && !r.Online)) // remote ones while their computer is connected
                .ToList();
            var groups = shown.GroupBy(i => (_plugins.Manifests[i].Remote as Plugins.RemoteOrigin)?.Computer ?? "", StringComparer.OrdinalIgnoreCase).ToList();
            if (groups.Count <= 1 && (groups.Count == 0 || groups[0].Key == ""))
            {
                foreach (int i in shown) yield return MenuEntry.Item(CmdAddPlugin + i, "Add " + MenuEntry.Escape(_plugins.Manifests[i].Name));
                yield break;
            }
            // Phase 16: inside a machine area, that computer's submenu comes first (on this computer's own area: this one's).
            string machine = _zones.ZoneAt(cx, cy)?.Computer;
            bool Here(string computer) => machine != null && (computer == "" ? IsThisComputerName(machine) : string.Equals(computer, machine, StringComparison.OrdinalIgnoreCase));
            foreach (var g in groups.OrderBy(g => Here(g.Key) ? 0 : 1).ThenBy(g => g.Key == "" ? 0 : 1).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var items = g.Select(i => MenuEntry.Item(CmdAddPlugin + i, MenuEntry.Escape(PlainPluginName(_plugins.Manifests[i])))).ToArray();
                yield return MenuEntry.Sub(g.Key == "" ? "This computer" : MenuEntry.Escape(g.Key), items);
            }
        }

        /// <summary>A remote plugin's name without its " (on COMPUTER)": in a submenu named after that computer.</summary>
        private static string PlainPluginName(PluginManifest m)
        {
            string suffix = m.Remote is Plugins.RemoteOrigin o ? $" (on {o.Computer})" : null;
            return suffix != null && m.Name != null && m.Name.EndsWith(suffix, StringComparison.Ordinal) ? m.Name.Substring(0, m.Name.Length - suffix.Length) : m.Name;
        }

        /// <summary>E2: "Show on canvas with <name>" for plugins that open this file's type.</summary>
        private List<(int id, string text, bool)> ShowWithMenuItems(string path)
        {
            var list = new List<(int, string, bool)>();
            if (_plugins == null || path == null) return list;
            _plugins.Refresh();
            for (int i = 0; i < Math.Min(16, _plugins.Manifests.Count); i++)
                if (_plugins.Manifests[i].Opens(path)) list.Add((CmdShowWith + i, "Show on canvas with " + MenuEntry.Escape(_plugins.Manifests[i].Name), false));
            return list;
        }

        /// <summary>Runs a plugin menu command from the canvas menus. True if it was one.</summary>
        private bool RunPluginCommand(int id, double cx, double cy, CanvasItem fileItem)
        {
            if (_plugins == null) return false;
            if (id >= CmdAddPlugin && id < CmdAddPlugin + MaxAddPlugin && id - CmdAddPlugin < _plugins.Manifests.Count)
            {
                CreatePluginInstance(_plugins.Manifests[id - CmdAddPlugin], cx, cy);
                return true;
            }
            if (id >= CmdShowWith && id < CmdShowWith + 16 && id - CmdShowWith < _plugins.Manifests.Count && fileItem?.Path != null)
            {
                // Next to the file's icon, opening it.
                var b = fileItem.Bounds;
                CreatePluginInstance(_plugins.Manifests[id - CmdShowWith], b.Right + 16, fileItem.Y, new List<string> { fileItem.Path });
                return true;
            }
            return false;
        }

        // ───────────────────────── Drag-and-drop between plugins and the canvas (D4) ─────────────────────────

        /// <summary>Canvas icons dropped onto a plugin instance: it gets their paths at the drop point.</summary>
        private void DropOntoPlugin(HostedInstance inst, IReadOnlyList<CanvasItem> items, int sx, int sy, bool ctrl)
        {
            var paths = items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null).Select(i => i.Path).ToList();
            if (paths.Count == 0) return;
            double x, y;
            if (inst.Minimized) { RestoreWindow(inst); return; } // Phase 36: dropped on its icon: it opens (drop again to give it the files)
            if (inst.Pinned) { var (dx, dy) = ToScreenDip(sx, sy); (x, y) = (dx - inst.PinX, dy - inst.PinY - inst.Top); }
            else if (inst.Item != null) { var (cx, cy) = ScreenToCanvas(sx, sy); (x, y) = (cx - inst.Item.X, cy - inst.Item.Y - inst.Top); }
            else return;
            Log.Info($"Drop of {paths.Count} item(s) onto plugin {inst.Name}");
            _plugins.SendDrop(inst, paths, x, y, ctrl ? Modifiers.Ctrl : Modifiers.None);
        }

        /// <summary>The plugin started dragging files out (beginDrag) during its press: the gesture becomes a file drag.</summary>
        private void OnPluginDragRequested(HostedInstance inst, List<string> paths)
        {
            var g = _pluginGesture;
            if (g == null || g.Inst != inst || g.Part != PluginPart.Content || g.DragPaths != null)
            {
                Log.Info($"Plugin {inst.Name} asked to drag outside a press (gesture: {(g == null ? "none" : g.Part + " on " + g.Inst.Name)}); ignored");
                return; // only while pressed
            }
            var existing = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
            if (existing.Count == 0) return;
            g.DragPaths = existing;
            (g.DragStartSx, g.DragStartSy) = (g.LastSx, g.LastSy);
            var r = CurrentRect(inst, g.StartRect);
            var (x, y) = g.ToSpace(g.LastSx, g.LastSy);
            _plugins.SendPointer(inst, "up", x - r.X, y - r.Y, 1, Modifiers.None); // its press ends here; the host carries the drag
            Log.Info($"Plugin {inst.Name} started dragging {existing.Count} item(s)");
            Invalidate();
        }

        private string DragGhostText(List<string> paths) =>
            (Directory.Exists(paths[0]) ? "📁 " : "📄 ") + Path.GetFileName(paths[0].TrimEnd('\\')) + (paths.Count > 1 ? $"  +{paths.Count - 1}" : "");

        private void DrawPluginDragGhost(ID2D1RenderTarget rt)
        {
            var g = _pluginGesture;
            if (g?.DragPaths == null) return;
            var (dx, dy) = ToScreenDip(g.LastSx, g.LastSy);
            _renderer.DrawDragGhost(rt, dx, dy, DragGhostText(g.DragPaths));
        }

        /// <summary>
        /// Where dragged-out files land: another plugin gets a drop; a portal's content copies them into its folder; the
        /// canvas copies them into this desktop's folder at the drop point (or into a folder icon). Shift moves instead of
        /// copying. Files already in the target folder just have their icons moved to the drop point.
        /// </summary>
        private void FinishDragOut(PluginGesture g, int sx, int sy, InputModifiers mods)
        {
            var paths = g.DragPaths;
            // A file operation needs a real drag by the user: the pointer moved after the plugin started it, and it was
            // released outside the plugin's own rectangle (as it was at the press). Otherwise a click could copy files.
            var (rx, ry) = g.ToSpace(sx, sy);
            bool moved = Math.Abs(sx - g.DragStartSx) > 8 || Math.Abs(sy - g.DragStartSy) > 8;
            if (!moved || g.StartRect.Contains(rx, ry)) { Log.Info("Drag out of a plugin ended without a real drag; nothing done"); return; }
            bool move = (mods & InputModifiers.Shift) != 0;
            var target = PluginAt(sx, sy) ?? PortalPluginAt(sx, sy);
            if (target != null)
            {
                if (target.Inst == g.Inst) return; // dropped back where it came from
                var (x, y) = target.ToSpace(sx, sy);
                _plugins.SendDrop(target.Inst, paths, x - target.Rect.X, y - target.Rect.Y, ToSdk(mods));
                return;
            }
            var (portal, part) = PortalAt(sx, sy);
            if (portal != null)
            {
                if (part == PortalPart.Content)
                {
                    if (Virtual.VirtualPaths.IsVirtual(portal.Target)) AddToVirtual(portal.Target, paths); // references, not copies (Phase 7)
                    else CopyInto(paths, portal.Target, move, null);
                }
                return;
            }
            if (_source == null || !IsCanvasPoint(new POINT(sx, sy))) return;
            var (cx, cy) = ScreenToCanvas(sx, sy);
            var folderItem = CanTouchCanvasAt(sx, sy) ? _scene.HitTest(cx, cy) : null;
            if (folderItem != null && folderItem.Kind == CanvasItemKind.File && folderItem.IsFolder) { CopyInto(paths, folderItem.Path, move, null); return; }
            if (_source.Folder == null) { if (CurrentVirtual != null) CurrentVirtual.AddMembers(paths, (cx, cy)); return; } // a virtual desktop takes references (Phase 7)
            CopyInto(paths, _source.Folder, move, (cx, cy));
        }

        private void CopyInto(List<string> paths, string folder, bool move, (double x, double y)? placeAt)
        {
            var outside = paths.Where(p => !NavigationModel.Same(Path.GetDirectoryName(p.TrimEnd('\\')), folder)).ToList();
            if (placeAt is var (px, py) && folder == _source?.Folder)
            {
                // Already here: just move their icons to the drop point.
                double y = py;
                foreach (var p in paths.Except(outside))
                {
                    var item = _scene.Items.FirstOrDefault(i => i.Kind == CanvasItemKind.File && string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase));
                    if (item == null) continue;
                    _scene.MoveTo(item, px, y);
                    _source.ItemMoved(item);
                    y += 32;
                }
                if (outside.Count > 0) _source.SuggestNextPlacement(px, y);
                RefreshZoneMembership();
            }
            if (outside.Count == 0) return;
            Log.Info($"Dragged out of a plugin: {(move ? "moving" : "copying")} {outside.Count} item(s) into {folder}");
            ShellFileOperations.MoveOrCopyAsync(outside, folder, copy: !move);
        }

        /// <summary>A path opened on a plugin's behalf (openFile), like a double-click on its icon.</summary>
        private void OpenPath(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) { Log.Info($"Plugin asked to open a missing path: {path}"); return; }
            Log.Info($"Opening {path} (asked by a plugin)");
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" })?.Dispose(); }
            catch (Exception ex) { Log.Info($"Open failed: {ex.Message}"); }
        }

        private bool AnyLivePlugins => _plugins != null && _plugins.Instances.Any(i => i.Live && i.Scene == _scene);
    }
}
