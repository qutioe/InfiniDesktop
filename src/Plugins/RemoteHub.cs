using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using InfiniDesktop.PluginSdk;

namespace InfiniDesktop.Plugins
{
    /// <summary>A computer allowed to show its plugins here (Phase 12), by IP address; the name is what its agent said.</summary>
    [System.Runtime.Serialization.DataContract]
    internal sealed class AllowedComputer
    {
        [System.Runtime.Serialization.DataMember(Order = 0)] public string Address;
        [System.Runtime.Serialization.DataMember(Order = 1)] public string Name;
    }

    /// <summary>Where a remote plugin lives: the agent's address and the plugin's id there.</summary>
    internal sealed class RemoteOrigin
    {
        public RemoteHub Hub;
        public string Address, Computer, PluginId;
        public bool Online => Hub.IsOnline(Address);
    }

    /// <summary>
    /// Remote plugins (Phase 12, docs/phase12-remote-plugins-decisions.md). Listens for InfiniDesktop Agents on other
    /// computers (only while the setting is on), checks each against the allowed list (asking about unknown ones), keeps
    /// the plugins each agent offers as manifests, and starts a plugin on request: the agent runs it and connects back with
    /// a one-time token, and that connection becomes the plugin's transport.
    ///
    /// Threads: an accept thread, one reader thread per agent, and callers of <see cref="Connect"/> (plugin reader threads).
    /// Everything shared is under <see cref="_gate"/>; <see cref="Changed"/> and prompts run on the UI thread.
    /// </summary>
    /// <remarks>
    /// Hardened after review: before a computer is known to be allowed, a connection gets at most
    /// <see cref="HandshakeTimeout"/> in total, its hello at most <see cref="MaxHelloBytes"/>, and at most
    /// <see cref="MaxHandshakes"/> such connections exist at once; a refused address is closed before it sends anything.
    /// Plugin connections handed out are tracked per computer and closed when it's removed, disconnects or reconnects.
    /// </remarks>
    internal sealed class RemoteHub : IDisposable
    {
        public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);
        public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(10);
        /// <summary>No message from an agent for this long (it pings every 10 s): the connection is dead (sleep, network loss).</summary>
        public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(35);
        public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
        public const int MaxHandshakes = 16, MaxHelloBytes = 4096;

        private sealed class Agent
        {
            public string Address, Computer;
            public TcpClient Client;
            public NetworkStream Stream;
            public readonly object WriteLock = new object();
            public List<RemotePluginInfo> Plugins = new List<RemotePluginInfo>();
            public int Generation;
            // Phase 16
            public HashSet<string> Features = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HealthInfo Health;
            public DateTime HealthAt;
            public bool Watching;
        }

        /// <summary>A plugin connection handed out by <see cref="Connect"/>; disposing it forgets it.</summary>
        private sealed class TrackedTransport : StreamTransport
        {
            private readonly RemoteHub _hub;
            public readonly string Address;
            private readonly TcpClient _client;
            public TrackedTransport(RemoteHub hub, string address, TcpClient client) : base(client.GetStream()) { _hub = hub; Address = address; _client = client; }
            public override void Dispose()
            {
                lock (_hub._gate) _hub._handedOut.Remove(this);
                try { base.Dispose(); } catch { }
                try { _client.Close(); } catch { }
            }
        }

        private readonly Dispatcher _dispatcher;
        private readonly object _gate = new object();
        private readonly Dictionary<string, Agent> _agents = new Dictionary<string, Agent>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Every remote plugin seen this run, online or not, by manifest id (so instances keep their manifest).</summary>
        private readonly Dictionary<string, PluginManifest> _manifests = new Dictionary<string, PluginManifest>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (TaskCompletionSource<TcpClient> tcs, string address)> _waiters = new Dictionary<string, (TaskCompletionSource<TcpClient>, string)>();
        private readonly HashSet<TrackedTransport> _handedOut = new HashSet<TrackedTransport>();
        private readonly HashSet<string> _refusedThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Phase 16: folder lists asked for, copies to an agent waiting for its connection, copies an agent offered us.
        private readonly Dictionary<string, (TaskCompletionSource<List<string>> tcs, string address)> _folderWaiters = new Dictionary<string, (TaskCompletionSource<List<string>>, string)>();
        private readonly Dictionary<string, (TaskCompletionSource<TcpClient> tcs, string address)> _fileWaiters = new Dictionary<string, (TaskCompletionSource<TcpClient>, string)>();
        private readonly Dictionary<string, (string address, string computer, DateTime at)> _inbound = new Dictionary<string, (string, string, DateTime)>();
        private string _asking; // the one computer being asked about right now (one question at a time)
        private int _handshakes;
        private int _generation; // bumped by Start/Stop: a handshake that began under an earlier one never registers
        private TcpListener _listener;
        private Timer _pinger;
        private int _port;

