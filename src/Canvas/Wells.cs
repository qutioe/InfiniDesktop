using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// A desktop well (Phase 13, docs/phase13-wells-decisions.md): a sorting target on the canvas pointing at any folder.
    /// Files dropped on it move there (Ctrl copies). Its place is a cell of its group's grid: <see cref="Row"/>, and
    /// <see cref="Col"/> = how far it's indented.
    /// </summary>
    internal sealed class Well
    {
        public string Id = Guid.NewGuid().ToString("N").Substring(0, 12);
        public string Folder;
        public string Label;
        /// <summary>Its own picture (a name in the icon store, as for icons' own pictures, #38), or null for the folder's icon.</summary>
        public string Picture;
        public int Col, Row;
        /// <summary>
        /// Phase 16: a remote well: <see cref="Folder"/> is on the computer with this name, and dropped files are copied there
        /// through its agent. Null: a folder on this computer.
        /// </summary>
        public string Computer;

        /// <summary>Runtime: the folder isn't there (drawn grayed; refuses drops).</summary>
        public bool Missing;
        /// <summary>Runtime: an off-scene item through which the folder's shell icon is loaded and drawn.</summary>
        public CanvasItem IconItem;
        /// <summary>Runtime: the label text last measured, and its width (see WellSet.LabelWidth).</summary>
        public string MeasuredLabel;
        public double MeasuredWidth;
        /// <summary>Runtime (Phase 16): a copy onto this remote well.</summary>
        public readonly CopyState Copy = new CopyState();

        public string DisplayLabel => !string.IsNullOrWhiteSpace(Label) ? Label : IsRemote ? $"{FolderName} on {Computer}" : FolderName;

        /// <summary>The folder's own name (a drive root keeps its "D:\").</summary>
        public string FolderName { get { string n = Path.GetFileName(Folder?.TrimEnd('\\')); return string.IsNullOrEmpty(n) ? Folder : n; } }

        public bool IsRemote => Computer != null;
    }

    /// <summary>
    /// A group of wells that moves as one, laid out on a grid: rows one well high, columns one indent step wide (an indented
    /// list). All its wells are as wide as the longest label; its area fits its wells plus a margin.
    /// </summary>
    internal sealed class WellGroup
    {
        public string Id = Guid.NewGuid().ToString("N").Substring(0, 12);
        /// <summary>Top-left of the area, canvas units.</summary>
        public double X, Y;
        public readonly List<Well> Wells = new List<Well>();

        /// <summary>Runtime: the common well width, and the area (both recomputed by <see cref="WellSet.Layout"/>).</summary>
        public double WellWidth = WellSet.MinWellWidth;
        public CanvasRect Bounds;
        /// <summary>Runtime: the hover outline's opacity (0..1), eased toward 1 while the pointer is near.</summary>
        public double OutlineAlpha;

        /// <summary>The well on a row (a row holds one well, at whatever indent: wells are wider than an indent step).</summary>
        public Well AtRow(int row) => Wells.FirstOrDefault(w => w.Row == row);
    }

    /// <summary>
    /// Every well group on one desktop (kept alongside its zones, so wherever a desktop is drawn — the main view, a portal,
    /// the background preview — its wells are too). UI thread only.
    /// </summary>
    internal sealed class WellSet
    {
        public const double RowHeight = 26, WellHeight = 22, IndentStep = 20, Margin = 10;
        public const double IconSize = 16, InnerPad = 4, IconGap = 6;
        public const double MinWellWidth = 96;
        /// <summary>Deepest indent, and most rows, a group keeps (what's saved always loads back the same).</summary>
        public const int MaxCol = 20, MaxRow = 500;
        public const double HoverMargin = 16;
        public const double FadeTau = 0.07;

        private readonly List<WellGroup> _groups = new List<WellGroup>();
        private WellGroup _hover;

        public IReadOnlyList<WellGroup> Groups => _groups;

        /// <summary>Width of a label as it's drawn (the renderer's measure; until set, a rough estimate).</summary>
        public static Func<string, double> MeasureLabel = s => (s?.Length ?? 0) * 7.0;

        /// <summary>A persistent change (added, removed, moved, edited): save it.</summary>
        public event Action Changed;

        /// <summary>While a well is dragged: its group, the well, and the cell it would land in (drawn there).</summary>
        public (WellGroup group, Well well, int col, int row)? Dragging;
        /// <summary>The well under items being dragged (drawn as a drop target), or null.</summary>
        public Well DropTarget;

        public void Load(IEnumerable<WellGroup> groups)
        {
            _groups.Clear();
            foreach (var g in groups.Where(g => g != null && g.Wells.Count > 0))
            {
                _groups.Add(g);
                foreach (var w in g.Wells) Prepare(w);
                Layout(g);
            }
            // Whether each folder is there is checked off the UI thread (a network share can take seconds): see FolderChecks.
        }

        public void NotifyChanged() => Changed?.Invoke();

        private static void Prepare(Well w)
        {
            w.IconItem = new CanvasItem { Kind = CanvasItemKind.File, Path = w.IsRemote ? RemoteIconFolder : w.Folder, IsFolder = true, Name = w.DisplayLabel, Size = IconSize };
        }

        /// <summary>A remote well's folder isn't here: its icon is a plain folder's (this one always exists).</summary>
        private static readonly string RemoteIconFolder = Path.GetTempPath().TrimEnd('\\');

        /// <summary>Phase 16: whether a computer can take files now (its agent is connected and new enough). Set by the app.</summary>
        public static Func<string, bool> RemoteReady = c => false;

        private static bool IsMissing(Well w) => w.IsRemote ? !RemoteReady(w.Computer) : !Folder.NetworkPaths.DirectoryExists(w.Folder);

        /// <summary>A new group with one well, its top-left at (x, y).</summary>
        public WellGroup NewGroup(double x, double y, string folder, string label, string computer = null)
        {
            var g = new WellGroup { X = x, Y = y };
            _groups.Add(g);
            Add(g, folder, label, 0, 0, computer);
            return g;
        }

        /// <summary>Adds a well to a group at a cell (or below the last one when the cell is taken).</summary>
        public Well Add(WellGroup g, string folder, string label, int col, int row, string computer = null)
        {
            if (g.AtRow(row) != null) row = g.Wells.Max(w => w.Row) + 1;
            var w = new Well { Folder = folder, Label = label, Col = col, Row = row, Computer = computer };
            Prepare(w);
            w.Missing = IsMissing(w);
            g.Wells.Add(w);
            Layout(g);
            Changed?.Invoke();
            return w;
        }

        /// <summary>Adds a well at a row of a group, moving the wells from that row on down one row (inserting into the list).</summary>
        public Well Insert(WellGroup g, string folder, string label, int col, int row, string computer = null)
        {
            foreach (var other in g.Wells.Where(o => o.Row >= row)) other.Row++;
            return Add(g, folder, label, Math.Max(0, col), row, computer);
        }

        /// <summary>Removes a well (never its folder). A group left empty goes too.</summary>
        public void Remove(WellGroup g, Well w)
        {
            if (!g.Wells.Remove(w)) return;
            if (g.Wells.Count == 0) _groups.Remove(g);
            else Layout(g);
            if (DropTarget == w) DropTarget = null;
            Changed?.Invoke();
        }

        public void RemoveGroup(WellGroup g)
        {
            if (_groups.Remove(g)) Changed?.Invoke();
        }

        /// <summary>A well's folder, label or picture changed.</summary>
        public void Edited(WellGroup g, Well w)
        {
            Prepare(w);
            w.Missing = IsMissing(w);
            Layout(g);
            Changed?.Invoke();
        }

        // ───────────────────────── Geometry ─────────────────────────

        /// <summary>
        /// Recomputes a group's well width and area. Cells are kept starting at (0, 0): if the top row or the leftmost column
        /// emptied (or a well went above or left of them), the indices shift and the group's origin moves the other way, so
        /// nothing visibly jumps.
        /// </summary>
        public void Layout(WellGroup g)
        {
            if (g.Wells.Count == 0) { g.Bounds = new CanvasRect(g.X, g.Y, 0, 0); return; }
            int minCol = g.Wells.Min(w => w.Col), minRow = g.Wells.Min(w => w.Row);
            if (minCol != 0 || minRow != 0)
            {
                foreach (var w in g.Wells) { w.Col -= minCol; w.Row -= minRow; }
                g.X += minCol * IndentStep;
                g.Y += minRow * RowHeight;
            }
            double label = g.Wells.Max(LabelWidth);
            g.WellWidth = Math.Max(MinWellWidth, Math.Ceiling(InnerPad + IconSize + IconGap + label + InnerPad + 4));
            int maxCol = g.Wells.Max(w => w.Col), maxRow = g.Wells.Max(w => w.Row);
            g.Bounds = new CanvasRect(g.X, g.Y, 2 * Margin + maxCol * IndentStep + g.WellWidth, 2 * Margin + maxRow * RowHeight + WellHeight);
        }

        public void LayoutAll() { foreach (var g in _groups) Layout(g); }

        /// <summary>A well's rectangle at a cell of its group.</summary>
        public static CanvasRect CellRect(WellGroup g, int col, int row) =>
            new CanvasRect(g.X + Margin + col * IndentStep, g.Y + Margin + row * RowHeight, g.WellWidth, WellHeight);

        /// <summary>Where a well is drawn: its cell, or while it's dragged, the cell it would land in.</summary>
        public CanvasRect RectOf(WellGroup g, Well w) =>
            Dragging is var (dg, dw, c, r) && dw == w ? CellRect(g, c, r) : CellRect(g, w.Col, w.Row);

        /// <summary>The cell nearest a well whose top-left is at (x, y), in its group's grid (may be outside the area: it grows).</summary>
        public static (int col, int row) CellNear(WellGroup g, double x, double y) =>
            (Math.Max(0, Math.Min(MaxCol, (int)Math.Round((x - g.X - Margin) / IndentStep))), (int)Math.Round((y - g.Y - Margin) / RowHeight));

        /// <summary>What's at a canvas point: a well (and its group), the empty space of a group (well null), or nothing.</summary>
        public (WellGroup group, Well well) HitTest(double x, double y)
        {
            for (int i = _groups.Count - 1; i >= 0; i--)
            {
                var g = _groups[i];
                if (!g.Bounds.Contains(x, y)) continue;
                foreach (var w in g.Wells) if (CellRect(g, w.Col, w.Row).Contains(x, y)) return (g, w);
                return (g, null);
            }
            return (null, null);
        }

        public Well WellAt(double x, double y) => HitTest(x, y).well;

        // ───────────────────────── Moving ─────────────────────────

        /// <summary>Drops a dragged well on a cell of its own group: a well already there swaps places with it.</summary>
        public void Place(WellGroup g, Well w, int col, int row)
        {
            col = Math.Max(0, Math.Min(MaxCol, col)); // indenting stops at the left edge and at MaxCol (rows may go above: the group grows upward)
            row = Math.Max(-MaxRow, Math.Min(MaxRow, row));
            if (w.Col == col && w.Row == row) return;
            var other = g.Wells.FirstOrDefault(o => o != w && o.Row == row); // the row's well swaps rows with it (keeping its indent)
            if (other != null) other.Row = w.Row;
            w.Col = col;
            w.Row = row;
            Layout(g);
            Changed?.Invoke();
        }

        /// <summary>Moves a whole group (no relayout: every mouse move of a group drag lands here).</summary>
        public void MoveGroup(WellGroup g, double x, double y)
        {
            g.Bounds = new CanvasRect(x, y, g.Bounds.Width, g.Bounds.Height);
            g.X = x;
            g.Y = y;
        }

        /// <summary>The group being moved by its empty space (its outline stays shown meanwhile).</summary>
        public WellGroup Moving;

        /// <summary>A label's drawn width, measured once per label text (layouts are costly to make).</summary>
        private static double LabelWidth(Well w)
        {
            string text = w.DisplayLabel ?? "";
            if (w.MeasuredLabel != text) { w.MeasuredLabel = text; w.MeasuredWidth = MeasureLabel(text); }
            return w.MeasuredWidth;
        }

        // ───────────────────────── Folders, hover ─────────────────────────

        /// <summary>
        /// Every well and its folder, to check on a worker thread whether the folders are there (Directory.Exists on an
        /// unreachable network share can block for seconds; the UI thread must never wait on it).
        /// </summary>
        public List<(Well well, string folder)> FolderChecks() => _groups.SelectMany(g => g.Wells).Where(w => !w.IsRemote).Select(w => (w, w.Folder)).ToList();

        /// <summary>The check's results (UI thread). A folder that came back gets its icon asked for again. True if any changed.</summary>
        public bool ApplyMissing(IEnumerable<(Well well, bool missing)> results)
        {
            bool changed = false;
            foreach (var (w, missing) in results)
            {
                if (missing == w.Missing || !_groups.Any(g => g.Wells.Contains(w))) continue;
                w.Missing = missing;
                if (!missing) Prepare(w); // its icon request failed while it was gone
                changed = true;
            }
            return changed;
        }

        /// <summary>Phase 16: remote wells follow whether their computer can take files now. True if any changed.</summary>
        public bool ApplyRemote()
        {
            bool changed = false;
            foreach (var w in _groups.SelectMany(g => g.Wells).Where(w => w.IsRemote))
            {
                bool missing = !RemoteReady(w.Computer);
                if (missing != w.Missing) { w.Missing = missing; changed = true; }
            }
            return changed;
        }

        /// <summary>The pointer is at a canvas point (or away, null): the outline shows for the group near it. True if that changed.</summary>
        public bool SetPointer(double? x, double? y)
        {
            WellGroup hover = null;
            if (x is double px && y is double py)
                hover = _groups.LastOrDefault(g => new CanvasRect(g.Bounds.X - HoverMargin, g.Bounds.Y - HoverMargin, g.Bounds.Width + 2 * HoverMargin, g.Bounds.Height + 2 * HoverMargin).Contains(px, py));
            if (hover == _hover) return false;
            _hover = hover;
            return true;
        }

        /// <summary>Eases outlines toward shown (hovered or being dragged) or hidden. True while anything is still fading.</summary>
        public bool Animate(double dt)
        {
            bool busy = false;
            double k = 1 - Math.Exp(-dt / FadeTau);
            foreach (var g in _groups)
            {
                double target = g == _hover || Dragging?.group == g || Moving == g ? 1 : 0;
                double a = g.OutlineAlpha + (target - g.OutlineAlpha) * k;
                if (Math.Abs(target - a) < 0.01) a = target;
                if (a != target) busy = true;
                g.OutlineAlpha = a;
            }
            return busy;
        }
    }
}
