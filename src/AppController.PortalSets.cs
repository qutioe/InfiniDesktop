using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;
using InfiniDesktop.Portals;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;

namespace InfiniDesktop
{
    /// <summary>
    /// Predefined portals (Phase 20, backlog #30, docs/phase20-drag-portals-decisions.md), both kinds decided:
    ///   • portal sets: this desktop's open portals saved under a name; choosing a set shows exactly its portals (as they
    ///     were saved), and choosing it again while it's shown hides them;
    ///   • toolbar buttons that show or hide one portal, at the place it last had.
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdPortalSetShow = ShellContextMenu.FirstCustomId + 420,   // + index (up to 16)
                          CmdPortalSetDelete = ShellContextMenu.FirstCustomId + 436, // + index (up to 16)
                          CmdPortalSetSave = ShellContextMenu.FirstCustomId + 452,
                          CmdPortalsCloseAll = ShellContextMenu.FirstCustomId + 453,
                          CmdPortalToolbar = ShellContextMenu.FirstCustomId + 21;

        private List<PortalSetRecord> PortalSets => _source?.SavedPortalSets.ToList() ?? new List<PortalSetRecord>();

        /// <summary>The empty-canvas menu's Portals ▸ entries.</summary>
        private IEnumerable<MenuEntry> PortalSetMenuEntries()
        {
            if (_source == null) yield break;
            var sets = PortalSets.Take(16).ToList();
            for (int i = 0; i < sets.Count; i++)
                yield return MenuEntry.Item(CmdPortalSetShow + i, MenuEntry.Escape(sets[i].Name), IsShown(sets[i]));
            if (sets.Count > 0) yield return MenuEntry.Separator;
            yield return MenuEntry.Item(CmdPortalSetSave, "Save these portals as a set…", disabled: _portals.Count == 0);
            if (sets.Count > 0)
                yield return MenuEntry.Sub("Delete a set", sets.Select((s, i) => MenuEntry.Item(CmdPortalSetDelete + i, MenuEntry.Escape(s.Name))).ToArray());
            if (_portals.Count > 0) yield return MenuEntry.Item(CmdPortalsCloseAll, "Close all portals");
        }

        /// <summary>Whether exactly this set's portals are the ones open.</summary>
        private bool IsShown(PortalSetRecord set) =>
            set.Portals.Count > 0 && set.Portals.Count == _portals.Count && set.Portals.All(r => _portals.Any(p => NavigationModel.Same(p.Target, r.Target)));

        private bool RunPortalSetCommand(int id)
        {
            var sets = PortalSets;
            if (id >= CmdPortalSetShow && id < CmdPortalSetShow + 16 && id - CmdPortalSetShow < sets.Count) { ShowPortalSet(sets[id - CmdPortalSetShow]); return true; }
            if (id >= CmdPortalSetDelete && id < CmdPortalSetDelete + 16 && id - CmdPortalSetDelete < sets.Count)
            {
                Log.Info($"Portal set deleted: {sets[id - CmdPortalSetDelete].Name} (its portals stay as they are)");
                sets.RemoveAt(id - CmdPortalSetDelete);
                _source?.PortalSetsChanged(sets);
                return true;
            }
            switch (id)
            {
                case CmdPortalSetSave: SavePortalSet(); return true;
                case CmdPortalsCloseAll:
                    foreach (var p in _portals.ToList()) ClosePortal(p);
                    return true;
            }
            return false;
        }

        /// <summary>The open portals, saved under a name (an existing name is replaced).</summary>
        private void SavePortalSet()
        {
            if (_source == null || _portals.Count == 0) return;
            var sets = PortalSets;
            int n = 1;
            while (sets.Any(s => s.Name == "Portals " + n)) n++;
            string name = AskName("Name for this set of portals", "Portals " + n);
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            sets.RemoveAll(s => string.Equals(s.Name, name, StringComparison.CurrentCultureIgnoreCase));
            sets.Add(new PortalSetRecord { Name = name, Portals = _portals.Select(p => p.ToRecord()).ToList() });
            _source.PortalSetsChanged(sets);
            Log.Info($"Portal set saved: {name} ({_portals.Count} portal(s))");
        }

        /// <summary>Shows exactly this set's portals, as saved; if they're the ones shown already, hides them.</summary>
        private void ShowPortalSet(PortalSetRecord set)
        {
            if (IsShown(set))
            {
                foreach (var p in _portals.ToList()) ClosePortal(p);
                Log.Info($"Portal set hidden: {set.Name}");
                return;
            }
            foreach (var p in _portals.Where(p => !set.Portals.Any(r => NavigationModel.Same(r.Target, p.Target))).ToList()) ClosePortal(p);
            foreach (var r in set.Portals)
            {
                var open = _portals.FirstOrDefault(p => NavigationModel.Same(p.Target, r.Target));
                if (open != null) ClosePortal(open); // reopened as saved (place, size, view)
                if (LiveElsewhere(r.Target)) { Log.Info($"Portal onto {r.Target} not opened: that desktop is already live"); continue; }
                var p = OpenPortal(r.Target, r.X, r.Y, r.Width, r.Height, r.CameraX, r.CameraY, r.Fullscreen);
                if (p != null && r.Anchored) { p.Anchored = true; p.AX = r.AX; p.AY = r.AY; p.FollowCanvas(_camera.X, _camera.Y); }
            }
            SavePortals();
            Log.Info($"Portal set shown: {set.Name}");
            Invalidate();
        }

        // ───────────────────────── Toolbar buttons for one portal ─────────────────────────

        /// <summary>From a portal's menu: a button on this desktop's toolbar that shows or hides it.</summary>
        private void AddPortalShortcut(Portal p)
        {
            if (_source == null || _shortcuts.Any(s => s.Kind == ShortcutInfo.Portal && NavigationModel.Same(s.Target, p.Target))) return;
            _shortcuts.Add(new ShortcutRecord { Kind = ShortcutInfo.Portal, Target = p.Target, Name = p.Title, X = p.X, Y = p.Y, Width = p.Width, Height = p.Height });
            Log.Info($"Toolbar button added for the portal onto {p.Target}");
            SaveShortcuts();
        }

        /// <summary>A portal button: closes its portal if it's open (remembering where it was), else opens it there.</summary>
        private void TogglePortalShortcut(ShortcutRecord s)
        {
            var open = _portals.FirstOrDefault(p => NavigationModel.Same(p.Target, s.Target));
            if (open != null)
            {
                (s.X, s.Y, s.Width, s.Height) = (open.X, open.Y, open.Width, open.Height);
                ClosePortal(open);
                SaveShortcuts();
                return;
            }
            if (!DesktopExists(s.Target)) { Log.Info($"Toolbar: {s.Target} isn't there"); return; }
            if (NavigationModel.Same(s.Target, _currentFolder) || LiveElsewhere(s.Target)) { Log.Info($"Toolbar: {s.Target} is already shown"); return; }
            var v = _camera.ViewRect;
            double w = s.Width ?? Portal.DefaultWidth, h = s.Height ?? Portal.DefaultHeight;
            var portal = OpenPortal(s.Target, s.X ?? (_camera.ViewWidth - w) / 2, s.Y ?? (_camera.ViewHeight - h) / 2, w, h);
            if (portal == null) return;
            _activePortal = portal;
            SavePortals();
            NotifySurfaceState(); // the button shows it's open
        }
    }
}