        /// <summary>The allowed list (settings): a snapshot safe to read on any thread.</summary>
        public Func<IReadOnlyList<AllowedComputer>> Allowed = () => Array.Empty<AllowedComputer>();
        /// <summary>UI thread: ask whether a computer may connect (address, name it gives). True adds it to the list.</summary>
        public Func<string, string, bool> AskAllow = (a, n) => false;
        /// <summary>UI thread: a computer was allowed (add it to the settings list) or its agent told us a new name.</summary>
        public Action<string, string> RememberAllowed = (a, n) => { };
        /// <summary>UI thread: agents connected or left, or their plugin lists changed.</summary>
        public event Action Changed;
        /// <summary>UI thread: an agent (address) is connected again, with its plugin list: its plugins can start.</summary>
        public event Action<string> AgentOnline;
        /// <summary>UI thread: an agent sent a new health line (Phase 16): machine areas redraw.</summary>
        public event Action HealthChanged;
        /// <summary>Any thread: where files another computer sends here are saved (Phase 16), or null to refuse them.</summary>
        public Func<string> InboundFolder = () => null;
        /// <summary>UI thread: files from another computer arrived (computer, names saved, folder), or failed (the error).</summary>
        public event Action<string, IReadOnlyList<string>, string, string> FilesReceived;

        public RemoteHub(Dispatcher dispatcher) { _dispatcher = dispatcher; }

        public bool Listening => _listener != null;
        public int Port => _port;
        public string LastError { get; private set; }

