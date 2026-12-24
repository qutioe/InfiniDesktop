using System;

namespace InfiniDesktop.Canvas
{
    /// <summary>Which way hand panning may move (design doc §2 pan-mode policy). Both: paged across and down, no axis lock.</summary>
    internal enum PanAxis { Free, Horizontal, Vertical, Both }

    /// <summary>
    /// A desktop's pan mode (design doc §2; Phase 11): free, locked to one axis, or locked and paged. Only hand panning
    /// (drag, fling, finger) is restricted; jumps (minimap, bookmarks, Home, fisheye click) go anywhere, and on a paged
    /// desktop they land on the nearest page.
    /// </summary>
    internal sealed class PanPolicy
    {
        public PanAxis Axis;
        /// <summary>Page length as a share of the view along the locked axis; 0 = not paged.</summary>
        public double PageFraction;
        /// <summary>The camera position that is page 0 (where paging was turned on), canvas units.</summary>
        public double OriginX, OriginY;

        public bool Paged => Axis != PanAxis.Free && PageFraction > 0;

        public const double DefaultPage = 0.5;

        /// <summary>The page sizes on offer (Phase 11: presets only, half a screen by default).</summary>
        public static readonly (double fraction, string name)[] PagePresets =
        {
            (0.25, "A quarter screen"), (1 / 3.0, "A third of a screen"), (0.5, "Half a screen"),
            (2 / 3.0, "Two thirds of a screen"), (0.75, "Three quarters of a screen"), (1, "A full screen"),
        };

        public static readonly PanPolicy Free = new PanPolicy();

        public PanPolicy Clone() => (PanPolicy)MemberwiseClone();

        /// <summary>The modes as offered in the menu and on the Settings tab, in that order.</summary>
        public static readonly string[] ModeNames = { "Free", "Horizontal only", "Vertical only", "Horizontal pages", "Vertical pages", "Pages in both directions" };

        public int ModeIndex => Axis == PanAxis.Free ? 0 : Axis == PanAxis.Both ? 5 : (Axis == PanAxis.Horizontal ? 1 : 2) + (Paged ? 2 : 0);

        public static (PanAxis axis, bool paged) Mode(int index) =>
            index == 1 ? (PanAxis.Horizontal, false) : index == 2 ? (PanAxis.Vertical, false) : index == 3 ? (PanAxis.Horizontal, true)
            : index == 4 ? (PanAxis.Vertical, true) : index == 5 ? (PanAxis.Both, true) : (PanAxis.Free, false);

        /// <summary>Hand panning may move horizontally / vertically.</summary>
        public bool MovesX => Axis != PanAxis.Vertical;
        public bool MovesY => Axis != PanAxis.Horizontal;
        /// <summary>Paged horizontally / vertically.</summary>
        public bool PagesX => Paged && Axis != PanAxis.Vertical;
        public bool PagesY => Paged && Axis != PanAxis.Horizontal;

        /// <summary>Page length in canvas units along one direction for a view of this size, or 0 when not paged that way.</summary>
        public double PageLength(bool horizontal, double viewWidth, double viewHeight) =>
            !(horizontal ? PagesX : PagesY) ? 0 : Math.Max(1, PageFraction * (horizontal ? viewWidth : viewHeight));
    }
}
