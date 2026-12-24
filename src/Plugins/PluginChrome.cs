using InfiniDesktop.Canvas;

namespace InfiniDesktop.Plugins
{
    internal enum PluginPart { None, Content, Bar, PinButton, CloseButton, ResizeGrip, MinimizeButton, MaximizeButton, Icon }

    /// <summary>
    /// The frame of a plugin window. Decision E3 (Phase 5): hidden at rest; on hover a slim bar slides over the top edge
    /// with the plugin's name (drag it to move), and its buttons, plus a resize grip in the bottom-right corner.
    /// Phase 36 (#85, docs/phase36-decisions.md): a window can instead have a permanent title bar above its content (icon,
    /// name and title, minimize, maximize, close), and a minimized window is an icon with its name.
    /// Geometry in the window's coordinate space (canvas units, or screen DIPs when pinned); <c>r</c> is the whole frame.
    /// </summary>
    internal static class PluginChrome
    {
        public const double BarHeight = 22, ButtonSize = 18, GripSize = 14;
        /// <summary>Phase 36: the permanent title bar, above the content.</summary>
        public const double TitleHeight = 28, TitleButton = 24;
        /// <summary>Phase 36: a minimized window's icon tile.</summary>
        public const double IconTileWidth = 96, IconTileHeight = 84;

        /// <summary>The content under a frame (below its title bar, if it has one).</summary>
        public static CanvasRect Content(in CanvasRect r, double top) => new CanvasRect(r.X, r.Y + top, r.Width, r.Height - top);

        public static CanvasRect Bar(in CanvasRect r, bool titleBar = false) => new CanvasRect(r.X, r.Y, r.Width, titleBar ? TitleHeight : BarHeight);

        /// <summary>The n-th button from the right (0 = close, 1 = maximize, 2 = minimize, 3 = pin).</summary>
        private static CanvasRect Button(in CanvasRect r, int n, bool titleBar)
        {
            double s = titleBar ? TitleButton : ButtonSize, gap = titleBar ? 2 : 3;
            return new CanvasRect(r.Right - (n + 1) * (s + gap), r.Y + (titleBar ? (TitleHeight - s) / 2 : 2), s, s);
        }

        public static CanvasRect CloseButton(in CanvasRect r, bool titleBar = false) => Button(r, 0, titleBar);
        public static CanvasRect MaximizeButton(in CanvasRect r, bool titleBar = false) => Button(r, 1, titleBar);
        public static CanvasRect MinimizeButton(in CanvasRect r, bool titleBar = false) => Button(r, 2, titleBar);
        public static CanvasRect PinButton(in CanvasRect r, bool titleBar = false) => Button(r, 3, titleBar);
        public static CanvasRect Grip(in CanvasRect r) => new CanvasRect(r.Right - GripSize, r.Bottom - GripSize, GripSize, GripSize);

        /// <summary>
        /// Which part is at a point. <paramref name="chrome"/>: the hover frame is shown (its parts exist only then);
        /// <paramref name="titleBar"/>: the window has a permanent title bar (its parts always exist; the grip on hover);
        /// <paramref name="minimized"/>: it's an icon (all of it is <see cref="PluginPart.Icon"/>);
        /// <paramref name="buttons"/>: minimize and maximize exist (not for a live window picture).
        /// </summary>
        public static PluginPart HitTest(in CanvasRect r, double x, double y, bool chrome, bool titleBar = false, bool minimized = false, bool buttons = true)
        {
            if (!r.Contains(x, y)) return PluginPart.None;
            if (minimized) return PluginPart.Icon;
            if (titleBar || chrome)
            {
                if (CloseButton(r, titleBar).Contains(x, y)) return PluginPart.CloseButton;
                if (buttons && MaximizeButton(r, titleBar).Contains(x, y)) return PluginPart.MaximizeButton;
                if (buttons && MinimizeButton(r, titleBar).Contains(x, y)) return PluginPart.MinimizeButton;
                if (PinButton(r, titleBar).Contains(x, y)) return PluginPart.PinButton;
                if (Bar(r, titleBar).Contains(x, y)) return PluginPart.Bar;
            }
            if (chrome && Grip(r).Contains(x, y)) return PluginPart.ResizeGrip;
            return PluginPart.Content;
        }
    }
}
