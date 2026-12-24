using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using InfiniDesktop.Plugins;
using InfiniDesktop.PluginSdk;

namespace InfiniDesktop.Agent
{
    /// <summary>
    /// The agent's work (Phase 12, docs/phase12-remote-plugins-decisions.md): keeps a control connection to each
    /// InfiniDesktop computer in its settings (reconnecting every few seconds), tells it which plugins it offers, and starts
    /// a plugin when asked. A started plugin runs here exactly as InfiniDesktop would run it (its own process, a named pipe);
    /// the agent relays the pipe to a second connection to InfiniDesktop, byte for byte (both carry the same frames). When
    /// either side goes away, the plugin is told to shut down and then stopped.
    /// </summary>
    internal sealed class AgentCore : IDisposable
    {
        public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(35);
        /// <summary>Testing only (with INFINI_AGENT_DATA pointing at a test folder): skip the first-run question.</summary>
        private static readonly bool TestTrustAll = Environment.GetEnvironmentVariable("INFINI_AGENT_TRUST_ALL") == "1" && Environment.GetEnvironmentVariable("INFINI_AGENT_DATA") != null;
        /// <summary>This computer's name as told to InfiniDesktop. Testing only (with INFINI_AGENT_DATA): INFINI_AGENT_NAME pretends to be another computer.</summary>
        public static readonly string ThisName = Environment.GetEnvironmentVariable("INFINI_AGENT_NAME") is string n && n.Length > 0 && Environment.GetEnvironmentVariable("INFINI_AGENT_DATA") != null ? n : Environment.MachineName;

        private readonly PluginTrust _trust;
        private readonly object _gate = new object();
        private readonly List<HostLink> _links = new List<HostLink>();
        private readonly List<Relay> _relays = new List<Relay>();
        private AgentConfig _config;

        /// <summary>Asks the user (on the UI thread) whether a plugin may run here the first time. True allows it.</summary>
        public Func<PluginManifest, bool> Confirm = m => false;
        /// <summary>Connections or running plugins changed (any thread).</summary>
        public event Action StatusChanged;

        public List<PluginManifest> Plugins { get; private set; } = new List<PluginManifest>();

        public AgentCore()
        {
            PluginTrust.FilePath = Path.Combine(AgentConfig.Folder, "approved-plugins.json");
            _trust = new PluginTrust { Ask = m => Confirm(m) };
        }

        /// <summary>Where plugins are found: next to the agent, the user's own folder, and InfiniDesktop's bundled ones beside it.</summary>
        public static IEnumerable<string> PluginRoots()
        {
            string here = AppDomain.CurrentDomain.BaseDirectory;
            yield return Path.GetFullPath(Path.Combine(here, "..", "plugins")); // the agent ships inside InfiniDesktop's folder
            yield return Path.Combine(here, "plugins");
            yield return Path.Combine(AgentConfig.Folder, "plugins");
        }

        /// <summary>
        /// Applies the settings. Only what changed is touched: links to computers that stay (with the same port) keep their
        /// connection and running plugins; removed ones are closed with their plugins; new ones start connecting.
        /// </summary>
        public void Start(AgentConfig config)
        {
            Plugins = PluginManifest.Discover(PluginRoots());
            Log.Info($"Agent: plugins offered: {(Plugins.Count == 0 ? "none" : string.Join(", ", Plugins.Select(p => p.Name)))}");
            var wanted = config.Hosts.Select(h => h.Trim()).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            List<HostLink> drop;
            lock (_gate)
            {
                bool portChanged = _config != null && _config.Port != config.Port;
                drop = _links.Where(l => portChanged || !wanted.Contains(l.Host, StringComparer.OrdinalIgnoreCase)).ToList();
                _links.RemoveAll(drop.Contains);
                _config = config;
            }
            foreach (var l in drop) CloseLink(l);
            List<HostLink> kept;
            lock (_gate) kept = _links.ToList();
            foreach (var l in kept) try { l.Announce(); } catch { } // the plugin list may have changed (not connected: ignored)
            lock (_gate)
                foreach (var host in wanted.Where(h => !_links.Any(l => string.Equals(l.Host, h, StringComparison.OrdinalIgnoreCase))))
                {
                    var link = new HostLink(this, host, config.Port);
                    _links.Add(link);
                    link.Start();
                }
            Changed();
        }

