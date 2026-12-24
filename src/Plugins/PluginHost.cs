using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.PluginSdk;
using InfiniDesktop.Shell;

namespace InfiniDesktop.Plugins
{
    /// <summary>
    /// One plugin instance as the host sees it. Canvas-anchored instances are <see cref="CanvasItemKind.Plugin"/> items in
    /// their desktop's scene (so culling, hit testing, selection, dragging and zones work as for icons); pinned ones
    /// (decision E1) have a screen rectangle instead.
    /// </summary>
    internal sealed class HostedInstance
    {
        /// <summary>
        /// Runtime id, unique per loaded copy: the same saved instance can be loaded twice at once (the current desktop and
        /// a portal or the preview onto it), and each copy must get its own messages.
        /// </summary>
        public readonly string Id = Guid.NewGuid().ToString("N").Substring(0, 12);
        /// <summary>The id it's saved under in its desktop's layout file.</summary>
        public string SavedId = Guid.NewGuid().ToString("N").Substring(0, 12);
        public string PluginId;              // what runs (#48: maybe resolved from what's saved)
        /// <summary>#48: what its desktop saves (null: <see cref="PluginId"/>), and the computer a remote plugin belongs to.</summary>
        public string SavedPluginId, SavedComputer;
        /// <summary>Phase 15: the link it was opened with by another plugin (which can then send it updates), or null.</summary>
        public string Link;
        public PluginManifest Manifest;      // null if the plugin isn't installed (any more): shown as a stand-in
        public CanvasItem Item;              // canvas-anchored: the item in its scene
        public bool Pinned;
        public double PinX, PinY, PinW, PinH; // pinned: screen DIPs
        public readonly Canvas.FittedPlace PinPlace = new Canvas.FittedPlace(); // where the user put it, while the view is too small for that
        public string State;
        public List<DrawOp> Ops;             // the latest frame; kept while the process is gone (D2 "cached last frame")
        public PluginProcess Process;
        public bool Live;                    // on a desktop that's being shown (the current one or a portal's), D1
        public bool Attached;                // attach sent to the current process run
        public bool Focused;
        /// <summary>#77 (Phase 35): whether the user can see it now (on screen, not covered). Plugins stop animating while false.</summary>
        public bool Visible = true;
        public long PendingSent;             // latency probe
        public CanvasScene Scene;            // the desktop it belongs to (main, a portal's, the preview's)
        public List<string> PendingDrop;     // files to open once attached ("Show on canvas with")
        public DateTime LastPress;           // the user's last press on it (requestFocus/beginDrag are honored only right after)
        /// <summary>Phase 23 (#12): a live picture of a window, not a plugin (no manifest, no process, not saved).</summary>
        public LiveWindows.LiveWindow Window;

        // ── Phase 36 (#85): plugin windows (docs/phase36-decisions.md) ──
        /// <summary>The user's choice for this window's title bar (null: the plugin's manifest decides).</summary>
        public bool? TitleBarChoice;
        /// <summary>What the plugin says it shows now (setTitle), or null.</summary>
        public string Title;
        /// <summary>Folded to an icon where it sits. <see cref="NormalW"/>/<see cref="NormalH"/>: its size (content) to come back to.</summary>
        public bool Minimized;
        public double NormalW, NormalH;
        /// <summary>Filling the view or its zone; <see cref="Restore"/> is its frame before (canvas units, or screen DIPs when pinned).</summary>
        public bool Maximized;
        public CanvasRect Restore;

        /// <summary>
        /// Phase 39: nothing drawn around the content: no title bar, no hover frame or grip, no focus or selection outline.
        /// Alt+drag moves it (Alt+drag near its bottom-right corner resizes); Shift+right-click ▸ Frameless turns it off.
        /// </summary>
        public bool Frameless;

        /// <summary>A permanent title bar (icon, name, minimize, maximize, close), or the hover frame only.</summary>
        public bool ShowsTitleBar => Window == null && !Frameless && (TitleBarChoice ?? Manifest?.TitleBar ?? false);
        /// <summary>The title bar's height above the content (0 without one, or while minimized).</summary>
        public double Top => ShowsTitleBar && !Minimized ? PluginChrome.TitleHeight : 0;

        /// <summary>The window's frame size (title bar and content; the icon while minimized).</summary>
        public double FrameWidth => Pinned ? PinW : Item.Width;
        public double FrameHeight => Pinned ? PinH : Item.Height;
        /// <summary>The content's size, what the plugin draws into (its size before it was minimized, while it is).</summary>
        public double Width => Minimized ? NormalW : FrameWidth;
        public double Height => Minimized ? NormalH : FrameHeight - Top;
        public string Name => Window != null ? "Live: " + Window.Title : Process?.Name ?? Manifest?.Name ?? PluginId;
        /// <summary>The name and what it shows ("Document viewer — report.pdf").</summary>
        public string Caption => string.IsNullOrEmpty(Title) ? Name : Name + " — " + Title;
        public bool IsRunning => Process?.State == PluginState.Running && Attached;
        public bool HasCrashed => Process?.State == PluginState.Crashed;
    }

