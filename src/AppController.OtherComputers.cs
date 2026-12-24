using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;

namespace InfiniDesktop
{
    /// <summary>
    /// #49 (Phase 26, docs/phase26-other-views-decisions.md): where the other computers look on a synced desktop, read
    /// from their view files (#47) and drawn on the maps as boxes with their names (their look: settings.json "MapLook", Phase 28). Polled every few seconds
    /// while a map is on screen; the files arrive at Resilio Sync's pace anyway.
    /// </summary>
    internal sealed partial class AppController
    {
        private static readonly TimeSpan OtherViewsPoll = TimeSpan.FromSeconds(3);
        /// <summary>A computer that hasn't looked at this desktop for this long is left off the maps.</summary>
        private static readonly TimeSpan OtherViewsMaxAge = TimeSpan.FromDays(30);

        private DispatcherTimer _otherViewsTimer;

        private void StartOtherViewsPolling()
        {
            _otherViewsTimer = new DispatcherTimer(OtherViewsPoll, DispatcherPriority.Background, (s, e) => PollOtherViews(), _dispatcher);
            _otherViewsTimer.Start();
            Later(PollOtherViews, DispatcherPriority.ApplicationIdle);
        }

        private bool AnyMapShown => _surfaceWindow?.IsVisible == true || _settings.CornerMap;

        private void PollOtherViews()
        {
            if (_settings.HideOtherComputersViews || !AnyMapShown) return;
            bool changed = false;
            var done = new HashSet<FolderCanvasSource>();
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v })
            {
                var source = view.Source;
                if (source == null || !done.Add(source)) continue;
                double w = view.Camera?.ViewWidth ?? 1920, h = view.Camera?.ViewHeight ?? 1080;
                changed |= source.RefreshOtherViews(w, h);
            }
            if (!changed) return;
            if (_settings.CornerMap) Invalidate();
            StateChanged?.Invoke(); // the control surface's map redraws
        }

        /// <summary>The active view's desktop: the other computers' views worth showing, with their labels.</summary>
        private IReadOnlyList<(CanvasRect view, string label)> OtherComputersHere()
        {
            if (_settings.HideOtherComputersViews || _source == null) return Array.Empty<(CanvasRect, string)>();
            var list = _source.OtherViews;
            if (list.Count == 0) return Array.Empty<(CanvasRect, string)>();
            var now = DateTime.UtcNow;
            return list.Where(v => now - v.WrittenUtc < OtherViewsMaxAge).Select(v => (v.Rect, OtherViewLabel(v, now))).ToList();
        }

        /// <summary>The computer's name, with how long ago it moved there once that's more than a couple of minutes.</summary>
        internal static string OtherViewLabel(FolderCanvasSource.OtherView v, DateTime nowUtc)
        {
            var age = nowUtc - v.WrittenUtc;
            if (age < TimeSpan.FromMinutes(2)) return v.Computer;
            string ago = age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min"
                       : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h"
                       : $"{(int)age.TotalDays} d";
            return $"{v.Computer} · {ago} ago";
        }

        private void SetShowOtherComputersViews(bool on)
        {
            if (_settings.HideOtherComputersViews == !on) return;
            _settings.HideOtherComputersViews = !on;
            _settings.Save();
            if (on) PollOtherViews();
            Invalidate();
            StateChanged?.Invoke();
        }
    }
}