        /// <summary>
        /// Starts listening on <paramref name="port"/> (all network interfaces; Windows Firewall asks the user the first time).
        /// <paramref name="loopbackOnly"/> is for testing on one machine without involving the firewall.
        /// </summary>
        public bool Start(int port, bool loopbackOnly)
        {
            Stop();
            try
            {
                var listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
                listener.Start();
                int generation;
                lock (_gate) { _listener = listener; generation = ++_generation; _refusedThisRun.Clear(); /* switched off and on again: ask anew */ }
                _port = port;
                LastError = null;
                new Thread(() => AcceptLoop(listener, generation)) { IsBackground = true, Name = "Remote plugins: listen" }.Start();
                _pinger = new Timer(_ => PingAgents(), null, PingInterval, PingInterval);
                Log.Info($"Remote plugins: listening on port {port}{(loopbackOnly ? " (this computer only)" : "")}");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log.Info($"Remote plugins: can't listen on port {port}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Stops listening, disconnects every agent and closes every remote plugin's connection.</summary>
        public void Stop()
        {
            TcpListener listener;
            List<Agent> agents;
            lock (_gate)
            {
                listener = _listener;
                _listener = null;
                _generation++;
                agents = _agents.Values.ToList();
                _agents.Clear();
            }
            _pinger?.Dispose();
            _pinger = null;
            try { listener?.Stop(); } catch { }
            foreach (var a in agents) Close(a);
            CloseHandedOut(null);
            if (listener != null) { Log.Info("Remote plugins: stopped listening"); RaiseChanged(); }
        }

        public bool IsOnline(string address) { lock (_gate) return _agents.ContainsKey(address); }

        /// <summary>Connected agents: address, computer name, plugin count.</summary>
        public IReadOnlyList<(string address, string computer, int plugins)> Agents
        {
            get { lock (_gate) return _agents.Values.Select(a => (a.Address, a.Computer, a.Plugins.Count)).ToList(); }
        }

        /// <summary>Remote plugins as manifests: those of connected agents, plus any seen this run (offline ones keep showing).</summary>
        public IReadOnlyList<PluginManifest> Manifests { get { lock (_gate) return _manifests.Values.ToList(); } }

        public static string ManifestId(string address, string pluginId) => $"remote:{address}:{pluginId}";

        /// <summary>The address of a remote plugin id ("remote:ADDRESS:id"; IPv4, so no ':' in it), or null for a local one.</summary>
        public static string AddressOf(string manifestId)
        {
            if (manifestId == null || !manifestId.StartsWith("remote:", StringComparison.OrdinalIgnoreCase)) return null;
            int end = manifestId.IndexOf(':', 7);
            return end > 7 ? manifestId.Substring(7, end - 7) : null;
        }

        // ───────────────────────── Connections ─────────────────────────

        private void AcceptLoop(TcpListener listener, int generation)
        {
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch { return; } // stopped
                if (Interlocked.Increment(ref _handshakes) > MaxHandshakes)
                {
                    Interlocked.Decrement(ref _handshakes);
                    try { client.Close(); } catch { } // too many half-open connections: drop the newcomer
                    continue;
                }
                new Thread(() => Serve(client, generation)) { IsBackground = true, Name = "Remote plugins: connection" }.Start();
            }
        }

        private void Serve(TcpClient client, int generation)
        {
            string address = Normalize(((IPEndPoint)client.Client.RemoteEndPoint).Address);
            bool handshaking = true;
            void EndHandshake() { if (handshaking) { handshaking = false; Interlocked.Decrement(ref _handshakes); } }
            // A total deadline for the opening exchange (a per-read timeout alone lets a peer trickle bytes forever).
            var deadline = new Timer(_ => { try { client.Close(); } catch { } }, null, HandshakeTimeout, Timeout.InfiniteTimeSpan);
            try
            {
                AgentProtocol.Tune(client.Client);
                var stream = client.GetStream();
                stream.ReadTimeout = 10000;
                var magic = AgentProtocol.ReadExactly(stream, 4);
                if (magic == null) { client.Close(); return; }
                if (magic.SequenceEqual(AgentProtocol.PluginMagic))
                {
                    if (!IsOnline(address)) { client.Close(); return; } // only a connected agent's computer starts plugins
                    ServePlugin(client, stream, address);
                    return;
                }
                if (magic.SequenceEqual(AgentProtocol.FileMagic))
                {
                    if (!IsOnline(address)) { client.Close(); return; } // as for plugins: only a connected agent's computer
                    var tokenBytes = AgentProtocol.ReadBlock(stream, 256);
                    deadline.Dispose(); // a copy can take as long as it takes
                    EndHandshake();
                    ServeFiles(client, stream, address, tokenBytes == null ? null : Encoding.UTF8.GetString(tokenBytes));
                    return;
                }
                if (!magic.SequenceEqual(AgentProtocol.AgentMagic)) { Log.Info($"Remote plugins: {address} isn't an agent; closed"); client.Close(); return; }
                lock (_gate) if (_refusedThisRun.Contains(address)) { client.Close(); return; } // refused: not even read

                var hello = AgentProtocol.Read(stream, MaxHelloBytes);
                if (hello == null || hello.Type != AgentProtocol.Hello) { client.Close(); return; }
                if (hello.Version != AgentProtocol.Version) { Log.Info($"Remote plugins: agent at {address} speaks version {hello.Version}; this InfiniDesktop speaks {AgentProtocol.Version}"); client.Close(); return; }
                string computer = Clean(hello.Computer) ?? address;
                deadline.Change(Timeout.Infinite, Timeout.Infinite); // the user may take a while to answer
                if (!IsAllowed(address, computer)) { client.Close(); return; }
                deadline.Dispose();
                EndHandshake();

                stream.ReadTimeout = (int)SilenceLimit.TotalMilliseconds;
                var agent = new Agent { Address = address, Computer = computer, Client = client, Stream = stream, Generation = generation };
                foreach (var f in (hello.Features ?? new List<string>()).Take(32)) if (Clean(f) is string feature) agent.Features.Add(feature);
                ReadAgent(agent); // it counts as online once its plugin list has arrived
            }
            catch (Exception ex)
            {
                Log.Info($"Remote plugins: connection from {address} failed: {ex.Message}");
                try { client.Close(); } catch { }
            }
            finally
            {
                deadline.Dispose();
                EndHandshake();
            }
        }

        /// <summary>
        /// The allowed list, or the user's answer for a computer that isn't on it. One question at a time (others are turned
        /// away until it's answered; their agents retry); a No lasts for the rest of the run.
        /// </summary>
        private bool IsAllowed(string address, string computer)
        {
            if (Allowed().Any(a => string.Equals(a.Address, address, StringComparison.OrdinalIgnoreCase))) return true;
            lock (_gate)
            {
                if (_refusedThisRun.Contains(address) || _asking != null || _listener == null) return false;
                _asking = address;
            }
            bool yes = false;
            try { yes = (bool)_dispatcher.Invoke(new Func<bool>(() => AskAllow(address, computer)), DispatcherPriority.Background); }
            catch (Exception ex) { Log.Info("Remote plugins: asking failed: " + ex.Message); }
            lock (_gate)
            {
                _asking = null;
                if (!yes) _refusedThisRun.Add(address);
            }
            Log.Info($"Remote plugins: {computer} ({address}) {(yes ? "allowed" : "refused for this run")}");
            return yes;
        }

        /// <summary>Settings: a computer was removed from the list. It's disconnected, its plugins' connections closed.</summary>
        public void Forget(string address)
        {
            Agent agent;
            lock (_gate) { _agents.TryGetValue(address, out agent); _agents.Remove(address); }
            if (agent != null) Close(agent);
            CloseHandedOut(address);
            RaiseChanged();
        }

        private void ReadAgent(Agent agent)
        {
            bool registered = false;
            try
            {
                AgentMessage m;
                while ((m = AgentProtocol.Read(agent.Stream)) != null)
                {
                    switch (m.Type)
                    {
                        case AgentProtocol.Plugins:
                            SetPlugins(agent, m.Plugins);
                            if (!registered)
                            {
                                if (!Register(agent)) return; // listening stopped meanwhile
                                registered = true;
                            }
                            break;
                        case AgentProtocol.StartFailed:
                            TaskCompletionSource<TcpClient> tcs = null;
                            lock (_gate) if (m.Token != null && _waiters.TryGetValue(m.Token, out var w) && w.address == agent.Address) { tcs = w.tcs; _waiters.Remove(m.Token); }
                            tcs?.TrySetException(new IOException(Clean(m.Reason) ?? "the agent couldn't start it"));
                            break;
                        case AgentProtocol.Health when m.Health != null:
                            lock (_gate) { agent.Health = m.Health; agent.HealthAt = DateTime.UtcNow; }
                            _dispatcher.BeginInvoke(new Action(() => HealthChanged?.Invoke()));
                            break;
                        case AgentProtocol.Folders:
                            TaskCompletionSource<List<string>> list = null;
                            lock (_gate) if (m.Token != null && _folderWaiters.TryGetValue(m.Token, out var fw) && fw.address == agent.Address) { list = fw.tcs; _folderWaiters.Remove(m.Token); }
                            if (m.Folders != null) list?.TrySetResult(m.Folders.Where(f => !string.IsNullOrWhiteSpace(f)).Take(5000).ToList());
                            else list?.TrySetException(new IOException(Clean(m.Reason) ?? "the folder can't be read"));
                            break;
                        case AgentProtocol.FilesRefused:
                            TaskCompletionSource<TcpClient> files = null;
                            lock (_gate) if (m.Token != null && _fileWaiters.TryGetValue(m.Token, out var w2) && w2.address == agent.Address) { files = w2.tcs; _fileWaiters.Remove(m.Token); }
                            files?.TrySetException(new IOException(LongReason(m.Reason) ?? $"{agent.Computer} refused the files"));
                            break;
                        case AgentProtocol.OfferFiles when m.Token != null && m.Token.Length <= 64:
                            // It wants to send files here: they're saved where InfiniDesktop keeps files from other computers.
                            bool take = InboundFolder() != null;
                            lock (_gate)
                            {
                                foreach (var old in _inbound.Where(i => DateTime.UtcNow - i.Value.at > StartTimeout).Select(i => i.Key).ToList()) _inbound.Remove(old);
                                if (take && _inbound.Count < 16) _inbound[m.Token] = (agent.Address, agent.Computer, DateTime.UtcNow);
                                else take = false;
                            }
                            Send(agent, take ? new AgentMessage { Type = AgentProtocol.AcceptFiles, Token = m.Token }
                                             : new AgentMessage { Type = AgentProtocol.FilesRefused, Token = m.Token, Reason = "InfiniDesktop isn't taking files (Settings ▸ Computers ▸ Accept files there), or is busy with others" });
                            break;
                    }
                }
            }
            catch (Exception ex) { Log.Info($"Remote plugins: {agent.Computer}: {ex.Message}"); }
            finally
            {
                bool current;
                lock (_gate)
                {
                    current = _agents.TryGetValue(agent.Address, out var a) && a == agent;
                    if (current) _agents.Remove(agent.Address);
                }
                Close(agent);
                if (current)
                {
                    // Its plugins' connections may be half-open (the computer slept): close them, so they wait properly.
                    CloseHandedOut(agent.Address);
                    FailWaiters(agent.Address, agent.Computer);
                    Log.Info($"Remote plugins: {agent.Computer} ({agent.Address}) disconnected");
                    RaiseChanged();
                }
            }
        }

        /// <summary>The agent is online (its plugins are known). Replaces an earlier connection from the same computer.</summary>
        private bool Register(Agent agent)
        {
            Agent replaced;
            lock (_gate)
            {
                if (_listener == null || agent.Generation != _generation) return false;
                _agents.TryGetValue(agent.Address, out replaced);
                _agents[agent.Address] = agent;
            }
            if (replaced != null) { Close(replaced); CloseHandedOut(agent.Address); } // the agent restarted: the old ones are stale
            Log.Info($"Remote plugins: {agent.Computer} ({agent.Address}) connected{(agent.Features.Count > 0 ? " (" + string.Join(", ", agent.Features) + ")" : "")}");
            // Phase 16: our own name (the agent's Send to shortcut is named after it) and what we can do. Older agents ignore it.
            try { Send(agent, new AgentMessage { Type = AgentProtocol.Hello, Version = AgentProtocol.Version, Computer = Environment.MachineName, Features = AgentProtocol.AllFeatures }); }
            catch { Close(agent); }
            _dispatcher.BeginInvoke(new Action(() => { RememberAllowed(agent.Address, agent.Computer); AgentOnline?.Invoke(agent.Address); }));
            RaiseChanged();
            return true;
        }

        private void SetPlugins(Agent agent, List<RemotePluginInfo> plugins)
        {
            var list = (plugins ?? new List<RemotePluginInfo>()).Where(p => p != null && !string.IsNullOrWhiteSpace(p.Id)).Take(64).ToList();
            var icons = list.Select(p => DecodeIcon(p.IconPng)).ToList(); // file work outside the lock
            lock (_gate)
            {
                agent.Plugins = list;
                for (int i = 0; i < list.Count; i++)
                {
                    string id = ManifestId(agent.Address, list[i].Id);
                    if (!_manifests.TryGetValue(id, out var m)) _manifests[id] = m = new PluginManifest { Id = id };
                    Fill(m, agent, list[i], icons[i]);
                }
            }
            RaiseChanged();
        }

        /// <summary>The remote plugin's manifest here: its name says where it runs; it opens no file types (no file access, decided).</summary>
        private void Fill(PluginManifest m, Agent agent, RemotePluginInfo p, (string folder, string file) icon)
        {
            string name = Clean(p.Name) ?? p.Id;
            m.Name = $"{name} (on {agent.Computer})";
            m.Version = Clean(p.Version);
            m.DefaultWidth = Clamp(p.DefaultWidth <= 0 ? 320 : p.DefaultWidth);
            m.DefaultHeight = Clamp(p.DefaultHeight <= 0 ? 220 : p.DefaultHeight);
            m.ProcessPerInstance = p.ProcessPerInstance;
            m.KeepAlive = p.KeepAlive;
            m.TitleBar = p.TitleBar; m.RightClick = p.RightClick; m.AllKeys = p.AllKeys; // Phase 42
            m.FileTypes = null;
            m.Remote = new RemoteOrigin { Hub = this, Address = agent.Address, Computer = agent.Computer, PluginId = p.Id };
            if (icon.file != null) (m.Folder, m.Icon) = icon;
        }

        /// <summary>Icons arrive as base64 PNG; the drawing code loads icons from files, so they're kept in a small cache folder.</summary>
        private static (string folder, string file) DecodeIcon(string base64)
        {
            if (string.IsNullOrEmpty(base64) || base64.Length > RemotePluginInfo.MaxIconBase64) return (null, null);
            byte[] png;
            try { png = Convert.FromBase64String(base64); } catch { return (null, null); }
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "remote-icons");
            string file;
            using (var sha = SHA256.Create()) file = BitConverter.ToString(sha.ComputeHash(png)).Replace("-", "").Substring(0, 24).ToLowerInvariant() + ".png";
            try
            {
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, file);
                if (!File.Exists(path)) File.WriteAllBytes(path, png);
            }
            catch (Exception ex) { Log.Info("Remote plugins: icon not cached: " + ex.Message); return (null, null); }
            return (folder, file);
        }

