using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using InfiniDesktop.Canvas;
using InfiniDesktop.Navigation;
using InfiniDesktop.Shell;
using InfiniDesktop.Virtual;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 17 (docs/phase17-pinned-folders-decisions.md):
    ///   • pinned folders: any real folder in the top-level stack, a root of its own like a drive;
    ///   • Add files… / Add a folder… on a virtual desktop;
    ///   • a virtual desktop in Explorer's Send to (shortcuts running "InfiniDesktop.exe --add-to vd:ID", handled by
    ///     <see cref="AddToCommand"/>: handed to this running copy through WM_COPYDATA, or written directly when it isn't running).
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdPinFolder = ShellContextMenu.FirstCustomId + 380, CmdUnpinFolder = CmdPinFolder + 1,
                          CmdPinThis = CmdPinFolder + 2, CmdUnpinThis = CmdPinFolder + 3, CmdPinWell = CmdPinFolder + 4,
                          CmdVdAddFiles = CmdPinFolder + 5, CmdVdAddFolder = CmdPinFolder + 6, CmdVdSendTo = CmdPinFolder + 7,
                          CmdThisVdAddFiles = CmdPinFolder + 8, CmdThisVdAddFolder = CmdPinFolder + 9, CmdThisVdSendTo = CmdPinFolder + 10;

        /// <summary>Pinned folders that weren't there at the last check (an unplugged drive, a share offline): left out of the stack.</summary>
        private HashSet<string> _pinnedMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _pinnedCheckRunning;

        private void InitPinned()
        {
            if (_nav == null) return;
            // Read on the UI thread whenever the stack is listed: from the settings, minus the ones found missing (checked
            // off the UI thread, as a share can take seconds to answer).
            _nav.PinnedTopLevel = () => _settings.PinnedFolders.Where(p => !_pinnedMissing.Contains(p));
            CheckPinnedFolders();
            SyncSendToShortcuts();
            if (_virtual != null) _virtual.Changed += SyncSendToShortcuts; // renamed or deleted: their shortcuts follow
        }

        // ───────────────────────── Pinned folders ─────────────────────────

        public bool IsPinned(string path) => path != null && _settings.PinnedFolders.Any(p => NavigationModel.Same(p, path));

        /// <summary>A real folder that could be pinned: not virtual, not Home or a drive (they're in the stack already), not pinned yet.</summary>
        private bool CanPin(string path, bool checkDisk = true) =>
            _nav != null && path != null && !VirtualPaths.IsVirtual(path) && !IsPinned(path) && !_nav.IsTopLevel(path) && (!checkDisk || Folder.NetworkPaths.DirectoryExists(path));

        public void PinFolder(string path)
        {
            if (!CanPin(path)) return;
            _settings.PinnedFolders.Add(NavigationModel.Normalize(path));
            _settings.Save();
            Log.Info($"Pinned to the top-level stack: {path}");
            StackChanged();
        }

        public void UnpinFolder(string path)
        {
            if (_settings.PinnedFolders.RemoveAll(p => NavigationModel.Same(p, path)) == 0) return;
            _settings.TopLevelOrder.RemoveAll(p => NavigationModel.Same(p, path));
            _settings.Save();
            Log.Info($"Unpinned from the top-level stack (the folder stays): {path}");
            StackChanged();
        }

        /// <summary>The Desktops tab's Add folder…: Windows' folder picker, then pinned.</summary>
        public void PinPickedFolder()
        {
            string folder = PickFolder("A folder for the top-level stack", _source?.Folder);
            if (folder == null) return;
            if (_nav != null && _nav.IsTopLevel(folder)) { Log.Info($"{folder} is in the stack already"); return; }
            PinFolder(folder);
        }

        private void StackChanged()
        {
            NotifySurfaceState(); // the Desktops tab, the breadcrumb (a pinned folder is a root of its own)
            Invalidate();
        }

        /// <summary>Health check: whether each pinned folder is there, off the UI thread. A change updates the stack.</summary>
        private void CheckPinnedFolders()
        {
            if (_pinnedCheckRunning || _settings.PinnedFolders.Count == 0) { if (_pinnedMissing.Count > 0 && _settings.PinnedFolders.Count == 0) _pinnedMissing.Clear(); return; }
            _pinnedCheckRunning = true;
            var folders = _settings.PinnedFolders.ToList();
            System.Threading.Tasks.Task.Run(() => new HashSet<string>(folders.Where(f => !Directory.Exists(f)), StringComparer.OrdinalIgnoreCase))
                .ContinueWith(t => _dispatcher.BeginInvoke(new Action(() =>
                {
                    _pinnedCheckRunning = false;
                    if (t.Status != System.Threading.Tasks.TaskStatus.RanToCompletion || t.Result.SetEquals(_pinnedMissing)) return;
                    _pinnedMissing = t.Result;
                    StackChanged();
                })));
        }

        /// <summary>Folder icons' menu: pin or unpin it.</summary>
        private List<(int, string, bool)> PinItemMenuItems(IReadOnlyList<CanvasItem> selection)
        {
            var list = new List<(int, string, bool)>();
            if (_nav == null || selection.Count != 1 || !(selection[0].IsFolder && selection[0].Path is string path)) return list;
            if (IsPinned(path)) list.Add((CmdUnpinFolder, "Remove from the top-level stack", false));
            else if (CanPin(path)) list.Add((CmdPinFolder, "Add to the top-level stack", false));
            return list;
        }

        /// <summary>This desktop ▸: pin or unpin the folder being shown.</summary>
        private IEnumerable<(int, string, bool)> PinBackgroundMenuItems()
        {
            if (_nav == null || _currentFolder == null || VirtualPaths.IsVirtual(_currentFolder)) yield break;
            if (IsPinned(_currentFolder)) yield return (CmdUnpinThis, "Remove this folder from the top-level stack", false);
            else if (CanPin(_currentFolder)) yield return (CmdPinThis, "Add this folder to the top-level stack", false);
        }

        // ───────────────────────── Adding to a virtual desktop ─────────────────────────

        /// <summary>A virtual desktop's own entries (its icon, its Desktops-tab entry, or the one being shown).</summary>
        private IEnumerable<(int, string, bool)> VirtualAddMenuItems(string vpath, bool thisOne)
        {
            var rec = _virtual?.Get(vpath);
            if (rec == null) yield break;
            yield return (thisOne ? CmdThisVdAddFiles : CmdVdAddFiles, "Add files…", false);
            yield return (thisOne ? CmdThisVdAddFolder : CmdVdAddFolder, "Add a folder…", false);
            yield return (thisOne ? CmdThisVdSendTo : CmdVdSendTo, "Show in Explorer's Send to", rec.SendTo);
        }

        /// <summary>Add files… (several at once): references, placed at <paramref name="at"/> when it's shown, else where it looks.</summary>
        public void AddFilesToVirtual(string vpath, (double x, double y)? at = null)
        {
            var rec = _virtual?.Get(vpath);
            if (rec == null) return;
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // clicks on the dialog must reach it
            try
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Title = $"Add files to “{rec.Name}”", Multiselect = true, CheckFileExists = true };
                if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0) AddToVirtual(vpath, dlg.FileNames, at);
            }
            catch (Exception ex) { Log.Info("Add files failed: " + ex.Message); }
            finally { _claimsSuspended = suspended; }
        }

        /// <summary>Add a folder…: a reference to the folder (wheeling into it goes to the real one, A7).</summary>
        public void AddFolderToVirtual(string vpath, (double x, double y)? at = null)
        {
            var rec = _virtual?.Get(vpath);
            if (rec == null) return;
            if (PickFolder($"Add a folder to “{rec.Name}”", null) is string folder) AddToVirtual(vpath, new[] { folder }, at);
        }

        public bool IsInSendTo(string vpath) => _virtual?.Get(vpath)?.SendTo == true;

        public void ToggleSendTo(string vpath)
        {
            var rec = _virtual?.Get(vpath);
            if (rec == null) return;
            rec.SendTo = !rec.SendTo;
            _virtual.Save(rec);
            Log.Info($"Virtual desktop {rec.Name}: {(rec.SendTo ? "in" : "out of")} Explorer's Send to");
            SyncSendToShortcuts();
            NotifySurfaceState();
        }

        /// <summary>Runs a Phase 17 menu command. True if it was one.</summary>
        private bool RunPinnedCommand(int id, double cx, double cy, IReadOnlyList<CanvasItem> selection)
        {
            string itemPath = selection.Count == 1 ? selection[0].Path : null;
            switch (id)
            {
                case CmdPinFolder: PinFolder(itemPath); return true;
                case CmdUnpinFolder: UnpinFolder(itemPath); return true;
                case CmdPinThis: PinFolder(_currentFolder); return true;
                case CmdUnpinThis: UnpinFolder(_currentFolder); return true;
                case CmdVdAddFiles: AddFilesToVirtual(itemPath); return true;
                case CmdVdAddFolder: AddFolderToVirtual(itemPath); return true;
                case CmdVdSendTo: ToggleSendTo(itemPath); return true;
                case CmdThisVdAddFiles: AddFilesToVirtual(_currentFolder, (cx, cy)); return true;
                case CmdThisVdAddFolder: AddFolderToVirtual(_currentFolder, (cx, cy)); return true;
                case CmdThisVdSendTo: ToggleSendTo(_currentFolder); return true;
            }
            return false;
        }

        // ───────────────────────── Explorer's Send to ─────────────────────────

        /// <summary>
        /// One shortcut per virtual desktop shown in Send to ("InfiniDesktop - NAME"), made, renamed and removed to match.
        /// Only shortcuts InfiniDesktop made (listed in the settings) are ever removed.
        /// </summary>
        private void SyncSendToShortcuts()
        {
            if (_virtual == null) return;
            var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // file name → vd path
            foreach (var rec in _virtual.All.Where(r => r.SendTo))
            {
                string name = $"InfiniDesktop - {ShellShortcut.SafeName(rec.Name, "virtual desktop")}";
                string file = name + ".lnk";
                for (int i = 2; wanted.ContainsKey(file); i++) file = $"{name} ({i}).lnk"; // two desktops with one name
                wanted[file] = VirtualPaths.For(rec.Id);
            }
            string folder = ShellShortcut.SendToFolder;
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var made = new List<string>();
            foreach (var old in _settings.SendToMade.Where(f => !wanted.ContainsKey(f)))
                try { File.Delete(Path.Combine(folder, old)); Log.Info("Send to: removed " + old); }
                catch (Exception ex) { Log.Info($"Send to: couldn't remove {old}: {ex.Message}"); made.Add(old); }
            foreach (var w in wanted)
            {
                string path = Path.Combine(folder, w.Key), args = $"--add-to {w.Value}";
                // Unchanged ones are left alone (made before, still there, same desktop): no rewriting on every change.
                if (_settings.SendToMade.Contains(w.Key, StringComparer.OrdinalIgnoreCase) && File.Exists(path) && _sendToTargets.TryGetValue(w.Key, out var t) && t == args) { made.Add(w.Key); continue; }
                try
                {
                    ShellShortcut.Create(path, exe, args, "Add to this InfiniDesktop virtual desktop (a reference: the file stays where it is)");
                    _sendToTargets[w.Key] = args;
                    made.Add(w.Key);
                    Log.Info("Send to: " + w.Key);
                }
                catch (Exception ex) { Log.Info($"Send to: couldn't make {w.Key}: {ex.Message}"); }
            }
            if (!made.OrderBy(m => m).SequenceEqual(_settings.SendToMade.OrderBy(m => m), StringComparer.OrdinalIgnoreCase))
            {
                _settings.SendToMade = made;
                _settings.Save();
            }
        }

        /// <summary>The arguments each shortcut was made with this run (one made in an earlier run is rewritten once).</summary>
        private readonly Dictionary<string, string> _sendToTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// WM_COPYDATA from "InfiniDesktop.exe --add-to" (Explorer's Send to) while this copy runs: references added, and a
        /// notice. True if the message was one.
        /// </summary>
        private bool HandleAddToMessage(IntPtr lParam)
        {
            if (!(AddToCommand.Read(lParam) is var (vpath, paths)) || paths.Count == 0) return false;
            var rec = _virtual?.Get(vpath);
            if (rec == null) { Log.Info($"Send to: no virtual desktop {vpath}"); return true; }
            Later(() =>
            {
                AddToVirtual(vpath, paths);
                _tray?.ShowNotice("Added to “" + rec.Name + "”", paths.Count == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : $"{paths.Count} items");
            });
            return true;
        }
    }

    /// <summary>
    /// "InfiniDesktop.exe --add-to vd:ID path…" (Phase 17, from Explorer's Send to). If InfiniDesktop is running, the
    /// paths go to it (WM_COPYDATA to its hidden "InfiniDesktop Control" window). If not (decided: add without starting it),
    /// this run writes the references into the virtual desktop's file itself, holding the single-instance lock so that
    /// InfiniDesktop can't start and write the same file meanwhile.
    /// </summary>
    internal static class AddToCommand
    {
        private const int WM_COPYDATA = 0x004A;
        private static readonly IntPtr Tag = (IntPtr)0x49444132; // "IDA2"

        public static bool IsAddTo(string[] args) => args.Length >= 2 && string.Equals(args[0], "--add-to", StringComparison.OrdinalIgnoreCase);

        /// <summary>Runs the command. Returns the process exit code.</summary>
        public static int Run(string[] args, string mutexName)
        {
            string vpath = args[1];
            var paths = args.Skip(2).Where(p => File.Exists(p) || Directory.Exists(p)).Select(p => Path.GetFullPath(p)).ToList();
            if (!VirtualPaths.IsVirtual(vpath) || paths.Count == 0) return 2;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (SendToRunning(vpath, paths)) return 0;
                using (var mutex = new System.Threading.Mutex(false, mutexName))
                {
                    bool owned;
                    try { owned = mutex.WaitOne(0); } catch (System.Threading.AbandonedMutexException) { owned = true; }
                    if (owned)
                    {
                        try { return WriteDirectly(vpath, paths) ? 0 : 3; }
                        finally { mutex.ReleaseMutex(); }
                    }
                }
                System.Threading.Thread.Sleep(250); // it's running but its window isn't up yet (starting), or it's busy
            }
            return 4;
        }

        private static bool SendToRunning(string vpath, List<string> paths)
        {
            IntPtr target = FindWindow(null, "InfiniDesktop Control");
            if (target == IntPtr.Zero) return false;
            string text = vpath + "\n" + string.Join("\n", paths);
            IntPtr data = Marshal.StringToHGlobalUni(text), cds = Marshal.AllocHGlobal(Marshal.SizeOf<CopyData>());
            try
            {
                Marshal.StructureToPtr(new CopyData { Tag = Tag, Bytes = (text.Length + 1) * 2, Data = data }, cds, false);
                return SendMessageTimeout(target, WM_COPYDATA, IntPtr.Zero, cds, 2 /* abort if hung */, 10000, out IntPtr result) != IntPtr.Zero && result == (IntPtr)1;
            }
            finally { Marshal.FreeHGlobal(cds); Marshal.FreeHGlobal(data); }
        }

        /// <summary>The running InfiniDesktop's side: the message's virtual desktop and paths, or null if it isn't one.</summary>
        public static (string vpath, List<string> paths)? Read(IntPtr lParam)
        {
            if (lParam == IntPtr.Zero) return null;
            var cd = Marshal.PtrToStructure<CopyData>(lParam);
            if (cd.Tag != Tag || cd.Bytes <= 2 || cd.Bytes > 4 * 1024 * 1024) return null;
            var lines = Marshal.PtrToStringUni(cd.Data, cd.Bytes / 2 - 1).Split('\n');
            if (lines.Length < 2 || !VirtualPaths.IsVirtual(lines[0])) return null;
            return (lines[0], lines.Skip(1).Where(p => File.Exists(p) || Directory.Exists(p)).ToList());
        }

        /// <summary>InfiniDesktop isn't running: the references go straight into the virtual desktop's file.</summary>
        internal static bool WriteDirectly(string vpath, List<string> paths, string storeDirectory = null)
        {
            var store = new VirtualDesktopStore(storeDirectory);
            var rec = store.Get(vpath);
            if (rec == null) return false;
            int added = 0;
            foreach (var p in paths)
            {
                if (rec.Members.Any(m => string.Equals(m.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
                rec.Members.Add(new MemberRecord { Path = p, FileId = FileIdentity.Of(p) });
                added++;
            }
            if (added > 0) store.Save(rec);
            Log.Info($"Send to (InfiniDesktop not running): added {added} reference(s) to {rec.Name}");
            Log.Flush();
            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyData { public IntPtr Tag; public int Bytes; public IntPtr Data; }

        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);
    }
}
