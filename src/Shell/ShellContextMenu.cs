using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using InfiniDesktop.Native;
using static InfiniDesktop.Native.ShellComNative;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// The real Windows shell context menu (design doc §4: "ideally integrates real Windows shell context-menu extensions"),
    /// either for a set of items in one folder or for the folder's background (New, Paste, …).
    ///
    /// Usage (UI/STA thread): create → optionally <see cref="AddCustomItems"/> → <see cref="Track"/> → if a shell command
    /// was picked and isn't one we handle ourselves (rename), <see cref="Invoke"/> → Dispose. While the menu is up, the
    /// owner window must forward menu messages to <see cref="HandleOwnerMessage"/> so owner-drawn and lazily-filled
    /// submenus (Send to, Open with, New) work.
    /// </summary>
    internal sealed class ShellContextMenu : IDisposable
    {
        public const uint FirstShellId = 1, LastShellId = 0x7FFF;
        public const int FirstCustomId = 0x8000;

        private object _menuObject; // RCW holding the IContextMenu (and 2/3 via QI)
        private IContextMenu _menu;
        private IContextMenu2 _menu2;
        private IContextMenu3 _menu3;
        private object _folderObject;
        private readonly List<IntPtr> _pidls = new List<IntPtr>();
        private IntPtr _hmenu;

        public IntPtr Owner { get; }

        /// <summary>The menu currently being tracked, if any (for the owner's message forwarding).</summary>
        public static ShellContextMenu Active { get; private set; }

        private ShellContextMenu(IntPtr owner) { Owner = owner; }

        /// <summary>Menu for items that all live in the same folder. Returns null if the shell can't provide one.</summary>
        public static ShellContextMenu ForItems(IntPtr owner, IReadOnlyList<string> paths, bool extendedVerbs)
        {
            if (paths.Count == 0) return null;
            // The names are looked up in the first one's folder: a file of another folder would be taken for its namesake there.
            if (!ShellVerbs.SameFolder(paths)) { Log.Info("Item context menu: the files are in different folders (use ShellVerbs)"); return null; }
            var m = new ShellContextMenu(owner);
            try
            {
                IShellFolder parent = null;
                var children = new IntPtr[paths.Count];
                for (int i = 0; i < paths.Count; i++)
                {
                    if (SHParseDisplayName(paths[i], IntPtr.Zero, out IntPtr abs, 0, out _) != 0) throw new InvalidOperationException("parse " + paths[i]);
                    m._pidls.Add(abs);
                    Guid iid = IID_IShellFolder;
                    if (SHBindToParent(abs, ref iid, out IntPtr pFolder, out IntPtr child) != 0) throw new InvalidOperationException("bind parent");
                    children[i] = child; // points into abs; freed with it
                    if (parent == null)
                    {
                        m._folderObject = Marshal.GetObjectForIUnknown(pFolder);
                        parent = (IShellFolder)m._folderObject;
                    }
                    Marshal.Release(pFolder);
                }

                Guid icm = IID_IContextMenu;
                if (parent.GetUIObjectOf(owner, (uint)children.Length, children, ref icm, IntPtr.Zero, out IntPtr pMenu) != 0) throw new InvalidOperationException("GetUIObjectOf");
                m.Attach(pMenu, CMF_NORMAL | CMF_CANRENAME | (extendedVerbs ? CMF_EXTENDEDVERBS : 0));
                return m;
            }
            catch (Exception ex)
            {
                Log.Info("Item context menu unavailable: " + ex.Message);
                m.Dispose();
                return null;
            }
        }

        /// <summary>Menu for a folder's empty space (New, Paste, Properties, …). Returns null if unavailable.</summary>
        public static ShellContextMenu ForFolderBackground(IntPtr owner, string folder, bool extendedVerbs)
        {
            var m = new ShellContextMenu(owner);
            try
            {
                if (SHParseDisplayName(folder, IntPtr.Zero, out IntPtr folderPidl, 0, out _) != 0) throw new InvalidOperationException("parse folder");
                m._pidls.Add(folderPidl);
                if (SHGetDesktopFolder(out IntPtr pDesktop) != 0) throw new InvalidOperationException("desktop folder");
                var desktop = (IShellFolder)Marshal.GetObjectForIUnknown(pDesktop);
                Marshal.Release(pDesktop);

                Guid isf = IID_IShellFolder;
                if (desktop.BindToObject(folderPidl, IntPtr.Zero, ref isf, out IntPtr pFolder) != 0) throw new InvalidOperationException("bind folder");
                m._folderObject = Marshal.GetObjectForIUnknown(pFolder);
                Marshal.Release(pFolder);
                Marshal.ReleaseComObject(desktop);

                Guid icm = IID_IContextMenu;
                if (((IShellFolder)m._folderObject).CreateViewObject(owner, ref icm, out IntPtr pMenu) != 0) throw new InvalidOperationException("CreateViewObject");
                m.Attach(pMenu, CMF_NORMAL | (extendedVerbs ? CMF_EXTENDEDVERBS : 0));
                return m;
            }
            catch (Exception ex)
            {
                Log.Info("Background context menu unavailable: " + ex.Message);
                m.Dispose();
                return null;
            }
        }

        private void Attach(IntPtr pMenu, uint flags)
        {
            _menuObject = Marshal.GetObjectForIUnknown(pMenu);
            Marshal.Release(pMenu);
            _menu = (IContextMenu)_menuObject;
            _menu2 = _menuObject as IContextMenu2;
            _menu3 = _menuObject as IContextMenu3;
            _hmenu = CreatePopupMenu();
            int hr = _menu.QueryContextMenu(_hmenu, 0, FirstShellId, LastShellId, flags);
            if (hr < 0) throw new InvalidOperationException($"QueryContextMenu 0x{hr:X8}");
        }

        /// <summary>Appends our own entries after a separator. Ids must be ≥ <see cref="FirstCustomId"/>.</summary>
        public void AddCustomItems(IEnumerable<(int id, string text, bool isChecked)> items, bool atTop = false)
        {
            uint pos = 0;
            bool any = false;
            foreach (var (id, text, isChecked) in items)
            {
                uint flags = MF_STRING | (isChecked ? MF_CHECKED : 0);
                if (atTop) InsertMenu(_hmenu, pos++, MF_BYPOSITION | flags, (UIntPtr)id, text);
                else
                {
                    if (!any && GetMenuItemCount(_hmenu) > 0) AppendMenu(_hmenu, MF_SEPARATOR, UIntPtr.Zero, null);
                    AppendMenu(_hmenu, flags, (UIntPtr)id, text);
                }
                any = true;
            }
            if (atTop && any && GetMenuItemCount(_hmenu) > pos) InsertMenu(_hmenu, pos, MF_BYPOSITION | MF_SEPARATOR, UIntPtr.Zero, null);
        }

        /// <summary>Appends our own entries, which may have submenus, after a separator (or at the top).</summary>
        public void AddCustomEntries(IEnumerable<MenuEntry> entries, bool atTop = false)
        {
            var list = entries.ToList();
            if (list.Count == 0) return;
            if (atTop)
            {
                uint pos = 0;
                foreach (var e in list) MenuEntry.Insert(_hmenu, pos++, e);
                if (GetMenuItemCount(_hmenu) > pos) InsertMenu(_hmenu, pos, MF_BYPOSITION | MF_SEPARATOR, UIntPtr.Zero, null);
            }
            else
            {
                if (GetMenuItemCount(_hmenu) > 0) AppendMenu(_hmenu, MF_SEPARATOR, UIntPtr.Zero, null);
                foreach (var e in list) MenuEntry.Append(_hmenu, e);
            }
        }

        /// <summary>
        /// Shows the menu at a screen point (physical pixels) and waits for a choice. Returns the chosen id (0 = dismissed)
        /// and, for shell commands, the language-independent verb when the handler has one ("rename", "delete", …).
        /// </summary>
        public (int id, string verb) Track(POINT screenPt)
        {
            // A popup menu only dismisses properly (click elsewhere, Esc) if its owner is the foreground window.
            ForceForeground(Owner);
            var previous = Active; // restored, not nulled, in case menus ever nest
            Active = this;
            int id;
            try
            {
                id = TrackPopupMenuEx(_hmenu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_LEFTALIGN, screenPt.X, screenPt.Y, Owner, IntPtr.Zero);
            }
            finally
            {
                Active = previous;
                PostMessage(Owner, WM_NULL, IntPtr.Zero, IntPtr.Zero); // documented TrackPopupMenu quirk
            }
            if (id <= 0 || id >= FirstCustomId) return (id, null);
            return (id, GetVerb((uint)id - FirstShellId));
        }

        private string GetVerb(uint offset)
        {
            IntPtr buf = Marshal.AllocHGlobal(512 * 2);
            try
            {
                Marshal.WriteInt16(buf, 0);
                int hr = _menu.GetCommandString((UIntPtr)offset, GCS_VERBW, IntPtr.Zero, buf, 512);
                return hr == 0 ? Marshal.PtrToStringUni(buf) : null;
            }
            catch { return null; }
            finally { Marshal.FreeHGlobal(buf); }
        }

        /// <summary>Runs a shell command chosen from <see cref="Track"/> (Open with, Delete, Properties, …).</summary>
        public void Invoke(int id, POINT screenPt, bool shift, bool ctrl)
        {
            var ci = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE | CMIC_MASK_ASYNCOK
                        | (shift ? CMIC_MASK_SHIFT_DOWN : 0) | (ctrl ? CMIC_MASK_CONTROL_DOWN : 0),
                hwnd = Owner,
                lpVerb = (IntPtr)(id - (int)FirstShellId),
                lpVerbW = (IntPtr)(id - (int)FirstShellId),
                nShow = 1, // SW_SHOWNORMAL
                ptInvoke = screenPt,
            };
            int hr = _menu.InvokeCommand(ref ci);
            if (hr < 0) Log.Info($"InvokeCommand failed 0x{hr:X8}");
        }

        /// <summary>
        /// Runs a shell verb by name without showing the menu (keyboard shortcuts: "delete", "copy", "cut", "paste",
        /// "open", "properties"). <paramref name="shift"/> passes Shift through, which is what turns "delete" into the
        /// shell's permanent delete (it asks for confirmation itself).
        /// </summary>
        public bool InvokeVerb(string verb, bool shift = false)
        {
            IntPtr ansi = Marshal.StringToHGlobalAnsi(verb), wide = Marshal.StringToHGlobalUni(verb);
            try
            {
                var ci = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = CMIC_MASK_UNICODE | CMIC_MASK_ASYNCOK | (shift ? CMIC_MASK_SHIFT_DOWN : 0),
                    hwnd = Owner,
                    lpVerb = ansi,
                    lpVerbW = wide,
                    nShow = 1,
                };
                int hr = _menu.InvokeCommand(ref ci);
                if (hr < 0) Log.Info($"Verb '{verb}' failed 0x{hr:X8}");
                return hr >= 0;
            }
            finally
            {
                Marshal.FreeHGlobal(ansi);
                Marshal.FreeHGlobal(wide);
            }
        }

        /// <summary>Owner window hook: lets the handler draw and fill submenus. Returns true if handled.</summary>
        public bool HandleOwnerMessage(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
        {
            result = IntPtr.Zero;
            if (msg != WM_INITMENUPOPUP && msg != WM_DRAWITEM && msg != WM_MEASUREITEM && msg != WM_MENUCHAR) return false;
            try
            {
                if (_menu3 != null) return _menu3.HandleMenuMsg2((uint)msg, wParam, lParam, out result) == 0;
                if (_menu2 != null) return _menu2.HandleMenuMsg((uint)msg, wParam, lParam) == 0;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// SetForegroundWindow is refused when another process owns the foreground (our clicks were swallowed by the hook,
        /// so Windows doesn't credit us with the input). Briefly attaching to the foreground thread's input queue is the
        /// standard way for a shell-like app to take focus for a menu the user just asked for.
        /// </summary>
        public static void ForceForeground(IntPtr hwnd)
        {
            if (SetForegroundWindow(hwnd)) return;
            IntPtr fg = GetForegroundWindow();
            uint fgThread = NativeMethods.GetWindowThreadProcessId(fg, out _);
            uint me = NativeMethods.GetCurrentThreadId();
            if (fgThread == 0 || fgThread == me) return;
            AttachThreadInput(me, fgThread, true);
            try { SetForegroundWindow(hwnd); }
            finally { AttachThreadInput(me, fgThread, false); }
        }

        // ───────────────────────── Rename support (shell-correct, like Explorer's in-place rename) ─────────────────────────

        /// <summary>The name to put in the edit box: honors "hide extensions for known file types", like Explorer.</summary>
        public static string GetEditName(string path)
        {
            return WithParent(path, (parent, child) =>
            {
                IntPtr strret = Marshal.AllocHGlobal(272); // sizeof(STRRET) on x64
                try
                {
                    if (parent.GetDisplayNameOf(child, SHGDN_INFOLDER | SHGDN_FOREDITING, strret) != 0) return null;
                    var sb = new StringBuilder(260);
                    return StrRetToBuf(strret, child, sb, (uint)sb.Capacity) == 0 ? sb.ToString() : null;
                }
                finally { Marshal.FreeHGlobal(strret); }
            });
        }

        /// <summary>
        /// Renames through the shell (IShellFolder::SetNameOf with the same flags Explorer uses), so a hidden extension is
        /// kept and the shell shows its own error dialogs (invalid characters, name in use) owned by <paramref name="owner"/>.
        /// </summary>
        public static bool Rename(IntPtr owner, string path, string newEditName)
        {
            return WithParent(path, (parent, child) =>
            {
                int hr = parent.SetNameOf(owner, child, newEditName, SHGDN_INFOLDER | SHGDN_FOREDITING, out IntPtr newPidl);
                if (newPidl != IntPtr.Zero) CoTaskMemFree(newPidl);
                if (hr != 0) Log.Info($"Rename failed 0x{hr:X8}");
                return hr == 0;
            });
        }

        private static T WithParent<T>(string path, Func<IShellFolder, IntPtr, T> action)
        {
            if (SHParseDisplayName(path, IntPtr.Zero, out IntPtr abs, 0, out _) != 0) return default;
            try
            {
                Guid iid = IID_IShellFolder;
                if (SHBindToParent(abs, ref iid, out IntPtr pFolder, out IntPtr child) != 0) return default;
                var parent = (IShellFolder)Marshal.GetObjectForIUnknown(pFolder);
                Marshal.Release(pFolder);
                try { return action(parent, child); }
                finally { Marshal.ReleaseComObject(parent); }
            }
            finally { CoTaskMemFree(abs); }
        }

        public void Dispose()
        {
            if (_hmenu != IntPtr.Zero) { DestroyMenu(_hmenu); _hmenu = IntPtr.Zero; }
            if (_menuObject != null) { Marshal.ReleaseComObject(_menuObject); _menuObject = null; }
            if (_folderObject != null) { Marshal.ReleaseComObject(_folderObject); _folderObject = null; }
            foreach (var p in _pidls) CoTaskMemFree(p);
            _pidls.Clear();
        }
    }
}
