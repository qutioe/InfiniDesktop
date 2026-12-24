using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Backlog #9: Delete on the canvas doesn't delete at once. The icons fade, and a ring counts down over them with
    /// Delete now / Cancel; when it runs out, the files go to the Recycle Bin as usual (through the shell, so Windows' own
    /// confirmation and Ctrl+Z still apply). Esc cancels the latest countdown on screen. Shift+Delete (permanent, and Windows asks
    /// first) and Windows' own menu Delete are unchanged.
    /// </summary>
    internal sealed partial class AppController
    {
        private const double DeleteCountdownSeconds = 8;

        private sealed class PendingDelete
        {
            public List<CanvasItem> Items;
            public List<string> Paths;
            public double Started;
            public DispatcherTimer Timer;
        }

        private readonly List<PendingDelete> _pendingDeletes = new List<PendingDelete>();
        private bool _countdownPress; // a press on a countdown's button: the rest of that gesture is ours
        private bool _shellBusy;      // a shell verb is running (it may be showing a dialog)

        private void BeginDeleteCountdown(List<CanvasItem> items)
        {
            // Delete again on something already counting down: that goes now. Anything else selected with it starts its own countdown.
            foreach (var already in _pendingDeletes.Where(p => p.Items.Intersect(items).Any()).ToList())
            {
                items = items.Except(already.Items).ToList();
                FinishDelete(already, delete: true);
            }
            if (items.Count == 0) return;

            var pd = new PendingDelete { Items = items, Paths = items.Select(i => i.Path).ToList(), Started = Now() };
            foreach (var item in items) item.PendingDelete = true;
            pd.Timer = new DispatcherTimer(TimeSpan.FromSeconds(DeleteCountdownSeconds), DispatcherPriority.Normal, (s, e) => FinishDelete(pd, delete: true), _dispatcher);
            pd.Timer.Start();
            _pendingDeletes.Add(pd);
            Log.Info($"Delete countdown: {items.Count} item(s)");
            _interaction.ClearSelection(); // so Enter / Ctrl+X can't reach them meanwhile
            Invalidate();
        }

        private void FinishDelete(PendingDelete pd, bool delete)
        {
            if (!_pendingDeletes.Contains(pd)) return;
            if (delete && (_menuOpen || _renameOpen || _shellBusy))
            {
                // A modal loop is running (a menu, or another shell operation's dialog): don't start one inside it. Try again shortly.
                pd.Timer.Interval = TimeSpan.FromSeconds(1);
                pd.Timer.Start();
                return;
            }
            _pendingDeletes.Remove(pd);
            pd.Timer.Stop();
            foreach (var item in pd.Items) item.PendingDelete = false;
            Invalidate();
            if (!delete) { Log.Info($"Delete countdown cancelled ({pd.Items.Count} item(s))"); return; }

            var paths = pd.Paths.Where(p => p != null && (File.Exists(p) || Directory.Exists(p))).ToList(); // moved or gone meanwhile: nothing to do
            Log.Info($"Delete countdown ran out: deleting {paths.Count} item(s)");
            if (paths.Count == 0) return;
            _shellBusy = true;
            try
            {
                ShellVerbs.Run(_controlWindow.Handle, paths, "delete");
            }
            finally { _shellBusy = false; }
        }

        /// <summary>Esc: cancels the most recent countdown shown on this desktop. True if there was one.</summary>
        private bool CancelLatestDelete()
        {
            var latest = VisibleCountdowns().Select(v => v.pd).LastOrDefault();
            if (latest == null) return false;
            FinishDelete(latest, delete: false);
            return true;
        }

        /// <summary>App exit with countdowns running: nothing is deleted (the safe side; the files simply stay).</summary>
        private void CancelAllDeletes()
        {
            foreach (var pd in _pendingDeletes.ToList()) FinishDelete(pd, delete: false);
        }

        /// <summary>The countdown's layout for each pending delete shown on this desktop: over its top-left icon.</summary>
        private IEnumerable<(PendingDelete pd, DeleteCountdownLayout layout)> VisibleCountdowns()
        {
            foreach (var pd in _pendingDeletes)
            {
                var anchor = pd.Items.Where(i => i.Owner == _scene && !i.Hidden).OrderBy(i => i.Y).ThenBy(i => i.X).FirstOrDefault();
                if (anchor == null) continue; // another desktop's, or its icons are gone: it still runs out, unseen
                var (x, y, s) = ItemOnScreen(anchor);
                // Only while its icon is on screen: otherwise the buttons would cling to the edge with nothing to show what they'd delete.
                float cx = x + s / 2, cy = y + s / 2;
                if (cx < 0 || cy < 0 || cx > _camera.ViewWidth || cy > _camera.ViewHeight) continue;
                yield return (pd, new DeleteCountdownLayout(x, y, s, (float)_camera.ViewWidth, (float)_camera.ViewHeight));
            }
        }

        /// <summary>An icon's square on screen (DIPs), through the fisheye if that's on.</summary>
        private (float x, float y, float size) ItemOnScreen(CanvasItem item)
        {
            if (CurrentFisheye() is FisheyeView fe)
            {
                double cx = item.X + item.Size / 2, cy = item.Y + item.Size / 2;
                float s = (float)(item.Size * Math.Min(fe.X.Scale(cx), fe.Y.Scale(cy)));
                return ((float)fe.X.ToScreen(cx) - s / 2, (float)fe.Y.ToScreen(cy) - s / 2, s);
            }
            double camX = Math.Round(_camera.X * _dpiScale) / _dpiScale, camY = Math.Round(_camera.Y * _dpiScale) / _dpiScale;
            return ((float)(item.X - camX), (float)(item.Y - camY), (float)item.Size);
        }

        private void DrawDeleteCountdowns(Vortice.Direct2D1.ID2D1RenderTarget rt)
        {
            if (_pendingDeletes.Count == 0) return;
            double now = Now();
            var saved = rt.Transform;
            rt.Transform = System.Numerics.Matrix3x2.Identity; // screen space (the canvas's translation is still set here)
            foreach (var (pd, layout) in VisibleCountdowns())
            {
                double left = Math.Max(0, DeleteCountdownSeconds - (now - pd.Started));
                _renderer.DrawDeleteCountdown(rt, layout, left / DeleteCountdownSeconds, (int)Math.Ceiling(left), pd.Items.Count);
            }
            rt.Transform = saved;
        }

        /// <summary>A press on a countdown's Delete now / Cancel (acted on at once). True if the press was on one.</summary>
        private bool CountdownDown(int sx, int sy)
        {
            if (_pendingDeletes.Count == 0) return false;
            var (x, y) = ToScreenDip(sx, sy);
            foreach (var (pd, l) in VisibleCountdowns().Reverse().ToList()) // the latest is drawn on top
            {
                // Not from inside the frame: the shell's delete can show a dialog (a modal loop).
                if (l.DeleteNow.Contains((float)x, (float)y)) { var now = pd; Later(() => FinishDelete(now, delete: true)); return true; }
                if (l.Cancel.Contains((float)x, (float)y)) { FinishDelete(pd, delete: false); return true; }
                float dx = (float)x - l.Center.X, dy = (float)y - l.Center.Y;
                if (dx * dx + dy * dy <= l.Radius * l.Radius) return true; // on the ring itself: nothing, but not the icon under it
            }
            return false;
        }
    }
}
