using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Navigation;
using InfiniDesktop.Surface;
using InfiniDesktop.Virtual;

namespace InfiniDesktop
{
    /// <summary>
    /// Rules (Phase 7 decisions B1–B4, C1–C3, D1–D2): editing them, and applying zone rules on folder desktops. A zone's
    /// rule pulls that folder's matching files into the zone, each file once: one dragged out stays out (D1), and one that
    /// stops being new stays where it is and just loses its dot (C3). Virtual desktops apply their own rules in
    /// <see cref="VirtualCanvasSource"/>.
    /// </summary>
    internal sealed partial class AppController
    {
        private DispatcherTimer _ruleClock;

        /// <summary>Re-applies rules every minute, so "older than N days" expires without any file activity.</summary>
        private void StartRuleClock()
        {
            _ruleClock = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (s, e) =>
            {
                foreach (var view in _views.ToArray()) // #14: every monitor's desktop
                    WithView(view, () =>
                    {
                        ScheduleZoneRules();
                        if (CurrentVirtual != null && OwnsDesktop(_v)) CurrentVirtual.ReconcileSoon();
                    });
            }, _dispatcher);
        }

        /// <summary>The active view's desktop's zone rules, soon (#14: by the view that owns the desktop, once).</summary>
        private void ScheduleZoneRules()
        {
            if (_v.ZoneRulesPending || !OwnsDesktop(_v)) return;
            _v.ZoneRulesPending = true;
            Later(() => { _v.ZoneRulesPending = false; ApplyZoneRules(); }, DispatcherPriority.Background);
        }

        /// <summary>
        /// Evaluates this folder's zone rules in the background (listing a big folder must not stall the desktop), then
        /// places newly matching files into their zones and updates the "new" dots on the UI thread.
        /// </summary>
        private void ApplyZoneRules()
        {
            if (_source?.Folder == null || _zones == null || _transition != null) return;
            if (_v.ZoneRulesRunning) { _v.ZoneRulesAgain = true; return; }
            var ruled = _zones.Zones.Where(z => z.Rule != null).Select(z => (zone: z, rule: z.Rule.Snapshot())).ToList();
            if (ruled.Count == 0 && !_scene.Items.Any(i => i.IsNew)) return;
            string folder = _source.Folder;
            var folders = new[] { folder, _source.PublicFolder }.Where(f => f != null && Directory.Exists(f)).ToArray(); // the icons of both are here
            var zones = _zones;
            var ack = _acknowledged;
            _v.ZoneRulesRunning = true;
            _v.ZoneRulesAgain = false;
            var view = _v;
            System.Threading.Tasks.Task.Run(() =>
            {
                var results = new List<(Zone zone, List<RuleMatch> matches)>();
                foreach (var (zone, rule) in ruled)
                {
                    try { results.Add((zone, RuleMatcher.Evaluate(rule, folders, DateTime.UtcNow, ack.Contains))); }
                    catch (Exception ex) { Log.Info($"Zone rule of {zone.Name} failed: {ex.Message}"); }
                }
                _dispatcher.BeginInvoke(new Action(() => WithView(view, () =>
                {
                    _v.ZoneRulesRunning = false;
                    if (!_views.Contains(view)) return; // its monitor is gone
                    // Still the same desktop? (Navigation replaces the zone set.)
                    if (_zones == zones && _source?.Folder == folder) PlaceZoneMatches(results);
                    if (_v.ZoneRulesAgain) ScheduleZoneRules();
                })), DispatcherPriority.Background);
            });
        }

        private void PlaceZoneMatches(List<(Zone zone, List<RuleMatch> matches)> results)
        {
            var byPath = _scene.Items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null).GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                                     .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(byPath.Values.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
            var newPaths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase); // path → dismissable
            bool zonesChanged = false;
            var moved = new List<CanvasItem>();

            foreach (var (z, matches) in results)
            {
                if (z.Rule == null) continue; // removed meanwhile
                foreach (var m in matches)
                {
                    if (!byPath.TryGetValue(m.Path, out var item)) continue;
                    if (m.IsNew) newPaths[m.Path] = (newPaths.TryGetValue(m.Path, out bool d) && d) || m.Dismissable;
                    string name = item.Name; // the file's name; "public:NAME" for the Public Desktop's
                    if (z.Placed.Contains(name)) continue; // placed before: wherever it is now is the user's business (D1)
                    z.Placed.Add(name);
                    zonesChanged = true;
                    if (_zones.ZoneOf(item) == z) continue; // already inside
                    if (FreeSpotIn(z, item) is var (x, y))
                    {
                        _scene.MoveTo(item, x, y);
                        moved.Add(item);
                    }
                }
                // Forget placements of files that are gone, so the list doesn't grow forever. Not when the folder listed as
                // empty (a failed read): that would forget what the user dragged out (D1) and pull it all back in.
                if (byPath.Count > 0)
                {
                    int before = z.Placed.Count;
                    z.Placed.RemoveWhere(n => !names.Contains(n));
                    zonesChanged |= z.Placed.Count != before;
                }
            }

