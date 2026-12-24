using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using InfiniDesktop.PluginSdk;

namespace InfiniDesktop.Plugins
{
    internal enum PluginState { NotRunning, Starting, Running, Crashed }

    /// <summary>
    /// One running plugin process and its transport (decisions B1–B2, D2).
    ///
    /// A plugin must never be able to stall the desktop, so nothing here blocks the UI thread:
    ///   • sends go into a bounded queue drained by a writer thread; pointer moves are dropped when it backs up, and a
    ///     plugin that stops reading (full queue, or a write stuck for <see cref="StuckWriteLimit"/>) is killed;
    ///   • messages are read on a reader thread and handed to <see cref="MessageReceived"/> there (the host batches them);
    ///   • stopping sends <c>shutdown</c> and waits/kills on a worker thread.
    /// <see cref="Crashed"/> is raised (reader thread) at most once per start, and never for a stop we asked for.
    /// </summary>
    internal sealed class PluginProcess : IDisposable
    {
        public const int MaxQueuedSends = 2000, DropMovesAbove = 200;
        /// <summary>Phase 41: lines of a plugin's stderr written to the log per run.</summary>
        public const int MaxStderrLines = 200;
        /// <summary>
        /// Read budget per plugin per second. Past it the reader pauses until the next second: the plugin's own writes then
        /// block, and the desktop's cost of decoding its messages stays bounded whatever it sends (a 60 fps animation of
        /// a few hundred ops is ~60 messages and ~2 MB a second).
        /// </summary>
        public const int MaxMessagesPerSecond = 300;
        public const long MaxBytesPerSecond = 2L * 1024 * 1024;
        /// <summary>Phase 22: a local plugin's pictures, apart from the budget above.</summary>
        public const long MaxImageBytesPerSecond = 48L * 1024 * 1024;
        public static readonly TimeSpan StuckWriteLimit = TimeSpan.FromSeconds(3);
        /// <summary>
        /// A plugin on another computer (Phase 12): its "not reading" is mostly the network, and a busy VPN link can hold data
        /// for seconds (NetBird under a speed test: 1.6 s of queueing). The bounded send queue still protects the desktop.
        /// </summary>
        public static readonly TimeSpan RemoteStuckWriteLimit = TimeSpan.FromSeconds(30);

        public PluginManifest Manifest { get; }
        public string Key { get; }                    // plugin id, or instance id for processPerInstance plugins
        public volatile PluginState State = PluginState.NotRunning;
        public string Name { get; private set; }

        public event Action<PluginMessage> MessageReceived; // reader thread
        public event Action Crashed;                         // reader/writer/watchdog thread, at most once per start

        private readonly object _gate = new object();
        private Run _run;   // the current start; replaced on each start, so old threads can tell they're stale
        private readonly List<DateTime> _starts = new List<DateTime>();

        /// <summary>Everything belonging to one start of the process.</summary>
        private sealed class Run
        {
            public Process Process;
            public IMessageTransport Transport;   // set once connected
            public readonly BlockingCollection<PluginMessage> Outbox = new BlockingCollection<PluginMessage>(MaxQueuedSends);
            public long WriteStartedTicks;        // Stopwatch ticks of a write in progress, 0 when idle
            public int StopReported;              // crash reported or deliberate stop: no (further) Crashed
            public Timer Watchdog;
        }

        public PluginProcess(PluginManifest manifest, string key)
        {
            Manifest = manifest;
            Key = key;
            Name = manifest.Name;
        }

        /// <summary>D2: automatic restarts are allowed 3 times in 2 minutes; after that only by hand.</summary>
        public bool MayAutoRestart
        {
            get
            {
                _starts.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(2));
                return _starts.Count < 4; // the start plus 3 restarts
            }
        }

