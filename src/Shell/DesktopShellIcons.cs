using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Phase 19 (#56, docs/phase19-shell-icons-decisions.md): Windows' special desktop icons (This PC, Recycle Bin, Network,
    /// Control Panel, the user's folder). They aren't files: they're shell namespace items, named "::{CLSID}" (a parsing
    /// name Windows' own functions accept), so the real icon, name and right-click menu come straight from Windows.
    /// </summary>
    internal static class DesktopShellIcons
    {
        public const string ThisPC = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
        public const string RecycleBin = "::{645FF040-5081-101B-9F08-00AA002F954E}";
        public const string Network = "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";
        public const string ControlPanel = "::{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}";
        public const string UserFiles = "::{59031A47-3F72-44A7-89C5-5595FE6B30EE}";

        /// <summary>All of them, in Windows' "Desktop icon settings" order, with a name for menus (the canvas label is Windows' own).</summary>
        public static readonly IReadOnlyList<(string key, string name, bool shownByDefault)> All = new[]
        {
            (ThisPC, "This PC", false),
            (UserFiles, "Your user folder", false),
            (Network, "Network", false),
            (RecycleBin, "Recycle Bin", true),
            (ControlPanel, "Control Panel", false),
        };

        public static bool IsShellKey(string key) => key != null && key.StartsWith("::{", StringComparison.Ordinal);

        public static string NameOf(string key) => All.FirstOrDefault(a => string.Equals(a.key, key, StringComparison.OrdinalIgnoreCase)).name ?? "Windows icon";

        private const string HideKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";

        /// <summary>
        /// The ones Windows' own "Desktop icon settings" show on the desktop: a value of 0 under HideDesktopIcons shows one,
        /// 1 hides it, and with no value it's Windows' default (only the Recycle Bin). Read only; never changed.
        /// </summary>
        public static List<string> ShownByWindows()
        {
            var shown = new List<string>();
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(HideKey))
                    foreach (var (key, _, byDefault) in All)
                    {
                        object v = k?.GetValue(key.Substring(2)); // the value is named "{CLSID}"
                        bool hidden = v is int i ? i != 0 : !byDefault;
                        if (!hidden) shown.Add(key);
                    }
            }
            catch (Exception ex) { Log.Info("Reading Windows' desktop icon settings failed: " + ex.Message); }
            return shown;
        }

        /// <summary>Whether the Recycle Bin has anything in it (all drives), or null if Windows can't say.</summary>
        public static bool? RecycleBinFull()
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            if (SHQueryRecycleBin(null, ref info) != 0) return null;
            return info.i64NumItems > 0;
        }

        [StructLayout(LayoutKind.Sequential)] // x64 only (the app is): Windows packs it to 8, the natural alignment
        private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBin(string rootPath, ref SHQUERYRBINFO info);
    }
}