    /// <summary>
    /// Manages plugins (Phase 5): installed manifests (C1), trust (C2), processes per plugin type (B1), instance lifecycle
    /// (D1: running while visible, 30 s linger), crash restarts (D2), images, and the message traffic (D4).
    ///
    /// Everything here runs on the UI thread. Plugin messages arrive on reader threads and are queued; they're handled in
    /// batches at background priority (below input and rendering), so a chatty or hostile plugin can't starve the
    /// desktop: only the latest frame per instance in a batch is used, logging is rate-limited, every display list is
    /// sanitized (<see cref="DisplayListSanitizer"/>), and a plugin with too many unhandled messages is killed.
    /// </summary>
    internal sealed class PluginHost : IDisposable
    {
        public static readonly TimeSpan Linger = TimeSpan.FromSeconds(30);
        public const int MaxOps = 20000;
        public const long MaxImageBytesPerProcess = 256L * 1024 * 1024;
        public const int MaxImageSide = 16384;
        public const int MaxPendingPerProcess = 5000, BatchSize = 500;
        public const int MaxLogLinesPer10s = 20, MaxLogChars = 500, MaxMeasureChars = 20000;


        private readonly Dispatcher _dispatcher;
        private readonly PluginTrust _trust;
        private readonly Dictionary<string, PluginProcess> _processes = new Dictionary<string, PluginProcess>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DispatcherTimer> _lingers = new Dictionary<string, DispatcherTimer>(StringComparer.OrdinalIgnoreCase);
        private readonly List<HostedInstance> _instances = new List<HostedInstance>();
        private readonly Dictionary<(PluginProcess, int), IconPixels> _images = new Dictionary<(PluginProcess, int), IconPixels>();

        private readonly ConcurrentQueue<(PluginProcess process, PluginMessage message)> _inbox = new ConcurrentQueue<(PluginProcess, PluginMessage)>();
        private readonly ConcurrentDictionary<PluginProcess, int> _pending = new ConcurrentDictionary<PluginProcess, int>();
        private int _drainScheduled;
        private readonly Dictionary<PluginProcess, (DateTime window, int count)> _logBudget = new Dictionary<PluginProcess, (DateTime, int)>();

        public List<PluginManifest> Manifests { get; private set; } = new List<PluginManifest>();
        public IReadOnlyList<HostedInstance> Instances => _instances;

        /// <summary>Text measuring for <c>measureText</c> (A4): text, size, bold, maxWidth → DIPs.</summary>
        public Func<PluginText, (double w, double h)> MeasureText = t => (0, 0);
        /// <summary>Phase 22: <c>hitTestText</c>, the character at a point of the laid-out text (−1 = none).</summary>
        public Func<PluginText, double, double, int> HitTestText = (t, x, y) => -1;
        /// <summary>Pixels per DIP where an instance shows (Phase 44: monitors differ).</summary>
        public Func<HostedInstance, double> Scale = _ => 1;

        public event Action<HostedInstance> ContentChanged;        // new frame, crash, restart: redraw it
        public event Action<HostedInstance> StateSaved;            // persist
        public event Action<HostedInstance, double, double> ResizeRequested;
        public event Action<HostedInstance> FocusRequested;
        /// <summary>Phase 36 (#85): the plugin changed what its title bar says (<see cref="HostedInstance.Title"/>).</summary>
        public event Action<HostedInstance> TitleChanged;
        /// <summary>Phase 39: the plugin asks for one of its windows to be frameless or framed (setFrameless).</summary>
        public event Action<HostedInstance, bool> FramelessRequested;
        /// <summary>Phase 39: the plugin closes one of its own windows (requestClose).</summary>
        public event Action<HostedInstance> CloseRequested;
        public event Action<string> OpenFileRequested;
        /// <summary>Phase 15: (asking instance, plugin id, state with {address}/{computer} filled in, link).</summary>
        public event Action<HostedInstance, string, string, string> OpenPluginRequested;
        /// <summary>Phase 23 (#12): a local plugin asked for a live picture of a window (the instance, the window).</summary>
        public event Action<HostedInstance, IntPtr> LiveWindowRequested;
        public event Action<HostedInstance, List<string>> DragRequested;
        /// <summary>Image pixels no longer used (replaced, released, plugin stopped): their GPU copies can go now.</summary>
        public event Action<IReadOnlyList<IconPixels>> ImagesDropped;

        public PluginHost(Dispatcher dispatcher, PluginTrust trust)
        {
            _dispatcher = dispatcher;
            _trust = trust;
            Refresh();
        }

        /// <summary>Rescans the plugin folders (cheap; done when the Add menu opens).</summary>
        public void Refresh()
        {
            // Local plugins, then those offered by connected agents (Phase 12).
            Manifests = PluginManifest.Discover(PluginManifest.DefaultRoots())
                                      .Where(m => !PluginIdentity.Replaced.ContainsKey(m.Id)) // Phase 22: a replaced plugin left in its folder
                                      .Concat(Remote?.Manifests ?? Enumerable.Empty<PluginManifest>()).ToList();
            foreach (var inst in _instances.Where(i => i.Manifest == null)) inst.Manifest = Find(inst.PluginId);
        }

        public PluginTrust Trust => _trust;

        /// <summary>Phase 12: plugins on other computers (null when not set up).</summary>
        public RemoteHub Remote;
        /// <summary>A computer's name by address (the allowed list), for instances whose agent hasn't connected this run.</summary>
        public Func<string, string> ComputerName = a => a;