        private void ServePlugin(TcpClient client, NetworkStream stream, string address)
        {
            var tokenBytes = AgentProtocol.ReadBlock(stream, 256);
            string token = tokenBytes == null ? null : Encoding.UTF8.GetString(tokenBytes);
            TaskCompletionSource<TcpClient> tcs = null;
            lock (_gate)
            {
                // Only the agent that was asked, from its own address, can answer a start request.
                if (token != null && _waiters.TryGetValue(token, out var w) && w.address == address) { tcs = w.tcs; _waiters.Remove(token); }
            }
            stream.ReadTimeout = Timeout.Infinite;
            if (tcs == null || !tcs.TrySetResult(client)) { Log.Info($"Remote plugins: unexpected plugin connection from {address}; closed"); client.Close(); }
        }

        /// <summary>
        /// Plugin reader thread: asks the remote plugin's agent to start it and waits for its connection. Throws if the agent
        /// is offline, refuses, reconnects meanwhile, or doesn't connect within <see cref="StartTimeout"/>, or once
        /// <paramref name="keepWaiting"/> says stop.
        /// </summary>
        public IMessageTransport Connect(RemoteOrigin origin, Func<bool> keepWaiting)
        {
            Agent agent;
            string token = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<TcpClient>();
            lock (_gate)
            {
                if (!_agents.TryGetValue(origin.Address, out agent)) throw new IOException($"{origin.Computer} is offline");
                _waiters[token] = (tcs, origin.Address);
            }
            bool handedOver = false;
            try
            {
                Send(agent, new AgentMessage { Type = AgentProtocol.Start, PluginId = origin.PluginId, Token = token });
                var started = DateTime.UtcNow;
                while (!tcs.Task.Wait(200))
                {
                    bool sameAgent;
                    lock (_gate) sameAgent = _agents.TryGetValue(origin.Address, out var now) && now == agent;
                    if (!keepWaiting() || DateTime.UtcNow - started > StartTimeout || !sameAgent)
                        throw new TimeoutException($"{origin.Computer} didn't start it");
                }
                var transport = new TrackedTransport(this, origin.Address, tcs.Task.Result);
                lock (_gate)
                {
                    // The agent may have gone in the meantime: don't hand out a connection nobody would close.
                    if (_agents.TryGetValue(origin.Address, out var now) && now == agent) { _handedOut.Add(transport); handedOver = true; }
                }
                if (!handedOver) { transport.Dispose(); throw new IOException($"{origin.Computer} went away"); }
                return transport;
            }
            catch (AggregateException ex) { throw ex.InnerException ?? ex; }
            finally
            {
                lock (_gate) _waiters.Remove(token);
                // Gave up: a connection arriving from now on is refused (TrySetResult fails), and one that just arrived is closed.
                tcs.TrySetCanceled();
                if (!handedOver && tcs.Task.Status == TaskStatus.RanToCompletion) try { tcs.Task.Result.Close(); } catch { }
            }
        }

