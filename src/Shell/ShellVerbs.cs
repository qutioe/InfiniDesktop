using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// 0.5: Windows' commands (delete, copy, cut, properties) on icons whose files are in different folders: a virtual
    /// desktop's, or the Public Desktop's beside the user's own. Windows' own menu takes the files of one folder only, by
    /// their names in it: handed files from two folders, it looked for all the names in the first one, and could delete a
    /// file there that merely had the same name. So those go to Windows by their full paths, or folder by folder.
    /// </summary>
    internal static class ShellVerbs
    {
        /// <summary>The folder a file is in ("" for a special icon such as the Recycle Bin, which is in none).</summary>
        private static string FolderOf(string path) =>
            DesktopShellIcons.IsShellKey(path) ? "" : Path.GetDirectoryName(path.TrimEnd('\\')) ?? path;

        /// <summary>Are they all in one folder, so that Windows' own menu can take them together?</summary>
        public static bool SameFolder(IEnumerable<string> paths) =>
            paths.Select(FolderOf).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() < 2;

        /// <summary>Runs one of Windows' commands on all of them. <paramref name="shift"/>: with delete, permanently.</summary>
        public static void Run(IntPtr owner, IReadOnlyList<string> paths, string verb, bool shift = false)
        {
            if (paths.Count == 0) return;
            if (!SameFolder(paths))
                switch (verb)
                {
                    case "delete": ShellFileOperations.DeleteAsync(paths, permanently: shift); return;
                    case "copy": PutOnClipboard(paths, cut: false); return;
                    case "cut": PutOnClipboard(paths, cut: true); return;
                }
            foreach (var group in paths.GroupBy(FolderOf, StringComparer.OrdinalIgnoreCase))
                using (var menu = ShellContextMenu.ForItems(owner, group.ToList(), extendedVerbs: false))
                    menu?.InvokeVerb(verb, shift);
        }

        /// <summary>Files on the clipboard as Explorer puts them there: pasted as a copy, or moved after Cut.</summary>
        internal static System.Windows.DataObject ClipboardData(IReadOnlyList<string> paths, bool cut)
        {
            var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, paths.ToArray());
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 /* move */ : 5 /* copy or link */)));
            return data;
        }

        private static void PutOnClipboard(IReadOnlyList<string> paths, bool cut)
        {
            try { System.Windows.Clipboard.SetDataObject(ClipboardData(paths, cut), copy: true); }
            catch (System.Runtime.InteropServices.ExternalException ex) { Log.Info("The clipboard is in use: " + ex.Message); }
        }
    }
}
