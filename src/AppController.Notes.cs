using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// #70 (Phase 35, docs/phase35-decisions.md): notes (text on a card, or the text alone: Phase 36 made labels one kind of note) placed anywhere on a
    /// desktop. Added from the canvas menu (Add ▸ Note… / Label…), moved like icons, edited by double-click, F2 or the
    /// right-click menu, removed with Delete. Saved in the desktop's layout (FolderCanvasSource).
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdNoteAdd = ShellContextMenu.FirstCustomId + 990, CmdLabelAdd = CmdNoteAdd + 1,
                          CmdNoteEdit = CmdNoteAdd + 2, CmdNoteDelete = CmdNoteAdd + 3, CmdNoteCard = CmdNoteAdd + 4,
                          CmdNoteSize = ShellContextMenu.FirstCustomId + 1000,   // + index into NoteLook.Sizes
                          CmdNoteColor = ShellContextMenu.FirstCustomId + 1010;  // + index into NoteLook.Colors

        /// <summary>For the canvas menu's Add ▸ group. Phase 36: one entry; "On a card" in the editor makes it a note or a label.</summary>
        private IEnumerable<MenuEntry> NoteMenuEntries()
        {
            if (_source == null) yield break;
            yield return MenuEntry.Item(CmdNoteAdd, "Note…");
        }

        /// <summary>Phase 36: a new note looks like the last one made (card or not, size, colour), this run.</summary>
        private NoteRecord _lastNoteLook;

        /// <summary>Runs a note command from the canvas menu at (cx, cy). True if it was one.</summary>
        private bool RunNoteCommand(int id, double cx, double cy)
        {
            if (id != CmdNoteAdd && id != CmdLabelAdd) return false;
            if (_source == null) return true;
            var note = NoteRecord.New(cx, cy, "", card: _lastNoteLook?.Card ?? true);
            if (_lastNoteLook != null) (note.Size, note.Color) = (_lastNoteLook.Size, _lastNoteLook.Color);
            if (!WithClaimsSuspended(() => Surface.NoteWindow.Edit("New note", note))) return true;
            _lastNoteLook = new NoteRecord { Card = note.Card, Size = note.Size, Color = note.Color };
            var item = _source.AddNote(note);
            if (item != null) { _interaction.SelectOnly(item); Log.Info($"Note added on {_currentFolder}{(note.Card ? "" : " (no card)")}"); }
            Invalidate();
            NotifySurfaceContent();
            return true;
        }

        private void EditNote(CanvasItem item)
        {
            if (!(item?.Payload is NoteRecord note) || _source == null) return;
            var copy = new NoteRecord { Id = note.Id, X = note.X, Y = note.Y, Text = note.Text, Size = note.Size, Card = note.Card, Color = note.Color };
            if (!WithClaimsSuspended(() => Surface.NoteWindow.Edit("Edit note", copy))) return;
            (note.Text, note.Size, note.Card, note.Color) = (copy.Text, copy.Size, copy.Card, copy.Color);
            NoteOwner(item)?.NoteChanged(item);
            Invalidate();
        }

        private void DeleteNotes(IList<CanvasItem> notes)
        {
            if (notes.Count == 0) return;
            // Phase 40 (#72): no question any more: Ctrl+Z brings them back (notes on this desktop; one in a portal is asked about).
            bool elsewhere = notes.Any(n => NoteOwner(n) != _source);
            bool long_ = notes.Any(n => (n.Payload as NoteRecord)?.Text?.Length > 40);
            if (elsewhere && long_ && !Confirm(notes.Count == 1 ? "Delete this note? It can't be brought back." : $"Delete these {notes.Count} notes? They can't be brought back.")) return;
            RecordDeletedNotes(notes.Where(n => NoteOwner(n) == _source).Select(n => n.Payload).OfType<NoteRecord>().ToList());
            foreach (var n in notes) NoteOwner(n)?.RemoveNote(n);
            if (!elsewhere) Notices.Post(notes.Count == 1 ? "Note deleted. Ctrl+Z brings it back." : $"{notes.Count} notes deleted. Ctrl+Z brings them back.");
            Log.Info($"{notes.Count} note(s) deleted on {_currentFolder}");
            Invalidate();
            NotifySurfaceContent();
        }

        /// <summary>The desktop a note belongs to (the main one, or one shown in a portal).</summary>
        private Folder.FolderCanvasSource NoteOwner(CanvasItem item)
        {
            if (_source?.Notes.Contains(item) == true) return _source;
            return _v.Portals.Select(p => p.Source).FirstOrDefault(s => s?.Notes.Contains(item) == true);
        }

        // ───────────────────────── #75 (Phase 35): notices ─────────────────────────

        private System.Windows.Threading.DispatcherTimer _noticeTimer;

        /// <summary>Shows notices as they're posted (any thread), and redraws when the last one ends.</summary>
        private void StartNotices()
        {
            _noticeTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, _dispatcher);
            _noticeTimer.Tick += (s, e) => { _noticeTimer.Stop(); RefreshNotices(); };
            Notices.Posted += () => _dispatcher.BeginInvoke(new Action(RefreshNotices));
            RefreshNotices(); // any posted before the canvas was up (settings, Explorer's icons)
        }

        private void RefreshNotices()
        {
            if (_disposed) return;
            Invalidate();
            var (_, next) = Notices.Current();
            _noticeTimer.Stop();
            if (next is DateTime end)
            {
                _noticeTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, (end - DateTime.UtcNow).TotalMilliseconds + 20));
                _noticeTimer.Start();
            }
        }

        private void ShowNoteMenu(CanvasItem item, POINT pt)
        {
            if (!(item.Payload is NoteRecord note)) return;
            var sizes = NoteLook.Sizes.Select((s, i) => MenuEntry.Item(CmdNoteSize + i, s.name, note.Size == i)).ToArray();
            var colors = NoteLook.Colors.Select((c, i) => MenuEntry.Item(CmdNoteColor + i, c.name, note.Color == i)).ToArray();
            var entries = new List<MenuEntry>
            {
                MenuEntry.Item(CmdNoteEdit, "Edit…"),
                MenuEntry.Sub("Size", sizes),
                MenuEntry.Sub("Colour", colors),
                MenuEntry.Item(CmdNoteCard, "On a card", note.Card),
                MenuEntry.Separator,
                MenuEntry.Item(CmdNoteDelete, "Delete note"),
            };
            int id = TrackCustomOnlyMenu(_controlWindow.Handle, pt, entries);
            if (id == CmdNoteEdit) { EditNote(item); return; }
            if (id == CmdNoteDelete) { DeleteNotes(new[] { item }); return; }
            if (id == CmdNoteCard) note.Card = !note.Card;
            else if (id >= CmdNoteSize && id < CmdNoteSize + NoteLook.Sizes.Length) note.Size = id - CmdNoteSize;
            else if (id >= CmdNoteColor && id < CmdNoteColor + NoteLook.Colors.Length) note.Color = id - CmdNoteColor;
            else return;
            NoteOwner(item)?.NoteChanged(item);
            Invalidate();
        }

        /// <summary>A modal window opened from the canvas: the canvas lets clicks through to it meanwhile.</summary>
        private T WithClaimsSuspended<T>(Func<T> show)
        {
            bool suspended = _claimsSuspended;
            _claimsSuspended = true;
            try { return show(); }
            finally { _claimsSuspended = suspended; }
        }
    }
}
