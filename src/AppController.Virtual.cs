using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;
using InfiniDesktop.Shell;
using InfiniDesktop.Virtual;

namespace InfiniDesktop
{
    /// <summary>
    /// Virtual desktops (Phase 7, docs/phase7-virtual-desktops-decisions.md): where they sit in navigation (A1), their
    /// sources, and the canvas commands for them: create, rename, delete, add and remove references (A4/A5), find a
    /// missing file (A6), and dismissing "new" files (C1).
    /// </summary>
    internal sealed partial class AppController
    {
        private VirtualDesktopStore _virtual;
        private AcknowledgedFiles _acknowledged;

        private const int CmdNewVirtualHere = ShellContextMenu.FirstCustomId + 80, CmdVdOpen = CmdNewVirtualHere + 1, CmdVdRename = CmdNewVirtualHere + 2,
                          CmdVdDelete = CmdNewVirtualHere + 3, CmdVdRules = CmdNewVirtualHere + 4, CmdRemoveRef = CmdNewVirtualHere + 5,
                          CmdLocate = CmdNewVirtualHere + 6, CmdDismissNew = CmdNewVirtualHere + 7, CmdThisVdRename = CmdNewVirtualHere + 8,
                          CmdThisVdDelete = CmdNewVirtualHere + 9, CmdAddTo = ShellContextMenu.FirstCustomId + 96; // + index (up to 16)

        private void InitVirtualDesktops()
        {
            _virtual = new VirtualDesktopStore();
            _acknowledged = new AcknowledgedFiles();
            _nav.VirtualTopLevel = () => _virtual.TopLevel.Select(r => VirtualPaths.For(r.Id));
            _nav.VirtualChildren = folder => _virtual.ChildrenOf(folder).Select(r => VirtualPaths.For(r.Id));
            _nav.VirtualParent = v => _virtual.ParentOf(v);
            _nav.VirtualName = v => _virtual.Get(v)?.Name ?? "Virtual desktop";
            _history.Exists = DesktopExists;
            FolderCanvasSource.VirtualChildrenOf = folder => _virtual.ChildrenOf(folder).Select(r => (VirtualPaths.For(r.Id), r.Name));
            _virtual.Changed += OnVirtualDesktopsChanged;
            _acknowledged.Changed += () => { ForEachSource(s => s.ReconcileSoon()); ScheduleZoneRules(); }; // acknowledged files lose their dot or leave a bin
            EnsureNewFilesDesktop();
        }

        /// <summary>C4: the global "New files" desktop, made once (watching Downloads); the user may edit or delete it.</summary>
        private void EnsureNewFilesDesktop()
        {
            if (_settings.NewFilesDesktopCreated) return;
            string downloads = KnownFolders.Downloads();
            _virtual.Create("New files", null, rec => rec.Rules.Add(new RuleRecord
            {
                Name = "New downloads",
                Folders = downloads != null ? new List<string> { downloads } : new List<string>(),
                NewFiles = true,
                Expiry = "Either",
                Days = 7,
            }));
            _settings.NewFilesDesktopCreated = true;
            _settings.Save();
        }

        /// <summary>A folder that exists, or a virtual desktop that does.</summary>
        private bool DesktopExists(string path) =>
            path != null && (VirtualPaths.IsVirtual(path) ? _virtual?.Exists(path) == true : Folder.NetworkPaths.DirectoryExists(path));

        /// <summary>The right source for a desktop: a folder's, or a virtual desktop's (whose rules may fill zones of <paramref name="zones"/>).</summary>
        private FolderCanvasSource CreateSource(string path, CanvasScene scene, ZoneSet zones)
        {
            if (!VirtualPaths.IsVirtual(path))
            {
                var source = new FolderCanvasSource(path, scene, _dispatcher);
                source.LayoutChangedOutside += () => Later(() => OnLayoutChangedOutside(source)); // Phase 32 (not from inside its own check)
                return source;
            }
            return new VirtualCanvasSource(path, _virtual, _acknowledged, scene, _dispatcher)
            {
                ZoneBounds = id => zones?.Zones.FirstOrDefault(z => z.Id == id)?.Bounds,
            };
        }

