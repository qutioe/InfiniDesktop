using System;
using System.Runtime.InteropServices;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Hides Explorer's own desktop icons while the canvas stands in for the desktop (otherwise they sit on top of ours as
    /// duplicates).
    ///
    /// This deliberately does NOT use Explorer's "View → Show desktop icons" command (DefView command 0x7402). That flips a
    /// persistent setting and makes Explorer refresh the view, which re-flowed the user's real icon layout during testing.
    /// Instead it just hides Explorer's icon list window for as long as the app wants. Nothing is persisted on Explorer's
    /// side, and an Explorer restart naturally shows the icons again.
    /// </summary>
    internal static class ExplorerDesktopIcons
    {
        private const int SW_HIDE = 0, SW_SHOWNA = 8;

        /// <summary>null when Explorer's desktop icon view can't be found (e.g. Explorer not running).</summary>
        public static bool? AreVisible()
        {
            IntPtr list = FindIconList();
            if (list == IntPtr.Zero) return null;
            return IsWindowVisible(list);
        }

        /// <summary>
        /// True only while this process is the reason the list is hidden. Restoring is keyed on this, so if the user
        /// already had "Show desktop icons" off in Explorer, we never turn them on.
        /// </summary>
        public static bool HiddenByUs { get; private set; }

        /// <summary>Shows or hides Explorer's icon list. Returns true if a change was made.</summary>
        public static bool SetVisible(bool visible)
        {
            IntPtr list = FindIconList();
            if (list == IntPtr.Zero || IsWindowVisible(list) == visible) return false;
            if (visible && !HiddenByUs) return false; // not ours to show
            ShowWindow(list, visible ? SW_SHOWNA : SW_HIDE);
            HiddenByUs = !visible;
            Mark(HiddenByUs);
            Log.Info(visible ? "Explorer desktop icons shown" : "Explorer desktop icons hidden");
            return true;
        }

        /// <summary>
        /// Puts Explorer's icons back if we hid them. Safe to call from any thread and from crash handlers: it's a
        /// cross-process ShowWindow and nothing else.
        /// </summary>
        public static void RestoreIfHiddenByUs()
        {
            if (!HiddenByUs) return;
            try
            {
                IntPtr list = FindIconList();
                if (list != IntPtr.Zero) ShowWindow(list, SW_SHOWNA);
                HiddenByUs = false;
                Mark(false);
            }
            catch { /* best effort: an Explorer restart also shows them */ }
        }

        // ── Phase 32: surviving a hard kill ──
        // "Hidden by us" used to live only in memory, so after taskkill /F or a power cut the next run found the icons already
        // hidden, hid nothing itself, and so never showed them again at exit. A marker file now says we hid them, and which
        // Explorer process that was (a restarted Explorer shows its icons again by itself).

        /// <summary>The marker file. Overridable for tests.</summary>
        public static string MarkerPath =
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "explorer-icons-hidden");

        /// <summary>
        /// At start, before anything is hidden: if a run that never got to exit left Explorer's icons hidden, show them again.
        /// (This run hides them itself afterwards if that's the setting.)
        /// </summary>
        public static void RestoreAfterUncleanExit()
        {
            try
            {
                if (!System.IO.File.Exists(MarkerPath)) return;
                bool ours = MarkerApplies(System.IO.File.ReadAllText(MarkerPath), ShellIdentity());
                if (ours)
                {
                    IntPtr list = FindIconList();
                    if (list != IntPtr.Zero && !IsWindowVisible(list)) ShowWindow(list, SW_SHOWNA);
                    Log.Info("Explorer desktop icons shown again: the last run ended without putting them back");
                    Notices.Post("InfiniDesktop stopped unexpectedly last time. Explorer's desktop icons, which it had hidden, are shown again."); // #75
                }
                System.IO.File.Delete(MarkerPath);
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { Log.Info("Explorer icons marker: " + ex.Message); }
        }

        /// <summary>Was the marker written for the Explorer that's running now? (Its icons are hidden only as long as it lives.)</summary>
        internal static bool MarkerApplies(string marker, string shellNow) =>
            !string.IsNullOrWhiteSpace(marker) && shellNow != null && marker.Trim() == shellNow;

        private static void Mark(bool hidden)
        {
            try
            {
                if (!hidden) { if (System.IO.File.Exists(MarkerPath)) System.IO.File.Delete(MarkerPath); return; }
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(MarkerPath));
                System.IO.File.WriteAllText(MarkerPath, ShellIdentity() ?? "");
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { /* best effort */ }
        }

        /// <summary>The running Explorer shell: its process id and start time (ids are reused; the pair isn't).</summary>
        private static string ShellIdentity()
        {
            try
            {
                GetWindowThreadProcessId(GetShellWindow(), out uint pid);
                if (pid == 0) return null;
                using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) return pid + ";" + p.StartTime.ToFileTimeUtc();
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { return null; }
        }

        private static IntPtr FindIconList()
        {
            IntPtr defView = FindDefView();
            return defView == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
        }

        private static IntPtr FindDefView()
        {
            IntPtr progman = FindWindow("Progman", null);
            IntPtr dv = progman == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero) return dv;
            // Legacy layout: DefView lives in a top-level WorkerW. Only accept the shell's own WorkerW. Other apps' windows
            // (old-style Open/Save dialogs) also host a SHELLDLL_DefView, and hiding their file list would be a nasty bug.
            GetWindowThreadProcessId(GetShellWindow(), out uint shellPid);
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                if (GetClassName(h) != "WorkerW") return true;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid != shellPid) return true;
                IntPtr d = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (d == IntPtr.Zero) return true;
                found = d;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        [DllImport("user32")] private static extern IntPtr GetShellWindow();

        [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    }
}
