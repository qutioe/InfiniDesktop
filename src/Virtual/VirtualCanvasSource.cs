using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;

namespace InfiniDesktop.Virtual
{
    /// <summary>
    /// Keeps a scene in sync with a virtual desktop (Phase 7, docs/phase7-virtual-desktops-decisions.md): its hand-picked
    /// members plus whatever its rules match (A3), by reference. Files never move (§7). Icons are keyed by full path.
    ///   • A member that moved on the same drive is followed (A6); one that's gone shows dimmed.
    ///   • Rule matches without a saved spot are laid out newest first in the rule's area (B3); once moved, their spot
    ///     is remembered while they still match.
    ///   • The folders involved are watched, plus the periodic re-check every desktop has (B4).
    /// </summary>
    internal sealed class VirtualCanvasSource : FolderCanvasSource
    {
        private readonly VirtualDesktopStore _store;
        private readonly AcknowledgedFiles _acknowledged;
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private Dictionary<string, RuleMatch> _matches = new Dictionary<string, RuleMatch>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, (RuleRecord rule, int rank)> _ruleOf = new Dictionary<string, (RuleRecord, int)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>A zone's bounds by id (for rules that fill a zone), from the owner.</summary>
        public Func<string, CanvasRect?> ZoneBounds = _ => null;

        public VirtualDesktopRecord Record => _store.Get(DesktopId);

        public VirtualCanvasSource(string vpath, VirtualDesktopStore store, AcknowledgedFiles acknowledged, CanvasScene scene, Dispatcher dispatcher)
            : base(vpath, null, scene, dispatcher)
        {
            _store = store;
            _acknowledged = acknowledged;
        }

        // ───────────────────────── Storage: the virtual desktop's own file ─────────────────────────

        protected override FolderLayout ReadLayout(out bool exists)
        {
            exists = true; // it was created on purpose: changes are always saved
            // A copy: another live source of the same desktop (a portal, the preview) must not share the object.
            return Record?.Layout is FolderLayout l ? Copy(l) : new FolderLayout();
        }

        // #47: a virtual desktop lives in this computer's store, and so does its view.
        protected override FolderView ReadView() => FolderViewStore.Load(FolderViewStore.LocalPath(DesktopId));

        protected override void WriteView(FolderView view)
        {
            System.IO.Directory.CreateDirectory(FolderViewStore.LocalDirectory);
            FolderViewStore.Save(FolderViewStore.LocalPath(DesktopId), view, hiddenDirectory: false);
        }

        // Phase 32: its layout lives in the virtual desktops' store, not in a file of its own that another computer could change.
        protected override (System.DateTime written, long length)? LayoutStamp() => null;

        // #49: never synced, so no other computer's view is ever here.
        public override bool RefreshOtherViews(double fallbackWidth, double fallbackHeight) => false;

        protected override void WriteLayout(FolderLayout layout)
        {
            var rec = Record;
            if (rec == null) return; // deleted meanwhile
            rec.Layout = Copy(layout);
            _store.Save(rec);
        }

        // #73 (Phase 40): history copies of a virtual desktop's layout, from and to its record in the store.
        protected override byte[] StoredLayoutBytes() => Record?.Layout is FolderLayout l ? FolderLayoutStore.Serialize(l) : null;

        protected override void ReplaceStoredLayout(byte[] json)
        {
            var rec = Record;
            if (rec == null) return;
            rec.Layout = FolderLayoutStore.Parse(json);
            _store.Save(rec);
        }

