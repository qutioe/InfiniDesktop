using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// The empty-canvas menu's own entries, grouped into submenus (backlog #46, docs/phase14-menus-decisions.md). They go
    /// below Windows' items (View, Sort by, Refresh, Paste, New…).
    /// </summary>
    internal sealed partial class AppController
    {
        private List<MenuEntry> BlankCanvasMenuEntries(double cx, double cy)
        {
            var entries = new List<MenuEntry>(UndoMenuEntries()); // #72 (Phase 40): first, when there's something to undo
            if (ZoneMenuEntry(cx, cy) is MenuEntry zone) entries.Add(zone); // only over a zone
            // One click away as well as in their groups.
            if (_source != null) entries.Add(MenuEntry.Item(CmdLineUp, "Line up icons"));
            entries.AddRange(PanMenuEntries());

            AddGroup(entries, "Add", AddPluginMenuItems(cx, cy).Concat(LauncherMenuEntries()),
                     NoteMenuEntries(), MachineCanvasMenuEntries(cx, cy), ShellIconCanvasMenuEntries(), WellCanvasMenuEntries().Concat(VirtualBackgroundMenuItems().Where(c => c.Item1 == CmdNewVirtualHere).Select(c => (MenuEntry)c)), ViewLinkMenuEntries(), LiveWindowMenuEntries()); // #28, #12 (Phase 36: recently closed windows are in the Windows tab, not here)

            var icons = new List<MenuEntry>();
            if (_source != null)
            {
                icons.Add(MenuEntry.Item(CmdLineUp, "Line up icons"));
                // #89 (Phase 35): off, or one of the grids (icon slots as before, or an even, finer grid).
                var grids = new List<MenuEntry> { MenuEntry.Item(CmdSnapStep, "Off", !_source.SnapToGrid) };
                for (int i = 0; i < IconGrid.Steps.Length; i++)
                    grids.Add(MenuEntry.Item(CmdSnapStep + 1 + i, IconGrid.Steps[i].name, _source.SnapToGrid && Math.Abs(_source.SnapStep - IconGrid.Steps[i].step) < 0.5));
                icons.Add(MenuEntry.Sub("Snap icons to grid", grids.ToArray()));
            }
            icons.Add(MenuEntry.Item(CmdEditZones, "Edit zones", _zones.EditMode));
            AddGroup(entries, "Icons && zones", icons); // && : a single & would mark the next letter as the access key

            // Not "View": Windows' own View ▸ (icon size, sort…) is just above.
            var view = new List<MenuEntry> { MenuEntry.Item(CmdEdgeDots, "Edge dots for off-screen icons", ViewMode == DisplayMode.EdgeDots) };
            if (ViewMode == DisplayMode.EdgeDots) view.Add(MenuEntry.Item(CmdEdgeDotsNearest, "Edge dots stay level with their icons", _settings.EdgeDotsNearest));
            view.Add(MenuEntry.Item(CmdFisheye, "Fisheye (whole canvas)", ViewMode == DisplayMode.Fisheye));
            if (_nav != null) view.Add(MenuEntry.Item(CmdPreview, "Show next desktop in background", _settings.BackgroundPreview));
            if (ExplorerDesktopIcons.AreVisible() is bool visible) view.Add(MenuEntry.Item(CmdExplorerIcons, "Hide Explorer's desktop icons", !visible));
            AddGroup(entries, "Canvas view", view);

            var desktop = new List<MenuEntry>();
            if (_source != null) desktop.Add(MenuEntry.Item(CmdBackground, "Background…"));
            if (_source != null && _nav != null) desktop.Add(MenuEntry.Item(CmdWheelStack, "Wheel switches between top-level desktops", _settings.WheelCyclesStack));
            AddGroup(entries, "Portals", PortalSetMenuEntries()); // #30

            AddGroup(entries, "This desktop", desktop, RestoreMenuEntries(), VirtualBackgroundMenuItems().Where(c => c.Item1 != CmdNewVirtualHere).Select(c => (MenuEntry)c),
                     (CurrentVirtual != null ? VirtualAddMenuItems(_currentFolder, thisOne: true) : PinBackgroundMenuItems()).Select(c => (MenuEntry)c)); // Phase 17

            entries.Add(MenuEntry.Separator);
            entries.Add(MenuEntry.Item(CmdDisplaySettings, "Display settings"));
            entries.Add(MenuEntry.Item(CmdPersonalize, "Personalize"));
            entries.Add(MenuEntry.Separator);
            entries.Add(MenuEntry.Item(CmdSettings, "Settings…")); // #57: the very bottom, easy to find
            return entries;
        }

        /// <summary>Adds submenu <paramref name="text"/> made of <paramref name="parts"/> (separated), unless they're all empty.</summary>
        private static void AddGroup(List<MenuEntry> entries, string text, params IEnumerable<MenuEntry>[] parts)
        {
            var children = new List<MenuEntry>();
            foreach (var part in parts)
            {
                var list = part.ToList();
                if (list.Count == 0) continue;
                if (children.Count > 0) children.Add(MenuEntry.Separator);
                children.AddRange(list);
            }
            if (children.Count > 0) entries.Add(MenuEntry.Sub(text, children.ToArray()));
        }
    }
}
