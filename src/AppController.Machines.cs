using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;
using InfiniDesktop.PluginSdk;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Machine areas and sending files (Phase 16, backlog #50 and #52, docs/phase16-machine-areas-decisions.md):
    ///   • a machine area is a zone with a computer: its header shows an online dot, the name and the health line
    ///     (the agent's, every 5 s while the area is on screen; this computer's own, sampled here);
    ///   • files dropped on its header are copied to that computer's receive folder, and onto a remote well into the
    ///     well's folder there, through the agent (always a copy; progress and ✕ on the header, a bar on the well);
    ///   • files another computer sends here land in Downloads, which the New files desktop watches.
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdNewMachine = ShellContextMenu.FirstCustomId + 300, // + index (up to 16)
                          CmdMachineSet = ShellContextMenu.FirstCustomId + 320,  // + index (up to 16)
                          CmdMachineClear = ShellContextMenu.FirstCustomId + 340,
                          CmdNewRemoteWell = ShellContextMenu.FirstCustomId + 341, // + index (up to 16)
                          CmdWellCancelCopy = ShellContextMenu.FirstCustomId + 360;

        public const double MachineDefaultWidth = 560, MachineDefaultHeight = 340;

        private readonly HealthSampler _localSampler = new HealthSampler();
        private HealthInfo _localHealth;
        private DateTime _localHealthAt;
        private bool _localHealthWanted;

        /// <summary>The copies running (and just finished), by what they were dropped on: a machine area or a well.</summary>
        private sealed class RunningCopy
        {
            public CopyState Target; // a machine area's or a remote well's
            public string Computer;
            public readonly CancellationTokenSource Cancel = new CancellationTokenSource();
            public long Done, Total;
            public int Items;
            public string Result;  // set when finished: what to show for a few seconds
            public bool Failed;
        }
        private readonly List<RunningCopy> _copies = new List<RunningCopy>();

        /// <summary>Once, after the hub exists (InitRemote).</summary>
        private void InitMachines()
        {
            WellSet.RemoteReady = c => RemoteAddressFor(c) is string a && _remote.Has(a, AgentProtocol.FeatureFiles);
            if (_remote == null) return;
            _remote.HealthChanged += Invalidate;
            _remote.InboundFolder = () => _settings.AcceptFilesFromComputers ? FileTransfer.Downloads() : null; // the New files desktop watches it (decided: files back to here land there)
            _remote.FilesReceived += (computer, saved, folder, error) =>
            {
                if (error != null) _tray?.ShowNotice("Files from " + computer + " didn't arrive", error);
                else if (saved.Count > 0) _tray?.ShowNotice("Files from " + computer, $"{Describe(saved)} saved in {folder}");
            };
            _remote.Changed += () => { foreach (var view in AllViews()) if (view.Zones?.Wells.ApplyRemote() == true) Invalidate(); };
        }

        /// <summary>Each interaction's machine-area events (called with HookWells).</summary>
        private void HookMachines()
        {
            _interaction.MachineAccepts = z => !IsThisComputerName(z.Computer) && RemoteAddressFor(z.Computer) is string a && _remote.Has(a, AgentProtocol.FeatureFiles);
            _interaction.DroppedOnMachine += (items, zone) => StartCopy(zone.Copy, zone.Computer, null, FilePaths(items));
            _interaction.MachineCancelRequested += zone => CancelCopies(zone.Copy);
        }

        private IEnumerable<DeskView> AllViews() => _views.Count > 0 ? _views.ToArray() : new[] { _v };

        private static bool IsThisComputerName(string computer) => PluginIdentity.IsThisComputer(computer, null);

        /// <summary>The address of the connected agent of that computer, or null (offline, or this computer).</summary>
        private string RemoteAddressFor(string computer) => computer == null || IsThisComputerName(computer) ? null : _remote?.AddressOfComputer(computer);

        private static List<string> FilePaths(IEnumerable<CanvasItem> items) =>
            items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null && !i.Missing).Select(i => i.Path).ToList();

        private static string Describe(IReadOnlyList<string> names) => FileTransfer.Describe(names);

        // ───────────────────────── Header ─────────────────────────

        /// <summary>A machine area's header: online, and the text after the name.</summary>
        private (bool online, string text) MachineStatus(Zone z)
        {
            if (IsThisComputerName(z.Computer)) return (true, _localHealth?.Line() ?? "this computer");
            string address = RemoteAddressFor(z.Computer);
            if (address == null)
                return (false, _remote?.Listening == true ? "offline" : "offline · turn on Accept plugins from other computers (Settings)");
            if (_remote.HealthOf(address) is HealthInfo h) return (true, h.Line());
            return (true, _remote.Has(address, AgentProtocol.FeatureHealth) ? "online" : "online · update its InfiniDesktop Agent for the health line");
        }

        private bool MachineOnline(Zone z) => MachineStatus(z).online;

        /// <summary>
        /// Health check (every 2 s): which computers' areas are on screen. Their agents send health lines only while they
        /// are (this computer's is sampled here every 5 s); the others are told to stop. Remote wells follow their computers.
        /// </summary>
        private void UpdateMachines()
        {
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var view in AllViews())
            {
                if (view?.Zones == null || view.Camera == null) continue;
                bool whole = view.Renderer?.Mode == DisplayMode.Fisheye; // the whole canvas is on screen
                var r = view.Camera.ViewRect;
                var near = new CanvasRect(r.X - 40, r.Y - 40, r.Width + 80, r.Height + 80); // headers sit just above their areas
                foreach (var z in view.Zones.Zones)
                    if (z.Computer != null && (whole || z.Bounds.Intersects(near))) visible.Add(z.Computer);
                if (view.Zones.Wells.ApplyRemote()) Invalidate();
            }
            if (_remote != null)
                foreach (var (address, computer, _) in _remote.Agents) _remote.WatchHealth(address, visible.Contains(computer));
            _localHealthWanted = visible.Any(IsThisComputerName);
            if (_localHealthWanted && (_localHealth == null || DateTime.UtcNow - _localHealthAt > TimeSpan.FromSeconds(4.5)))
            {
                _localHealth = _localSampler.Sample();
                _localHealthAt = DateTime.UtcNow;
                Invalidate();
            }
            ExpireCopies();
        }

        // ───────────────────────── Menus ─────────────────────────

        /// <summary>The computers to offer: this one, the connected ones, then the rest of the allowed list (up to 16).</summary>
        private List<string> MachineChoices()
        {
            var names = new List<string> { PluginIdentity.ThisComputer };
            if (_remote != null) names.AddRange(_remote.Agents.Select(a => a.computer));
            names.AddRange(_settings.AllowedComputers.Select(c => c.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
            return names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToList();
        }

        /// <summary>Computers that can take files now (for New remote well ▸).</summary>
        private List<string> RemoteWellChoices() =>
            _remote == null ? new List<string>() : _remote.Agents.Where(a => _remote.Has(a.address, AgentProtocol.FeatureFiles)).Select(a => a.computer)
                .Where(c => !IsThisComputerName(c)).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToList();

        private List<string> _menuMachines = new List<string>(), _menuRemoteWells = new List<string>();

        /// <summary>The empty-canvas menu's Add entries: a machine area (outside zones), a remote well.</summary>
        private IEnumerable<MenuEntry> MachineCanvasMenuEntries(double cx, double cy)
        {
            if (_source == null || _zones.EditMode) yield break;
            if (_zones.ZoneAt(cx, cy) == null)
            {
                _menuMachines = MachineChoices();
                yield return MenuEntry.Sub("Machine area for",
                    _menuMachines.Select((n, i) => MenuEntry.Item(CmdNewMachine + i, MenuEntry.Escape(n) + (IsThisComputerName(n) ? " (this computer)" : ""))).ToArray());
            }
            _menuRemoteWells = RemoteWellChoices();
            if (_menuRemoteWells.Count > 0)
                yield return MenuEntry.Sub("New remote well on", _menuRemoteWells.Select((n, i) => MenuEntry.Item(CmdNewRemoteWell + i, MenuEntry.Escape(n) + "…")).ToArray());
        }

        /// <summary>The zone menu's "Machine area" submenu: which computer it stands for, or none.</summary>
        private MenuEntry MachineZoneMenuEntry(Zone z)
        {
            _menuMachines = MachineChoices();
            if (z.Computer != null && !_menuMachines.Contains(z.Computer, StringComparer.OrdinalIgnoreCase) && _menuMachines.Count < 16) _menuMachines.Add(z.Computer);
            var items = _menuMachines.Select((n, i) => MenuEntry.Item(CmdMachineSet + i, MenuEntry.Escape(n) + (IsThisComputerName(n) ? " (this computer)" : ""),
                                                                      string.Equals(n, z.Computer, StringComparison.OrdinalIgnoreCase))).ToList();
            items.Add(MenuEntry.Separator);
            items.Add(MenuEntry.Item(CmdMachineClear, "Not a machine area", z.Computer == null));
            return MenuEntry.Sub("Machine area", items.ToArray());
        }

        /// <summary>Runs a machine-area or remote-well command from the canvas menus. True if it was one.</summary>
        private bool RunMachineCommand(int id, double cx, double cy)
        {
            if (id >= CmdNewMachine && id < CmdNewMachine + 16 && id - CmdNewMachine < _menuMachines.Count)
            {
                NewMachineArea(_menuMachines[id - CmdNewMachine], cx, cy);
                return true;
            }
            if (id >= CmdMachineSet && id < CmdMachineSet + 16 && id - CmdMachineSet < _menuMachines.Count && _menuZone is Zone z)
            {
                string computer = _menuMachines[id - CmdMachineSet];
                if (z.Computer == null && (z.Name == null || z.Name.StartsWith("Zone ", StringComparison.Ordinal))) z.Name = computer; // a default name follows
                z.Computer = computer;
                Log.Info($"Zone '{z.Name}' is now the machine area of {computer}");
                ZoneEdited();
                return true;
            }
            if (id == CmdMachineClear && _menuZone is Zone zc)
            {
                zc.Computer = null;
                ZoneEdited();
                return true;
            }
            if (id >= CmdNewRemoteWell && id < CmdNewRemoteWell + 16 && id - CmdNewRemoteWell < _menuRemoteWells.Count)
            {
                string computer = _menuRemoteWells[id - CmdNewRemoteWell];
                if (NewRemoteWellFolder(computer, null) is var (f, l) && f != null)
                {
                    var (group, _) = _zones.Wells.HitTest(cx, cy);
                    if (group != null) _zones.Wells.Add(group, f, l, 0, group.Wells.Max(w => w.Row) + 1, computer);
                    else _zones.Wells.NewGroup(cx, cy, f, l, computer);
                    WellsTouched();
                }
                return true;
            }
            return false;
        }

        private void ZoneEdited()
        {
            _zones.NotifyChanged();
            _source?.ZonesChanged(_zones.Zones);
            RefreshZoneMembership();
            UpdateMachines();
            Invalidate();
        }

        /// <summary>A new machine area at the click, as big as fits there (up to the default size).</summary>
        private void NewMachineArea(string computer, double cx, double cy)
        {
            var rect = _zones.ConstrainCreate(cx, cy, cx + MachineDefaultWidth, cy + MachineDefaultHeight);
            var zone = _zones.Create(rect);
            if (zone == null) { Log.Info($"No room for a machine area at {cx:0},{cy:0}"); return; }
            zone.Name = computer;
            zone.Computer = computer;
            Log.Info($"New machine area for {computer} at {rect.X:0},{rect.Y:0} ({rect.Width:0}×{rect.Height:0})");
            ZoneEdited();
        }

        /// <summary>A remote well's folder (picked on that computer) and label. (null, null) if cancelled.</summary>
        private (string folder, string label) NewRemoteWellFolder(string computer, string start)
        {
            string folder = PickRemoteFolder(computer, $"A folder on {computer} for a new well", start);
            if (folder == null) return (null, null);
            var probe = new Well { Folder = folder, Computer = computer };
            string label = AskName("Well label", probe.DisplayLabel);
            if (label == null) return (null, null);
            return (folder, string.IsNullOrWhiteSpace(label) || label.Trim() == probe.DisplayLabel ? null : label.Trim());
        }

        private string PickRemoteFolder(string computer, string title, string start)
        {
            string address = RemoteAddressFor(computer);
            if (address == null) { Log.Info($"{computer} is offline: no folders to pick"); return null; }
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // clicks on the dialog must reach it
            try { return Surface.RemoteFolderPicker.Pick(title, path => _remote.ListFolders(RemoteAddressFor(computer) ?? address, path), start); }
            catch (Exception ex) { Log.Info("Remote folder picker failed: " + ex.Message); return null; }
            finally { _claimsSuspended = suspended; }
        }

        // ───────────────────────── Copies ─────────────────────────

        /// <summary>
        /// Copies <paramref name="paths"/> to <paramref name="computer"/>: into <paramref name="folder"/> (a remote well's), or
        /// its agent's receive folder (null). Runs on a worker thread; the header or well shows how far it got.
        /// </summary>
        private void StartCopy(CopyState target, string computer, string folder, List<string> paths)
        {
            string address = RemoteAddressFor(computer);
            if (paths.Count == 0 || address == null) return;
            var copy = new RunningCopy { Target = target, Computer = computer, Items = paths.Count };
            _copies.Add(copy);
            ShowCopies(target);
            Log.Info($"Copying {paths.Count} item(s) to {computer}{(folder != null ? " → " + folder : "")}");
            long lastShown = 0;
            FileTransfer.Progress progress = (done, total) =>
            {
                copy.Done = done;
                copy.Total = total;
                long now = Environment.TickCount;
                if (now - Interlocked.Read(ref lastShown) < 100 && done < total) return; // a few redraws a second is plenty
                Interlocked.Exchange(ref lastShown, now);
                _dispatcher.BeginInvoke(new Action(() => ShowCopies(target)));
            };
            Task.Run(() => _remote.SendFiles(address, folder, paths, progress, copy.Cancel.Token)).ContinueWith(t => _dispatcher.BeginInvoke(new Action(() =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result.Ok)
                {
                    var saved = t.Result.Saved ?? new List<string>();
                    copy.Result = $"Copied {Describe(saved)}";
                    Log.Info($"Copied {saved.Count} item(s) to {computer}");
                }
                else
                {
                    copy.Failed = true;
                    string why = copy.Cancel.IsCancellationRequested ? "cancelled"
                        : t.Status == TaskStatus.RanToCompletion ? t.Result.Reason ?? "it didn't arrive"
                        : t.Exception?.GetBaseException().Message ?? "it didn't arrive";
                    copy.Result = "Not copied: " + why;
                    Log.Info($"Copy to {computer} failed: {why}");
                    if (!copy.Cancel.IsCancellationRequested) _tray?.ShowNotice("Not copied to " + computer, why);
                }
                copy.Done = Math.Max(copy.Done, copy.Total);
                _copyFinishedAt[copy] = DateTime.UtcNow;
                ShowCopies(target);
            })));
        }

        private readonly Dictionary<RunningCopy, DateTime> _copyFinishedAt = new Dictionary<RunningCopy, DateTime>();

        /// <summary>A finished copy's message stays a few seconds (a failure a little longer), then the header is quiet again.</summary>
        private void ExpireCopies()
        {
            foreach (var c in _copyFinishedAt.Where(kv => DateTime.UtcNow - kv.Value > TimeSpan.FromSeconds(kv.Key.Failed ? 10 : 5)).Select(kv => kv.Key).ToList())
            {
                _copyFinishedAt.Remove(c);
                _copies.Remove(c);
                ShowCopies(c.Target);
            }
        }

        /// <summary>Puts the copies' state on what they were dropped on (UI thread).</summary>
        private void ShowCopies(CopyState target)
        {
            var copies = _copies.Where(c => c.Target == target).ToList();
            var running = copies.Where(c => c.Result == null).ToList();
            double progress = -1;
            string text = null;
            if (running.Count > 0)
            {
                long done = running.Sum(c => c.Done), total = running.Sum(c => c.Total);
                progress = total > 0 ? (double)done / total : 0;
                int items = running.Sum(c => c.Items);
                text = $"Copying {(items == 1 ? "1 item" : items + " items")} · {progress * 100:0}%";
            }
            else if (copies.Count > 0)
            {
                progress = 1;
                text = copies.Last().Result;
            }
            target.Progress = progress;
            target.Text = text;
            Invalidate();
        }

        /// <summary>The ✕ on a header: running copies stop (the file being written there is deleted); finished messages go.</summary>
        private void CancelCopies(CopyState target)
        {
            foreach (var c in _copies.Where(c => c.Target == target).ToList())
            {
                if (c.Result == null) c.Cancel.Cancel();
                else { _copies.Remove(c); _copyFinishedAt.Remove(c); }
            }
            ShowCopies(target);
        }

        private bool CopyRunning(CopyState target) => _copies.Any(c => c.Target == target && c.Result == null);
    }
}
