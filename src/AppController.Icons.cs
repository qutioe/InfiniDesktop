using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Icons and zones from the ideas backlog (docs/ideas-backlog.md, Phase 9 notes in docs/phase9-icons-decisions.md):
    /// icon size and own picture (#38), Line up (#3), snap to grid (#4), the zone menu (#6), the wheel toggle (#22).
    /// </summary>
    internal sealed partial class AppController
    {
        /// <summary>#89: snap grid off (+0) or one of IconGrid.Steps (+1…).</summary>
        private const int CmdSnapStep = ShellContextMenu.FirstCustomId + 980;
        private const int CmdLineUp = ShellContextMenu.FirstCustomId + 120, CmdSnapGrid = CmdLineUp + 1, CmdWheelStack = CmdLineUp + 2,
                          CmdIconSize = CmdLineUp + 4, // + index into IconGrid.Sizes
                          CmdChangeIcon = CmdLineUp + 10, CmdResetIcon = CmdLineUp + 11, CmdLineUpSelection = CmdLineUp + 12,
                          CmdZoneRename = CmdLineUp + 20, CmdZoneLayout = CmdLineUp + 21, // + 0 free, 1..3 grid presets
                          CmdZoneOutline = CmdLineUp + 25, // + mode
                          CmdZoneStyle = CmdLineUp + 28,   // + style
                          CmdZoneRule = CmdLineUp + 30, CmdZoneCollapse = CmdLineUp + 31, CmdZoneDelete = CmdLineUp + 32;

        private Zone _menuZone; // the zone a background menu was opened in

        // ───────────────────────── Menus ─────────────────────────

        /// <summary>Entries for an icon menu: size, own picture, line up (the selection).</summary>
        private IEnumerable<MenuEntry> IconMenuEntries(IReadOnlyList<CanvasItem> selection)
        {
            var icons = selection.Where(i => i.Kind != CanvasItemKind.Plugin && i.Name != null).ToList();
            if (icons.Count == 0) yield break;
            double current = icons.Count == 1 ? icons[0].Size : -1;
            yield return MenuEntry.Sub("Icon size", IconGrid.Sizes.Select((s, i) => MenuEntry.Item(CmdIconSize + i, s.name, Math.Abs(current - s.size) < 0.5)).ToArray());
            yield return MenuEntry.Item(CmdChangeIcon, "Change icon…");
            if (icons.Any(i => i.CustomIcon != null)) yield return MenuEntry.Item(CmdResetIcon, "Reset icon");
            if (icons.Count > 1) yield return MenuEntry.Item(CmdLineUpSelection, "Line up selected icons");
        }

        /// <summary>
        /// #8: the global default background's anchor was a point on the old 20,000 square. Desktops are now shaped like
        /// the main monitor (their layouts move everything relative to the centre), so the anchor moves the same way, once.
        /// </summary>
        private void ReshapeDefaultBackground()
        {
            if (_settings.DefaultBackgroundReshaped) return;
            if (_settings.DefaultBackground is Backgrounds.BackgroundRecord bg)
            {
                var (w, h) = CanvasShape.Default;
                bg.AnchorX = Math.Max(0, Math.Min(w, bg.AnchorX + w / 2 - CanvasShape.LegacySide / 2));
                bg.AnchorY = Math.Max(0, Math.Min(h, bg.AnchorY + h / 2 - CanvasShape.LegacySide / 2));
            }
            _settings.DefaultBackgroundReshaped = true;
            _settings.Save();
        }

        /// <summary>The empty-canvas menu's submenu for the zone under the pointer (#6), or null when there's none.</summary>
        private MenuEntry ZoneMenuEntry(double cx, double cy)
        {
            _menuZone = _source == null ? null : _zones.ZoneAt(cx, cy);
            if (_menuZone is Zone z)
            {
                int layout = z.Layout == ZoneLayout.Free ? 0
                           : Array.FindIndex(CanvasInteraction.GridPresets, p => Math.Abs(p.w - z.GridWidth) < 0.5 && Math.Abs(p.h - z.GridHeight) < 0.5) + 1;
                return MenuEntry.Sub($"Zone “{MenuEntry.Escape(z.Name)}”",
                    MenuEntry.Item(CmdZoneRename, "Rename…"),
                    MenuEntry.Sub("Layout",
                        MenuEntry.Item(CmdZoneLayout + 0, "Free", layout == 0),
                        MenuEntry.Item(CmdZoneLayout + 1, "Grid: small icons", layout == 1),
                        MenuEntry.Item(CmdZoneLayout + 2, "Grid: large icons", layout == 2),
                        MenuEntry.Item(CmdZoneLayout + 3, "Grid: squares", layout == 3)),
                    MenuEntry.Sub("Outline",
                        MenuEntry.Item(CmdZoneOutline + 0, "Always", z.OutlineMode == ZoneOutlineMode.Always),
                        MenuEntry.Item(CmdZoneOutline + 1, "On hover", z.OutlineMode == ZoneOutlineMode.Hover),
                        MenuEntry.Item(CmdZoneOutline + 2, "Never", z.OutlineMode == ZoneOutlineMode.Never)),
                    MenuEntry.Sub("Style",
                        MenuEntry.Item(CmdZoneStyle + 0, "Panel", z.OutlineStyle == ZoneOutlineStyle.Panel),
                        MenuEntry.Item(CmdZoneStyle + 1, "Border", z.OutlineStyle == ZoneOutlineStyle.Border)),
                    MenuEntry.Item(CmdZoneRule, z.Rule != null ? "Rule… (on)" : "Rule…"),
                    MenuEntry.Item(CmdZoneCollapse, "Collapse"),
                    MachineZoneMenuEntry(z),
                    MenuEntry.Separator,
                    MenuEntry.Item(CmdZoneDelete, "Delete zone (icons stay)"));
            }
            return null;
        }

        /// <summary>Runs one of these commands. True if it was one.</summary>
        private bool RunIconCommand(int id, double cx, double cy, IReadOnlyList<CanvasItem> selection)
        {
            var icons = selection.Where(i => i.Kind != CanvasItemKind.Plugin && i.Name != null && i.Owner == _scene).ToList();
            if (id >= CmdIconSize && id < CmdIconSize + IconGrid.Sizes.Length) { SetIconSize(icons, IconGrid.Sizes[id - CmdIconSize].size); return true; }
            if (id >= CmdSnapStep && id <= CmdSnapStep + IconGrid.Steps.Length && _source != null) { SetSnapGrid(id - CmdSnapStep); return true; }
            switch (id)
            {
                case CmdChangeIcon: ChangeIcon(icons); return true;
                case CmdResetIcon: foreach (var i in icons) _source?.ItemIconChanged(i, null); Invalidate(); NotifySurfaceContent(); return true;
                case CmdLineUpSelection: LineUp(icons); return true;
                case CmdLineUp: LineUp(_scene.Items); return true;
                case CmdSnapGrid:
                    if (_source != null) { _source.SnapToGrid = !_source.SnapToGrid; Log.Info($"Snap to grid: {_source.SnapToGrid}"); if (_source.SnapToGrid) LineUp(_scene.Items); }
                    return true;
                case CmdWheelStack:
                    _settings.WheelCyclesStack = !_settings.WheelCyclesStack;
                    _settings.Save();
                    NotifySurfaceState();
                    return true;
            }
            return _menuZone != null && RunZoneCommand(id, _menuZone);
        }

        /// <summary>#89 (Phase 35): snap off (0), or on with IconGrid.Steps[choice - 1]; turning it on lines the icons up.</summary>
        private void SetSnapGrid(int choice)
        {
            if (choice == 0) { _source.SnapToGrid = false; Log.Info("Snap to grid: off"); NotifySurfaceState(); return; }
            var (step, name) = IconGrid.Steps[choice - 1];
            _source.SnapStep = step;
            _source.SnapToGrid = true;
            Log.Info($"Snap to grid: {name}");
            LineUp(_scene.Items);
            NotifySurfaceState();
        }

        private bool RunZoneCommand(int id, Zone z)
        {
            if (id >= CmdZoneLayout && id < CmdZoneLayout + 4)
            {
                int preset = id - CmdZoneLayout;
                if (preset == 0) z.Layout = ZoneLayout.Free;
                else { z.Layout = ZoneLayout.Grid; (z.GridWidth, z.GridHeight) = CanvasInteraction.GridPresets[preset - 1]; }
            }
            else if (id >= CmdZoneOutline && id < CmdZoneOutline + 3) z.OutlineMode = (ZoneOutlineMode)(id - CmdZoneOutline);
            else if (id >= CmdZoneStyle && id < CmdZoneStyle + 2) z.OutlineStyle = (ZoneOutlineStyle)(id - CmdZoneStyle);
            else switch (id)
            {
                case CmdZoneRename:
                    string name = AskName("Rename zone", z.Name);
                    if (string.IsNullOrWhiteSpace(name)) return true;
                    z.Name = name.Trim();
                    break;
                case CmdZoneRule: OpenZoneRuleEditor(z); return true;
                case CmdZoneCollapse: z.Collapsed = true; _interaction.ClearSelection(); break;
                case CmdZoneDelete: _zones.Remove(z); break;
                default: return false;
            }
            var zonesBefore = ZonesForUndo(); // #72
            _source?.ZonesChanged(_zones.Zones);
            RecordZones(zonesBefore, id == CmdZoneDelete ? "Delete zone" : "Zone change");
            RefreshZoneMembership();
            return true;
        }

        // ───────────────────────── Icon size and picture (#38) ─────────────────────────

        private void SetIconSize(List<CanvasItem> icons, double size)
        {
            foreach (var i in icons)
            {
                _scene.SetIconSize(i, size);
                if (_source?.SnapToGrid == true && _zones.ZoneOf(i) == null) { var (x, y) = IconGrid.Nearest(i.X, i.Y, size, _source.SnapStep); _scene.MoveTo(i, x, y); }
                _source?.ItemResized(i, Math.Abs(size - CanvasScene.SmallIconSize) < 0.5 ? (double?)null : size);
            }
            Log.Info($"Icon size {size} for {icons.Count} icon(s)");
            RefreshZoneMembership();
        }

        public static string IconStore = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "icons");

        private void ChangeIcon(List<CanvasItem> icons)
        {
            if (icons.Count == 0 || _source == null) return;
            bool suspended = _claimsSuspended;
            _claimsSuspended = true;
            try
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = icons.Count == 1 ? $"A picture for “{icons[0].Label}”" : $"A picture for {icons.Count} icons",
                    Filter = "Pictures and icons|*.ico;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|All files|*.*",
                };
                if (dlg.ShowDialog() != true) return;
                string name = ImportIcon(dlg.FileName);
                _iconPicturesFailed.Remove(name); // it's there now
                foreach (var i in icons) _source.ItemIconChanged(i, name);
                Log.Info($"Own icon for {icons.Count} icon(s): {name}");
                Invalidate();
                NotifySurfaceContent();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"That file can't be used as an icon:\n{ex.Message}", "InfiniDesktop");
            }
            finally { _claimsSuspended = suspended; }
        }

        /// <summary>Copies a picture into the icon store (named by its content), so the original can go anywhere.</summary>
        private static string ImportIcon(string source)
        {
            ImageFiles.Decode(source, 32); // must be readable as a picture
            string hash;
            using (var sha = SHA1.Create())
            using (var s = File.OpenRead(source))
                hash = BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").Substring(0, 16).ToLowerInvariant();
            string name = hash + Path.GetExtension(source).ToLowerInvariant();
            Directory.CreateDirectory(IconStore);
            string dest = Path.Combine(IconStore, name);
            if (!File.Exists(dest)) File.Copy(source, dest);
            return name;
        }

        private readonly Dictionary<string, IconPixels> _iconPictures = new Dictionary<string, IconPixels>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _iconPicturesLoading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _iconPicturesFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // missing or unreadable: the usual icon shows

        /// <summary>For the renderer: a stored icon picture, decoded (null while that happens in the background).</summary>
        private IconPixels IconPicture(string name)
        {
            if (_iconPictures.TryGetValue(name, out var p)) return p;
            if (_iconPicturesFailed.Contains(name)) return null;
            if (_iconPicturesLoading.Add(name))
            {
                string path = Path.Combine(IconStore, Path.GetFileName(name));
                Task.Run(() =>
                {
                    IconPixels pixels = null;
                    try { pixels = ImageFiles.Decode(path, 256); }
                    catch (Exception ex) { Log.Info($"Icon picture {name} unreadable: {ex.Message}"); }
                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        _iconPicturesLoading.Remove(name);
                        if (pixels == null) { _iconPicturesFailed.Add(name); Invalidate(); return; } // not retried every frame
                        _iconPictures[name] = pixels;
                        Invalidate();
                        NotifySurfaceContent();
                    }), DispatcherPriority.Background);
                });
            }
            return null;
        }

        // ───────────────────────── Line up (#3) ─────────────────────────

        /// <summary>
        /// Moves icons outside zones to the nearest free grid point (by their size), keeping their arrangement: top rows
        /// first, left to right. Icons in zones and plugin instances aren't touched.
        /// </summary>
        private void LineUp(IEnumerable<CanvasItem> candidates)
        {
            var icons = candidates.Where(i => i.Owner == _scene && i.Kind != CanvasItemKind.Plugin && i.Kind != CanvasItemKind.Note && !i.Hidden && _zones.ZoneOf(i) == null)
                                  .OrderBy(i => i.Y).ThenBy(i => i.X).ToList();
            if (icons.Count == 0) return;
            var zoneAreas = _zones.Zones.Select(z => z.Bounds).ToList();
            var origins = icons.Select(i => (i, i.X, i.Y)).ToList(); // #72
            var moved = new List<CanvasItem>();
            foreach (var item in icons)
            {
                foreach (var (x, y) in IconGrid.Around(item.X, item.Y, item.Size, step: _source?.SnapStep ?? 0))
                {
                    var b = item.Bounds;
                    var at = new CanvasRect(b.X + (x - item.X) + 2, b.Y + (y - item.Y) + 2, Math.Max(1, b.Width - 4), Math.Max(1, b.Height - 4));
                    if (at.X < 0 || at.Y < 0 || at.Right > _scene.Width || at.Bottom > _scene.Height) continue;
                    if (zoneAreas.Any(z => z.Intersects(at)) || _scene.AnyIntersectingExcept(at, item)) continue;
                    if (Math.Abs(x - item.X) > 0.01 || Math.Abs(y - item.Y) > 0.01) { _scene.MoveTo(item, x, y); moved.Add(item); }
                    break;
                }
            }
            foreach (var item in moved) _source?.ItemMoved(item);
            RecordMoves(origins, "Line up icons");
            Log.Info($"Line up: {moved.Count} of {icons.Count} icon(s) moved");
            RefreshZoneMembership();
        }

        // ───────────────────────── Wheel toggle (#22) ─────────────────────────

        /// <summary>The wheel over empty canvas: the next/previous sibling folder, or (when switched) the next top-level desktop.</summary>
        private string WheelTarget(int dir)
        {
            if (!_settings.WheelCyclesStack) return _nav.Sibling(_currentFolder, dir);
            // The top-level entry this desktop is under (a drive, Home, or a top-level virtual desktop).
            string entry = _currentFolder;
            for (string p = _nav.Parent(entry); p != null; p = _nav.Parent(entry)) entry = p;
            return _nav.Sibling(entry, dir);
        }
    }
}
