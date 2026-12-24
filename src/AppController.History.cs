using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Folder;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// #73 (Phase 40): canvas menu ▸ This desktop ▸ Restore arrangement from ▸ (the layout history's copies, newest first).
    /// A restore keeps the arrangement it replaces ("Just before you restored…"), so it can be undone from the same menu.
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdRestoreLayout = ShellContextMenu.FirstCustomId + 1510, MaxRestoreEntries = 12;
        private List<LayoutHistory.Entry> _restoreEntries = new List<LayoutHistory.Entry>();

        private IEnumerable<MenuEntry> RestoreMenuEntries()
        {
            _restoreEntries = _source == null ? new List<LayoutHistory.Entry>() : LayoutHistory.Entries(_source.DesktopId).Take(MaxRestoreEntries).ToList();
            if (_source == null) yield break;
            var today = DateTime.Now;
            var items = _restoreEntries.Select((e, i) => MenuEntry.Item(CmdRestoreLayout + i, e.Label(today))).ToList();
            if (items.Count == 0) items.Add(MenuEntry.Item(CmdRestoreLayout + MaxRestoreEntries, "(no copies yet: one is kept each day you change it)", disabled: true));
            yield return MenuEntry.Sub("Restore arrangement from", items.ToArray());
        }

        private bool RunRestoreCommand(int id)
        {
            int i = id - CmdRestoreLayout;
            if (i < 0 || i > MaxRestoreEntries) return false;
            if (i >= _restoreEntries.Count || _source == null) return true;
            var entry = _restoreEntries[i];
            var source = _source;
            string label = entry.Label(DateTime.Now);
            if (!Confirm($"Put this desktop's icons, zones, windows and notes back as they were ({label.ToLowerInvariant()})?\n\n" +
                         "Files aren't touched. What's there now is kept: Restore arrangement from ▸ \"Just before you restored\" brings it back.")) return true;
            if (!source.RestoreLayout(entry.Path, out string error))
            {
                Notices.Post($"That copy couldn't be read ({error}).");
                return true;
            }
            _undoBySource.Remove(source); // the old steps don't fit the restored arrangement
            ReloadDesktop(source);
            Notices.Post($"Arrangement restored ({label.ToLowerInvariant()}).");
            return true;
        }
    }
}
