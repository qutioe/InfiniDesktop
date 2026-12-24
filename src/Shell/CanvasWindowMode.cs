using System;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Backlog #5 (Phase 14): where the canvas lives. On the desktop (the wallpaper layer, as always), or in a window of
    /// its own: an ordinary one, one kept under every other window, or one kept above them. In a window, the real desktop
    /// is Windows' own again (docs/phase14-menus-decisions.md).
    /// </summary>
    internal enum CanvasWindowMode { Desktop, Window, OnBottom, OnTop }

    internal static class CanvasWindowModes
    {
        public static readonly CanvasWindowMode[] All = { CanvasWindowMode.Desktop, CanvasWindowMode.Window, CanvasWindowMode.OnBottom, CanvasWindowMode.OnTop };

        public static string Name(CanvasWindowMode m)
        {
            switch (m)
            {
                case CanvasWindowMode.Window: return "In a window";
                case CanvasWindowMode.OnBottom: return "Window, always below";
                case CanvasWindowMode.OnTop: return "Window, always on top";
                default: return "On the desktop";
            }
        }

        public static CanvasWindowMode Parse(string s) =>
            Enum.TryParse(s, out CanvasWindowMode m) && Array.IndexOf(All, m) >= 0 ? m : CanvasWindowMode.Desktop;
    }
}