        /// <summary>Everything off (agent exit): every link closed, every plugin stopped.</summary>
        public void Stop()
        {
            List<HostLink> links;
            lock (_gate) { links = _links.ToList(); _links.Clear(); }
            foreach (var l in links) CloseLink(l);
        }

        /// <summary>A link is gone: its connection closes, and so do the plugins running for that computer.</summary>
        private void CloseLink(HostLink link)
        {
            link.Dispose();
            CloseRelays(link);
        }

        private void CloseRelays(HostLink link)
        {
            List<Relay> relays;
            lock (_gate) relays = _relays.Where(r => r.Link == link).ToList();
            foreach (var r in relays) r.EndConnection();
        }

        /// <summary>Each InfiniDesktop computer and its connection status.</summary>
        public IReadOnlyList<(string host, string status)> Status
        {
            get { lock (_gate) return _links.Select(l => (l.Host, l.Status)).ToList(); }
        }

        /// <summary>Plugins running now, and for whom.</summary>
        public IReadOnlyList<string> Running
        {
            get { lock (_gate) return _relays.Select(r => $"{r.Manifest.Name} → {r.Host}").ToList(); }
        }

        private void Changed() => StatusChanged?.Invoke();

        // ───────────────────────── Phase 16: health, folders, files ─────────────────────────

        /// <summary>Something to tell the user in the tray (title, text), any thread.</summary>
        public event Action<string, string> Notice;
        /// <summary>An InfiniDesktop computer told us its name (Send to shortcuts are named after it).</summary>
        public event Action NamesChanged;

        private readonly HealthSampler _sampler = new HealthSampler();
        private HealthInfo _lastHealth;
        private DateTime _lastHealthAt;

        /// <summary>This computer's health line; one sample serves every InfiniDesktop watching (CPU is measured between samples).</summary>
        public HealthInfo SampleHealth()
        {
            lock (_sampler)
            {
                if (_lastHealth == null || DateTime.UtcNow - _lastHealthAt > TimeSpan.FromSeconds(2)) { _lastHealth = _sampler.Sample(); _lastHealthAt = DateTime.UtcNow; }
                return _lastHealth;
            }
        }

        private void RemoteNameLearned() { NamesChanged?.Invoke(); Changed(); }

        /// <summary>The InfiniDesktop computers we're connected to now: (address, name to show).</summary>
        public IReadOnlyList<(string host, string name)> ConnectedHosts
        {
            get { lock (_gate) return _links.Where(l => l.Connected).Select(l => (l.Host, l.DisplayName)).ToList(); }
        }

        /// <summary>Every InfiniDesktop computer in the settings, with the name it told us (or its address).</summary>
        public IReadOnlyList<(string host, string name)> KnownHosts
        {
            get { lock (_gate) return _links.Select(l => (l.Host, l.DisplayName)).ToList(); }
        }

        /// <summary>A remote well's folder browser: drives (no path), or the folders in one. Folder names only, never files.</summary>
        private void ListFolders(HostLink link, string token, string path)
        {
            var reply = new AgentMessage { Type = AgentProtocol.Folders, Token = token };
            try
            {
                // One switch covers remote wells (decided): with Accept files off, not even folder names are given out.
                if (_config == null || !_config.AcceptFiles) throw new InvalidOperationException($"Accept files from InfiniDesktop is off in the InfiniDesktop Agent on {ThisName}");
                if (string.IsNullOrEmpty(path))
                    reply.Folders = DriveInfo.GetDrives().Where(d => { try { return d.IsReady; } catch { return false; } }).Select(d => d.Name).ToList();
                else
                    reply.Folders = new DirectoryInfo(path).GetDirectories()
                        .Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != (FileAttributes.Hidden | FileAttributes.System)) // $Recycle.Bin and the like
                        .Select(d => d.FullName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(5000).ToList();
            }
            catch (Exception ex) { reply.Folders = null; reply.Reason = ex.Message; }
            try { link.Send(reply); } catch { }
        }

