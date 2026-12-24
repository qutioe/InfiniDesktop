using System;

namespace InfiniDesktop.LiveWindows
{
    /// <summary>How a live picture is made (#12, chosen per picture).</summary>
    internal enum LiveMode
    {
        /// <summary>Windows.Graphics.Capture: frames drawn by the canvas like anything else (pans, portals, things over it).</summary>
        Capture,
        /// <summary>A DWM thumbnail: Windows draws it, at no cost to us, but on top of everything on the canvas there, and
        /// only on the canvas itself (not in portals, the preview or transitions).</summary>
        Thumbnail,
    }

    /// <summary>
    /// #12 (Phase 23): a live picture of one of this computer's windows. It's a plugin instance with no plugin behind it
    /// (<see cref="Plugins.HostedInstance.Window"/>), so it moves, resizes, pins and closes like one. Not saved: it lasts
    /// while its window does (decided), and goes when the window closes.
    /// </summary>
    internal sealed class LiveWindow
    {
        public const string PluginId = "infinidesktop.livewindow"; // no such plugin: nothing is ever started for it

        public IntPtr Hwnd;
        public string Title = "";
        public LiveMode Mode = LiveMode.Capture;
        /// <summary>Most frames a second (capture mode).</summary>
        public int Fps = 30;
        public WindowCapture Capture;
        public string Error;
        public bool Minimized;
        /// <summary>Environment.TickCount when a canvas last drew it (the capture pauses when nobody does).</summary>
        public volatile int LastDrawn;

        /// <summary>#61: its small picture for the maps, when made (TickCount), and the same as a WPF drawing for the control
        /// surface's map.</summary>
        public Shell.IconPixels MapPixels;
        public int MapPixelsAt;
        public System.Windows.Media.Drawing MapDrawing;

        /// <summary>#61: capture failed when the picture was made, so it switched to a DWM thumbnail by itself.</summary>
        public bool AutoThumbnail;

        public static readonly int[] Rates = { 60, 30, 5 };
        public static string RateName(int fps) => fps >= 60 ? "Smooth (60 a second)" : fps >= 30 ? "Normal (30 a second)" : "Low (5 a second)";
    }
}