        // ───────────────────────── Phase 16: health, folders, files ─────────────────────────

        public static readonly TimeSpan HealthStale = TimeSpan.FromSeconds(15);

        /// <summary>The connected agent of the computer called <paramref name="computer"/>, by its address, or null.</summary>
        public string AddressOfComputer(string computer)
        {
            if (string.IsNullOrEmpty(computer)) return null;
            lock (_gate) return _agents.Values.FirstOrDefault(a => string.Equals(a.Computer, computer, StringComparison.OrdinalIgnoreCase))?.Address;
        }

        public bool Has(string address, string feature)
        {
            lock (_gate) return address != null && _agents.TryGetValue(address, out var a) && a.Features.Contains(feature);
        }

        /// <summary>The agent's latest health line, or null if there's none recent (not watched, or an older agent).</summary>
        public HealthInfo HealthOf(string address)
        {
            lock (_gate) return address != null && _agents.TryGetValue(address, out var a) && a.Health != null && DateTime.UtcNow - a.HealthAt < HealthStale ? a.Health : null;
        }

        /// <summary>Asks the agent to send its health line every 5 s (a machine area shows it), or to stop. Sent only on a change.</summary>
        public void WatchHealth(string address, bool on)
        {
            Agent agent;
            lock (_gate)
            {
                if (address == null || !_agents.TryGetValue(address, out agent) || !agent.Features.Contains(AgentProtocol.FeatureHealth) || agent.Watching == on) return;
                agent.Watching = on;
                if (!on) agent.Health = null;
            }
            try { Send(agent, new AgentMessage { Type = AgentProtocol.WatchHealth, On = on }); }
            catch { Close(agent); }
        }

