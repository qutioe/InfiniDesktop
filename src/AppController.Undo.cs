using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Plugins;

namespace InfiniDesktop
{
    /// <summary>
    /// #72 (Phase 40): Ctrl+Z / Ctrl+Y for arranging: moves of icons, windows, notes and launcher icons (by dragging, on the
    /// maps, Line up icons), a window's size, zone edits, and deleted notes and launcher icons. One history per desktop,
    /// while the program runs. Items are found again by what they are (a file's name, a note's id…), so a step still applies
    /// after the item was shown again. docs/phase40-decisions.md.
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdUndo = Shell.ShellContextMenu.FirstCustomId + 1500, CmdRedo = Shell.ShellContextMenu.FirstCustomId + 1501;

        private readonly ConditionalWeakTable<FolderCanvasSource, UndoHistory> _undoBySource = new ConditionalWeakTable<FolderCanvasSource, UndoHistory>();

        private UndoHistory Undos => _source == null ? null : _undoBySource.GetValue(_source, _ => new UndoHistory());

        /// <summary>What finds an item again: its kind and name, or its note's, launcher's or window's id.</summary>
        internal static string UndoKey(CanvasItem item)
        {
            switch (item.Payload)
            {
                case NoteRecord n: return "note:" + n.Id;
                case LauncherRecord l: return "launcher:" + l.Id;
                case HostedInstance i: return "window:" + i.SavedId;
            }
            return item.Name == null ? null : "item:" + item.Name;
        }

        private CanvasItem FindForUndo(string key, List<CanvasItem> items) => key == null ? null : items.FirstOrDefault(i => UndoKey(i) == key);

        private static string Things(int n, string one, string many) => n == 1 ? one : many;

        private static string MoveName(IReadOnlyCollection<CanvasItem> items)
        {
            if (items.All(i => i.Kind == CanvasItemKind.Plugin)) return Things(items.Count, "Move window", "Move windows");
            if (items.All(i => i.Kind == CanvasItemKind.Note)) return Things(items.Count, "Move note", "Move notes");
            return Things(items.Count, "Move icon", "Move icons");
        }

        /// <summary>Records a move: where the items were (<paramref name="origins"/>) and where they are now.</summary>
        private void RecordMoves(IEnumerable<(CanvasItem item, double x, double y)> origins, string name = null)
        {
            var undos = Undos;
            if (undos == null) return;
            var moved = origins.Where(o => Math.Abs(o.item.X - o.x) > 0.01 || Math.Abs(o.item.Y - o.y) > 0.01).ToList();
            if (moved.Count == 0) return;
            var before = moved.Select(o => (key: UndoKey(o.item), o.x, o.y)).Where(o => o.key != null).ToList();
            var after = moved.Select(o => (key: UndoKey(o.item), x: o.item.X, y: o.item.Y)).Where(o => o.key != null).ToList();
            if (before.Count == 0) return;
            undos.Push(name ?? MoveName(moved.Select(o => o.item).ToList()), () => PlaceForUndo(before), () => PlaceForUndo(after));
        }

        private void PlaceForUndo(List<(string key, double x, double y)> places)
        {
            var items = _scene.Items;
            var placed = new List<CanvasItem>();
            foreach (var (key, x, y) in places)
            {
                var item = FindForUndo(key, items);
                if (item == null) continue;
                if (item.Payload is HostedInstance inst && inst.Maximized) inst.Maximized = false;
                _scene.MoveTo(item, x, y);
                placed.Add(item);
            }
            if (placed.Count == 0) return;
            if (placed.Any(i => i.Kind == CanvasItemKind.Plugin)) SavePluginInstances(_scene);
            foreach (var item in placed) _source?.ItemMoved(item);
            RefreshZoneMembership();
            NotifySurfaceContent();
            Invalidate();
        }