        public void Start()
        {
            Stop();
            _starts.Add(DateTime.UtcNow);
            var run = new Run();
            if (Manifest.Remote is RemoteOrigin remote)
            {
                // Phase 12: no local process. The agent on that computer runs it and connects back; that's the transport.
                lock (_gate) { _run = run; State = PluginState.Starting; }
                Log.Info($"Plugin {Name}: asking {remote.Computer} to start it");
                new Thread(() => ReadLoop(run, () => remote.Hub.Connect(remote, () => IsCurrent(run)))) { IsBackground = true, Name = "Plugin reader: " + Name }.Start();
                new Thread(() => WriteLoop(run)) { IsBackground = true, Name = "Plugin writer: " + Name }.Start();
                run.Watchdog = new Timer(_ => CheckStuckWrite(run), null, 1000, 1000);
                return;
            }
            System.IO.Pipes.NamedPipeServerStream server = null;
            string pipeName = "InfiniDesktop.Plugin." + Guid.NewGuid().ToString("N");
            lock (_gate) { _run = run; State = PluginState.Starting; }
            try
            {
                server = PipeTransport.CreateServer(pipeName);
                var start = Manifest.StartInfo($"--pipe {pipeName}"); // Phase 41: or a Python script
                start.RedirectStandardError = true;
                run.Process = Process.Start(start);
                // Phase 41: what it writes to stderr (a Python traceback, a C++ plugin's fprintf) goes to our log, so a
                // plugin that fails before it can say so isn't silent. The first lines of each run only.
                int lines = 0;
                string name = Name;
                run.Process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    int n = Interlocked.Increment(ref lines);
                    if (n <= MaxStderrLines) Log.Info($"Plugin {name} (stderr): {(e.Data.Length > 500 ? e.Data.Substring(0, 500) + "…" : e.Data)}");
                    else if (n == MaxStderrLines + 1) Log.Info($"Plugin {name}: more on stderr, not logged");
                };
                run.Process.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                Log.Info($"Plugin {Name}: start failed: {ex.Message}");
                try { server?.Dispose(); } catch { }
                ReportCrash(run);
                return;
            }
            Log.Info($"Plugin {Name}: started pid {run.Process.Id}");
            var started = DateTime.UtcNow;
            new Thread(() => ReadLoop(run, () =>
            {
                try { return PipeTransport.WaitForPlugin(server, () => IsCurrent(run) && !run.Process.HasExited && DateTime.UtcNow - started < TimeSpan.FromSeconds(15)); }
                catch { try { server.Dispose(); } catch { } throw; }
            })) { IsBackground = true, Name = "Plugin reader: " + Name }.Start();
            new Thread(() => WriteLoop(run)) { IsBackground = true, Name = "Plugin writer: " + Name }.Start();
            run.Watchdog = new Timer(_ => CheckStuckWrite(run), null, 1000, 1000);
        }

        private bool IsCurrent(Run run) { lock (_gate) return _run == run; }

        /// <summary>
        /// Phase 36 (#85): the CPU time the running process has used so far, for the window lists' cost figures (null: not
        /// running here, e.g. a remote plugin, or it can't be read).
        /// </summary>
        public TimeSpan? CpuTime
        {
            get
            {
                Process p;
                lock (_gate) p = _run?.Process;
                if (p == null) return null;
                try { p.Refresh(); return p.HasExited ? (TimeSpan?)null : p.TotalProcessorTime; }
                catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is NotSupportedException) { return null; }
            }
        }

        /// <param name="connect">Waits for the plugin's connection (the local pipe, or a remote agent's relay).</param>
        private void ReadLoop(Run run, Func<IMessageTransport> connect)
        {
            IMessageTransport transport = null;
            try
            {
                transport = connect();
                lock (_gate)
                {
                    if (_run != run) { transport.Dispose(); return; } // stopped while connecting
                    run.Transport = transport;
                }
                PluginMessage m;
                long second = Stopwatch.GetTimestamp() / Stopwatch.Frequency, bytesAtSecond = 0, imageBytesThisSecond = 0;
                int messagesThisSecond = 0;
                bool throttledLogged = false;
                long frameStart = transport.BytesReceived;
                while ((m = transport.Receive()) != null)
                {
                    if (!IsCurrent(run)) return;
                    long frameBytes = transport.BytesReceived - frameStart;
                    frameStart = transport.BytesReceived;
                    if (m.Type == Protocol.Echo && State == PluginState.Running)
                    {
                        // Speed tests have their own allowance (below), not the read budget: that budget would cap every
                        // measurement at 2 MB/s. Answered right here, so the desktop's UI thread doesn't skew the timing.
                        bytesAtSecond += frameBytes;
                        AnswerEcho(m, frameBytes);
                        continue;
                    }
                    // Read budget: past it, wait for the next second (backpressure on the plugin, bounded cost for us).
                    long now = Stopwatch.GetTimestamp();
                    if (now / Stopwatch.Frequency != second) { second = now / Stopwatch.Frequency; bytesAtSecond = transport.BytesReceived; messagesThisSecond = 0; imageBytesThisSecond = 0; }
                    // Phase 22: a local plugin's pictures (a PDF page is 4–13 MB) have their own, larger allowance: they cost
                    // a copy into memory (capped per process), not decoding, and 2 MB/s made a page take seconds to appear.
                    if (m.Type == Protocol.StoreImage && Manifest.Remote == null && State == PluginState.Running)
                    {
                        bytesAtSecond += frameBytes; // not counted in the general budget
                        imageBytesThisSecond += frameBytes;
                        if (imageBytesThisSecond > MaxImageBytesPerSecond)
                        {
                            Thread.Sleep((int)Math.Max(1, 1000 - (now % Stopwatch.Frequency) * 1000 / Stopwatch.Frequency));
                            imageBytesThisSecond = 0;
                        }
                    }
                    if (++messagesThisSecond > MaxMessagesPerSecond || transport.BytesReceived - bytesAtSecond > MaxBytesPerSecond)
                    {
                        if (!throttledLogged) { Log.Info($"Plugin {Name}: sending too fast; slowing it down"); throttledLogged = true; }
                        Thread.Sleep((int)Math.Max(1, 1000 - (now % Stopwatch.Frequency) * 1000 / Stopwatch.Frequency));
                    }
                    if (m.Type == Protocol.Hello)
                    {
                        if (m.Version != Protocol.Version) throw new InvalidOperationException($"speaks protocol {m.Version}; this InfiniDesktop speaks {Protocol.Version}");
                        if (!string.IsNullOrWhiteSpace(m.Name)) Name = m.Name.Length > 80 ? m.Name.Substring(0, 80) : m.Name;
                        lock (_gate) { if (_run != run) return; State = PluginState.Running; }
                    }
                    else if (State != PluginState.Running) throw new InvalidOperationException("sent " + m.Type + " before hello");
                    MessageReceived?.Invoke(m);
                }
                if (IsCurrent(run)) Log.Info($"Plugin {Name}: connection closed");
            }
            catch (Exception ex)
            {
                if (IsCurrent(run)) Log.Info($"Plugin {Name}: {ex.Message}");
                // It said something wrong, and may not know that nobody listens any more: it doesn't stay behind.
                if (!(ex is System.IO.IOException)) try { run.Process?.Kill(); } catch (Exception again) when (again is InvalidOperationException || again is System.ComponentModel.Win32Exception) { }
            }

            ReportCrash(run);
        }

        /// <summary>Speed-test allowance per plugin process: bytes up and down together, per minute.</summary>
        public const long EchoBytesPerMinute = 256L * 1024 * 1024;
        private long _echoWindowStart, _echoBytes; // reader thread only
        private bool _echoLimitLogged;

        /// <summary>
        /// Reader thread: a speed-test message. Bytes sent up just count toward the allowance; on the request's last message
        /// the asked-for bytes go back in chunks (small writes, so a slow link never looks like a plugin that stopped reading).
        /// Over the allowance, the answer is a refusal instead.
        /// </summary>
        private void AnswerEcho(PluginMessage m, long upBytes)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _echoWindowStart > Stopwatch.Frequency * 60) { _echoWindowStart = now; _echoBytes = 0; _echoLimitLogged = false; }
            _echoBytes += upBytes;
            if (!m.Flag) return;
            long size = Math.Max(0, Math.Min(m.Size, Protocol.MaxEchoSize));
            if (_echoBytes + size > EchoBytesPerMinute)
            {
                if (!_echoLimitLogged) { Log.Info($"Plugin {Name}: speed tests over {EchoBytesPerMinute / (1024 * 1024)} MB a minute; refusing for now"); _echoLimitLogged = true; }
                Send(new PluginMessage { Type = Protocol.Echoed, RequestId = m.RequestId, Flag = true, Text = "over the speed-test allowance; try again in a minute" });
                return;
            }
            _echoBytes += size;
            var chunk = new byte[(int)Math.Min(Protocol.MaxEchoChunk, size)];
            long left = size;
            do
            {
                int n = (int)Math.Min(chunk.Length, left);
                left -= n;
                Send(new PluginMessage { Type = Protocol.Echoed, RequestId = m.RequestId, Flag = left == 0, Payload = n == 0 ? null : n == chunk.Length ? chunk : new byte[n] });
            } while (left > 0);
        }

        private void WriteLoop(Run run)
        {
            try
            {
                foreach (var m in run.Outbox.GetConsumingEnumerable())
                {
                    var t = run.Transport;
                    if (t == null) continue; // not connected yet: only possible for messages queued before hello (none are)
                    Interlocked.Exchange(ref run.WriteStartedTicks, Stopwatch.GetTimestamp());
                    t.Send(m);
                    Interlocked.Exchange(ref run.WriteStartedTicks, 0);
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(run) && Volatile.Read(ref run.StopReported) == 0) Log.Info($"Plugin {Name}: send failed: {ex.Message}");
                Kill(run); // the reader then reports the crash
            }
        }

        /// <summary>A plugin that stopped reading its pipe would otherwise hold our writer forever.</summary>
        private void CheckStuckWrite(Run run)
        {
            long started = Interlocked.Read(ref run.WriteStartedTicks);
            var limit = run.Process == null ? RemoteStuckWriteLimit : StuckWriteLimit; // no process here: it runs through an agent
            if (started == 0 || Stopwatch.GetTimestamp() - started < limit.TotalSeconds * Stopwatch.Frequency) return;
            Log.Info($"Plugin {Name}: not reading its messages for {limit.TotalSeconds:0} s; {(run.Process == null ? "closing its connection" : "killing it")}");
            Kill(run);
        }

        private static void Kill(Run run)
        {
            try { if (run.Process != null && !run.Process.HasExited) run.Process.Kill(); } catch { }
            // A remote plugin has no process here: closing its connection makes the agent stop it.
            if (run.Process == null) try { run.Transport?.Dispose(); } catch { }
        }

        private void ReportCrash(Run run)
        {
            if (Interlocked.Exchange(ref run.StopReported, 1) != 0) return;
            lock (_gate)
            {
                if (_run != run) return;
                State = PluginState.Crashed;
            }
            run.Watchdog?.Dispose();
            run.Outbox.CompleteAdding();
            try { if (run.Process != null && run.Process.HasExited) Log.Info($"Plugin {Name}: exited with code {run.Process.ExitCode}"); } catch { }
            Crashed?.Invoke();
        }

        /// <summary>
        /// Queues a message; never blocks. Dropped unless the plugin is running. When the plugin falls behind, pointer
        /// moves are dropped first; a full queue means it has stopped reading, and it's killed.
        /// </summary>
        public void Send(PluginMessage message)
        {
            Run run;
            lock (_gate) run = _run;
            if (run == null || State != PluginState.Running || run.Outbox.IsAddingCompleted) return;
            if (run.Outbox.Count > DropMovesAbove && message.Type == Protocol.Pointer && message.Kind == "move") return;
            bool queued;
            try { queued = run.Outbox.TryAdd(message); }
            catch (InvalidOperationException) { return; } // completed meanwhile
            if (!queued)
            {
                Log.Info($"Plugin {Name}: {MaxQueuedSends} messages waiting; it has stopped reading; killing it");
                Kill(run);
            }
        }

        /// <summary>
        /// Asks the plugin to exit; a worker thread kills it if it hasn't after 1 s. Doesn't wait. Not reported as a crash.
        /// </summary>
        public void Stop()
        {
            Run run;
            lock (_gate) { run = _run; _run = null; State = PluginState.NotRunning; }
            if (run == null) return;
            Interlocked.Exchange(ref run.StopReported, 1);
            run.Watchdog?.Dispose();
            try { if (run.Transport != null) run.Outbox.TryAdd(new PluginMessage { Type = Protocol.Shutdown }); } catch { }
            run.Outbox.CompleteAdding();
            Task.Run(() => Finish(run, 1000));
        }

        private static void Finish(Run run, int graceMs)
        {
            try { run.Process?.WaitForExit(graceMs); } catch { }
            Kill(run);
            try { run.Transport?.Dispose(); } catch { }
            try { run.Process?.Dispose(); } catch { }
        }

        /// <summary>App exit: like <see cref="Stop"/>, but returns a task that completes when the process is gone.</summary>
        public Task StopAsync()
        {
            Run run;
            lock (_gate) { run = _run; _run = null; State = PluginState.NotRunning; }
            if (run == null) return Task.CompletedTask;
            Interlocked.Exchange(ref run.StopReported, 1);
            run.Watchdog?.Dispose();
            try { if (run.Transport != null) run.Outbox.TryAdd(new PluginMessage { Type = Protocol.Shutdown }); } catch { }
            run.Outbox.CompleteAdding();
            return Task.Run(() => Finish(run, 1000));
        }

        /// <summary>Kills a misbehaving plugin (it's then reported as crashed, so the restart budget applies).</summary>
        public void Abort(string reason)
        {
            Run run;
            lock (_gate) run = _run;
            if (run == null) return;
            Log.Info($"Plugin {Name}: {reason}; killing it");
            Kill(run);
        }

        public void Dispose() => Stop();
    }
}
