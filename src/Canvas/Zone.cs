using System;

namespace InfiniDesktop.Canvas
{
    internal enum ZoneLayout { Free, Grid }

    /// <summary>Design doc §9: when the zone outline/panel shows.</summary>
    internal enum ZoneOutlineMode { Always, Hover, Never }

    /// <summary>Design doc §9: subtle background panel (default) or a plain border.</summary>
    internal enum ZoneOutlineStyle { Panel, Border }

    /// <summary>
    /// Phase 16: a copy to another computer, shown on what it was dropped on (a machine area's header, a remote well):
    /// how far it got (0..1; −1 when there's none) and what it says.
    /// </summary>
    internal sealed class CopyState
    {
        public double Progress = -1;
        public string Text;
        public bool Active => Progress >= 0;
        public bool Failed => Text != null && Text.StartsWith("Not copied", StringComparison.Ordinal);
    }

    [Flags]
    internal enum ZoneEdges { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

    /// <summary>
    /// A user-defined rectangular region of the canvas that groups icons (design doc §9). Membership is positional:
    /// an icon belongs to the zone its square's center lies in. Collapsing is purely visual. Members are hidden and a
    /// bundle icon stands in for them; nothing on disk moves.
    /// </summary>
    internal sealed class Zone
    {
        public string Id = Guid.NewGuid().ToString("N").Substring(0, 8);
        public string Name;
        public double X, Y, Width, Height;
        public ZoneLayout Layout = ZoneLayout.Free;
        public double GridWidth = 180, GridHeight = 32;   // grid pitch for ZoneLayout.Grid (one small icon + label per cell)
        public ZoneOutlineMode OutlineMode = ZoneOutlineMode.Always;
        public ZoneOutlineStyle OutlineStyle = ZoneOutlineStyle.Panel;
        public bool Collapsed;
        /// <summary>
        /// Phase 7 (§9, D1–D2, C3): a rule that pulls this folder's matching files into the zone, or null (positional
        /// membership only). Each file is placed once (<see cref="Placed"/>); dragged out, it stays out.
        /// </summary>
        public Virtual.RuleRecord Rule;
        public System.Collections.Generic.HashSet<string> Placed = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Phase 16 (#50, docs/phase16-machine-areas-decisions.md): a machine area: this zone stands for the computer with
        /// this name. Its header shows the name, an online dot and the health line; files dropped on the header are copied
        /// to that computer. Null: an ordinary zone.
        /// </summary>
        public string Computer;
        /// <summary>Runtime: a copy to its computer (dropped on its header), shown there.</summary>
        internal readonly CopyState Copy = new CopyState();

        // Presentation state (not persisted). Opacities animate toward their targets for the §9 cross-fades.
        internal double OutlineOpacity = -1;     // −1 = not yet initialized (jump straight to target)
        internal double CollapseButtonOpacity;
        internal int MemberCount;

        public CanvasRect Bounds => new CanvasRect(X, Y, Width, Height);

        public const double GridPadding = 12;

        /// <summary>
        /// Nearest grid point for an icon's top-left, or null if this isn't a grid zone or the icon wouldn't fit.
        /// Grid points start at the zone's padded top-left corner.
        /// </summary>
        public (double x, double y)? NearestGridPoint(double x, double y, double iconSize)
        {
            if (Layout != ZoneLayout.Grid) return null;
            double ox = X + GridPadding, oy = Y + GridPadding;
            int maxI = (int)Math.Floor((Width - 2 * GridPadding - iconSize) / GridWidth);
            int maxJ = (int)Math.Floor((Height - 2 * GridPadding - iconSize) / GridHeight);
            if (maxI < 0 || maxJ < 0) return null;
            int i = Math.Max(0, Math.Min(maxI, (int)Math.Round((x - ox) / GridWidth)));
            int j = Math.Max(0, Math.Min(maxJ, (int)Math.Round((y - oy) / GridHeight)));
            return (ox + i * GridWidth, oy + j * GridHeight);
        }
    }
}