        /// <summary>
        /// InfiniDesktop wants to copy files here: into <paramref name="path"/> (a remote well's folder) or the receive folder.
        /// Only with Accept files on (decided: one switch, any folder).
        /// </summary>
        private void ReceiveFiles(HostLink link, string token, string path)
        {
            var config = _config;
            if (config == null || !config.AcceptFiles)
            {
                Log.Info($"Agent: refused files from {link.DisplayName} (Accept files is off)");
                try { link.Send(new AgentMessage { Type = AgentProtocol.FilesRefused, Token = token, Reason = $"Accept files from InfiniDesktop is off in the InfiniDesktop Agent on {ThisName}" }); } catch { }
                return;
            }
            string folder = string.IsNullOrWhiteSpace(path) ? config.ReceiveFolderOrDefault : path;
            bool connected = false;
            try
            {
                if (string.IsNullOrWhiteSpace(path)) Directory.CreateDirectory(folder); // the receive folder is ours to make; a well's must exist
                using (var net = AgentProtocol.ConnectFiles(link.Host, link.Port, token))
                {
                    connected = true;
                    net.ReadTimeout = 120000;
                    var saved = FileTransfer.Receive(net, folder, null, null);
                    if (saved.Count == 0) return; // refused by the checks (no room, no folder): the sender says why
                    Log.Info($"Agent: received {saved.Count} item(s) from {link.DisplayName} into {folder}");
                    Notice?.Invoke("Files from " + link.DisplayName, $"{Describe(saved)} copied into {folder}");
                }
            }
            catch (Exception ex)
            {
                // Before the copy's connection opened, InfiniDesktop is still waiting: tell it why. After, Receive already answered there.
                Log.Info($"Agent: receiving files from {link.DisplayName} failed: {ex.Message}");
                if (!connected) try { link.Send(new AgentMessage { Type = AgentProtocol.FilesRefused, Token = token, Reason = ex.Message }); } catch { }
            }
        }

        /// <summary>The tray's Send files and Explorer's Send to: copies <paramref name="paths"/> to that InfiniDesktop computer.</summary>
        public async Task SendFiles(string host, IReadOnlyList<string> paths)
        {
            HostLink link;
            lock (_gate) link = _links.FirstOrDefault(l => string.Equals(l.Host, host, StringComparison.OrdinalIgnoreCase));
            string name = link?.DisplayName ?? host;
            try
            {
                if (link == null || !link.Connected) throw new IOException($"not connected to {name}");
                string token = Guid.NewGuid().ToString("N");
                string refused = await link.Offer(token).ConfigureAwait(false);
                if (refused != null) throw new IOException(refused);
                var reply = await Task.Run(() =>
                {
                    using (var net = AgentProtocol.ConnectFiles(link.Host, link.Port, token))
                    {
                        net.ReadTimeout = 120000;
                        return FileTransfer.Send(net, paths, null, CancellationToken.None);
                    }
                }).ConfigureAwait(false);
                if (!reply.Ok) throw new IOException(reply.Reason ?? "it didn't arrive");
                Log.Info($"Agent: sent {reply.Saved?.Count ?? 0} item(s) to {name}");
                Notice?.Invoke("Sent to " + name, $"{Describe(reply.Saved ?? new List<string>())} copied to {name} (its Downloads folder)");
            }
            catch (Exception ex)
            {
                Log.Info($"Agent: sending files to {name} failed: {ex.Message}");
                Notice?.Invoke("Not sent to " + name, ex.Message);
            }
        }

        private static string Describe(IReadOnlyList<string> names) => FileTransfer.Describe(names);

        /// <summary>What InfiniDesktop learns about our plugins: their public manifest fields and icons.</summary>
        private List<RemotePluginInfo> Offer() => Plugins.Select(p => new RemotePluginInfo
        {
            Id = p.Id, Name = p.Name, Version = p.Version, DefaultWidth = p.DefaultWidth, DefaultHeight = p.DefaultHeight,
            ProcessPerInstance = p.ProcessPerInstance, KeepAlive = p.KeepAlive, IconPng = ReadIcon(p),
            TitleBar = p.TitleBar, RightClick = p.RightClick, AllKeys = p.AllKeys, // Phase 42
        }).ToList();

        /// <summary>The icon as base64 PNG, or null if it's missing or too big to send.</summary>
        private static string ReadIcon(PluginManifest p)
        {
            try
            {
                var path = p.IconPath;
                if (path == null || !File.Exists(path) || new FileInfo(path).Length > RemotePluginInfo.MaxIconBase64 * 3 / 4) return null;
                return Convert.ToBase64String(File.ReadAllBytes(path));
            }
            catch { return null; }
        }

        // ───────────────────────── One InfiniDesktop computer ─────────────────────────

