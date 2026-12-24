using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Native;
using InfiniDesktop.Navigation;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// Bookmarks (Phase 6 C3, and Phase 21, docs/phase21-bookmarks-surface-decisions.md):
    ///   • each desktop's own bookmarks, saved with it (as before);
    ///   • #29 global bookmarks: listed on every desktop, each a view of one desktop, kept in this computer's settings; a
    ///     desktop's bookmark becomes global from its menu, and back again from its own desktop;
    ///   • #17 the ☆ on the canvas pill: the bookmarks, Save this view, and editing them;
    ///   • #28 view links: a ".infiniview" file whose icon goes to a bookmarked view (<see cref="ViewLink"/>); Explorer opens
    ///     them through "InfiniDesktop.exe --view", handed to this running copy.
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdBmBase = ShellContextMenu.FirstCustomId + 500,
                          CmdBmGo = CmdBmBase,             // + index in AllBookmarks (up to 64)
                          CmdBmRename = CmdBmBase + 64,    // + index
                          CmdBmDelete = CmdBmBase + 128,   // + index
                          CmdBmGlobal = CmdBmBase + 192,   // + index
                          CmdBmLink = CmdBmBase + 256,     // + index
                          CmdBmSave = CmdBmBase + 320,
                          CmdBmSaveGlobal = CmdBmBase + 321;
        private const int MaxListed = 32; // of each kind, in menus

        /// <summary>#29: app-wide, unlike a desktop's own bookmarks (<see cref="_bookmarks"/>, per view).</summary>
        private readonly List<Bookmark> _globalBookmarks = new List<Bookmark>();

        private void InitBookmarks()
        {
            _globalBookmarks.Clear();
            foreach (var r in _settings.GlobalBookmarks)
                _globalBookmarks.Add(new Bookmark { Name = string.IsNullOrWhiteSpace(r.Name) ? "View" : r.Name, Desktop = r.Desktop, Global = true, Rect = new CanvasRect(r.X, r.Y, r.Width, r.Height) });
            RegisterViewLinkType();
        }

        /// <summary>What the maps draw: this desktop's bookmarks and the global ones pointing at it.</summary>
        private List<Bookmark> MapBookmarks =>
            _bookmarks.Concat(_globalBookmarks.Where(b => _currentFolder != null && NavigationModel.Same(b.Desktop, _currentFolder))).ToList();

        /// <summary>Menus list this desktop's bookmarks, then the global ones.</summary>
        private List<Bookmark> AllBookmarks => _bookmarks.Take(MaxListed).Concat(_globalBookmarks.Take(MaxListed)).ToList();

        private void LoadBookmarksAndShortcuts()
        {
            _bookmarks.Clear();
            _shortcuts.Clear();
            if (_source == null) return;
            foreach (var r in _source.SavedBookmarks)
                if (r != null && r.Width > 0 && r.Height > 0 && !double.IsNaN(r.X + r.Y + r.Width + r.Height))
                    _bookmarks.Add(new Bookmark { Name = string.IsNullOrWhiteSpace(r.Name) ? "View" : r.Name, Rect = new CanvasRect(r.X, r.Y, r.Width, r.Height) });
            foreach (var r in _source.SavedShortcuts)
                if (r != null && !string.IsNullOrEmpty(r.Target) && (r.Kind == ShortcutInfo.App || r.Kind == ShortcutInfo.Plugin || r.Kind == ShortcutInfo.Portal))
                {
                    if (r.Kind == ShortcutInfo.Plugin) r.Target = Plugins.PluginIdentity.Current(r.Target); // Phase 22: a replaced plugin's button
                    _shortcuts.Add(r);
                }
        }

        private void SaveBookmarks()
        {
            _source?.BookmarksChanged(_bookmarks.Select(b => new BookmarkRecord { Name = b.Name, X = b.Rect.X, Y = b.Rect.Y, Width = b.Rect.Width, Height = b.Rect.Height }));
            NotifySurfaceState();
            Invalidate(); // the pill's star
        }

        private void SaveGlobalBookmarks()
        {
            _settings.GlobalBookmarks = _globalBookmarks.Select(b => new GlobalBookmarkRecord { Name = b.Name, Desktop = b.Desktop, X = b.Rect.X, Y = b.Rect.Y, Width = b.Rect.Width, Height = b.Rect.Height }).ToList();
            _settings.Save();
            // Every monitor's pill and corner map list them.
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) WithView(view, () => { NotifySurfaceState(); Invalidate(); });
        }

        private void SaveBookmarkOf(Bookmark b)
        {
            if (b.Global) SaveGlobalBookmarks();
            else SaveBookmarks();
        }

        public void AddBookmark(CanvasRect? rect) => AddBookmark(rect, global: false);

        private void AddBookmark(CanvasRect? rect, bool global)
        {
            if (_source == null) return;
            var r = rect ?? _camera.ViewRect;
            if (r.Width < 1 || r.Height < 1) return;
            int n = 1;
            while (_bookmarks.Concat(_globalBookmarks).Any(b => b.Name == "View " + n)) n++;
            var bm = new Bookmark { Name = "View " + n, Rect = r, Global = global, Desktop = global ? _currentFolder : null };
            Log.Info($"Bookmark added{(global ? " (every desktop)" : "")}: {bm.Name} at ({r.X:0},{r.Y:0}) {r.Width:0}×{r.Height:0}");
            if (global) { _globalBookmarks.Add(bm); SaveGlobalBookmarks(); }
            else { _bookmarks.Add(bm); SaveBookmarks(); }
        }

        public void RenameBookmark(Bookmark b, string name)
        {
            if (b == null || string.IsNullOrWhiteSpace(name)) return;
            b.Name = name.Trim();
            SaveBookmarkOf(b);
        }

        public void DeleteBookmark(Bookmark b)
        {
            if (b == null) return;
            if (b.Global ? _globalBookmarks.Remove(b) : _bookmarks.Remove(b))
            {
                Log.Info($"Bookmark deleted: {b.Name}");
                SaveBookmarkOf(b);
            }
        }

        public bool CanMakeLocal(Bookmark b) => b != null && b.Global && _source != null && _currentFolder != null && NavigationModel.Same(b.Desktop, _currentFolder);

        /// <summary>#29: a desktop's bookmark goes into the global list (it keeps pointing at this desktop), or back.</summary>
        public void SetBookmarkGlobal(Bookmark b, bool global)
        {
            if (b == null || b.Global == global) return;
            if (global)
            {
                if (!_bookmarks.Remove(b) || _currentFolder == null) return;
                b.Global = true;
                b.Desktop = _currentFolder;
                _globalBookmarks.Add(b);
                SaveBookmarks();
                SaveGlobalBookmarks();
            }
            else
            {
                if (!CanMakeLocal(b) || !_globalBookmarks.Remove(b)) return;
                b.Global = false;
                b.Desktop = null;
                _bookmarks.Add(b);
                SaveGlobalBookmarks();
                SaveBookmarks();
            }
            Log.Info($"Bookmark {b.Name}: {(global ? "on every desktop" : "this desktop's only")}");
        }

        /// <summary>Glides so the bookmark's rectangle is centred in the view; one of another desktop opens that desktop there.</summary>
        public void GoToBookmark(Bookmark b)
        {
            if (b == null) return;
            GoToView(b.Global ? b.Desktop : _currentFolder, b.Rect);
        }

        /// <summary>Shows <paramref name="rect"/> of <paramref name="desktop"/>: a glide on this desktop, else a move there (#28/#29).</summary>
        private void GoToView(string desktop, CanvasRect rect)
        {
            if (desktop == null || _currentFolder == null) return;
            if (NavigationModel.Same(desktop, _currentFolder))
            {
                PanTo(rect.X + rect.Width / 2 - _camera.ViewWidth / 2, rect.Y + rect.Height / 2 - _camera.ViewHeight / 2, animate: true);
                return;
            }
            if (!DesktopExists(desktop)) { Log.Info($"Bookmark: {desktop} isn't there"); _tray?.ShowNotice("That desktop isn't there", desktop); return; }
            _lookAt = (NavigationModel.Normalize(desktop), rect);
            Navigate(desktop);
        }

        /// <summary>Where the camera goes on <paramref name="path"/>, opened by <see cref="GoToView"/> (used once).</summary>
        private (double x, double y)? LookAtFor(string path)
        {
            var look = _lookAt;
            _lookAt = null;
            if (!(look is var (p, r)) || !NavigationModel.Same(p, path)) return null;
            return (r.X + r.Width / 2 - _camera.ViewWidth / 2, r.Y + r.Height / 2 - _camera.ViewHeight / 2);
        }

        private string BookmarkMenuText(Bookmark b)
        {
            string text = MenuEntry.Escape(b.Name);
            if (b.Global && !NavigationModel.Same(b.Desktop, _currentFolder)) text += "    (" + MenuEntry.Escape(_nav?.Label(b.Desktop) ?? b.Desktop) + ")";
            return text;
        }

        // ───────────────────────── #17: the ☆ on the pill ─────────────────────────

        private void ShowBookmarkMenu(int sx, int sy)
        {
            if (_menuOpen || _host == null || _source == null) return;
            var all = AllBookmarks;
            var entries = new List<MenuEntry>();
            int locals = Math.Min(_bookmarks.Count, MaxListed);
            for (int i = 0; i < all.Count; i++)
            {
                if (i == locals && locals > 0) entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Item(CmdBmGo + i, BookmarkMenuText(all[i])));
            }
            if (all.Count > 0) entries.Add(MenuEntry.Separator);
            entries.Add(MenuEntry.Item(CmdBmSave, "Save this view"));
            entries.Add(MenuEntry.Item(CmdBmSaveGlobal, "Save this view for every desktop"));
            if (all.Count > 0)
            {
                entries.Add(MenuEntry.Sub("Rename", all.Select((b, i) => MenuEntry.Item(CmdBmRename + i, BookmarkMenuText(b)) ).ToArray()));
                entries.Add(MenuEntry.Sub("On every desktop", all.Select((b, i) => MenuEntry.Item(CmdBmGlobal + i, BookmarkMenuText(b), b.Global, disabled: b.Global && !CanMakeLocal(b))).ToArray()));
                entries.Add(MenuEntry.Sub("Delete", all.Select((b, i) => MenuEntry.Item(CmdBmDelete + i, BookmarkMenuText(b))).ToArray()));
            }
            _menuOpen = true;
            _claimsSuspended = true; // let the clicks that dismiss the menu reach Windows
            int id;
            try { id = TrackCustomOnlyMenu(_controlWindow.Handle, new POINT(sx, sy), entries); }
            finally { _menuOpen = false; if (!_renameOpen) _claimsSuspended = false; }
            RunBookmarkCommand(id, 0, 0, all);
        }

        /// <summary>The empty-canvas menu's Add ▸ Link to a view ▸ (#28): not on a virtual desktop (it has no folder of its own).</summary>
        private IEnumerable<MenuEntry> ViewLinkMenuEntries()
        {
            if (_source == null || CurrentVirtual != null) yield break;
            var all = AllBookmarks;
            if (all.Count == 0) yield break;
            yield return MenuEntry.Sub("Link to a view", all.Select((b, i) => MenuEntry.Item(CmdBmLink + i, BookmarkMenuText(b))).ToArray());
        }

        private bool RunBookmarkCommand(int id, double cx, double cy, List<Bookmark> all = null)
        {
            if (id < CmdBmBase || id > CmdBmSaveGlobal) return false;
            all = all ?? AllBookmarks;
            if (id == CmdBmSave || id == CmdBmSaveGlobal) { AddBookmark(null, global: id == CmdBmSaveGlobal); return true; }
            int kind = (id - CmdBmBase) / 64, index = (id - CmdBmBase) % 64;
            if (index >= all.Count) return true;
            var b = all[index];
            switch (kind)
            {
                case 0: GoToBookmark(b); break;
                case 1:
                    string name = AskName("Rename bookmark", b.Name);
                    if (!string.IsNullOrWhiteSpace(name)) RenameBookmark(b, name);
                    break;
                case 2: DeleteBookmark(b); break;
                case 3: SetBookmarkGlobal(b, !b.Global); break;
                case 4: CreateViewLink(b, cx, cy); break;
            }
            return true;
        }

        // ───────────────────────── #28: view links ─────────────────────────

        /// <summary>A link to <paramref name="b"/>'s view, as a file on this desktop at (cx, cy).</summary>
        private void CreateViewLink(Bookmark b, double cx, double cy)
        {
            if (_source == null || CurrentVirtual != null || b == null) return;
            string desktop = b.Global ? b.Desktop : _currentFolder;
            try
            {
                string path = ViewLink.FreePath(_source.Folder, b.Name);
                _source.ExpectArrivals(new[] { Path.GetFileName(path) }, cx, cy); // it appears where the menu was opened
                ViewLink.Write(path, b.Name, desktop, b.Rect);
                Log.Info($"View link made: {path} → {desktop} ({b.Rect.X:0},{b.Rect.Y:0})");
            }
            catch (Exception ex) { Log.Info($"View link not made: {ex.Message}"); }
        }

        /// <summary>A view link opened (double-click on the canvas, or Explorer through --view): go to its view.</summary>
        private void FollowViewLink(string path)
        {
            if (!(ViewLink.Read(path) is var (name, desktop, rect))) { _tray?.ShowNotice("That view link can't be read", Path.GetFileName(path)); return; }
            Log.Info($"View link {name}: {desktop} ({rect.X:0},{rect.Y:0})");
            GoToView(desktop, rect);
        }

        /// <summary>WM_COPYDATA from "InfiniDesktop.exe --view file" (Explorer) while this copy runs. True if it was one.</summary>
        private bool HandleViewMessage(IntPtr lParam)
        {
            if (!(ViewCommand.Read(lParam) is string path)) return false;
            Later(() => FollowViewLink(path));
            return true;
        }

        /// <summary>
        /// .infiniview files open with this InfiniDesktop (this user's file types, HKCU): written at each start if they point
        /// anywhere else, so a moved InfiniDesktop takes them over. Test runs skip it (INFINI_NO_FILE_TYPE=1).
        /// </summary>
        private static void RegisterViewLinkType()
        {
            if (Environment.GetEnvironmentVariable("INFINI_NO_FILE_TYPE") == "1") return;
            try
            {
                string exe = System.Reflection.Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrEmpty(exe)) return;
                const string ProgId = "InfiniDesktop.ViewLink";
                bool changed = false;
                void Set(string key, string value)
                {
                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + key))
                    {
                        if (k == null || (k.GetValue("") as string) == value) return;
                        k.SetValue("", value);
                        changed = true;
                    }
                }
                Set(ViewLink.Extension, ProgId);
                Set(ProgId, "InfiniDesktop view link");
                Set(ProgId + @"\DefaultIcon", $"\"{exe}\",0");
                Set(ProgId + @"\shell\open\command", $"\"{exe}\" --view \"%1\"");
                if (changed)
                {
                    SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
                    Log.Info($"View links (.infiniview) open with {exe}");
                }
            }
            catch (Exception ex) { Log.Info("Registering .infiniview failed: " + ex.Message); }
        }

        [DllImport("shell32")] private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
    }

    /// <summary>
    /// "InfiniDesktop.exe --view file" (#28, from Explorer). If InfiniDesktop is running, the file goes to it (WM_COPYDATA to
    /// its hidden "InfiniDesktop Control" window); if not, this run starts InfiniDesktop, which then follows the link.
    /// </summary>
    internal static class ViewCommand
    {
        private const int WM_COPYDATA = 0x004A;
        private static readonly IntPtr Tag = (IntPtr)0x49445631; // "IDV1"

        public static string LinkIn(string[] args) =>
            args.Length >= 2 && string.Equals(args[0], "--view", StringComparison.OrdinalIgnoreCase) ? args[1] : null;

        /// <summary>True if a running InfiniDesktop took the link (waiting a little for one that's still starting).</summary>
        public static bool HandToRunning(string path, string mutexName)
        {
            path = Path.GetFullPath(path);
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (Send(path)) return true;
                if (!System.Threading.Mutex.TryOpenExisting(mutexName, out var m)) return false; // not running: start it
                m.Dispose();
                System.Threading.Thread.Sleep(250); // running, but its window isn't up yet
            }
            return false;
        }

        private static bool Send(string path)
        {
            IntPtr target = FindWindow(null, "InfiniDesktop Control");
            if (target == IntPtr.Zero) return false;
            IntPtr data = Marshal.StringToHGlobalUni(path), cds = Marshal.AllocHGlobal(Marshal.SizeOf<CopyData>());
            try
            {
                Marshal.StructureToPtr(new CopyData { Tag = Tag, Bytes = (path.Length + 1) * 2, Data = data }, cds, false);
                return SendMessageTimeout(target, WM_COPYDATA, IntPtr.Zero, cds, 2 /* abort if hung */, 10000, out IntPtr result) != IntPtr.Zero && result == (IntPtr)1;
            }
            finally { Marshal.FreeHGlobal(cds); Marshal.FreeHGlobal(data); }
        }

        /// <summary>The running InfiniDesktop's side: the link's path, or null if the message isn't one.</summary>
        public static string Read(IntPtr lParam)
        {
            if (lParam == IntPtr.Zero) return null;
            var cd = Marshal.PtrToStructure<CopyData>(lParam);
            if (cd.Tag != Tag || cd.Bytes <= 2 || cd.Bytes > 64 * 1024) return null;
            string path = Marshal.PtrToStringUni(cd.Data, cd.Bytes / 2 - 1);
            return ViewLink.Is(path) && File.Exists(path) ? path : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyData { public IntPtr Tag; public int Bytes; public IntPtr Data; }

        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);
    }
}
