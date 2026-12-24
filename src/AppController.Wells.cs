using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using InfiniDesktop.Navigation;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Desktop wells (Phase 13, docs/phase13-wells-decisions.md): sorting targets on the canvas. Icons dropped on a well
    /// move into its folder (Ctrl copies) through Windows; double-click opens the folder in Explorer; the right-click menu
    /// opens it (Explorer, portal, as a desktop), edits the well, adds wells, and removes them (never the folders).
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdWellExplorer = ShellContextMenu.FirstCustomId + 180, CmdWellPortal = CmdWellExplorer + 1, CmdWellGoInto = CmdWellExplorer + 2,
                          CmdWellRename = CmdWellExplorer + 3, CmdWellPicture = CmdWellExplorer + 4, CmdWellResetPicture = CmdWellExplorer + 5,
                          CmdWellFolder = CmdWellExplorer + 6, CmdWellAdd = CmdWellExplorer + 7, CmdWellRemove = CmdWellExplorer + 8,
                          CmdWellRemoveGroup = CmdWellExplorer + 9, CmdNewWell = CmdWellExplorer + 10;

        /// <summary>Hooks the interaction's well events (called for each desktop's interaction).</summary>
        private void HookWells()
        {
            _interaction.WellOpenRequested += OpenWellInExplorer;
            _interaction.DroppedOnWell += (items, well, copy) =>
            {
                if (well.IsRemote) { StartCopy(well.Copy, well.Computer, well.Folder, FilePaths(items)); return; } // Phase 16: always a copy, through its agent
                // Not the well's own folder, nor a folder it's inside (Windows would refuse: "the destination is a subfolder").
                string target = well.Folder?.TrimEnd('\\') ?? "";
                var paths = items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null && !i.Missing).Select(i => i.Path)
                                 .Where(p => !string.Equals(p.TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase)
                                          && !target.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
                if (paths.Count == 0 || well.Missing) return;
                if (!copy) CurrentVirtual?.ExpectDeletion(paths); // on a virtual desktop, the moved files' references go with them
                Log.Info($"Drop of {paths.Count} item(s) on well '{well.DisplayLabel}' → {well.Folder} ({(copy ? "copy" : "move")})");
                // Through Windows: its progress, its Replace / Skip / Keep both question, and Ctrl+Z undo.
                ShellFileOperations.MoveOrCopyAsync(paths, well.Folder, copy);
            };
        }

        private static void OpenWellInExplorer(Well well)
        {
            if (well.IsRemote) { Log.Info($"Well '{well.DisplayLabel}' is on {well.Computer}: nothing to open here"); return; }
            if (well.Missing) { Log.Info($"Well '{well.DisplayLabel}': its folder {well.Folder} is gone"); return; }
            try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + well.Folder + "\"") { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { Log.Info($"Opening {well.Folder} failed: {ex.Message}"); }
        }

        /// <summary>The empty-canvas menu's entry.</summary>
        private IEnumerable<MenuEntry> WellCanvasMenuEntries()
        {
            if (_source == null || _zones.EditMode) yield break;
            yield return MenuEntry.Item(CmdNewWell, "New well…");
        }

        /// <summary>
        /// Right-click on a well or a group's empty space (canvas point <paramref name="cx"/>, <paramref name="cy"/>). True if
        /// there was one there (its menu was shown).
        /// </summary>
        private bool WellContextMenu(double cx, double cy, POINT pt)
        {
            var (group, well) = _zones.Wells.HitTest(cx, cy);
            if (group == null) return false;
            var entries = new List<MenuEntry>();
            if (well != null && well.IsRemote)
            {
                // Phase 16: a folder on another computer. Its state is here, as the well itself only shows a bar.
                entries.Add(MenuEntry.Item(0, MenuEntry.Escape($"{well.Folder} on {well.Computer}"), disabled: true));
                if (well.Missing) entries.Add(MenuEntry.Item(0, $"{well.Computer} can't take files now (offline, or its agent is too old)", disabled: true));
                if (well.Copy.Text != null) entries.Add(MenuEntry.Item(0, MenuEntry.Escape(well.Copy.Text), disabled: true));
                if (CopyRunning(well.Copy)) entries.Add(MenuEntry.Item(CmdWellCancelCopy, "Cancel the copy"));
                entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Item(CmdWellRename, "Rename…"));
                entries.Add(MenuEntry.Item(CmdWellPicture, "Change picture…"));
                if (well.Picture != null) entries.Add(MenuEntry.Item(CmdWellResetPicture, "Reset picture"));
                entries.Add(MenuEntry.Item(CmdWellFolder, "Change folder…", disabled: well.Missing));
                entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Item(CmdWellAdd, $"New well below on {MenuEntry.Escape(well.Computer)}…", disabled: well.Missing));
                entries.Add(MenuEntry.Item(CmdWellRemove, "Remove well (its folder stays)"));
            }
            else if (well != null)
            {
                entries.Add(MenuEntry.Item(CmdWellExplorer, "Open in Explorer", disabled: well.Missing));
                entries.Add(MenuEntry.Item(CmdWellPortal, "Open as a portal", disabled: well.Missing || _nav == null));
                entries.Add(MenuEntry.Item(CmdWellGoInto, "Go into it", disabled: well.Missing || _nav == null));
                if (!well.Missing && CanPin(well.Folder, checkDisk: false)) entries.Add(MenuEntry.Item(CmdPinWell, "Add its folder to the top-level stack")); // Phase 17
                entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Item(CmdWellRename, "Rename…"));
                entries.Add(MenuEntry.Item(CmdWellPicture, "Change picture…"));
                if (well.Picture != null) entries.Add(MenuEntry.Item(CmdWellResetPicture, "Reset picture"));
                entries.Add(MenuEntry.Item(CmdWellFolder, well.Missing ? "Change folder… (it's gone)" : "Change folder…"));
                entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Item(CmdWellAdd, "New well below…"));
                entries.Add(MenuEntry.Item(CmdWellRemove, "Remove well (its folder stays)"));
            }
            else
            {
                entries.Add(MenuEntry.Item(CmdWellAdd, "New well in this group…"));
                _menuRemoteWells = RemoteWellChoices();
                if (_menuRemoteWells.Count > 0)
                    entries.Add(MenuEntry.Sub("New remote well in this group on", _menuRemoteWells.Select((n, i) => MenuEntry.Item(CmdNewRemoteWell + i, MenuEntry.Escape(n) + "…")).ToArray()));
                entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Item(CmdWellRemoveGroup, $"Remove these {group.Wells.Count} wells (their folders stay)"));
            }
            int id = TrackCustomOnlyMenu(_controlWindow.Handle, pt, entries);
            if (!RunWellCommand(id, group, well, cx, cy, pt)) RunMachineCommand(id, cx, cy);
            return true;
        }

        private bool RunWellCommand(int id, WellGroup group, Well well, double cx, double cy, POINT pt)
        {
            var wells = _zones.Wells;
            switch (id)
            {
                case CmdWellExplorer when well != null: OpenWellInExplorer(well); return true;
                case CmdWellPortal when well != null:
                    var (dx, dy) = ToScreenDip(pt.X, pt.Y);
                    CreatePortal(well.Folder, dx, dy);
                    return true;
                case CmdWellGoInto when well != null: NavigateTo(well.Folder, TransitionKind.Forward); return true;
                case CmdPinWell when well != null: PinFolder(well.Folder); return true;
                case CmdWellRename when well != null:
                    string label = AskName("Well label", well.DisplayLabel);
                    if (label == null) return true;
                    well.Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(); // empty = the folder's name
                    wells.Edited(group, well);
                    break;
                case CmdWellPicture when well != null:
                    if (PickPicture($"A picture for the well “{well.DisplayLabel}”") is string picture) { well.Picture = picture; wells.Edited(group, well); }
                    break;
                case CmdWellResetPicture when well != null: well.Picture = null; wells.Edited(group, well); break;
                case CmdWellCancelCopy when well != null: CancelCopies(well.Copy); return true;
                case CmdWellFolder when well != null && well.IsRemote:
                    if (PickRemoteFolder(well.Computer, $"The folder on {well.Computer} for the well “{well.DisplayLabel}”", well.Folder) is string remoteFolder) { well.Folder = remoteFolder; wells.Edited(group, well); }
                    break;
                case CmdWellAdd when well != null && well.IsRemote:
                    // Below it, on the same computer, starting where its folder is.
                    if (NewRemoteWellFolder(well.Computer, well.Folder) is var (rf, rl) && rf != null) wells.Insert(group, rf, rl, well.Col, well.Row + 1, well.Computer);
                    break;
                case CmdWellFolder when well != null:
                    if (PickFolder($"The folder for the well “{well.DisplayLabel}”", well.Folder) is string folder) { well.Folder = folder; wells.Edited(group, well); }
                    break;
                case CmdWellAdd when group != null:
                    if (NewWellFolder() is var (f, l) && f != null)
                    {
                        if (well != null) wells.Insert(group, f, l, well.Col, well.Row + 1); // just below, at its indent
                        else wells.Add(group, f, l, 0, group.Wells.Max(w => w.Row) + 1);
                    }
                    break;
                case CmdWellRemove when well != null:
                    Log.Info($"Well '{well.DisplayLabel}' removed ({well.Folder} stays)");
                    wells.Remove(group, well);
                    break;
                case CmdWellRemoveGroup when group != null:
                    if (!Confirm($"Remove these {group.Wells.Count} wells?\n\nOnly the wells go; the folders they point at stay as they are.")) return true;
                    wells.RemoveGroup(group);
                    break;
                case CmdNewWell:
                    if (NewWellFolder() is var (nf, nl) && nf != null) wells.NewGroup(cx, cy, nf, nl);
                    break;
                default: return false;
            }
            WellsTouched();
            return true;
        }

        /// <summary>After wells were added, removed or edited: hover tracking may be needed now, and redraw.</summary>
        private void WellsTouched()
        {
            UpdateHoverTracking();
            Invalidate();
        }

        /// <summary>New well: the folder, then its label (the folder's name by default). (null, null) if cancelled.</summary>
        private (string folder, string label) NewWellFolder()
        {
            string folder = PickFolder("The folder for a new well", _source?.Folder);
            if (folder == null) return (null, null);
            string name = Path.GetFileName(folder.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = folder;
            string label = AskName("Well label", name);
            if (label == null) return (null, null);
            return (folder, string.IsNullOrWhiteSpace(label) || label.Trim() == name ? null : label.Trim());
        }

        private string PickFolder(string title, string start)
        {
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // clicks on the dialog must reach it
            try { return FolderPicker.Pick(_controlWindow.Handle, title, start); }
            catch (Exception ex) { Log.Info("Folder picker failed: " + ex.Message); return null; }
            finally { _claimsSuspended = suspended; }
        }

        /// <summary>A picture file, copied into the icon store (as for icons' own pictures, #38). Null if cancelled or unusable.</summary>
        private string PickPicture(string title)
        {
            bool suspended = _claimsSuspended;
            _claimsSuspended = true;
            try
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = title,
                    Filter = "Pictures and icons|*.png;*.ico;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|All files|*.*",
                };
                if (dlg.ShowDialog() != true) return null;
                string name = ImportIcon(dlg.FileName);
                _iconPicturesFailed.Remove(name);
                return name;
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"That file can't be used as a picture:\n{ex.Message}", "InfiniDesktop");
                return null;
            }
            finally { _claimsSuspended = suspended; }
        }

        /// <summary>Health check: a well's folder appeared or disappeared (moved, deleted, a drive unplugged).</summary>
        private readonly HashSet<WellSet> _wellChecksRunning = new HashSet<WellSet>(); // #14: each monitor's desktop has its own wells

        private void CheckWellFolders()
        {
            // On a worker thread: Directory.Exists on an unreachable network share can block for seconds. One check at a
            // time, so a slow one never piles up more behind it.
            var wells = _zones?.Wells;
            if (wells == null || _wellChecksRunning.Contains(wells)) return;
            var checks = wells.FolderChecks();
            if (checks.Count == 0) return;
            _wellChecksRunning.Add(wells);
            System.Threading.Tasks.Task.Run(() => checks.Select(c => (c.well, string.IsNullOrEmpty(c.folder) || !Directory.Exists(c.folder))).ToList())
                .ContinueWith(t => _dispatcher.BeginInvoke(new Action(() =>
                {
                    _wellChecksRunning.Remove(wells);
                    if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && wells.ApplyMissing(t.Result)) Invalidate();
                })));
        }
    }
}