        /// <summary>The folders in <paramref name="path"/> on that computer (null: its drives). Throws with the reason if it can't.</summary>
        public async Task<List<string>> ListFolders(string address, string path)
        {
            var (agent, computer) = Require(address);
            string token = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _folderWaiters[token] = (tcs, address);
            try
            {
                Send(agent, new AgentMessage { Type = AgentProtocol.ListFolders, Token = token, Path = path });
                if (await Task.WhenAny(tcs.Task, Task.Delay(StartTimeout)).ConfigureAwait(false) != tcs.Task) throw new TimeoutException($"{computer} didn't answer");
                return await tcs.Task.ConfigureAwait(false);
            }
            finally { lock (_gate) _folderWaiters.Remove(token); }
        }

        /// <summary>
        /// Copies <paramref name="paths"/> to that computer, into <paramref name="folder"/> (null: the folder its agent receives
        /// files in). Worker thread. Returns the agent's answer; throws if it's offline, refuses, or the copy breaks or is cancelled.
        /// </summary>
        public TransferReply SendFiles(string address, string folder, IReadOnlyList<string> paths, FileTransfer.Progress progress, CancellationToken cancel)
        {
            var (agent, computer) = Require(address);
            string token = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<TcpClient>();
            lock (_gate) _fileWaiters[token] = (tcs, address);
            TcpClient client = null;
            try
            {
                Send(agent, new AgentMessage { Type = AgentProtocol.SendFiles, Token = token, Path = folder });
                var started = DateTime.UtcNow;
                while (!tcs.Task.Wait(200))
                    if (cancel.IsCancellationRequested || DateTime.UtcNow - started > StartTimeout) throw new TimeoutException($"{computer} didn't answer");
                client = tcs.Task.Result;
                using (cancel.Register(() => { try { client.Close(); } catch { } }))
                {
                    var stream = client.GetStream();
                    stream.ReadTimeout = 120000;
                    try { return FileTransfer.Send(stream, paths, progress, cancel); }
                    catch when (cancel.IsCancellationRequested) { throw new OperationCanceledException(cancel); }
                }
            }
            catch (AggregateException ex) { throw ex.InnerException ?? ex; }
            finally
            {
                lock (_gate) _fileWaiters.Remove(token);
                tcs.TrySetCanceled();
                if (client == null && tcs.Task.Status == TaskStatus.RanToCompletion) client = tcs.Task.Result; // arrived just as we gave up
                try { client?.Close(); } catch { }
            }
        }

