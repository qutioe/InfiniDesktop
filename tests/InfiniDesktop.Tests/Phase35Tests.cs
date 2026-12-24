using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Native;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 35: views kept (#88), snap grids (#89), notes and labels (#70), notices (#75), covered monitors (#77), packages.</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class Phase35Tests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        private readonly string _local = FolderViewStore.LocalDirectory;

        public Phase35Tests()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
            FolderViewStore.LocalDirectory = _dir + "-local-views"; // beside the desktop, not in it (it would show up as a folder on it)
        }

        public void Dispose()
        {
            FolderViewStore.LocalDirectory = _local;
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                foreach (var d in Directory.EnumerateDirectories(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(d, FileAttributes.Normal);
                Directory.Delete(_dir, true);
                if (Directory.Exists(_dir + "-local-views")) Directory.Delete(_dir + "-local-views", true);
            }
            catch { }
        }

        private FolderCanvasSource Open(Action<FolderCanvasSource> act = null)
        {
            var s = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            s.Start();
            act?.Invoke(s);
            s.Dispose();
            return s;
        }

        // ───────── #88 ─────────

        [Fact]
        public void A_desktop_never_arranged_still_reopens_where_it_was_left()
        {
            Open(s => s.CameraMoved(4000, 5000));

            Assert.False(File.Exists(FolderLayoutStore.PathFor(_dir)));                    // still nothing written into the folder…
            Assert.False(Directory.Exists(Path.Combine(_dir, FolderViewStore.DirectoryName)));
            var again = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            again.Start();
            Assert.Equal(4000, again.SavedCameraX);                                       // …but it comes back there
            again.Dispose();
        }

        // ───────── #89 ─────────

        [Fact]
        public void Icons_snap_to_the_chosen_grid()
        {
            Assert.Equal((IconGrid.Origin + 32, IconGrid.Origin + 64), IconGrid.Nearest(IconGrid.Origin + 40, IconGrid.Origin + 70, 16, step: 32));
            Assert.Equal(IconGrid.Nearest(500, 500, 16), IconGrid.Nearest(500, 500, 16, step: 0)); // 0: icon slots, as before
        }

        [Fact]
        public void The_snap_grid_is_saved_with_the_desktop_and_bad_values_fall_back()
        {
            Open(s => { s.ItemMoved(s.Items().Single()); s.SnapStep = 16; s.SnapToGrid = true; });
            var again = new FolderCanvasSource(_dir, new CanvasScene(), Dispatcher.CurrentDispatcher);
            again.Start();
            Assert.Equal(16, again.SnapStep);
            again.SnapStep = 100000; // e.g. hand-edited
            Assert.Equal(0, again.SnapStep);
            again.Dispose();
        }

        // ───────── #70 ─────────

        [Fact]
        public void Notes_are_saved_with_the_desktop_and_come_back()
        {
            Open(s => s.AddNote(NoteRecord.New(300, 400, "Projects\nthis way", card: true)));
            var scene = new CanvasScene();
            var again = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher);
            again.Start();
            var note = Assert.Single(scene.Items, i => i.Kind == CanvasItemKind.Note);
            var rec = (NoteRecord)note.Payload;
            Assert.Equal("Projects\nthis way", rec.Text);
            Assert.True(rec.Card);
            Assert.Equal((300.0, 400.0), (note.X, note.Y));
            Assert.True(note.Width > 0 && note.Height > 0);
            Assert.Single(scene.Items, i => i.Kind == CanvasItemKind.File); // the note is no file: the folder still has just notes.txt

            // Moved, changed, then removed: each is saved.
            scene.MoveTo(note, 900, 950);
            again.ItemMoved(note);
            double h = note.Height;
            rec.Size = 3;
            again.NoteChanged(note);
            Assert.True(note.Height > h); // a heading is bigger
            again.Dispose();

            var third = new FolderCanvasSource(_dir, scene = new CanvasScene(), Dispatcher.CurrentDispatcher);
            third.Start();
            note = scene.Items.Single(i => i.Kind == CanvasItemKind.Note);
            Assert.Equal((900.0, 950.0), (note.X, note.Y));
            Assert.Equal(3, ((NoteRecord)note.Payload).Size);
            third.RemoveNote(note);
            third.Dispose();
            var fourth = new FolderCanvasSource(_dir, scene = new CanvasScene(), Dispatcher.CurrentDispatcher);
            fourth.Start();
            Assert.DoesNotContain(scene.Items, i => i.Kind == CanvasItemKind.Note);
            fourth.Dispose();
        }

        [Fact]
        public void A_hand_edited_note_is_brought_into_range()
        {
            var n = new NoteRecord { Text = null, Size = 99, Color = -4, X = double.NaN }.Sanitized();
            Assert.Equal("", n.Text);
            Assert.Equal(NoteLook.Sizes.Length - 1, n.Size);
            Assert.Equal(0, n.Color);
            Assert.Equal(0, n.X);
            Assert.False(string.IsNullOrEmpty(n.Id));
        }

        [Fact]
        public void Notes_never_join_a_zone()
        {
            var scene = new CanvasScene();
            var zones = new ZoneSet();
            var zone = zones.Create(new CanvasRect(0, 0, 1000, 1000));
            zone.Collapsed = true;
            var note = new CanvasItem { Payload = NoteRecord.New(100, 100, "hi", card: false) };
            scene.AddNote(note, 100, 100, 50, 20);
            zones.UpdateMembership(scene.Items);
            Assert.Null(note.Zone);
            Assert.False(note.Hidden);
        }

        // ───────── #75 ─────────

        [Fact]
        public void Notices_are_not_repeated_and_only_the_latest_few_show()
        {
            Notices.Clear();
            Notices.Post("one");
            Notices.Post("one");
            Notices.Post("two"); Notices.Post("three"); Notices.Post("four");
            var (texts, next) = Notices.Current();
            Assert.Equal(new[] { "two", "three", "four" }, texts);
            Assert.NotNull(next);
            Notices.Clear();
        }

        // ───────── #77 ─────────

        [Fact]
        public void A_window_covers_a_canvas_when_it_hides_almost_all_of_it()
        {
            var canvas = new RECT { Left = 0, Top = 0, Right = 3840, Bottom = 2160 };
            Assert.True(AppController.Covers(new RECT { Left = 0, Top = 0, Right = 3840, Bottom = 2160 }, canvas));        // full screen
            Assert.True(AppController.Covers(new RECT { Left = 0, Top = 0, Right = 3840, Bottom = 2112 }, canvas));        // maximized (taskbar below)
            Assert.False(AppController.Covers(new RECT { Left = 100, Top = 100, Right = 2000, Bottom = 1500 }, canvas));   // an ordinary window
            Assert.False(AppController.Covers(new RECT { Left = 3840, Top = 0, Right = 5760, Bottom = 1080 }, canvas));    // the other monitor
        }

        // ───────── Packages ─────────

        [Fact]
        public void A_packages_version_is_read_from_the_program_inside_it()
        {
            string zip = Path.Combine(_dir, "InfiniDesktop-test.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                archive.CreateEntryFromFile(typeof(AppController).Assembly.Location, "InfiniDesktop/net48/InfiniDesktop.exe");
            string v = AppController.PackageVersion(zip);
            Assert.StartsWith(AppVersion.Name, v);

            string notPackage = Path.Combine(_dir, "InfiniDesktop-other.zip");
            using (var archive = ZipFile.Open(notPackage, ZipArchiveMode.Create)) archive.CreateEntry("readme.txt");
            Assert.Null(AppController.PackageVersion(notPackage));
        }
    }
}