        /// <summary>Approved to run: a remote plugin was approved on its own computer (by its agent), not here.</summary>
        private bool Approved(PluginManifest m, bool fresh) => m.Remote != null || TrustAllForTests || _trust.IsApproved(m, fresh);

        /// <summary>
        /// Test switch (like the agent's INFINI_AGENT_TRUST_ALL): INFINI_TRUST_ALL_PLUGINS=1 runs every plugin without asking,
        /// for test runs only. Nothing is saved as approved; normal runs ask as always.
        /// </summary>
        private static readonly bool TrustAllForTests = Environment.GetEnvironmentVariable("INFINI_TRUST_ALL_PLUGINS") == "1";

        /// <summary>
        /// Phase 12: the computer a remote instance is waiting for (its agent isn't connected), or null. Its tile shows
        /// the last picture dimmed with "Waiting for COMPUTER…".
        /// </summary>
        public string WaitingFor(HostedInstance inst)
        {
            if (inst.Manifest?.Remote is RemoteOrigin r) return r.Online ? null : r.Computer;
            return inst.Manifest == null && RemoteHub.AddressOf(inst.PluginId) is string address ? inst.SavedComputer ?? ComputerName(address) : null;
        }

        /// <summary>Phase 12: an agent connected: its plugins' visible instances start (again), whatever their restart budget.</summary>
        public void RemoteOnline(string address)
        {
            Refresh(); // instances loaded before the agent connected find their manifest now
            foreach (var inst in _instances.Where(i => i.Live && i.Manifest?.Remote?.Address == address).ToList())
            {
                if (inst.Process?.State == PluginState.Crashed) inst.Process.Start();
                else EnsureRunning(inst);
                ContentChanged?.Invoke(inst);
            }
        }

        public PluginManifest Find(string id) => Manifests.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        // ───────────────────────── Instances ─────────────────────────

        public HostedInstance Register(HostedInstance inst)
        {
            inst.Manifest = inst.Manifest ?? Find(inst.PluginId);
            _instances.Add(inst);
            return inst;
        }

        /// <summary>The instance is gone for good (closed, or its desktop unloaded).</summary>
        public void Unregister(HostedInstance inst)
        {
            SetLive(inst, false);
            _instances.Remove(inst);
        }

        /// <summary>
        /// D1: an instance is live while its desktop is shown (current desktop or an open portal). A live instance gets a
        /// running process and an attach; the last one going away starts the 30 s linger before its process is stopped.
        /// </summary>
        public void SetLive(HostedInstance inst, bool live)
        {
            if (inst.Live == live) return;
            inst.Live = live;
            if (live) EnsureRunning(inst);
            else
            {
                if (inst.Attached) inst.Process?.Send(new PluginMessage { Type = Protocol.Detach, Instance = inst.Id });
                inst.Attached = false;
                inst.Focused = false;
                if (inst.Process != null) ScheduleStopIfIdle(inst.Process);
            }
        }

        private void EnsureRunning(HostedInstance inst)
        {
            var m = inst.Manifest;
            if (m == null) return; // not installed: drawn as a stand-in
            if (m.Remote != null && !m.Remote.Online) return; // its computer is away: starts when its agent connects (Phase 12)
            string key = m.ProcessPerInstance ? inst.Id : m.Id;
            bool known = _processes.TryGetValue(key, out var process);
            if (known && process.Manifest != m && (process.State == PluginState.NotRunning || process.State == PluginState.Crashed && process.MayAutoRestart))
                known = false; // its plugin.json was read anew since: the next run goes by that
            if (!known)
            {
                process = new PluginProcess(m, key);
                process.MessageReceived += msg => Enqueue(process, msg);
                process.Crashed += () => _dispatcher.BeginInvoke(new Action(() => OnCrashed(process)));
                _processes[key] = process;
            }
            inst.Process = process;
            CancelLinger(key);
            switch (process.State)
            {
                case PluginState.Running: Attach(inst); break;
                case PluginState.Starting: break; // attached on hello
                case PluginState.Crashed when !process.MayAutoRestart: break; // waits for a click
                case PluginState.Crashed:   // crashed while nothing showed it: start fresh rather than show a stale crash
                case PluginState.NotRunning:
                    // C2: approval is checked against the files as they are right now, not a cached fingerprint.
                    if (!Approved(m, fresh: true)) { RequestApproval(m, askEvenIfDeclined: false); return; }
                    process.Start();
                    break;
            }
        }

        private readonly HashSet<string> _approvalsPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<PluginManifest> _approvalQueue = new Queue<PluginManifest>();

        /// <summary>
        /// C2: the first-run confirmation. Never shown synchronously: instances go live during navigation, and a modal
        /// dialog there would re-enter the app mid-switch. Queued on the dispatcher instead; a yes starts the plugin.
        /// </summary>
        private void RequestApproval(PluginManifest m, bool askEvenIfDeclined)
        {
            if (_trust.WasDeclined(m) && !askEvenIfDeclined) return;
            if (!_approvalsPending.Add(m.Id)) return;
            _approvalQueue.Enqueue(m);
            if (_approvalQueue.Count == 1) _dispatcher.BeginInvoke(new Action(AskNextApproval), DispatcherPriority.Background);
        }