        private sealed class HostLink : IDisposable
        {
            private readonly AgentCore _core;
            public readonly string Host;
            private readonly int _port;
            private volatile bool _disposed;
            private TcpClient _client;
            private NetworkStream _stream;
            private readonly object _writeLock = new object();
            private Timer _pinger;
            public volatile string Status = "Connecting…";

            public HostLink(AgentCore core, string host, int port) { _core = core; Host = host; _port = port; }

            public void Start() => new Thread(Run) { IsBackground = true, Name = "Agent link: " + Host }.Start();

            private void Run()
            {
                while (!_disposed)
                {
                    try
                    {
                        var client = new TcpClient();
                        var connect = client.ConnectAsync(Host, _port);
                        if (!connect.Wait(TimeSpan.FromSeconds(5))) { client.Close(); throw new TimeoutException("no answer"); }
                        if (connect.IsFaulted) throw connect.Exception.InnerException ?? connect.Exception;
                        AgentProtocol.Tune(client.Client);
                        _client = client;
                        if (_disposed) { client.Close(); return; } // removed while it was connecting
                        _stream = client.GetStream();
                        _stream.Write(AgentProtocol.AgentMagic, 0, AgentProtocol.AgentMagic.Length);
                        Send(new AgentMessage { Type = AgentProtocol.Hello, Version = AgentProtocol.Version, Computer = ThisName, Features = AgentProtocol.AllFeatures });
                        Announce();
                        _stream.ReadTimeout = (int)SilenceLimit.TotalMilliseconds; // InfiniDesktop pings every 10 s: silence means it's gone
                        SetStatus("Connected");
                        Log.Info($"Agent: connected to {Host}:{_port}");
                        _pinger = new Timer(_ => { try { Send(new AgentMessage { Type = AgentProtocol.Ping }); } catch { try { _client?.Close(); } catch { } } }, null, PingInterval, PingInterval);
                        AgentMessage m;
                        while ((m = AgentProtocol.Read(_stream)) != null)
                        {
                            var msg = m;
                            switch (m.Type)
                            {
                                case AgentProtocol.Start when m.Token != null:
                                    Task.Run(() => _core.StartPlugin(this, msg.PluginId, msg.Token));
                                    break;
                                // Phase 16
                                case AgentProtocol.Hello:
                                    string name = CleanName(m.Computer);
                                    if (name != RemoteName) { RemoteName = name; _core.RemoteNameLearned(); }
                                    break;
                                case AgentProtocol.WatchHealth:
                                    SetWatching(m.On);
                                    break;
                                case AgentProtocol.ListFolders when m.Token != null:
                                    Task.Run(() => _core.ListFolders(this, msg.Token, msg.Path));
                                    break;
                                case AgentProtocol.SendFiles when m.Token != null:
                                    Task.Run(() => _core.ReceiveFiles(this, msg.Token, msg.Path));
                                    break;
                                case AgentProtocol.AcceptFiles when m.Token != null:
                                case AgentProtocol.FilesRefused when m.Token != null:
                                    TaskCompletionSource<string> offer;
                                    lock (_offers) { _offers.TryGetValue(m.Token, out offer); _offers.Remove(m.Token); }
                                    offer?.TrySetResult(m.Type == AgentProtocol.AcceptFiles ? null : m.Reason ?? "InfiniDesktop refused the files");
                                    break;
                            }
                        }
                        // InfiniDesktop closed the connection: it may have refused us (not on its allowed list), or exited.
                        SetStatus("Not connected (closed by InfiniDesktop; is this computer allowed there?)");
                        _core.CloseRelays(this); // its plugins can't be reached any more
                    }
                    catch (Exception ex)
                    {
                        _core.CloseRelays(this);
                        if (_disposed) break;
                        SetStatus("Not connected: " + Short(ex));
                    }
                    finally
                    {
                        _pinger?.Dispose();
                        _pinger = null;
                        SetWatching(false);
                        FailOffers("the connection to " + Host + " ended");
                        try { _client?.Close(); } catch { }
                        _client = null;
                        _stream = null;
                    }
                    for (int i = 0; i < RetryDelay.TotalMilliseconds / 200 && !_disposed; i++) Thread.Sleep(200);
                }
            }

            /// <summary>Tells InfiniDesktop which plugins this computer offers (after hello, and when the list changes).</summary>
            public void Announce() => Send(new AgentMessage { Type = AgentProtocol.Plugins, Plugins = _core.Offer() });