        /// <summary>Records a window's new size (a drag of its corner).</summary>
        private void RecordResize(HostedInstance inst, CanvasRect before)
        {
            var undos = Undos;
            if (undos == null || inst.Pinned || inst.Item == null) return;
            var after = CurrentRect(inst, before);
            if (Math.Abs(after.Width - before.Width) < 0.5 && Math.Abs(after.Height - before.Height) < 0.5) return;
            string key = UndoKey(inst.Item);
            void size(CanvasRect r)
            {
                if (!(FindForUndo(key, _scene.Items)?.Payload is HostedInstance i)) return;
                if (i.Maximized) i.Maximized = false;
                ResizePlugin(i, r.Width, r.Height);
                SavePluginInstances(i.Scene);
            }
            undos.Push("Resize window", () => size(before), () => size(after));
        }

        /// <summary>The zones as saved now (before an edit is saved).</summary>
        private List<ZoneRecord> ZonesForUndo() => _source?.ZoneRecords;

        /// <summary>Records a zone edit: the zones as they were (<paramref name="before"/>) and as they are now.</summary>
        private void RecordZones(List<ZoneRecord> before, string name = "Zone change")
        {
            var undos = Undos;
            var after = ZonesForUndo();
            if (undos == null || before == null || after == null) return;
            undos.Push(name, () => PlaceZones(before), () => PlaceZones(after));
        }

        private void PlaceZones(List<ZoneRecord> zones)
        {
            _zones.Load(zones.Select(z => z.ToZone()));
            RefreshZoneMembership();
            _source?.ZonesChanged(_zones.Zones);
            Invalidate();
        }

        /// <summary>Records deleted notes (they come back as they were).</summary>
        private void RecordDeletedNotes(List<NoteRecord> notes)
        {
            var undos = Undos;
            if (undos == null || notes.Count == 0) return;
            var source = _source;
            undos.Push(Things(notes.Count, "Delete note", "Delete notes"),
                () => { foreach (var n in notes) if (!source.Notes.Any(i => (i.Payload as NoteRecord)?.Id == n.Id)) source.AddNote(n); Invalidate(); NotifySurfaceContent(); },
                () => { foreach (var n in notes) if (source.Notes.FirstOrDefault(i => (i.Payload as NoteRecord)?.Id == n.Id) is CanvasItem item) source.RemoveNote(item); Invalidate(); NotifySurfaceContent(); });
        }

        private void RecordRemovedLaunchers(List<LauncherRecord> launchers)
        {
            var undos = Undos;
            if (undos == null || launchers.Count == 0) return;
            var source = _source;
            undos.Push(Things(launchers.Count, "Remove launcher icon", "Remove launcher icons"),
                () => { foreach (var l in launchers) if (!source.Launchers.Any(i => (i.Payload as LauncherRecord)?.Id == l.Id)) source.AddLauncher(l); Invalidate(); },
                () => { foreach (var l in launchers) if (source.Launchers.FirstOrDefault(i => (i.Payload as LauncherRecord)?.Id == l.Id) is CanvasItem item) source.RemoveLauncher(item); Invalidate(); });
        }

        private bool UndoArranging(bool redo)
        {
            var undos = Undos;
            if (undos == null) return false;
            if (_interaction.IsActive || _pluginGesture != null || _mapDrag != null) return true; // not in the middle of a gesture
            string name = redo ? undos.RedoName : undos.UndoName;
            if (!(redo ? undos.Redo() : undos.Undo())) return false;
            Log.Info($"{(redo ? "Redo" : "Undo")}: {name}");
            return true;
        }

        /// <summary>The canvas menu's Undo / Redo entries (only when there's something to undo or redo).</summary>
        private IEnumerable<Shell.MenuEntry> UndoMenuEntries()
        {
            var undos = Undos;
            if (undos?.UndoName is string u) yield return Shell.MenuEntry.Item(CmdUndo, $"Undo {u.ToLowerInvariant()}\tCtrl+Z");
            if (undos?.RedoName is string r) yield return Shell.MenuEntry.Item(CmdRedo, $"Redo {r.ToLowerInvariant()}\tCtrl+Y");
        }

        private bool RunUndoCommand(int id)
        {
            if (id == CmdUndo) { UndoArranging(false); return true; }
            if (id == CmdRedo) { UndoArranging(true); return true; }
            return false;
        }
    }
}