        /// <summary>One question at a time: a second modal dialog must not open inside the first one's message loop.</summary>
        private void AskNextApproval()
        {
            if (_approvalQueue.Count == 0) return;
            var m = _approvalQueue.Peek();
            try { Approve(m); }
            finally
            {
                _approvalQueue.Dequeue();
                if (_approvalQueue.Count > 0) _dispatcher.BeginInvoke(new Action(AskNextApproval), DispatcherPriority.Background);
            }
        }

        private void Approve(PluginManifest m)
        {
            if (!_instances.Any(i => i.Manifest == m && i.Live)) { _approvalsPending.Remove(m.Id); return; } // went away while waiting
            bool yes;
            try { yes = _trust.Confirm(m); }
            finally { _approvalsPending.Remove(m.Id); } // "waiting for your OK" until the dialog closes
            foreach (var inst in _instances.Where(i => i.Manifest == m && i.Live).ToList())
            {
                if (yes) EnsureRunning(inst);
                ContentChanged?.Invoke(inst); // stand-in text changes either way
            }
        }

        /// <summary>The first-run question is waiting for an answer.</summary>
        public bool IsAwaitingApproval(HostedInstance inst) => inst.Manifest != null && _approvalsPending.Contains(inst.Manifest.Id);

        /// <summary>True if the user declined this plugin this run (its stand-in says so; a click asks again).</summary>
        public bool IsBlocked(HostedInstance inst) => inst.Manifest != null && _trust.WasDeclined(inst.Manifest) && !_trust.IsApproved(inst.Manifest);

        /// <summary>The crash panel's "click to restart" (and "click to allow" for a declined plugin).</summary>
        public void Restart(HostedInstance inst)
        {
            if (inst.Manifest != null && !Approved(inst.Manifest, fresh: true)) { RequestApproval(inst.Manifest, askEvenIfDeclined: true); return; }
            if (inst.Manifest?.Remote is RemoteOrigin offline && !offline.Online) return; // nothing to restart until it's back
            if (inst.Process == null || inst.Manifest == null) { EnsureRunning(inst); return; }
            Log.Info($"Plugin {inst.Name}: restart requested");
            inst.Process.Start();
            ContentChanged?.Invoke(inst);
        }

        private void Attach(HostedInstance inst)
        {
            inst.Attached = true;
            inst.Process.Send(new PluginMessage
            {
                Type = Protocol.Attach, Instance = inst.Id, Width = inst.Width, Height = inst.Height, Scale = Scale(inst), State = inst.State,
            });
            if (inst.Focused) inst.Process.Send(new PluginMessage { Type = Protocol.Focus, Instance = inst.Id, Flag = true });
            if (inst.Frameless) inst.Process.Send(new PluginMessage { Type = Protocol.Frame, Instance = inst.Id, Flag = true }); // Phase 39
            if (!inst.Visible) inst.Process.Send(new PluginMessage { Type = Protocol.Visibility, Instance = inst.Id, Flag = false }); // #77
            if (inst.PendingDrop != null)
            {
                SendDrop(inst, inst.PendingDrop, inst.Width / 2, inst.Height / 2, Modifiers.None);
                inst.PendingDrop = null;
            }
        }

        private void ScheduleStopIfIdle(PluginProcess process)
        {
            if (process.Manifest.KeepAlive || _instances.Any(i => i.Process == process && i.Live)) return;
            CancelLinger(process.Key);
            var t = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = Linger };
            t.Tick += (s, e) =>
            {
                CancelLinger(process.Key);
                if (_instances.Any(i => i.Process == process && i.Live)) return;
                Log.Info($"Plugin {process.Name}: no visible instances for {Linger.TotalSeconds:0} s; stopping");
                process.Stop();
                DropImages(process);
                foreach (var inst in _instances.Where(i => i.Process == process)) inst.Attached = false;
            };
            _lingers[process.Key] = t;
            t.Start();
        }

        private void CancelLinger(string key)
        {
            if (_lingers.TryGetValue(key, out var t)) { t.Stop(); _lingers.Remove(key); }
        }

        private void DropImages(PluginProcess process)
        {
            DropShared(process); // Phase 25: its shared pictures and textures go with it
            var keys = _images.Keys.Where(k => k.Item1 == process).ToList();
            if (keys.Count == 0) return;
            var dropped = keys.Select(k => _images[k]).ToList();
            foreach (var k in keys) _images.Remove(k);
            ImagesDropped?.Invoke(dropped);
        }

        // ───────────────────────── Host → plugin ─────────────────────────

