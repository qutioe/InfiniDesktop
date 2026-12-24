using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Windows' special desktop icons (Phase 19, backlog #56, docs/phase19-shell-icons-decisions.md): This PC, Recycle Bin,
    /// Network, Control Panel and the user's folder, as canvas icons with no file behind them.
    ///   • Home shows the ones Windows' own Desktop icon settings show; Add ▸ Windows icons puts them on any desktop.
    ///   • Double-click opens them in Explorer; right-click is Windows' own menu (Empty Recycle Bin, Properties…).
    ///   • Delete (or the menu's Remove) takes the icon off that desktop only; nothing real, nor Windows' settings, changes.
    ///   • The Recycle Bin shows empty or full, and files dropped on it go there through Windows (Ctrl+Z undoes).
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdShellIconToggle = ShellContextMenu.FirstCustomId + 400, // + index (5)
                          CmdShellIconRemove = ShellContextMenu.FirstCustomId + 410;

        private List<string> _windowsShellIcons = new List<string>();
        private bool? _recycleBinFull;

        private void InitShellIcons()
        {
            _windowsShellIcons = DesktopShellIcons.ShownByWindows();
            FolderCanvasSource.AutoShellIcons = folder => _nav != null && folder != null && NavigationModel.Same(folder, _nav.Home) ? _windowsShellIcons : Enumerable.Empty<string>();
            _recycleBinFull = DesktopShellIcons.RecycleBinFull();
            // 0.5: Windows' desktop is two folders, the user's and the Public Desktop.
            _publicDesktopShown = _settings.ShowPublicDesktop;
            string shared = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            FolderCanvasSource.PublicFolderFor = folder => _publicDesktopShown && shared.Length > 0 && _nav != null && NavigationModel.Same(folder, _nav.Home) && !NavigationModel.Same(folder, shared) ? shared : null;
        }

        private volatile bool _publicDesktopShown;

        /// <summary>The setting changed: the Public Desktop's icons come or go (their places are kept).</summary>
        private void PublicDesktopSettingChanged()
        {
            if (_publicDesktopShown == _settings.ShowPublicDesktop) return;
            _publicDesktopShown = _settings.ShowPublicDesktop;
            Log.Info("The Public Desktop's icons: " + (_publicDesktopShown ? "shown" : "not shown"));
            ForEachSource(s => s.ReconcileSoon());
        }

        /// <summary>
        /// Health check (every 2 s): Windows' Desktop icon settings changed (Home follows), or the Recycle Bin filled or
        /// emptied (its icon is fetched again: Windows gives the full or the empty one).
        /// </summary>
        private void CheckShellIcons()
        {
            var shown = DesktopShellIcons.ShownByWindows();
            if (!shown.SequenceEqual(_windowsShellIcons))
            {
                Log.Info("Windows' desktop icon settings changed: " + string.Join(", ", shown.Select(DesktopShellIcons.NameOf)));
                _windowsShellIcons = shown;
                ForEachSource(s => s.Reconcile());
            }
            var full = DesktopShellIcons.RecycleBinFull();
            if (full == _recycleBinFull) return;
            _recycleBinFull = full;
            ForEachSource(s =>
            {
                foreach (var item in s.ShellItems.Where(i => i.Path == DesktopShellIcons.RecycleBin))
                    _iconLoader?.Request(item, Math.Max(16, item.RequestedIconPixels)); // its new picture replaces the old one when it comes
            });
        }

        // ───────────────────────── Menus ─────────────────────────

        /// <summary>Add ▸ Windows icons ▸ each one, checked when it's on this desktop (choosing it adds or removes it).</summary>
        private IEnumerable<MenuEntry> ShellIconCanvasMenuEntries()
        {
            if (_source == null || _zones.EditMode) yield break;
            yield return MenuEntry.Sub("Windows icons", DesktopShellIcons.All.Select((a, i) =>
                MenuEntry.Item(CmdShellIconToggle + i, a.name, _source.HasShellIcon(a.key))).ToArray());
        }

        private bool RunShellIconCommand(int id, double cx, double cy)
        {
            if (id < CmdShellIconToggle || id >= CmdShellIconToggle + DesktopShellIcons.All.Count || _source == null) return false;
            var (key, name, _) = DesktopShellIcons.All[id - CmdShellIconToggle];
            if (_source.HasShellIcon(key)) { _source.RemoveShellIcon(key); Log.Info($"{name} removed from {_currentFolder}"); }
            else { _source.AddShellIcon(key, (cx, cy)); Log.Info($"{name} added to {_currentFolder}"); }
            return true;
        }

        /// <summary>
        /// Right-click on a special icon: Windows' own menu for it, plus Remove from this desktop. Windows' Delete means the
        /// same here (only the icon goes); Rename isn't offered on the canvas.
        /// </summary>
        private void ShowShellIconMenu(CanvasItem item, Native.POINT pt, bool shift, bool ctrl)
        {
            _interaction.SelectOnly(item);
            using (var menu = ShellContextMenu.ForItems(_controlWindow.Handle, new[] { item.Path }, extendedVerbs: shift))
            {
                if (menu == null)
                {
                    if (TrackCustomOnlyMenu(_controlWindow.Handle, pt, new List<(int, string, bool)> { (CmdShellIconRemove, "Remove from this desktop", false) }) == CmdShellIconRemove)
                        RemoveShellIcons(new[] { item });
                    return;
                }
                menu.AddCustomItems(new[] { (CmdShellIconRemove, "Remove from this desktop", false) }, atTop: true);
                menu.AddCustomEntries(IconMenuEntries(new[] { item })); // its size and picture (#38), as for any icon
                var (id, verb) = menu.Track(pt);
                Log.Info($"Windows icon menu: id={id} verb={verb ?? "-"} ({DesktopShellIcons.NameOf(item.Path)})");
                if (id <= 0) return;
                if (id == CmdShellIconRemove || string.Equals(verb, "delete", StringComparison.OrdinalIgnoreCase)) { RemoveShellIcons(new[] { item }); return; }
                if (RunIconCommand(id, 0, 0, new[] { item })) return;
                if (string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase)) return; // would rename it for all of Windows
                menu.Invoke(id, pt, shift, ctrl);
            }
        }

        /// <summary>Takes special icons off the desktops they're on (each item's own: the main one's or a portal's).</summary>
        private void RemoveShellIcons(IEnumerable<CanvasItem> items)
        {
            foreach (var item in items.Where(i => i.Kind == CanvasItemKind.ShellFolder).ToList())
            {
                var source = SourceFor(item.Owner) ?? _source;
                source?.RemoveShellIcon(item.Path);
                Log.Info($"{DesktopShellIcons.NameOf(item.Path)} removed from {source?.DesktopId}");
            }
        }

        /// <summary>Double-click / Enter: Explorer, opened on it (This PC: the drives).</summary>
        private static void OpenShellIcon(CanvasItem item)
        {
            Log.Info($"Opening {DesktopShellIcons.NameOf(item.Path)}");
            try { Process.Start(new ProcessStartInfo("explorer.exe", item.Path) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { Log.Info($"Opening {item.Path} failed: {ex.Message}"); }
        }

        /// <summary>Files dropped on the Recycle Bin: deleted through Windows, as its own Delete does (its confirmation, Ctrl+Z).</summary>
        private void DropOntoRecycleBin(IReadOnlyList<CanvasItem> items)
        {
            var paths = items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null && !i.Missing).Select(i => i.Path).ToList();
            if (paths.Count == 0) return;
            Log.Info($"Drop of {paths.Count} item(s) on the Recycle Bin");
            CurrentVirtual?.ExpectDeletion(paths); // on a virtual desktop, the references go with the files
            Later(() =>
            {
                _shellBusy = true;
                try
                {
                    ShellVerbs.Run(_controlWindow.Handle, paths, "delete");
                }
                catch (Exception ex) { Log.Info("Recycling failed: " + ex.Message); }
                finally { _shellBusy = false; }
            });
        }
    }
}