        private (Agent agent, string computer) Require(string address)
        {
            lock (_gate)
            {
                if (address == null || !_agents.TryGetValue(address, out var agent)) throw new IOException("that computer is offline");
                if (!agent.Features.Contains(AgentProtocol.FeatureFiles)) throw new IOException($"the InfiniDesktop Agent on {agent.Computer} is too old for this: update it");
                return (agent, agent.Computer);
            }
        }

        /// <summary>An "IDFT" connection: one we asked for (a copy to the agent), or one it offered (a copy to here).</summary>
        private void ServeFiles(TcpClient client, NetworkStream stream, string address, string token)
        {
            TaskCompletionSource<TcpClient> outbound = null;
            (string address, string computer, DateTime at) inbound = default;
            lock (_gate)
            {
                if (token != null && _fileWaiters.TryGetValue(token, out var w) && w.address == address) { outbound = w.tcs; _fileWaiters.Remove(token); }
                else if (token != null && _inbound.TryGetValue(token, out inbound) && inbound.address == address) _inbound.Remove(token);
                else inbound = default;
            }
            if (outbound != null)
            {
                stream.ReadTimeout = Timeout.Infinite;
                if (!outbound.TrySetResult(client)) client.Close();
                return;
            }
            if (inbound.address == null) { Log.Info($"Remote plugins: unexpected file connection from {address}; closed"); client.Close(); return; }

            string folder = InboundFolder();
            string computer = inbound.computer;
            try
            {
                stream.ReadTimeout = 120000;
                var saved = FileTransfer.Receive(stream, folder, folder == null ? "InfiniDesktop isn't taking files (Settings ▸ Computers ▸ Accept files there)" : null, null);
                if (saved.Count > 0) Log.Info($"Files: received {saved.Count} item(s) from {computer} into {folder}");
                _dispatcher.BeginInvoke(new Action(() => FilesReceived?.Invoke(computer, saved, folder, null)));
            }
            catch (Exception ex)
            {
                Log.Info($"Files: receiving from {computer} failed: {ex.Message}");
                _dispatcher.BeginInvoke(new Action(() => FilesReceived?.Invoke(computer, Array.Empty<string>(), folder, ex.Message)));
            }
            finally { try { client.Close(); } catch { } }
        }