        public void SendResize(HostedInstance inst)
        {
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Resize, Instance = inst.Id, Width = inst.Width, Height = inst.Height, Scale = Scale(inst) });
        }

        public void SendPointer(HostedInstance inst, string kind, double x, double y, int button, Modifiers mods)
        {
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Pointer, Instance = inst.Id, Kind = kind, X = x, Y = y, Code = button, Modifiers = mods });
        }

        public void SendWheel(HostedInstance inst, double x, double y, int delta, Modifiers mods)
        {
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Wheel, Instance = inst.Id, X = x, Y = y, Delta = delta, Modifiers = mods });
        }

        public void SendKey(HostedInstance inst, int vk, bool down, Modifiers mods)
        {
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Key, Instance = inst.Id, Code = vk, Flag = down, Modifiers = mods });
        }

        public void SendChar(HostedInstance inst, string text)
        {
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Char, Instance = inst.Id, Text = text });
        }

        /// <summary>#77 (Phase 35): tells the plugin when its instance can or can't be seen (off screen, or covered by another window).</summary>
        public void SetVisible(HostedInstance inst, bool visible)
        {
            if (inst.Visible == visible) return;
            inst.Visible = visible;
            if (inst.IsRunning && inst.Attached) inst.Process.Send(new PluginMessage { Type = Protocol.Visibility, Instance = inst.Id, Flag = visible });
        }

        public void SetFocus(HostedInstance inst, bool focused)
        {
            if (inst.Focused == focused) return;
            inst.Focused = focused;
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Focus, Instance = inst.Id, Flag = focused });
        }

        /// <summary>Phase 39: tells the plugin its window is frameless (or not), so it can drop its own toolbars too.</summary>
        public void SendFrame(HostedInstance inst)
        {
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Frame, Instance = inst.Id, Flag = inst.Frameless });
        }

        public void SendDrop(HostedInstance inst, List<string> paths, double x, double y, Modifiers mods)
        {
            if (inst.Manifest?.Remote != null) return; // Phase 12: remote plugins get no files from this computer
            if (inst.IsRunning) inst.Process.Send(new PluginMessage { Type = Protocol.Drop, Instance = inst.Id, Paths = paths, X = x, Y = y, Modifiers = mods });
        }

        public IconPixels Image(PluginProcess process, int id) => process != null && _images.TryGetValue((process, id), out var p) ? p : null;

        // ───────────────────────── Plugin → host ─────────────────────────

        /// <summary>Reader thread: queue the message; a plugin with too much unhandled traffic is killed.</summary>
        private void Enqueue(PluginProcess process, PluginMessage m)
        {
            if (m.Type == Protocol.Present) Rendering.FrameTrace.Arrived(); // Phase 35
            if (_pending.AddOrUpdate(process, 1, (_, n) => n + 1) > MaxPendingPerProcess)
            {
                process.Abort($"more than {MaxPendingPerProcess} unhandled messages (flooding)");
                return;
            }
            _inbox.Enqueue((process, m));
            if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
                _dispatcher.BeginInvoke(new Action(Drain), DispatcherPriority.Input); // review 2.1 (Phase 35): with input, not below drawing
        }

        /// <summary>Handles queued messages in batches, at input priority (Phase 35: was below drawing, which held a new frame back a tick). Older frames superseded in a batch are skipped.</summary>
        private void Drain()
        {
            var batch = new List<(PluginProcess process, PluginMessage message)>(BatchSize);
            while (batch.Count < BatchSize && _inbox.TryDequeue(out var entry))
            {
                batch.Add(entry);
                _pending.AddOrUpdate(entry.Item1, 0, (_, n) => Math.Max(0, n - 1));
            }
            var lastPresent = new Dictionary<(PluginProcess, string), int>();
            for (int i = 0; i < batch.Count; i++)
                if (batch[i].message.Type == Protocol.Present && batch[i].message.Instance != null) lastPresent[(batch[i].process, batch[i].message.Instance)] = i;
            for (int i = 0; i < batch.Count; i++)
            {
                var (process, m) = batch[i];
                if (m.Type == Protocol.Present && m.Instance != null && lastPresent[(process, m.Instance)] != i) continue; // superseded
                try { OnMessage(process, m); }
                catch (Exception ex) { Log.Info($"Plugin {process.Name}: message {m.Type} failed: {ex.Message}"); }
            }
            Interlocked.Exchange(ref _drainScheduled, 0);
            if (!_inbox.IsEmpty && Interlocked.Exchange(ref _drainScheduled, 1) == 0)
                _dispatcher.BeginInvoke(new Action(Drain), DispatcherPriority.Input); // review 2.1 (Phase 35): with input, not below drawing
        }

        private void OnMessage(PluginProcess process, PluginMessage m)
        {
            if (!_processes.ContainsValue(process)) return; // disposed meanwhile
            HostedInstance inst = m.Instance == null ? null : _instances.FirstOrDefault(i => i.Id == m.Instance && i.Process == process);
            switch (m.Type)
            {
                case Protocol.Hello:
                    Log.Info($"Plugin {process.Name}: hello (protocol {m.Version})");
                    foreach (var i in _instances.Where(i => i.Process == process && i.Live && !i.Attached).ToList()) Attach(i); // (one made live just now has been)
                    break;
                case Protocol.Present when inst != null:
                    Rendering.FrameTrace.Handled();
                    if (m.Ops != null && m.Ops.Count > MaxOps) { Log.Info($"Plugin {process.Name}: display list too long ({m.Ops.Count}); ignored"); break; }
                    inst.Ops = DisplayListSanitizer.Sanitize(m.Ops);
                    inst.PendingSent = m.Sent;
                    ContentChanged?.Invoke(inst);
                    break;
                case Protocol.StoreImage:
                    StoreImage(process, m);
                    break;
                case Protocol.ReleaseImage:
                    if (_images.TryGetValue((process, m.ImageId), out var released))
                    {
                        _images.Remove((process, m.ImageId));
                        ImagesDropped?.Invoke(new[] { released });
                    }
                    ReleaseShared(process, m.ImageId); // Phase 25
                    break;
                // Phase 25 (#54): shared-memory pictures and GPU textures, this computer's plugins only.
                case Protocol.SharePicture when process.Manifest.Remote == null:
                    SharePicture(process, m);
                    break;
                case Protocol.PictureChanged when process.Manifest.Remote == null:
                    if (_pictures.TryGetValue((process, m.ImageId), out var picture))
                    {
                        picture.Changed((int)m.X, (int)m.Y, (int)m.Width, (int)m.Height);
                        foreach (var i in _instances.Where(i => i.Process == process)) ContentChanged?.Invoke(i);
                    }
                    break;
                case Protocol.ShareTexture when process.Manifest.Remote == null:
                    if (SharedTextureInfo.ParseHandles(m.Text) is IntPtr[] handles && m.Width >= 1 && m.Height >= 1 && m.Width <= MaxImageSide && m.Height <= MaxImageSide)
                    {
                        ReleaseShared(process, m.ImageId);
                        _textures[(process, m.ImageId)] = new SharedTextureInfo(handles, (int)m.Width, (int)m.Height);
                        Log.Info($"Plugin {process.Name}: GPU texture {m.ImageId} ({m.Width}×{m.Height})");
                    }
                    else Log.Info($"Plugin {process.Name}: bad shared texture {m.ImageId}");
                    break;
                case Protocol.TexturePresented when process.Manifest.Remote == null:
                    if (_textures.TryGetValue((process, m.ImageId), out var texture) && (m.Index == 0 || m.Index == 1))
                    {
                        texture.Front = m.Index;
                        foreach (var i in _instances.Where(i => i.Process == process)) ContentChanged?.Invoke(i);
                    }
                    break;
                case Protocol.SaveState when inst != null:
                    if (m.State != null && m.State.Length > Protocol.MaxStateChars) { Log.Info($"Plugin {process.Name}: state too long; ignored"); break; }
                    inst.State = m.State;
                    StateSaved?.Invoke(inst);
                    break;
                case Protocol.RequestResize when inst != null:
                    ResizeRequested?.Invoke(inst, Clamp(m.Width), Clamp(m.Height));
                    break;
                case Protocol.RequestFocus when inst != null:
                    FocusRequested?.Invoke(inst);
                    break;
                case Protocol.SetTitle when inst != null: // Phase 36 (#85)
                {
                    string title = new string((m.Text ?? "").Where(c => !char.IsControl(c)).Take(Protocol.MaxTitleChars).ToArray()).Trim();
                    if (title.Length == 0) title = null;
                    if (title == inst.Title) break;
                    inst.Title = title;
                    TitleChanged?.Invoke(inst);
                    break;
                }
                case Protocol.SetFrameless when inst != null: // Phase 39: e.g. a list tile turning one of its plugin's windows' frame back on
                    if (inst.Frameless != m.Flag) FramelessRequested?.Invoke(inst, m.Flag);
                    break;
                case Protocol.RequestClose when inst != null: // Phase 39: e.g. a VM's window tile whose window closed
                    Log.Info($"Plugin {process.Name}: closes one of its windows");
                    CloseRequested?.Invoke(inst);
                    break;
                case Protocol.OpenFile when process.Manifest.Remote != null: // Phase 12: no file access for remote plugins
                case Protocol.BeginDrag when process.Manifest.Remote != null:
                    break;
                case Protocol.OpenFile when !string.IsNullOrWhiteSpace(m.Path):
                    OpenFileRequested?.Invoke(m.Path);
                    break;
                case Protocol.BeginDrag when inst != null && m.Paths != null && m.Paths.Count > 0:
                    DragRequested?.Invoke(inst, m.Paths.Where(p => !string.IsNullOrWhiteSpace(p)).Take(1000).ToList());
                    break;
                case Protocol.MeasureText:
                {
                    var (w, h) = MeasureText(PluginText.From(m));
                    process.Send(new PluginMessage { Type = Protocol.Measured, RequestId = m.RequestId, Width = w, Height = h });
                    break;
                }
                case Protocol.HitTestText: // Phase 22
                {
                    int index = double.IsNaN(m.X) || double.IsNaN(m.Y) ? -1 : HitTestText(PluginText.From(m), m.X, m.Y);
                    process.Send(new PluginMessage { Type = Protocol.Measured, RequestId = m.RequestId, Index = index });
                    break;
                }
                case Protocol.OpenPlugin when inst != null && !string.IsNullOrWhiteSpace(m.Name):
                {
                    if (m.State != null && m.State.Length > Protocol.MaxStateChars) break;
                    // Where the asking plugin runs, as InfiniDesktop reaches it: a plugin on another computer means that one.
                    var origin = process.Manifest.Remote;
                    string address = origin?.Address ?? "127.0.0.1", computer = origin?.Computer ?? Environment.MachineName;
                    string state = (m.State ?? "").Replace("{address}", address).Replace("{computer}", computer);
                    OpenPluginRequested?.Invoke(inst, m.Name.Trim(), state, string.IsNullOrWhiteSpace(m.Text) ? null : m.Text.Trim());
                    break;
                }
                case Protocol.ShowWindowLive when inst != null && process.Manifest.Remote == null && long.TryParse(m.Text, out long hwnd) && hwnd != 0: // Phase 23
                    LiveWindowRequested?.Invoke(inst, new IntPtr(hwnd));
                    break;
                case Protocol.ToLinked when !string.IsNullOrEmpty(m.Text):
                    if (m.State != null && m.State.Length > Protocol.MaxStateChars) break;
                    foreach (var linked in _instances.Where(i => i.Link == m.Text && i.Process != null && i.Attached).ToList())
                        linked.Process.Send(new PluginMessage { Type = Protocol.Linked, Instance = linked.Id, State = m.State });
                    break;
                case Protocol.Log:
                    if (!LogAllowed(process)) break;
                    string line = m.Text ?? "";
                    Log.Info($"Plugin {process.Name}: {(line.Length > MaxLogChars ? line.Substring(0, MaxLogChars) + "…" : line)}");
                    break;
            }
        }

        private bool LogAllowed(PluginProcess process)
        {
            var now = DateTime.UtcNow;
            if (!_logBudget.TryGetValue(process, out var b) || now - b.window > TimeSpan.FromSeconds(10)) b = (now, 0);
            b.count++;
            _logBudget[process] = b;
            if (b.count == MaxLogLinesPer10s + 1) Log.Info($"Plugin {process.Name}: logging too much; ignoring its log for a few seconds");
            return b.count <= MaxLogLinesPer10s;
        }

        private void StoreImage(PluginProcess process, PluginMessage m)
        {
            double dw = m.Width, dh = m.Height;
            if (double.IsNaN(dw) || double.IsNaN(dh) || dw < 1 || dh < 1 || dw > MaxImageSide || dh > MaxImageSide ||
                m.Payload == null || m.Payload.LongLength != (long)dw * (long)dh * 4)
            {
                Log.Info($"Plugin {process.Name}: bad image {m.ImageId} ({dw}×{dh}, {m.Payload?.Length ?? 0} bytes; sides up to {MaxImageSide})");
                return;
            }
            int w = (int)dw, h = (int)dh;
            long used = _images.Where(k => k.Key.Item1 == process && k.Key.Item2 != m.ImageId).Sum(k => (long)k.Value.Bgra.Length);
            if (used + m.Payload.Length > MaxImageBytesPerProcess) { Log.Info($"Plugin {process.Name}: image memory limit reached; image {m.ImageId} dropped"); return; }
            if (_images.TryGetValue((process, m.ImageId), out var replaced)) ImagesDropped?.Invoke(new[] { replaced });
            _images[(process, m.ImageId)] = new IconPixels { Width = w, Height = h, Bgra = m.Payload };
            foreach (var inst in _instances.Where(i => i.Process == process)) ContentChanged?.Invoke(inst);
        }

        // ───────────────────────── Phase 25 (#54): shared pictures and GPU textures ─────────────────────────

        private readonly Dictionary<(PluginProcess, int), SharedPictureView> _pictures = new Dictionary<(PluginProcess, int), SharedPictureView>();
        private readonly Dictionary<(PluginProcess, int), SharedTextureInfo> _textures = new Dictionary<(PluginProcess, int), SharedTextureInfo>();
        /// <summary>Shared memory mapped per plugin process, at most (it's the plugin's memory; we only map it).</summary>
        public const long MaxSharedBytesPerProcess = 1024L * 1024 * 1024;

        public SharedPictureView SharedPicture(PluginProcess process, int id) => process != null && _pictures.TryGetValue((process, id), out var p) ? p : null;
        public SharedTextureInfo SharedTexture(PluginProcess process, int id) => process != null && _textures.TryGetValue((process, id), out var t) ? t : null;

        /// <summary>For the control surface's map: a stored image, or a copy of a shared picture (textures: none).</summary>
        public IconPixels MapImage(PluginProcess process, int id) => Image(process, id) ?? SharedPicture(process, id)?.Snapshot();

        private void SharePicture(PluginProcess process, PluginMessage m)
        {
            var view = SharedPictureView.Open(m.Text, (int)m.Width, (int)m.Height, out string error);
            if (view == null) { Log.Info($"Plugin {process.Name}: shared picture {m.ImageId} not opened ({error})"); return; }
            long used = _pictures.Where(k => k.Key.Item1 == process && k.Key.Item2 != m.ImageId).Sum(k => k.Value.Bytes);
            if (used + view.Bytes > MaxSharedBytesPerProcess) { view.Dispose(); Log.Info($"Plugin {process.Name}: shared picture limit reached; {m.ImageId} not shown"); return; }
            ReleaseShared(process, m.ImageId);
            _pictures[(process, m.ImageId)] = view;
            foreach (var i in _instances.Where(i => i.Process == process)) ContentChanged?.Invoke(i);
        }

        private void ReleaseShared(PluginProcess process, int id)
        {
            if (_pictures.TryGetValue((process, id), out var p)) { p.Dispose(); _pictures.Remove((process, id)); }
            if (_textures.TryGetValue((process, id), out var t)) { t.Disposed = true; _textures.Remove((process, id)); }
        }

        private void DropShared(PluginProcess process)
        {
            foreach (var k in _pictures.Keys.Where(k => k.Item1 == process).ToList()) ReleaseShared(k.Item1, k.Item2);
            foreach (var k in _textures.Keys.Where(k => k.Item1 == process).ToList()) ReleaseShared(k.Item1, k.Item2);
        }

        /// <summary>The canvas couldn't open a plugin's textures: it's told once, to share new ones ("redraw your texture").</summary>
        public void TextureFailed(PluginProcess process, int id)
        {
            if (!_textures.TryGetValue((process, id), out var t) || t.Lost) return;
            t.Lost = true;
            Log.Info($"Plugin {process.Name}: GPU texture {id} can't be shown; asking for new ones");
            process.Send(new PluginMessage { Type = Protocol.TextureLost, ImageId = id });
        }

        private void OnCrashed(PluginProcess process)
        {
            if (!_processes.ContainsValue(process)) return;
            var affected = _instances.Where(i => i.Process == process).ToList();
            foreach (var inst in affected) { inst.Attached = false; inst.Focused = false; }
            if (process.Manifest.Remote is RemoteOrigin remote && !remote.Online)
            {
                // Phase 12: its computer went away. Keep the last picture (with its images) and wait for the agent to come
                // back, rather than using up restarts that can't work.
                Log.Info($"Plugin {process.Name}: {remote.Computer} is offline; waiting for it");
                foreach (var inst in affected) ContentChanged?.Invoke(inst);
                return;
            }
            DropImages(process);
            if (affected.Any(i => i.Live) && process.MayAutoRestart && affected.First().Manifest is PluginManifest m && Approved(m, fresh: true))
            {
                Log.Info($"Plugin {process.Name} stopped unexpectedly; restarting");
                Notices.Post($"The plugin '{process.Name}' stopped unexpectedly and is being restarted."); // #75
                process.Start();
            }
            else if (affected.Any(i => i.Live)) { Log.Info($"Plugin {process.Name} stopped; waiting for a click to restart"); Notices.Post($"The plugin '{process.Name}' stopped. Click it to start it again."); } // #75
            foreach (var inst in affected) ContentChanged?.Invoke(inst);
        }

        private static double Clamp(double v) => Math.Max(PluginLimits.MinSize, Math.Min(PluginLimits.MaxSize, double.IsNaN(v) ? PluginLimits.MinSize : v));

        /// <summary>App exit: every plugin is asked to quit; waits at most ~1.5 s in total, then they're killed.</summary>
        public void Dispose()
        {
            foreach (var t in _lingers.Values) t.Stop();
            _lingers.Clear();
            var stops = _processes.Values.Select(p => p.StopAsync()).ToArray();
            try { Task.WaitAll(stops, 1500); } catch { }
            _processes.Clear();
            _images.Clear();
            foreach (var p in _pictures.Values) p.Dispose();
            _pictures.Clear();
            _textures.Clear();
        }
    }

    /// <summary>
    /// Makes a plugin's display list safe to draw (review finding 3): one NaN or absurd value would otherwise make
    /// Direct2D fail the whole frame, every frame. Ops with non-finite numbers are dropped; sizes, coordinates and text
    /// lengths are clamped.
    /// </summary>
    internal static class DisplayListSanitizer
    {
        public const float MaxCoord = 1e6f, MaxThickness = 1000, MaxRadius = 10000, MaxFont = 200;
        public const int MaxTextChars = 20000;

        public static List<DrawOp> Sanitize(List<DrawOp> ops)
        {
            var result = new List<DrawOp>(ops?.Count ?? 0);
            if (ops == null) return result;
            foreach (var op in ops)
            {
                if (op == null || !Finite(op.X) || !Finite(op.Y) || !Finite(op.W) || !Finite(op.H) || !Finite(op.Radius) ||
                    !Finite(op.Thickness) || !Finite(op.FontSize) || !Finite(op.Opacity)) continue;
                if (!Enum.IsDefined(typeof(DrawKind), op.Kind)) continue;
                op.X = Clamp(op.X, -MaxCoord, MaxCoord);
                op.Y = Clamp(op.Y, -MaxCoord, MaxCoord);
                // Lines use W/H as a direction (may be negative); everything else is a rectangle.
                float minSize = op.Kind == DrawKind.Line ? -MaxCoord : 0;
                op.W = Clamp(op.W, minSize, MaxCoord);
                op.H = Clamp(op.H, minSize, MaxCoord);
                op.Radius = Clamp(op.Radius, 0, MaxRadius);
                op.Thickness = Clamp(op.Thickness, 0, MaxThickness);
                op.FontSize = Clamp(op.FontSize, 0, MaxFont);
                op.Opacity = Clamp(op.Opacity, 0, 1);
                if (op.Text != null && op.Text.Length > MaxTextChars) op.Text = op.Text.Substring(0, MaxTextChars);
                op.Runs = op.Kind == DrawKind.Text ? SanitizeRuns(op.Runs, op.Text?.Length ?? 0) : null;
                result.Add(op);
            }
            return result;
        }

        public const int MaxRuns = 2000;

        /// <summary>Phase 22: styled spans kept inside their text, with sane sizes; null if none are left.</summary>
        public static List<TextRun> SanitizeRuns(List<TextRun> runs, int textLength)
        {
            if (runs == null || runs.Count == 0 || textLength == 0) return null;
            var result = new List<TextRun>(Math.Min(runs.Count, MaxRuns));
            foreach (var r in runs)
            {
                if (r == null || r.Start < 0 || r.Length <= 0 || r.Start >= textLength || !Finite(r.FontSize)) continue;
                if (r.Length > textLength - r.Start) r.Length = textLength - r.Start;
                r.FontSize = Clamp(r.FontSize, 0, MaxFont);
                result.Add(r);
                if (result.Count == MaxRuns) break;
            }
            return result.Count == 0 ? null : result;
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;
    }
}