        private void ForEachSource(Action<FolderCanvasSource> action)
        {
            var seen = new HashSet<FolderCanvasSource>();
            void One(FolderCanvasSource s) { if (s != null && seen.Add(s)) action(s); }
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) // #14: every monitor's
            {
                One(view.Source);
                foreach (var p in view.Portals) One(p.Source);
                One(view.Preview?.Source);
            }
        }

        private VirtualCanvasSource CurrentVirtual => _source as VirtualCanvasSource;

        /// <summary>Created, renamed or deleted: icons in folders, the breadcrumb, the stack and the surface follow.</summary>
        private void OnVirtualDesktopsChanged()
        {
            ForEachSource(s => s.ReconcileSoon());
            if (_views.Count > 1) { foreach (var view in _views.ToArray()) WithView(view, OnVirtualDesktopsChangedHere); return; }
            OnVirtualDesktopsChangedHere();
        }

        private void OnVirtualDesktopsChangedHere()
        {
            if (_currentFolder != null && VirtualPaths.IsVirtual(_currentFolder) && !_virtual.Exists(_currentFolder))
            {
                Later(GoHome); // the desktop being shown was deleted
                return;
            }
            if (_currentFolder != null) _renderer.Breadcrumb = _nav.Breadcrumb(_currentFolder).Select(c => c.label).ToList();
            CheckPreviewTarget();
            Invalidate();
            NotifySurfaceState();
        }

        // ───────────────────────── Commands ─────────────────────────

        /// <summary>A small modal name prompt; clicks must reach it, so the canvas stops claiming them meanwhile.</summary>
        private string AskName(string title, string text)
        {
            bool suspended = _claimsSuspended;
            _claimsSuspended = true;
            try { return Surface.PromptWindow.Ask(null, title, text); }
            finally { _claimsSuspended = suspended; }
        }