        private static FolderLayout Copy(FolderLayout l)
        {
            var ser = new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(FolderLayout));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, l);
                ms.Position = 0;
                var copy = (FolderLayout)ser.ReadObject(ms);
                copy.Items = copy.Items ?? new List<ItemRecord>();
                return copy;
            }
        }

        // ───────────────────────── Contents: members ∪ rule matches ─────────────────────────

        protected override Dictionary<string, string> Enumerate()
        {
            var rec = Record;
            var present = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (rec == null) return present;

            bool membersChanged = false;
            var removedMembers = new List<MemberRecord>();
            foreach (var m in rec.Members)
            {
                bool network = NetworkPaths.IsNetwork(m.Path); // no file ids there, and asking while it's offline can block for 20 s
                if (network && !_deleting.ContainsKey(m.Path)) { present[m.Path] = m.Path; continue; }
                if (!Exists(m.Path))
                {
                    if (_deleting.TryGetValue(m.Path, out var until) && DateTime.UtcNow < until)
                    {
                        Log.Info($"Virtual desktop {rec.Name}: {m.Path} was deleted here; reference removed");
                        _deleting.Remove(m.Path);
                        removedMembers.Add(m);
                        continue;
                    }
                    if (network) { present[m.Path] = m.Path; continue; }
                    // A6: moved or renamed on the same drive? Follow it, and carry the icon's spot along.
                    string now = FileIdentity.Find(m.Path, m.FileId);
                    if (now != null && !string.Equals(now, m.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Info($"Virtual desktop {rec.Name}: {m.Path} moved to {now}");
                        MoveRecord(m.Path, now);
                        m.Path = now;
                        membersChanged = true;
                    }
                }
                else if (!network)
                {
                    // Editors that save by writing a new file and renaming it over the old one change its id: keep up.
                    string id = FileIdentity.Of(m.Path);
                    if (id != null && id != m.FileId) { m.FileId = id; membersChanged = true; }
                }
                present[m.Path] = m.Path;
            }
            foreach (var m in removedMembers) rec.Members.Remove(m);
            foreach (var p in _deleting.Where(kv => DateTime.UtcNow >= kv.Value).Select(kv => kv.Key).ToList()) _deleting.Remove(p);
            if (membersChanged || removedMembers.Count > 0) _store.Save(rec);

            // Rule matches come from the last evaluation, which runs in the background (B4: folders can be big or slow);
            // a fresh one is started now, and its result triggers another reconcile when it differs.
            if (!_applyingMatches) RequestEvaluation(rec);
            foreach (var path in _matches.Keys) present[path] = path;
            return present;
        }

        // ───────────────────────── Background rule evaluation ─────────────────────────

        private bool _evaluating, _evaluateAgain, _applyingMatches;

        // Files the user deleted for real from this desktop (Windows' Delete), with when that stops counting.
        private readonly Dictionary<string, DateTime> _deleting = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The user is deleting these files themselves: when they disappear (within a couple of minutes, allowing for the
        /// confirmation and the move to the Recycle Bin), drop the references too instead of showing them as missing.
        /// </summary>
        public void ExpectDeletion(IEnumerable<string> paths)
        {
            foreach (var p in paths) _deleting[p] = DateTime.UtcNow.AddMinutes(2);
        }

        private void RequestEvaluation(VirtualDesktopRecord rec)
        {
            if (_evaluating) { _evaluateAgain = true; return; }
            _evaluating = true;
            _evaluateAgain = false;
            // Snapshots: the UI thread keeps editing the real rules (exclusions) meanwhile.
            var rules = rec.Rules.Select(r => (orig: r, copy: r.Snapshot())).ToList();
            var ack = _acknowledged;
            System.Threading.Tasks.Task.Run(() =>
            {
                var matches = new Dictionary<string, RuleMatch>(StringComparer.OrdinalIgnoreCase);
                var ruleOf = new Dictionary<string, (RuleRecord, int)>(StringComparer.OrdinalIgnoreCase);
                foreach (var (orig, copy) in rules)
                {
                    List<RuleMatch> found;
                    try { found = RuleMatcher.Evaluate(copy, copy.Folders, DateTime.UtcNow, ack.Contains); }
                    catch (Exception ex) { Log.Info($"Rule {copy.Name} failed: {ex.Message}"); continue; }
                    for (int i = 0; i < found.Count; i++)
                        if (!matches.ContainsKey(found[i].Path)) { matches[found[i].Path] = found[i]; ruleOf[found[i].Path] = (orig, i); }
                }
                _dispatcher.BeginInvoke(new Action(() => ApplyMatches(matches, ruleOf)));
            });
        }

        private void ApplyMatches(Dictionary<string, RuleMatch> matches, Dictionary<string, (RuleRecord, int)> ruleOf)
        {
            _evaluating = false;
            if (IsDisposed) return;
            bool changed = matches.Count != _matches.Count || matches.Any(kv => !_matches.TryGetValue(kv.Key, out var old) || old.IsNew != kv.Value.IsNew || old.Dismissable != kv.Value.Dismissable);
            _matches = matches;
            _ruleOf = ruleOf;
            if (changed)
            {
                _applyingMatches = true;
                try { Reconcile(); }
                finally { _applyingMatches = false; }
            }
            if (_evaluateAgain && Record is VirtualDesktopRecord rec) RequestEvaluation(rec);
        }

        /// <summary>A followed move: the remembered position goes with the file.</summary>
        private void MoveRecord(string from, string to)
        {
            if (!_records.TryGetValue(from, out var rec) || _records.ContainsKey(to)) return;
            _records.Remove(from);
            rec.Name = to;
            _records[to] = rec;
            if (_items.TryGetValue(from, out var item)) { _items.Remove(from); _scene.Remove(item); } // re-added under the new key
            ScheduleSave();
        }

        private static bool Exists(string path) => NetworkPaths.FileExists(path) || NetworkPaths.DirectoryExists(path);

        protected override CanvasItem MakeItem(string key, string path) => new CanvasItem
        {
            Kind = CanvasItemKind.File,
            IsFolder = NetworkPaths.DirectoryExists(path),
            Name = key,
            Path = path,
            ColorArgb = 0xFF5A6270,
        };

        protected override string LabelFor(string key, string path) => DefaultLabel(Path.GetFileName(path.TrimEnd('\\')));

        /// <summary>B3: rule matches go to their rule's area in order (newest first); members go where the user is looking.</summary>
        protected override (double x, double y) PlaceNew(string key, string path)
        {
            if (!_ruleOf.TryGetValue(key, out var r)) return FindFreeSlot();
            var rec = Record;
            int index = rec?.Rules.IndexOf(r.rule) ?? 0;
            var area = (r.rule.ZoneId != null ? ZoneBounds(r.rule.ZoneId) : null) ?? DefaultRuleArea(index);
            // Slots in reading order down the area's columns, from the match's rank on; the first free one.
            const double SlotW = 180, SlotH = 32, Pad = 12;
            int rows = Math.Max(1, (int)((area.Height - 2 * Pad) / SlotH));
            for (int i = r.rank; i < r.rank + 2000; i++)
            {
                double x = area.X + Pad + (i / rows) * SlotW, y = area.Y + Pad + (i % rows) * SlotH;
                if (IsFree(x, y)) return (x, y);
            }
            return FindFreeSlot();
        }

        /// <summary>A rule without a zone gets a band of its own: rule n sits n bands to the right of the canvas centre.</summary>
        private CanvasRect DefaultRuleArea(int ruleIndex) =>
            new CanvasRect(_scene.Width / 2 - 700 + ruleIndex * 1100, _scene.Height / 2 - 400, 1000, 800);

        protected override bool AfterReconcile()
        {
            bool changed = false;
            var rec = Record;
            var members = new HashSet<string>(rec?.Members.Select(m => m.Path) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _items)
            {
                var item = kv.Value;
                bool isNew = _matches.TryGetValue(kv.Key, out var m) && m.IsNew, dismissable = isNew && m.Dismissable;
                bool missing = members.Contains(kv.Key) && !NetworkPaths.IsNetwork(kv.Key) && !Exists(kv.Key);
                if (item.IsNew != isNew || item.Missing != missing || item.NewDismissable != dismissable)
                { item.IsNew = isNew; item.NewDismissable = dismissable; item.Missing = missing; changed = true; }
            }
            return changed;
        }

        // ───────────────────────── Watching the folders involved ─────────────────────────

        protected override void StartWatching()
        {
            StopWatching();
            var rec = Record;
            if (rec == null) return;
            var dirs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase); // folder → include subfolders
            foreach (var m in rec.Members)
            {
                string parent = Path.GetDirectoryName(m.Path);
                if (parent != null && !dirs.ContainsKey(parent)) dirs[parent] = false;
            }
            foreach (var rule in rec.Rules)
                foreach (var f in rule.Folders)
                    dirs[f] = (dirs.TryGetValue(f, out bool sub) && sub) || rule.Subfolders;
            var chosen = dirs.Take(64).ToList(); // a sanity cap; the periodic re-check covers the rest
            foreach (var kv in chosen.Where(d => !NetworkPaths.IsNetwork(d.Key)))
                if (Watch(kv.Key, kv.Value) is FileSystemWatcher w) _watchers.Add(w);
            // On a share, this can block for long while the other computer is off: not on the UI thread.
            var shares = chosen.Where(d => NetworkPaths.IsNetwork(d.Key)).ToList();
            if (shares.Count == 0) return;
            int round = _watchRound;
            System.Threading.Tasks.Task.Run(() =>
            {
                foreach (var kv in shares)
                {
                    var w = Watch(kv.Key, kv.Value);
                    if (w == null) continue;
                    _dispatcher.BeginInvoke(new Action(() => { if (IsDisposed || round != _watchRound) w.Dispose(); else _watchers.Add(w); }));
                }
            });
        }

        private int _watchRound; // UI thread: which StartWatching the watchers belong to

        private FileSystemWatcher Watch(string folder, bool subfolders)
        {
            FileSystemWatcher w = null;
            try
            {
                if (!Directory.Exists(folder)) return null;
                w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = subfolders,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes | NotifyFilters.CreationTime,
                    InternalBufferSize = 32 * 1024,
                };
                w.Created += (s, e) => OnWatcherEvent(null);
                w.Deleted += (s, e) => OnWatcherEvent(null);
                w.Renamed += (s, e) => OnWatcherEvent(null);
                w.Changed += (s, e) => OnWatcherEvent(null);
                w.Error += (s, e) => OnWatcherEvent(null);
                w.EnableRaisingEvents = true;
                return w;
            }
            catch (Exception ex) { Log.Info($"Watching {folder} failed: {ex.Message}"); w?.Dispose(); return null; }
        }

        protected override void StopWatching()
        {
            _watchRound++;
            foreach (var w in _watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
            _watchers.Clear();
        }

        /// <summary>Members or rules changed: watch the right folders and re-read.</summary>
        public void DefinitionChanged()
        {
            StartWatching();
            Reconcile();
        }

        // ───────────────────────── Editing membership (A4, A5) ─────────────────────────

        /// <summary>Adds references (A4). New ones appear around <paramref name="at"/> (canvas units) if given.</summary>
        public int AddMembers(IEnumerable<string> paths, (double x, double y)? at = null)
        {
            var rec = Record;
            if (rec == null) return 0;
            int added = 0;
            foreach (var p in paths.Where(p => !string.IsNullOrEmpty(p) && (Exists(p))))
            {
                if (rec.Members.Any(m => string.Equals(m.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
                rec.Members.Add(new MemberRecord { Path = p, FileId = FileIdentity.Of(p) });
                foreach (var rule in rec.Rules) rule.Excluded.RemoveAll(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase));
                added++;
            }
            if (added == 0) return 0;
            if (at is var (x0, y0)) SuggestNextPlacement(x0, y0);
            _store.Save(rec);
            DefinitionChanged();
            return added;
        }

        /// <summary>A5: drops references only (a rule's match is excluded from that rule). The files stay.</summary>
        public void RemoveMembers(IEnumerable<string> paths)
        {
            var rec = Record;
            if (rec == null) return;
            foreach (var p in paths)
            {
                rec.Members.RemoveAll(m => string.Equals(m.Path, p, StringComparison.OrdinalIgnoreCase));
                // Out of every rule that matches it now, or another rule would bring it straight back.
                if (_matches.ContainsKey(p))
                    foreach (var rule in rec.Rules)
                        if (!rule.Excluded.Contains(p, StringComparer.OrdinalIgnoreCase)) rule.Excluded.Add(p);
                _matches.Remove(p);
            }
            _store.Save(rec);
            DefinitionChanged();
        }

        /// <summary>A6: points a missing member at a file the user located.</summary>
        public void Relocate(string oldPath, string newPath)
        {
            var rec = Record;
            var m = rec?.Members.FirstOrDefault(x => string.Equals(x.Path, oldPath, StringComparison.OrdinalIgnoreCase));
            if (m == null || string.IsNullOrEmpty(newPath)) return;
            MoveRecord(oldPath, newPath);
            m.Path = newPath;
            m.FileId = FileIdentity.Of(newPath);
            _store.Save(rec);
            DefinitionChanged();
        }

        public bool IsMember(string path) => Record?.Members.Any(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase)) == true;

        public RuleMatch MatchFor(string path) => _matches.TryGetValue(path, out var m) ? m : null;
    }
}
