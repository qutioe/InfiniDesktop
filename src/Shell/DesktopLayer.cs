using System;
using System.Threading;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop.Shell
{
    internal enum DesktopLayerMode
    {
        /// <summary>
        /// Pre-24H2 layout: after 0x052C, SHELLDLL_DefView lives in a top-level WorkerW, and the *next*
        /// top-level WorkerW (behind it) paints the wallpaper. We become a child of that WorkerW.
        /// </summary>
        LegacyWorkerW,

        /// <summary>
        /// Windows 11 24H2+ layout (verified on build 26200): Progman owns both SHELLDLL_DefView and the
        /// spawned WorkerW as *children*. We become a child of Progman, Z-ordered between DefView (icons,
        /// above us) and WorkerW (wallpaper, below us). Progman has WS_EX_NOREDIRECTIONBITMAP, so our child
        /// must be WS_EX_LAYERED to get its own redirection surface; otherwise it doesn't show up at all.
        /// </summary>
        ProgmanChild,

        /// <summary>Debug/fallback: an ordinary top-level window (--windowed).</summary>
        Windowed,

        /// <summary>#5 (Phase 14): the canvas in a window of its own, with a frame (see <see cref="DesktopLayerTarget.WindowMode"/>).</summary>
        Framed,
    }

    /// <summary>Where the canvas window should live in the desktop window hierarchy.</summary>
    internal sealed class DesktopLayerTarget
    {
        public DesktopLayerMode Mode;
        public IntPtr Progman;
        public IntPtr DefView;
        public IntPtr WallpaperWorker; // ProgmanChild mode: the WorkerW child we must stay above
        public IntPtr Parent;       // window we SetParent/create under (Zero for Windowed)
        public IntPtr InsertAfter;  // sibling to sit directly below (DefView in ProgmanChild mode), else HWND_TOP
        public CanvasWindowMode WindowMode; // Framed: an ordinary window, always below, or always on top

        public override string ToString() =>
            $"{Mode} progman=0x{Progman.ToInt64():X} defView=0x{DefView.ToInt64():X} parent=0x{Parent.ToInt64():X}";
    }

    /// <summary>
    /// The undocumented WorkerW/Progman technique (Phase 1 spec §4). Sends Progman 0x052C so it splits out
    /// a wallpaper WorkerW, then works out which of the two known window layouts this Windows build uses.
    /// </summary>
    internal static class DesktopLayer
    {
        private const uint SpawnWorkerWMessage = 0x052C;

        public static DesktopLayerTarget Find()
        {
            IntPtr progman = FindWindow("Progman", null);
            if (progman == IntPtr.Zero)
            {
                Log.Info("DesktopLayer: Progman not found (explorer not running?)");
                return null;
            }

            // wParam 0xD / lParam 1 is the variant used by current wallpaper engines; harmless if already split.
            SendMessageTimeout(progman, SpawnWorkerWMessage, new IntPtr(0xD), new IntPtr(1), SMTO_ABORTIFHUNG, 1000, out _);

            // Explorer normally restructures while handling the message; allow a couple of short retries. Longer waits
            // happen across health-check ticks, never by blocking the UI thread here.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var target = TryProgmanChild(progman) ?? TryLegacy(progman);
                if (target != null) return target;
                Thread.Sleep(50);
            }

            Log.Info("DesktopLayer: no known desktop layout found after 0x052C");
            return null;
        }

        private static DesktopLayerTarget TryProgmanChild(IntPtr progman)
        {
            IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView == IntPtr.Zero) return null;
            IntPtr worker = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            // On legacy builds, DefView also sits under Progman until 0x052C moves it, but no WorkerW child appears.
            if (worker == IntPtr.Zero) return null;

            return new DesktopLayerTarget
            {
                Mode = DesktopLayerMode.ProgmanChild,
                Progman = progman,
                DefView = defView,
                WallpaperWorker = worker,
                Parent = progman,
                InsertAfter = defView,
            };
        }

        private static DesktopLayerTarget TryLegacy(IntPtr progman)
        {
            IntPtr defViewHost = IntPtr.Zero, defView = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                IntPtr dv = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv == IntPtr.Zero) return true;
                defViewHost = hwnd;
                defView = dv;
                return false;
            }, IntPtr.Zero);

            if (defViewHost == IntPtr.Zero || defViewHost == progman) return null;

            // The wallpaper WorkerW is the next top-level WorkerW after the one hosting the icons.
            IntPtr wallpaperWorker = FindWindowEx(IntPtr.Zero, defViewHost, "WorkerW", null);
            if (wallpaperWorker == IntPtr.Zero) return null;

            return new DesktopLayerTarget
            {
                Mode = DesktopLayerMode.LegacyWorkerW,
                Progman = progman,
                DefView = defView,
                Parent = wallpaperWorker,
                InsertAfter = HWND_TOP,
            };
        }

        /// <summary>
        /// Cheap periodic health check (spec §4 re-hook). Returns null when healthy, otherwise a reason string.
        /// </summary>
        public static string Diagnose(DesktopLayerTarget target, IntPtr host)
        {
            if (host == IntPtr.Zero || !IsWindow(host)) return "host window destroyed";
            if (target.Mode == DesktopLayerMode.Windowed || target.Mode == DesktopLayerMode.Framed) return null;
            if (!IsWindow(target.Parent)) return "parent window destroyed";
            if (GetParent(host) != target.Parent) return "host was re-parented";
            if (FindWindow("Progman", null) != target.Progman) return "Progman changed (explorer restarted?)";
            if (target.Mode == DesktopLayerMode.ProgmanChild)
            {
                if (!IsWindow(target.DefView) || GetParent(target.DefView) != target.Progman) return "DefView moved";
                if (!IsBelowSibling(host, target.DefView)) return "host Z-order above DefView";
                // Explorer may restack the wallpaper WorkerW (e.g. on a wallpaper change); if it lands above us we're hidden.
                if (!IsWindow(target.WallpaperWorker) || GetParent(target.WallpaperWorker) != target.Progman) return "wallpaper WorkerW changed";
                if (!IsBelowSibling(target.WallpaperWorker, host)) return "wallpaper WorkerW above host";
            }
            return null;
        }
    }
}