        private bool Confirm(string text)
        {
            bool suspended = _claimsSuspended;
            _claimsSuspended = true;
            try
            {
                ShellContextMenu.ForceForeground(_controlWindow.Handle);
                return MessageBox.Show(text, "InfiniDesktop", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
            }
            finally { _claimsSuspended = suspended; }
        }

        /// <summary>
        /// A new virtual desktop: inside <paramref name="parentFolder"/> (its icon appears at <paramref name="at"/>), or in
        /// the top-level stack when null (A1). Returns its "vd:" path, or null if cancelled.
        /// </summary>
        public string CreateVirtualDesktop(string parentFolder, (double x, double y)? at = null)
        {
            string name = AskName("New virtual desktop", "Virtual desktop");
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (at is var (x, y) && _source != null && parentFolder != null && NavigationModel.Same(parentFolder, _source.Folder)) _source.SuggestNextPlacement(x, y);
            var rec = _virtual.Create(name, parentFolder);
            return VirtualPaths.For(rec.Id);
        }

        public void RenameVirtualDesktop(string vpath)
        {
            var rec = _virtual.Get(vpath);
            if (rec == null) return;
            string name = AskName("Rename virtual desktop", rec.Name);
            if (!string.IsNullOrWhiteSpace(name)) _virtual.Rename(vpath, name);
        }

        public void DeleteVirtualDesktop(string vpath)
        {
            var rec = _virtual.Get(vpath);
            if (rec == null) return;
            if (!Confirm($"Delete the virtual desktop “{rec.Name}”?\n\nOnly the virtual desktop goes: the files it shows stay where they are.")) return;
            _portals.Where(p => NavigationModel.Same(p.Target, vpath)).ToList().ForEach(ClosePortal);
            _virtual.Delete(vpath);
        }

        /// <summary>A4: references to these files on a virtual desktop. Its live source (shown, in a portal, previewed) updates.</summary>
        public void AddToVirtual(string vpath, IReadOnlyList<string> paths, (double x, double y)? at = null)
        {
            var rec = _virtual.Get(vpath);
            if (rec == null || paths.Count == 0) return;
            var live = LiveVirtualSource(vpath);
            int added;
            if (live != null) added = live.AddMembers(paths, at);
            else
            {
                added = 0;
                foreach (var p in paths)
                {
                    if (rec.Members.Any(m => string.Equals(m.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
                    rec.Members.Add(new MemberRecord { Path = p, FileId = FileIdentity.Of(p) });
                    added++;
                }
                if (added > 0) _virtual.Save(rec);
            }
            Log.Info($"Added {added} reference(s) to virtual desktop {rec.Name}");
        }

        private VirtualCanvasSource LiveVirtualSource(string vpath)
        {
            VirtualCanvasSource found = null;
            ForEachSource(s => { if (found == null && s is VirtualCanvasSource v && NavigationModel.Same(v.DesktopId, vpath)) found = v; });
            return found;
        }

        /// <summary>A6: point a missing reference at the file where it is now.</summary>
        private void Locate(CanvasItem item)
        {
            var v = SourceFor(item.Owner) as VirtualCanvasSource; // the main desktop's, or a portal's
            if (v == null) return;
            bool suspended = _claimsSuspended;
            _claimsSuspended = true;
            try
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Where is " + Path.GetFileName(item.Path) + " now?", FileName = Path.GetFileName(item.Path), CheckFileExists = true };
                string dir = Path.GetDirectoryName(item.Path);
                if (Directory.Exists(dir)) dlg.InitialDirectory = dir;
                if (dlg.ShowDialog() == true) v.Relocate(item.Path, dlg.FileName);
            }
            finally { _claimsSuspended = suspended; }
        }

        /// <summary>C1: opened or dismissed files stop being new.</summary>
        private void AcknowledgeNew(IEnumerable<CanvasItem> items)
        {
            foreach (var item in items.Where(i => i.IsNew && i.NewDismissable && i.Path != null))
            {
                DateTime created;
                try { created = File.GetCreationTimeUtc(item.Path); } catch { continue; }
                _acknowledged.Acknowledge(item.Path, created);
                item.IsNew = false;
            }
            Invalidate();
        }

        // ───────────────────────── Menus ─────────────────────────

        /// <summary>The custom entries for an item menu: Add to ▸ (A4), Remove from this desktop (A5), Dismiss (C1).</summary>
        private List<(int, string, bool)> VirtualItemMenuItems(IReadOnlyList<CanvasItem> selection)
        {
            var list = new List<(int, string, bool)>();
            if (_virtual == null) return list;
            var targets = _virtual.All.Where(r => !NavigationModel.Same(VirtualPaths.For(r.Id), _currentFolder)).Take(16).ToList();
            for (int i = 0; i < targets.Count; i++) list.Add((CmdAddTo + i, $"Add to “{targets[i].Name}”", false));
            if (CurrentVirtual != null) list.Add((CmdRemoveRef, "Remove from this desktop", false));
            if (selection.Any(i => i.IsNew && i.NewDismissable)) list.Add((CmdDismissNew, "Dismiss (no longer new)", false));
            return list;
        }

        /// <summary>The empty-canvas entries: a new virtual desktop in this folder, or this virtual desktop's own.</summary>
        private IEnumerable<(int, string, bool)> VirtualBackgroundMenuItems()
        {
            if (_virtual == null || _currentFolder == null) yield break;
            if (CurrentVirtual != null)
            {
                yield return (CmdVdRules, "Rules for this desktop…", false);
                yield return (CmdThisVdRename, "Rename this desktop…", false);
                yield return (CmdThisVdDelete, "Delete this desktop", false);
            }
            else yield return (CmdNewVirtualHere, "New virtual desktop here", false);
        }

        /// <summary>A virtual desktop's icon (A1): its own small menu.</summary>
        private void ShowVirtualIconMenu(CanvasItem item, Native.POINT pt)
        {
            var entries = new List<MenuEntry>
            {
                MenuEntry.Item(CmdVdOpen, "Open"), MenuEntry.Item(CmdOpenPortal, "Open as portal"), MenuEntry.Item(CmdVdRules, "Rules…"),
                MenuEntry.Item(CmdVdRename, "Rename…"), MenuEntry.Item(CmdVdDelete, "Delete virtual desktop"), MenuEntry.Separator,
            };
            entries.AddRange(VirtualAddMenuItems(item.Path, thisOne: false).Select(c => (MenuEntry)c)); // Phase 17
            entries.Add(MenuEntry.Separator);
            entries.AddRange(IconMenuEntries(new[] { item })); // its size and picture (backlog #38)
            int id = TrackCustomOnlyMenu(_controlWindow.Handle, pt, entries);
            if (RunIconCommand(id, 0, 0, new[] { item }) || RunPinnedCommand(id, 0, 0, new[] { item })) return;
            switch (id)
            {
                case CmdVdOpen: NavigateTo(item.Path, TransitionKind.Forward); break;
                case CmdOpenPortal: { var (dx, dy) = ToScreenDip(pt.X, pt.Y); CreatePortal(item.Path, dx, dy); break; }
                case CmdVdRules: OpenRuleEditor(item.Path); break;
                case CmdVdRename: RenameVirtualDesktop(item.Path); break;
                case CmdVdDelete: DeleteVirtualDesktop(item.Path); break;
            }
        }

        /// <summary>A missing reference (A6): it can't have Windows' menu, as there's no file.</summary>
        private void ShowMissingItemMenu(CanvasItem item, Native.POINT pt)
        {
            int id = TrackCustomOnlyMenu(_controlWindow.Handle, pt, new List<(int, string, bool)> { (CmdLocate, "Locate…", false), (CmdRemoveRef, "Remove from this desktop", false) });
            if (id == CmdLocate) Locate(item);
            else if (id == CmdRemoveRef) CurrentVirtual?.RemoveMembers(new[] { item.Path });
        }

        /// <summary>Runs a Phase 7 menu command. True if it was one.</summary>
        private bool RunVirtualCommand(int id, double cx, double cy, IReadOnlyList<CanvasItem> selection)
        {
            if (id >= CmdAddTo && id < CmdAddTo + 16)
            {
                var targets = _virtual.All.Where(r => !NavigationModel.Same(VirtualPaths.For(r.Id), _currentFolder)).Take(16).ToList();
                if (id - CmdAddTo < targets.Count)
                    AddToVirtual(VirtualPaths.For(targets[id - CmdAddTo].Id), selection.Where(i => i.Kind == CanvasItemKind.File && i.Path != null).Select(i => i.Path).ToList());
                return true;
            }
            switch (id)
            {
                case CmdNewVirtualHere: CreateVirtualDesktop(_source?.Folder, (cx, cy)); return true;
                case CmdRemoveRef: CurrentVirtual?.RemoveMembers(selection.Where(i => i.Path != null).Select(i => i.Path).ToList()); return true;
                case CmdDismissNew: AcknowledgeNew(selection); return true;
                case CmdVdRules: OpenRuleEditor(_currentFolder); return true;
                case CmdThisVdRename: RenameVirtualDesktop(_currentFolder); return true;
                case CmdThisVdDelete: DeleteVirtualDesktop(_currentFolder); return true;
            }
            return false;
        }

        /// <summary>Icons dropped onto a virtual desktop's icon (A4): references to them. The icons stay where they were.</summary>
        private void DropOntoVirtualIcon(CanvasItem target, IReadOnlyList<CanvasItem> items) =>
            AddToVirtual(target.Path, items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null).Select(i => i.Path).ToList());
    }

    /// <summary>A canvas drag over a virtual desktop's entry on the control surface (an overlay drop target).</summary>
    internal sealed class VirtualDropTarget
    {
        public readonly string Path;
        public VirtualDropTarget(string path) { Path = path; }
        public override bool Equals(object o) => o is VirtualDropTarget v && v.Path == Path;
        public override int GetHashCode() => Path.GetHashCode();
    }

    /// <summary>Shell known folders (Downloads has no Environment.SpecialFolder value).</summary>
    internal static class KnownFolders
    {
        /// <summary>The Downloads folder (shared with the agent: PluginSdk.FileTransfer), or null if it isn't there.</summary>
        public static string Downloads()
        {
            string d = PluginSdk.FileTransfer.Downloads();
            return Directory.Exists(d) ? d : null;
        }
    }
}