            public void Send(AgentMessage m)
            {
                var s = _stream ?? throw new IOException("not connected");
                lock (_writeLock) AgentProtocol.Write(s, m);
            }

            private void SetStatus(string s)
            {
                if (Status == s) return;
                Status = s;
                _core.Changed();
            }

            public int Port => _port;

            // ── Phase 16 ──

            /// <summary>The InfiniDesktop computer's own name (from its hello), or null until it said it (an older one never does).</summary>
            public volatile string RemoteName;
            public bool Connected => Status == "Connected";
            /// <summary>The name to show for it: its own, or the address it's reached at.</summary>
            public string DisplayName => RemoteName ?? Host;

            private readonly Dictionary<string, TaskCompletionSource<string>> _offers = new Dictionary<string, TaskCompletionSource<string>>();
            private Timer _health;

            /// <summary>A machine area shows this computer there: its health line every 5 s, or no more.</summary>
            private void SetWatching(bool on)
            {
                lock (_writeLock)
                {
                    _health?.Dispose();
                    _health = null;
                    if (on) _health = new Timer(_ => { try { Send(new AgentMessage { Type = AgentProtocol.Health, Health = _core.SampleHealth() }); } catch { } }, null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
                }
            }

            /// <summary>Offers files to InfiniDesktop; returns null once it accepted (connect "IDFT" with the token), or why not.</summary>
            public async Task<string> Offer(string token)
            {
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_offers) _offers[token] = tcs;
                try
                {
                    Send(new AgentMessage { Type = AgentProtocol.OfferFiles, Token = token });
                    if (await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(false) != tcs.Task) return DisplayName + " didn't answer";
                    return await tcs.Task.ConfigureAwait(false);
                }
                finally { lock (_offers) _offers.Remove(token); }
            }

            private void FailOffers(string reason)
            {
                List<TaskCompletionSource<string>> offers;
                lock (_offers) { offers = _offers.Values.ToList(); _offers.Clear(); }
                foreach (var o in offers) o.TrySetResult(reason);
            }

            private static string CleanName(string s)
            {
                if (string.IsNullOrWhiteSpace(s)) return null;
                s = new string(s.Where(c => !char.IsControl(c) && Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0).ToArray()).Trim();
                return s.Length == 0 ? null : s.Length > 40 ? s.Substring(0, 40) : s;
            }

            public void Dispose()
            {
                _disposed = true;
                _pinger?.Dispose();
                SetWatching(false);
                try { _client?.Close(); } catch { }
            }

            private static string Short(Exception wrapped)
            {
                var ex = wrapped.GetBaseException(); // a Task's own message is only "One or more errors occurred."
                if (!(ex is SocketException se)) return ex.Message;
                switch (se.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused: return "it refused (is InfiniDesktop running there, with remote plugins on?)";
                    case SocketError.HostNotFound: case SocketError.NoData: return "no computer of that name was found";
                    case SocketError.TimedOut: return "no answer";
                    default: return ex.Message;
                }
            }
        }

        // ───────────────────────── Running a plugin for InfiniDesktop ─────────────────────────

        private sealed class Relay
        {
            public HostLink Link;
            public PluginManifest Manifest;
            public string Host;
            public Process Process;
            public Stream Pipe, Net;

            /// <summary>Cuts the network side (any thread). The relay then winds the plugin down (see <see cref="StartPlugin"/>).</summary>
            public void EndConnection()
            {
                try { Net?.Dispose(); } catch { }
            }
        }

        private readonly object _trustLock = new object();

        /// <summary>
        /// May this plugin run here? One question at a time (concurrent starts wait for it, then see its answer), and a No
        /// lasts for the rest of this run, so InfiniDesktop's restarts don't keep asking.
        /// </summary>
        private bool MayRun(PluginManifest m)
        {
            if (TestTrustAll) return true;
            lock (_trustLock)
            {
                if (_trust.IsApproved(m, fresh: true)) return true;
                if (_trust.WasDeclined(m)) return false;
                return _trust.Confirm(m);
            }
        }