        /// <summary>The agent went away: folder lists and copies waiting on it fail now, not after their timeout.</summary>
        private void FailWaiters(string address, string computer)
        {
            List<TaskCompletionSource<List<string>>> folders;
            List<TaskCompletionSource<TcpClient>> files;
            lock (_gate)
            {
                folders = _folderWaiters.Where(w => w.Value.address == address).Select(w => w.Value.tcs).ToList();
                files = _fileWaiters.Where(w => w.Value.address == address).Select(w => w.Value.tcs).ToList();
            }
            foreach (var t in folders) t.TrySetException(new IOException($"{computer} went away"));
            foreach (var t in files) t.TrySetException(new IOException($"{computer} went away"));
        }

        /// <summary>A refusal's reason, kept whole (a path in it can be long), but without control characters.</summary>
        private static string LongReason(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
            return s.Length > 300 ? s.Substring(0, 300) : s;
        }

        /// <summary>Closes the remote plugins' connections (of one computer, or all): their plugins stop and wait for it.</summary>
        private void CloseHandedOut(string address)
        {
            List<TrackedTransport> close;
            lock (_gate) close = _handedOut.Where(t => address == null || t.Address == address).ToList();
            foreach (var t in close) t.Dispose();
        }

        private void Send(Agent agent, AgentMessage m)
        {
            lock (agent.WriteLock) AgentProtocol.Write(agent.Stream, m);
        }

        private void PingAgents()
        {
            List<Agent> agents;
            lock (_gate) agents = _agents.Values.ToList();
            foreach (var a in agents)
            {
                try { Send(a, new AgentMessage { Type = AgentProtocol.Ping }); }
                catch { Close(a); } // its reader then reports it gone
            }
        }

        private static void Close(Agent a)
        {
            try { a.Client.Close(); } catch { }
        }

        private void RaiseChanged() => _dispatcher.BeginInvoke(new Action(() => Changed?.Invoke()));

        private static string Normalize(IPAddress ip) => (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

        private static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        private static double Clamp(double v) => Math.Max(PluginLimits.MinSize, Math.Min(PluginLimits.MaxSize, double.IsNaN(v) ? 320 : v));

        public void Dispose() => Stop();
    }
}