            bool dots = false;
            foreach (var item in byPath.Values)
            {
                bool isNew = newPaths.TryGetValue(item.Path, out bool dismissable);
                if (item.IsNew != isNew || item.NewDismissable != (isNew && dismissable)) { item.IsNew = isNew; item.NewDismissable = isNew && dismissable; dots = true; }
            }
            foreach (var item in moved) _source.ItemMoved(item);
            if (moved.Count > 0) Log.Info($"Zone rules placed {moved.Count} file(s)");
            if (zonesChanged) _source.ZonesChanged(_zones.Zones);
            if (moved.Count > 0) RefreshZoneMembership();
            else if (dots) { Invalidate(); NotifySurfaceContent(); }
        }

        /// <summary>The first free spot in a zone (its grid if it has one, else rows of small-icon slots), or null if full.</summary>
        private (double x, double y)? FreeSpotIn(Zone z, CanvasItem item)
        {
            double w = z.Layout == ZoneLayout.Grid ? z.GridWidth : 180, h = z.Layout == ZoneLayout.Grid ? z.GridHeight : 32;
            double pad = Zone.GridPadding;
            // A free zone starts below its top strip (the collapse button; the chips in zone-edit mode).
            double top = z.Layout == ZoneLayout.Grid ? pad : 34;
            int cols = Math.Max(1, (int)((z.Width - 2 * pad) / w)), rows = Math.Max(1, (int)((z.Height - top - pad - item.Size) / h) + 1);
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    double x = z.X + pad + c * w, y = z.Y + top + r * h;
                    var slot = new CanvasRect(x, y, Math.Max(item.Size, w - 8), Math.Max(item.Size, h - 8));
                    if (!_scene.AnyIntersectingExcept(slot, item)) return (x, y);
                }
            return null;
        }

        // ───────────────────────── Editing (B2) ─────────────────────────

        /// <summary>A virtual desktop's rules.</summary>
        public void OpenRuleEditor(string vpath)
        {
            var rec = _virtual?.Get(vpath);
            if (rec == null) return;
            // Zones its rules may fill: the live ones if it's on screen, else those saved with it.
            var zones = NavigationModel.Same(vpath, _currentFolder)
                ? _zones.Zones.Select(z => (z.Id, z.Name)).ToList()
                : (rec.Layout.Zones ?? new List<Folder.ZoneRecord>()).Select(z => (z.Id, z.Name)).ToList();
            var edited = ShowRuleEditor($"Rules — {rec.Name}", rec.Rules, zoneMode: false, zones);
            if (edited == null) return;
            rec.Rules = edited.Where(r => r.Folders.Count > 0 || r.NewFiles || !string.IsNullOrEmpty(r.Patterns)).ToList();
            _virtual.Save(rec);
            Log.Info($"Rules of {rec.Name}: {rec.Rules.Count}");
            LiveVirtualSource(vpath)?.DefinitionChanged();
        }

        /// <summary>A zone's rule, from its chip in zone-edit mode. Zones on virtual desktops are filled by the desktop's rules.</summary>
        private void OpenZoneRuleEditor(Zone z)
        {
            if (CurrentVirtual != null) { OpenRuleEditor(_currentFolder); return; }
            var edited = ShowRuleEditor($"Rule — zone {z.Name}", z.Rule != null ? new[] { z.Rule } : Array.Empty<RuleRecord>(), zoneMode: true, null);
            if (edited == null) return;
            var rule = edited.FirstOrDefault();
            // A rule that says nothing would match every file in the folder and pull them all in: treat it as no rule.
            if (rule != null && string.IsNullOrWhiteSpace(rule.Patterns) && !rule.NewFiles && rule.ModifiedWithinDays <= 0)
            {
                Log.Info($"Zone {z.Name}: an empty rule (no names, not a bin, any age) counts as no rule");
                rule = null;
            }
            // A changed rule starts over: what it matches now gets placed (files placed before stay where they are).
            if (rule == null || z.Rule == null || rule.Patterns != z.Rule.Patterns || rule.NewFiles != z.Rule.NewFiles) z.Placed.Clear();
            z.Rule = rule;
            Log.Info(rule == null ? $"Zone {z.Name}: rule removed" : $"Zone {z.Name}: rule '{rule.Patterns}'{(rule.NewFiles ? " (new files)" : "")}");
            _source?.ZonesChanged(_zones.Zones);
            ScheduleZoneRules();
            Invalidate();
        }

        private List<RuleRecord> ShowRuleEditor(string title, IEnumerable<RuleRecord> rules, bool zoneMode, IReadOnlyList<(string, string)> zones)
        {
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // clicks must reach the dialog
            try
            {
                var w = new RuleEditorWindow(title, rules, zoneMode, zones);
                return w.ShowDialog() == true ? w.Rules : null;
            }
            finally { _claimsSuspended = suspended; }
        }
    }
}
