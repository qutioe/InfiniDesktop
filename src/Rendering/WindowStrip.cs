using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Plugins;

namespace InfiniDesktop.Rendering
{
    /// <summary>Phase 37: which edge of the canvas the taskbar sits on (settings: "TaskbarPosition").</summary>
    internal enum TaskbarSide { Off, Bottom, Left, Right }

    /// <summary>
    /// One button on the taskbar (Phase 36 #85; Phase 37: one per plugin, like Windows 11's taskbar). A plugin pinned
    /// (everywhere or on this desktop) is always there; any other shows while it has a window here. Or the "all windows"
    /// button at the end.
    /// </summary>
    internal sealed class StripChip
    {
        public string Key;                  // Canvas.PluginKeys
        public PluginManifest Manifest;     // null: not here now (its computer isn't connected; uninstalled)
        public string Name;
        public List<HostedInstance> Windows = new List<HostedInstance>(); // its windows on this desktop (pinned to the screen too)
        public bool PinnedEverywhere, PinnedHere;
        public bool AllWindows;             // the "all windows" button (the control surface's Windows tab)
        public int Others;                  // that button: windows on other desktops

        public bool Focused => Windows.Any(w => w.Focused && w.Live && !w.Minimized);
        public bool AllMinimized => Windows.Count > 0 && Windows.All(w => w.Minimized);
        public bool Pinned => PinnedEverywhere || PinnedHere;
    }

    /// <summary>
    /// Phase 36 (#85), Phase 37 (docs/phase37-decisions.md): the taskbar on an edge of the canvas: a dock of plugin icons.
    /// It hides until the pointer rests at that edge, or (auto-hide off) stays. Geometry in screen DIPs of the view.
    /// </summary>
    internal static class WindowStrip
    {
        /// <summary>The bar's thickness, a button's size, the space between buttons and at the ends.</summary>
        public const double Height = 56, Button = 44, Gap = 6, Side = 12;
        /// <summary>How close to the edge the pointer must rest (DIPs), and for how long, to bring it out.</summary>
        public const double EdgeBand = 6;
        public const int DwellMs = 300, LeaveMs = 450, SlideMs = 140;

        public static bool Vertical(TaskbarSide side) => side == TaskbarSide.Left || side == TaskbarSide.Right;

        /// <summary>The bar and its buttons (as many as fit; the last one shown then stands for the rest).</summary>
        public static (CanvasRect strip, List<CanvasRect> chips) Layout(int count, double viewWidth, double viewHeight, double progress, TaskbarSide side = TaskbarSide.Bottom)
        {
            progress = Math.Max(0, Math.Min(1, progress));
            double shown = Height * progress;
            CanvasRect strip;
            switch (side)
            {
                case TaskbarSide.Left: strip = new CanvasRect(shown - Height, 0, Height, viewHeight); break;
                case TaskbarSide.Right: strip = new CanvasRect(viewWidth - shown, 0, Height, viewHeight); break;
                default: strip = new CanvasRect(0, viewHeight - shown, viewWidth, Height); break;
            }
            var chips = new List<CanvasRect>();
            if (count <= 0) return (strip, chips);
            bool vertical = Vertical(side);
            double length = vertical ? viewHeight : viewWidth;
            int fit = Math.Max(1, Math.Min(count, (int)((length - 2 * Side + Gap) / (Button + Gap))));
            double total = fit * Button + (fit - 1) * Gap;
            double start = (length - total) / 2, across = (Height - Button) / 2;
            for (int i = 0; i < fit; i++)
            {
                double along = start + i * (Button + Gap);
                chips.Add(vertical ? new CanvasRect(strip.X + across, along, Button, Button) : new CanvasRect(along, strip.Y + across, Button, Button));
            }
            return (strip, chips);
        }

        /// <summary>The button at a point (DIPs), −1 on the bar between buttons, null off the bar.</summary>
        public static int? ChipAt(int count, double viewWidth, double viewHeight, double progress, double x, double y, TaskbarSide side = TaskbarSide.Bottom)
        {
            var (strip, chips) = Layout(count, viewWidth, viewHeight, progress, side);
            if (progress <= 0 || !strip.Contains(x, y)) return null;
            for (int i = 0; i < chips.Count; i++) if (chips[i].Contains(x, y)) return i;
            return -1;
        }

        /// <summary>The pointer is at the taskbar's edge (where resting brings it out).</summary>
        public static bool AtEdge(TaskbarSide side, double viewWidth, double viewHeight, double x, double y)
        {
            if (x < 0 || y < 0 || x > viewWidth || y > viewHeight) return false;
            switch (side)
            {
                case TaskbarSide.Left: return x <= EdgeBand;
                case TaskbarSide.Right: return x >= viewWidth - EdgeBand;
                case TaskbarSide.Bottom: return y >= viewHeight - EdgeBand;
                default: return false;
            }
        }

        /// <summary>The pointer is on the bar that's out, or within <paramref name="margin"/> of it (it stays out).</summary>
        public static bool Near(TaskbarSide side, double viewWidth, double viewHeight, double x, double y, double margin = 24)
        {
            switch (side)
            {
                case TaskbarSide.Left: return x <= Height + margin;
                case TaskbarSide.Right: return x >= viewWidth - Height - margin;
                default: return y >= viewHeight - Height - margin;
            }
        }

        /// <summary>The slide: 0 (hidden) to 1 (out), eased, from when it started moving and which way.</summary>
        public static double Progress(double msSinceChange, bool showing)
        {
            double t = Math.Max(0, Math.Min(1, msSinceChange / SlideMs));
            double eased = 1 - (1 - t) * (1 - t);
            return showing ? eased : 1 - eased;
        }

        /// <summary>
        /// The buttons, in order: pinned everywhere, pinned on this desktop, then other plugins with windows here (in the
        /// order their windows were opened). <paramref name="manifestFor"/> finds a key's plugin (null: not here now).
        /// </summary>
        public static List<StripChip> Arrange(IEnumerable<string> pinnedEverywhere, IEnumerable<string> pinnedHere, IEnumerable<(string key, HostedInstance window)> windows,
                                              Func<string, PluginManifest> manifestFor, Func<string, string> nameFor)
        {
            var chips = new List<StripChip>();
            StripChip Find(string key) => chips.FirstOrDefault(c => PluginKeys.Same(c.Key, key));
            StripChip Get(string key)
            {
                var c = Find(key);
                if (c != null) return c;
                var m = manifestFor(key);
                c = new StripChip { Key = key, Manifest = m, Name = nameFor(key) };
                chips.Add(c);
                return c;
            }
            foreach (var k in pinnedEverywhere ?? Enumerable.Empty<string>()) if (!string.IsNullOrEmpty(k)) Get(k).PinnedEverywhere = true;
            foreach (var k in pinnedHere ?? Enumerable.Empty<string>()) if (!string.IsNullOrEmpty(k)) Get(k).PinnedHere = true;
            foreach (var (key, w) in windows) Get(key).Windows.Add(w);
            return chips;
        }
    }
}
