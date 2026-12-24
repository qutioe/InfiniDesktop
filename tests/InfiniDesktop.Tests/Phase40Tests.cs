using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 40: undo for arranging (#72), layout history (#73), the watcher and start with Windows (#76).</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class Phase40Tests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        private readonly string _root;
        private readonly int _days;

        public Phase40Tests()
        {
            Directory.CreateDirectory(_dir);
            _root = LayoutHistory.Root;
            _days = FolderCanvasSource.HistoryDays;
            LayoutHistory.Root = Path.Combine(_dir, "history");
        }

        public void Dispose()
        {
            LayoutHistory.Root = _root;
            FolderCanvasSource.HistoryDays = _days;
            try { Directory.Delete(_dir, true); } catch { }
        }

        // ───────── Undo (#72) ─────────

        [Fact]
        public void Undo_and_redo_go_back_and_forth_and_a_new_step_forgets_what_was_undone()
        {
            long clock = 0;
            var h = new UndoHistory { Clock = () => clock };
            int value = 0;
            void set(int from, int to) => h.Push($"Set {to}", () => value = from, () => value = to);
            value = 1; set(0, 1); clock += 1000;
            value = 2; set(1, 2); clock += 1000;
            Assert.Equal("Set 2", h.UndoName);
            Assert.True(h.Undo()); Assert.Equal(1, value);
            Assert.True(h.Undo()); Assert.Equal(0, value);
            Assert.False(h.Undo());
            Assert.True(h.Redo()); Assert.Equal(1, value);
            clock += 1000;
            value = 5; set(1, 5);
            Assert.Null(h.RedoName); // a new step: what was undone can't be redone
            Assert.True(h.Undo()); Assert.Equal(1, value);
        }

        [Fact]
        public void Steps_pushed_together_are_one_step_and_the_history_is_capped()
        {
            long clock = 0;
            var h = new UndoHistory { Clock = () => clock };
            var log = new List<string>();
            h.Push("Move icons", () => log.Add("icons back"), () => log.Add("icons again"));
            clock += 10; // the same gesture: a zone moved with its icons
            h.Push("Zone change", () => log.Add("zone back"), () => log.Add("zone again"));
            Assert.Equal(1, h.Count);
            Assert.Equal("Move icons", h.UndoName);
            h.Undo();
            Assert.Equal(new[] { "zone back", "icons back" }, log.ToArray()); // later part first
            log.Clear();
            h.Redo();
            Assert.Equal(new[] { "icons again", "zone again" }, log.ToArray());

            for (int i = 0; i < UndoHistory.Max + 10; i++) { clock += 1000; h.Push("x", () => { }, () => { }); }
            Assert.Equal(UndoHistory.Max, h.Count);
        }

        [Fact]
        public void Items_are_found_again_by_what_they_are()
        {
            var note = new CanvasItem { Payload = new NoteRecord { Id = "n1" } };
            var launcher = new CanvasItem { Payload = new LauncherRecord { Id = "l1" } };
            var file = new CanvasItem { Name = "a.txt" };
            Assert.Equal("note:n1", AppController.UndoKey(note));
            Assert.Equal("launcher:l1", AppController.UndoKey(launcher));
            Assert.Equal("item:a.txt", AppController.UndoKey(file));
            Assert.Null(AppController.UndoKey(new CanvasItem()));
        }

        // ───────── Layout history (#73) ─────────

        [Fact]
        public void A_copy_is_kept_once_a_day_before_the_first_save_and_old_ones_go()
        {
            int reads = 0;
            byte[] current() { reads++; return Encoding.UTF8.GetBytes("{\"Version\":2,\"Items\":[]}"); }
            var day = new DateTime(2026, 12, 1, 9, 0, 0);
            Assert.NotNull(LayoutHistory.KeepDaily("C:\\Desk", current, 3, day));
            Assert.Null(LayoutHistory.KeepDaily("C:\\Desk", current, 3, day.AddHours(5))); // that day has one
            Assert.Equal(1, reads); // and the layout wasn't even read the second time
            for (int i = 1; i <= 4; i++) LayoutHistory.KeepDaily("C:\\Desk", current, 3, day.AddDays(i));
            var entries = LayoutHistory.Entries("C:\\Desk");
            Assert.Equal(3, entries.Count);
            Assert.Equal(day.AddDays(4).Date, entries[0].When);
            Assert.Null(LayoutHistory.KeepDaily("C:\\Desk", () => null, 3, day.AddDays(9))); // nothing saved yet
            Assert.Null(LayoutHistory.KeepDaily("C:\\Desk", current, 0, day.AddDays(10)));  // history off
            Assert.Empty(LayoutHistory.Entries("C:\\Other"));
        }

        [Fact]
        public void Copies_are_named_for_the_menu()
        {
            var today = new DateTime(2026, 12, 2, 15, 0, 0);
            Assert.Equal("Start of today", LayoutHistory.Parse("2026-12-02").Label(today));
            Assert.Equal("Start of yesterday", LayoutHistory.Parse("2026-12-01").Label(today));
            var r = LayoutHistory.Parse("2026-12-02-140301-restore");
            Assert.True(r.BeforeRestore);
            Assert.Equal("Just before you restored, today 14:03", r.Label(today));
            Assert.Null(LayoutHistory.Parse("notes"));
            Assert.NotEqual(LayoutHistory.FolderFor("C:\\A\\Desk"), LayoutHistory.FolderFor("C:\\B\\Desk"));
            Assert.Equal(LayoutHistory.FolderFor("C:\\A\\Desk"), LayoutHistory.FolderFor("c:\\a\\desk\\"));
        }

        [Fact]
        public void A_desktop_keeps_a_copy_of_yesterdays_layout_and_can_be_restored_from_it()
        {
            FolderCanvasSource.HistoryDays = 7;
            string desk = Path.Combine(_dir, "desk");
            Directory.CreateDirectory(desk);
            var source = new FolderCanvasSource(desk, new CanvasScene(), Dispatcher.CurrentDispatcher);
            source.Start();
            var note = source.AddNote(new NoteRecord { Text = "first", X = 100, Y = 100 });
            source.SaveNow(); // the first layout: nothing to keep yet
            Assert.Empty(LayoutHistory.Entries(desk));

            source.RemoveNote(note);
            source.SaveNow(); // the first save "today" with a layout before it: that layout is kept
            var copy = LayoutHistory.Entries(desk).Single();
            Assert.Contains("first", File.ReadAllText(copy.Path));
            Assert.Empty(source.Notes);

            Assert.True(source.RestoreLayout(copy.Path, out _));
            source.Dispose();
            var again = new FolderCanvasSource(desk, new CanvasScene(), Dispatcher.CurrentDispatcher);
            again.Start();
            Assert.Equal("first", ((NoteRecord)again.Notes.Single().Payload).Text);
            again.Dispose();
            Assert.Contains(LayoutHistory.Entries(desk), e => e.BeforeRestore); // what the restore replaced is kept

            Assert.False(source.RestoreLayout(Path.Combine(_dir, "missing.json"), out string error));
            Assert.NotNull(error);
        }

        // ───────── The watcher and start with Windows (#76) ─────────

        [Fact]
        public void The_watcher_is_told_the_process_the_freeze_limit_and_the_arguments_but_not_a_view_link()
        {
            string line = Watcher.WatchCommandLine(1234, 20, new[] { "--folder", "C:\\My Desk", "--view", "x.infiniview", "--edit-zones" });
            Assert.Equal("--watch 1234 20 -- --folder \"C:\\My Desk\" --edit-zones", line);
            Assert.Equal("a\\", Watcher.Quote("a\\")); // no space or quote: as it is
            Assert.Equal("\"C:\\My Desk\\\\\"", Watcher.Quote("C:\\My Desk\\")); // a trailing backslash before the closing quote is doubled
            Assert.Equal("\"say \\\"hi\\\"\"", Watcher.Quote("say \"hi\""));
            Assert.Equal("\"\"", Watcher.Quote(""));
            Assert.True(Watcher.IsWatchRun(new[] { "--WATCH", "1" }));
            Assert.False(Watcher.IsWatchRun(new[] { "--folder" }));
        }

        [Fact]
        public void The_watcher_gives_up_after_three_restarts_within_two_minutes()
        {
            var t = new DateTime(2026, 12, 2, 10, 0, 0);
            var restarts = new List<DateTime>();
            for (int i = 0; i < Watcher.MaxRestarts; i++) { Assert.True(Watcher.MayRestart(restarts, t.AddSeconds(i * 10))); restarts.Add(t.AddSeconds(i * 10)); }
            Assert.False(Watcher.MayRestart(restarts, t.AddSeconds(40)));
            Assert.True(Watcher.MayRestart(restarts, t.AddMinutes(3))); // the old ones have aged out
            Assert.Equal("\"C:\\Program Files\\InfiniDesktop\\InfiniDesktop.exe\"", LoginStart.Command("C:\\Program Files\\InfiniDesktop\\InfiniDesktop.exe"));
        }

        [Fact]
        public void New_settings_have_their_defaults_when_missing_from_the_file()
        {
            var ser = new DataContractJsonSerializer(typeof(AppSettings));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("{}")))
            {
                var s = ((AppSettings)ser.ReadObject(ms)).Sanitized();
                Assert.True(s.RestartAfterCrash);
                Assert.Equal(20, s.FrozenSeconds);
                Assert.False(s.StartAtLogin);
                Assert.Equal(7, s.LayoutHistoryDays);
            }
            var odd = new AppSettings { FrozenSeconds = 3, LayoutHistoryDays = 500 }.Sanitized();
            Assert.Equal(10, odd.FrozenSeconds);
            Assert.Equal(60, odd.LayoutHistoryDays);
            Assert.Equal(0, new AppSettings { FrozenSeconds = -1 }.Sanitized().FrozenSeconds);
        }
    }
}
