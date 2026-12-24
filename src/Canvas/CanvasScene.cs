using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniDesktop.Canvas
{
    /// <summary>Axis-aligned rectangle in logical canvas units.</summary>
    internal readonly struct CanvasRect
    {
        public readonly double X, Y, Width, Height;
        public CanvasRect(double x, double y, double w, double h) { X = x; Y = y; Width = w; Height = h; }
        public double Right => X + Width;
        public double Bottom => Y + Height;
        public bool Intersects(in CanvasRect o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
        public bool Contains(double px, double py) => px >= X && px < Right && py >= Y && py < Bottom;

        public static CanvasRect FromCorners(double x0, double y0, double x1, double y1) =>
            new CanvasRect(Math.Min(x0, x1), Math.Min(y0, y1), Math.Abs(x1 - x0), Math.Abs(y1 - y0));
    }

    internal enum LabelPlacement { Right, Below }

    /// <summary>Plugin: a plugin instance (Phase 5), a Width × Height rectangle with no label.</summary>
    /// <summary>VirtualDesktop: the icon of a virtual desktop living in this folder (Phase 7 A1); its Path is "vd:…".</summary>
    /// <summary>Note: #70 (Phase 35) text placed on the canvas (a label or a note card), a Width × Height rectangle; Payload is its NoteRecord.</summary>
    internal enum CanvasItemKind { Placeholder, File, Plugin, VirtualDesktop, ShellFolder /* Phase 19: This PC, Recycle Bin… */, Note, Launcher /* Phase 37 */ }

    /// <summary>
    /// One icon on the canvas: a square image plus a text label. Positions are plain numbers in canvas space (design doc §1.4).
    /// Geometry is owned by <see cref="CanvasScene"/>; change it only through the scene so the spatial index stays right.
    /// </summary>
    internal sealed class CanvasItem
    {
        public CanvasItemKind Kind;
        public double X { get; internal set; }       // top-left of the icon square, canvas units
        public double Y { get; internal set; }
        public double Size { get; internal set; }    // square edge (16 = default small icon, design doc §4)
        public string Label { get; internal set; }
        public LabelPlacement Placement { get; internal set; }

        /// <summary>Measured width of the label text, canvas units (≤ the label box width).</summary>
        public double LabelWidth { get; internal set; }

        /// <summary>Full footprint (square + label), used for culling and hit-testing.</summary>
        public CanvasRect Bounds { get; internal set; }

        public uint ColorArgb;        // placeholder square color (also shown until a real icon loads)
        public string Name;           // File items: file name within the folder; the layout key
        public string Path;           // File items: full path
        public int IconIndex = -1;    // File items: system image list index once known
        public int RequestedIconPixels; // File items: pixel size last asked of the icon loader (0 = none)
        public bool IsSelected;
        public Zone Zone;             // zone the item is in (positional membership), or null
        public bool Hidden;           // member of a collapsed zone: not drawn, not hit-testable
        public bool IsFolder;         // File items: a directory (a drop target for moving files)
        public double Width, Height;  // Plugin items: the instance's size (Size stays small: zone membership goes by the top-left)
        public object Payload;        // Plugin items: the host's instance object
        public bool IsNew;            // matched by a new-files rule and not yet acknowledged (Phase 7 C5: the dot)
        public bool NewDismissable;   // …and dismissing it ends that (not in a "for N days" bin)
        public bool Missing;          // a virtual desktop's reference whose file is gone (A6: drawn dimmed)
        public bool PendingDelete;    // backlog #9: deleted, waiting out its countdown (drawn faded)
        public string CustomIcon;     // backlog #38: its own picture (file name in the icon store), or null
        public Folder.ChatFile Chat;  // #84 (Phase 33): a chat archive file, shown as a tile (title and gist) and opened at its web address

        internal long Z;              // draw order; higher draws on top and wins hit tests
        internal int Cell = -1;       // spatial grid bucket
        internal CanvasScene Owner;   // the scene the item is in (null once removed)

        public CanvasRect SquareBounds => new CanvasRect(X, Y, Size, Size);
    }

    /// <summary>
    /// The logical canvas: a bounded coordinate space with items bucketed in a uniform grid so per-frame work only touches
    /// items near the viewport (design doc §1.4 culling).
    ///
    /// Thread safety: the UI thread mutates and queries; the mouse-hook thread calls <see cref="HitTest"/>. All access
    /// goes through one lock (changes are rare and cheap, so there's no real contention).
    /// </summary>
    internal sealed class CanvasScene
    {
        /// <summary>
        /// The canvas size in canvas units (DIPs). Each desktop has its own (#8, set by its source when its layout loads);
        /// the legacy 20,000 square until then.
        /// </summary>
        public double Width { get; private set; } = CanvasShape.LegacySide;
        public double Height { get; private set; } = CanvasShape.LegacySide;

        public const double SmallIconSize = 16, LargeIconSize = 48;
        public const double LabelGap = 6, LabelWidthRight = 140, LabelHeightRight = 18;
        public const double LabelWidthBelow = 120, LabelHeightBelow = 34;
        /// <summary>#84 (Phase 33): a chat tile's text box (title, then up to two lines of gist), wider than a file name's.</summary>
        public const double ChatLabelWidth = 240, ChatGistHeight = 28;

        private const double CellSize = 512;
        // Largest width or height any item footprint (square + label box) can have.
        private static readonly double MaxFootprint = Math.Max(
            Math.Max(SmallIconSize + LabelGap + Math.Max(LabelWidthRight, ChatLabelWidth), Math.Max(LabelWidthBelow, ChatLabelWidth)),
            Math.Max(Math.Max(SmallIconSize, LabelHeightRight + ChatGistHeight), LargeIconSize + LabelGap + LabelHeightBelow + ChatGistHeight));

        private readonly object _gate = new object();
        private readonly List<CanvasItem> _items = new List<CanvasItem>();
        private List<CanvasItem>[] _cells;
        private readonly List<CanvasItem> _large = new List<CanvasItem>(); // items too big for the grid
        private const int LargeCell = int.MaxValue;
        private int _cols, _rows;
        private long _nextZ;

        /// <summary>Measures label text in canvas units (set by the renderer, which owns DirectWrite). Null → assume full box width.</summary>
        public Func<string, LabelPlacement, double> MeasureLabel;

        /// <summary>Snapshot of all items (copy; safe to enumerate while the scene changes).</summary>
        public List<CanvasItem> Items { get { lock (_gate) return new List<CanvasItem>(_items); } }

        public int Count { get { lock (_gate) return _items.Count; } }

        public CanvasScene()
        {
            _cols = (int)Math.Ceiling(Width / CellSize);
            _rows = (int)Math.Ceiling(Height / CellSize);
            _cells = new List<CanvasItem>[_cols * _rows];
        }

        /// <summary>Gives the canvas its size (#8). Items outside it are pulled in.</summary>
        public void SetSize(double width, double height)
        {
            if (!CanvasShape.Valid(width) || !CanvasShape.Valid(height)) return;
            lock (_gate)
            {
                if (width == Width && height == Height) return;
                Width = width;
                Height = height;
                _cols = (int)Math.Ceiling(Width / CellSize);
                _rows = (int)Math.Ceiling(Height / CellSize);
                _cells = new List<CanvasItem>[_cols * _rows];
                _large.Clear();
                foreach (var item in _items)
                {
                    item.Cell = -1;
                    item.X = ClampX(item.X);
                    item.Y = ClampY(item.Y);
                    UpdateBounds(item);
                    Bucket(item);
                }
            }
        }

        // ───────────────────────── Mutation (UI thread) ─────────────────────────

        public void Add(CanvasItem item, double x, double y, double size, string label)
        {
            lock (_gate)
            {
                item.X = ClampX(x); item.Y = ClampY(y);
                item.Size = size;
                item.Placement = size >= LargeIconSize ? LabelPlacement.Below : LabelPlacement.Right;
                item.Label = label;
                item.LabelWidth = item.Kind == CanvasItemKind.Plugin || item.Kind == CanvasItemKind.Note ? 0 : Measure(item, label);
                item.Z = ++_nextZ;
                UpdateBounds(item);
                _items.Add(item);
                item.Owner = this;
                Bucket(item);
            }
        }

        /// <summary>Adds a plugin instance: a <paramref name="width"/> × <paramref name="height"/> rectangle.</summary>
        public void AddPlugin(CanvasItem item, double x, double y, double width, double height)
        {
            item.Kind = CanvasItemKind.Plugin;
            item.Width = width; item.Height = height;
            Add(item, x, y, SmallIconSize, null);
        }

        /// <summary>#70: adds a note or label: a <paramref name="width"/> × <paramref name="height"/> rectangle.</summary>
        public void AddNote(CanvasItem item, double x, double y, double width, double height)
        {
            item.Kind = CanvasItemKind.Note;
            item.Width = width; item.Height = height;
            Add(item, x, y, SmallIconSize, null);
        }

        public void Resize(CanvasItem item, double width, double height)
        {
            lock (_gate)
            {
                if (item.Owner != this || item.Kind != CanvasItemKind.Plugin && item.Kind != CanvasItemKind.Note) return;
                Unbucket(item);
                item.Width = width; item.Height = height;
                UpdateBounds(item);
                Bucket(item);
            }
        }

        public void Remove(CanvasItem item)
        {
            lock (_gate)
            {
                if (item.Owner != this) return;
                Unbucket(item);
                _items.Remove(item);
                item.Owner = null;
            }
        }

        /// <summary>Moves an item. No-op if it was removed from the scene meanwhile (e.g. its file was deleted mid-drag).</summary>
        public void MoveTo(CanvasItem item, double x, double y)
        {
            lock (_gate)
            {
                if (item.Owner != this) return;
                Unbucket(item);
                item.X = ClampX(x); item.Y = ClampY(y);
                UpdateBounds(item);
                Bucket(item);
            }
        }

        /// <summary>Backlog #38: a new icon size (labels go below from 48 up, as when added). Keeps the top-left.</summary>
        public void SetIconSize(CanvasItem item, double size)
        {
            lock (_gate)
            {
                if (item.Owner != this || item.Kind == CanvasItemKind.Plugin) return;
                Unbucket(item);
                item.Size = size;
                item.Placement = size >= LargeIconSize ? LabelPlacement.Below : LabelPlacement.Right;
                item.LabelWidth = Measure(item, item.Label);
                item.RequestedIconPixels = 0; // fetch an icon image of the new size
                UpdateBounds(item);
                Bucket(item);
            }
        }

        /// <summary>#84: an item becomes (or stops being, or changes as) a chat tile: its text and footprint follow.</summary>
        public void SetChat(CanvasItem item, Folder.ChatFile chat, string label)
        {
            lock (_gate)
            {
                if (item.Owner != this) return;
                Unbucket(item);
                item.Chat = chat;
                item.Label = label;
                item.LabelWidth = Measure(item, label);
                UpdateBounds(item);
                Bucket(item);
            }
        }

        public void SetLabel(CanvasItem item, string label)
        {
            lock (_gate)
            {
                if (item.Label == label || item.Owner != this) return; // e.g. an icon result for another scene's item
                Unbucket(item);
                item.Label = label;
                item.LabelWidth = Measure(item, label);
                UpdateBounds(item);
                Bucket(item);
            }
        }

        public void BringToFront(CanvasItem item)
        {
            lock (_gate) item.Z = ++_nextZ;
        }

        // ───────────────────────── Queries ─────────────────────────

        /// <summary>
        /// Appends every item whose footprint intersects <paramref name="view"/>, in draw order (bottom → top).
        /// Cost scales with the viewport, not the canvas.
        /// </summary>
        public void Query(in CanvasRect view, List<CanvasItem> results)
        {
            int start = results.Count;
            lock (_gate)
            {
                int c0 = CellCol(view.X - MaxFootprint), r0 = CellRow(view.Y - MaxFootprint);
                int c1 = CellCol(view.Right), r1 = CellRow(view.Bottom);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        var cell = _cells[r * _cols + c];
                        if (cell == null) continue;
                        foreach (var item in cell)
                            if (!item.Hidden && item.Bounds.Intersects(view)) results.Add(item);
                    }
                foreach (var item in _large)
                    if (!item.Hidden && item.Bounds.Intersects(view)) results.Add(item);
            }
            results.Sort(start, results.Count - start, ZOrder.Instance);
        }

        /// <summary>Thread-safe. The topmost item under a canvas point, or null.</summary>
        public CanvasItem HitTest(double x, double y)
        {
            lock (_gate)
            {
                CanvasItem best = null;
                int c0 = CellCol(x - MaxFootprint), r0 = CellRow(y - MaxFootprint);
                int c1 = CellCol(x), r1 = CellRow(y);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        var cell = _cells[r * _cols + c];
                        if (cell == null) continue;
                        foreach (var item in cell)
                            if (!item.Hidden && item.Bounds.Contains(x, y) && (best == null || item.Z > best.Z)) best = item;
                    }
                foreach (var item in _large)
                    if (!item.Hidden && item.Bounds.Contains(x, y) && (best == null || item.Z > best.Z)) best = item;
                return best;
            }
        }

        /// <summary>Topmost item under a point that satisfies <paramref name="accept"/> (e.g. "not one of the items being dragged").</summary>
        public CanvasItem HitTestWhere(double x, double y, Func<CanvasItem, bool> accept)
        {
            lock (_gate)
            {
                CanvasItem best = null;
                int c0 = CellCol(x - MaxFootprint), r0 = CellRow(y - MaxFootprint);
                int c1 = CellCol(x), r1 = CellRow(y);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        var cell = _cells[r * _cols + c];
                        if (cell == null) continue;
                        foreach (var item in cell)
                            if (!item.Hidden && item.Bounds.Contains(x, y) && accept(item) && (best == null || item.Z > best.Z)) best = item;
                    }
                foreach (var item in _large)
                    if (!item.Hidden && item.Bounds.Contains(x, y) && accept(item) && (best == null || item.Z > best.Z)) best = item;
                return best;
            }
        }

        /// <summary>Replaces <paramref name="results"/>' contents with every item, in draw order (no allocation per frame).</summary>
        public void CopyItemsTo(List<CanvasItem> results)
        {
            results.Clear();
            lock (_gate) results.AddRange(_items);
            results.Sort(ZOrder.Instance);
        }

        /// <summary>True if any item's footprint intersects <paramref name="area"/> (used for auto-placement).</summary>
        public bool AnyIntersecting(in CanvasRect area)
        {
            var hits = new List<CanvasItem>();
            Query(area, hits);
            return hits.Count > 0;
        }

        /// <summary>Like <see cref="AnyIntersecting"/>, ignoring one item (the one being placed) and hidden ones.</summary>
        public bool AnyIntersectingExcept(in CanvasRect area, CanvasItem except)
        {
            var hits = new List<CanvasItem>();
            Query(area, hits);
            return hits.Any(h => h != except && !h.Hidden);
        }

        // ───────────────────────── Internals ─────────────────────────

        private double Measure(CanvasItem item, string label)
        {
            if (item.Chat != null) return ChatLabelWidth; // a tile: the same width for every chat
            var placement = item.Placement;
            double box = placement == LabelPlacement.Right ? LabelWidthRight : LabelWidthBelow;
            double w = MeasureLabel?.Invoke(label ?? string.Empty, placement) ?? box;
            return Math.Max(1, Math.Min(box, w));
        }

        private static void UpdateBounds(CanvasItem item)
        {
            double s = item.Size;
            if (item.Kind == CanvasItemKind.Plugin || item.Kind == CanvasItemKind.Note) { item.Bounds = new CanvasRect(item.X, item.Y, item.Width, item.Height); return; }
            double gist = item.Chat?.Gist != null ? ChatGistHeight : 0; // #84: a chat tile's gist under its title
            double below = item.Chat != null ? ChatLabelWidth : LabelWidthBelow;
            item.Bounds = item.Placement == LabelPlacement.Right
                ? new CanvasRect(item.X, item.Y, s + LabelGap + item.LabelWidth, Math.Max(s, LabelHeightRight + gist))
                : new CanvasRect(item.X + s / 2 - Math.Max(s, below) / 2, item.Y, Math.Max(s, below), s + LabelGap + LabelHeightBelow + gist); // an icon wider than its label (Jumbo) is the footprint
        }

        // Bucket by the footprint's top-left (a "below" label extends left of the square), so inflating queries
        // left/up by MaxFootprint is enough to find every item that can reach into a view.
        private void Bucket(CanvasItem item)
        {
            if (item.Bounds.Width > MaxFootprint || item.Bounds.Height > MaxFootprint)
            {
                // Bigger than the grid's reach (plugin instances): kept in a short list that every query also scans.
                _large.Add(item);
                item.Cell = LargeCell;
                return;
            }
            int index = CellRow(item.Bounds.Y) * _cols + CellCol(item.Bounds.X);
            (_cells[index] ??= new List<CanvasItem>()).Add(item);
            item.Cell = index;
        }

        private void Unbucket(CanvasItem item)
        {
            if (item.Cell == LargeCell) _large.Remove(item);
            else if (item.Cell >= 0) _cells[item.Cell]?.Remove(item);
            item.Cell = -1;
        }

        private int CellCol(double x) => Clamp((int)Math.Floor(x / CellSize), 0, _cols - 1);
        private int CellRow(double y) => Clamp((int)Math.Floor(y / CellSize), 0, _rows - 1);
        private double ClampX(double x) => Math.Max(0, Math.Min(Width - SmallIconSize, x));
        private double ClampY(double y) => Math.Max(0, Math.Min(Height - SmallIconSize, y));
        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

        private sealed class ZOrder : IComparer<CanvasItem>
        {
            public static readonly ZOrder Instance = new ZOrder();
            public int Compare(CanvasItem a, CanvasItem b) => a.Z.CompareTo(b.Z);
        }

        // ───────────────────────── Phase 1 demo content ─────────────────────────

        /// <summary>Deterministic placeholder layout: a dense cluster around the canvas center plus a sparse scatter everywhere.</summary>
        public static CanvasScene CreatePlaceholderScene(int scatterCount = 2500, int seed = 1234)
        {
            var scene = new CanvasScene();
            scene.AddPlaceholders(scatterCount, seed);
            return scene;
        }

        public void AddPlaceholders(int scatterCount = 2500, int seed = 1234)
        {
            var rng = new Random(seed);
            double cx = Width / 2, cy = Height / 2;
            int n = 0;

            void AddOne(double x, double y, bool large) =>
                Add(new CanvasItem { Kind = CanvasItemKind.Placeholder, ColorArgb = RandomColor(rng) },
                    x, y, large ? LargeIconSize : SmallIconSize, $"Placeholder {++n:0000}");

            for (int row = 0; row < 8; row++)
                for (int col = 0; col < 10; col++)
                    AddOne(cx - 900 + col * 180 + rng.Next(-20, 20), cy - 450 + row * 110 + rng.Next(-15, 15), (row * 10 + col) % 9 == 0);

            for (int i = 0; i < scatterCount; i++)
                AddOne(rng.NextDouble() * (Width - 200), rng.NextDouble() * (Height - 60), rng.Next(10) == 0);
        }

        public static uint RandomColor(Random rng) => HsvToArgb(rng.NextDouble() * 360, 0.55 + rng.NextDouble() * 0.3, 0.85);

        public static uint HsvToArgb(double h, double s, double v)
        {
            double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return 0xFF000000u | (uint)((r + m) * 255) << 16 | (uint)((g + m) * 255) << 8 | (uint)((b + m) * 255);
        }
    }
}