        private void StartPlugin(HostLink link, string pluginId, string token)
        {
            var m = Plugins.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            void Fail(string reason)
            {
                Log.Info($"Agent: can't start {pluginId} for {link.Host}: {reason}");
                try { link.Send(new AgentMessage { Type = AgentProtocol.StartFailed, Token = token, Reason = reason }); } catch { }
            }
            if (m == null) { Fail("it isn't installed on " + ThisName); return; }
            // As in InfiniDesktop: the first time a plugin (or a changed executable) is to run here, the user confirms it.
            if (!MayRun(m)) { Fail($"it isn't allowed to run on {ThisName}"); return; }

            var relay = new Relay { Link = link, Manifest = m, Host = link.Host };
            NamedPipeServerStream server = null;
            try
            {
                string pipeName = "InfiniDesktop.Agent." + Guid.NewGuid().ToString("N");
                server = PipeTransport.CreateServer(pipeName);
                var start = m.StartInfo($"--pipe {pipeName}"); // Phase 41: or a Python script
                // Which address InfiniDesktop was reached at (e.g. a VPN one): a plugin can show the route it's on.
                start.EnvironmentVariables["INFINIDESKTOP_LINK"] = link.Host;
                relay.Process = Process.Start(start);
                var started = DateTime.UtcNow;
                var connect = server.BeginWaitForConnection(null, null);
                while (!connect.AsyncWaitHandle.WaitOne(200))
                    if (relay.Process.HasExited || DateTime.UtcNow - started > TimeSpan.FromSeconds(15)) throw new TimeoutException("the plugin didn't connect");
                server.EndWaitForConnection(connect);
                relay.Pipe = server;
                relay.Net = AgentProtocol.ConnectPlugin(link.Host, link.Port, token);
            }
            catch (Exception ex)
            {
                Fail(ex.Message);
                relay.Pipe = relay.Pipe ?? server;
                WindDown(relay, sayGoodbye: server != null && server.IsConnected);
                return;
            }
            lock (_gate) _relays.Add(relay);
            Log.Info($"Agent: {m.Name} running for {link.Host} (pid {relay.Process.Id})");
            Changed();
            // Plugin → InfiniDesktop: raw bytes. InfiniDesktop → plugin: whole frames only, so a connection cut mid-frame never
            // leaves half a message in the pipe (the shutdown message below must be read cleanly).
            var toHost = Task.Run(() => Pump(relay.Pipe, relay.Net));
            var toPlugin = Task.Run(() => PumpFrames(relay.Net, relay.Pipe));
            Task.WaitAny(toHost, toPlugin);
            relay.EndConnection();
            toPlugin.Wait(2000); // nothing else writes to the pipe from here on
            WindDown(relay, sayGoodbye: !toHost.IsCompleted);
            lock (_gate) _relays.Remove(relay);
            Log.Info($"Agent: {m.Name} for {link.Host} ended");
            Changed();
        }

        /// <summary>The plugin is asked to shut down (if it's still listening), then stopped a second later if it hasn't.</summary>
        private static void WindDown(Relay relay, bool sayGoodbye)
        {
            relay.EndConnection();
            if (sayGoodbye)
                try
                {
                    var bye = Framing.Encode(new PluginMessage { Type = Protocol.Shutdown });
                    relay.Pipe.Write(bye, 0, bye.Length);
                    relay.Pipe.Flush();
                }
                catch { }
            try { if (relay.Process != null && !relay.Process.WaitForExit(1000)) relay.Process.Kill(); } catch { }
            try { relay.Pipe?.Dispose(); } catch { }
            try { relay.Process?.Dispose(); } catch { }
        }

        /// <summary>Copies whole plugin frames (<c>[int32][int32][json][binary]</c>); a frame cut short is dropped.</summary>
        private static void PumpFrames(Stream from, Stream to)
        {
            try
            {
                while (true)
                {
                    var header = AgentProtocol.ReadExactly(from, 8);
                    if (header == null) return;
                    int json = BitConverter.ToInt32(header, 0), bin = BitConverter.ToInt32(header, 4);
                    if (json <= 0 || json > Protocol.MaxJsonBytes || bin < 0 || bin > Protocol.MaxBinaryBytes) return;
                    var body = AgentProtocol.ReadExactly(from, json + bin);
                    if (body == null) return;
                    var frame = new byte[8 + body.Length];
                    header.CopyTo(frame, 0);
                    body.CopyTo(frame, 8);
                    to.Write(frame, 0, frame.Length);
                    to.Flush();
                }
            }
            catch { }
        }

        private static void Pump(Stream from, Stream to)
        {
            var buffer = new byte[64 * 1024];
            try
            {
                int n;
                while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
                {
                    to.Write(buffer, 0, n);
                    to.Flush();
                }
            }
            catch { }
        }

        public void Dispose() => Stop();
    }
}
