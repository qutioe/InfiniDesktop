using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Threading;
using InfiniDesktop.Plugins;
using InfiniDesktop.PluginSdk;

namespace InfiniDesktop.PluginHarness
{
    public sealed class HarnessOptions
    {
        /// <summary>Print every message both ways.</summary>
        public bool Trace;
        /// <summary>Keep the first window open this long before closing it (to see a timer at work).</summary>
        public double WatchSeconds;
        /// <summary>Where the report goes (null: nowhere; the result holds it too).</summary>
        public TextWriter Out;
    }

    public sealed class HarnessResult
    {
        public readonly List<string> Errors = new List<string>(), Warnings = new List<string>();
        public string PluginName;
        /// <summary>present messages per window id (<see cref="Harness.A"/>, <see cref="Harness.B"/>).</summary>
        public readonly Dictionary<string, int> Presents = new Dictionary<string, int>();
        public readonly List<string> Logs = new List<string>();
        public readonly List<string> SavedStates = new List<string>();
        public readonly List<string> Titles = new List<string>();
        public string Output = "";
        public bool Passed => Errors.Count == 0;
    }

    /// <summary>
    /// Phase 41: a stand-in InfiniDesktop. It starts a plugin from its folder exactly as InfiniDesktop does (plugin.json,
    /// "--pipe", Python scripts through Python), plays a short session with it (two windows: attach, resize, pointer,
    /// wheel, keys, focus, frame, visibility, a drop, detach, shutdown), answers its requests (measureText, hitTestText,
    /// requestResize), and checks everything it sends against the protocol (docs/plugin-protocol.md). It's how the C#,
    /// C++ and Python SDKs are kept in step, and how a plugin author tests without InfiniDesktop.
    /// </summary>
    public sealed class Harness
    {
        /// <summary>The two windows' ids (keys of <see cref="HarnessResult.Presents"/>).</summary>
        public const string A = "harness-window-A", B = "harness-window-B";
        private static readonly HashSet<string> PluginTypes = new HashSet<string>
        {
            Protocol.Hello, Protocol.Present, Protocol.StoreImage, Protocol.ReleaseImage, Protocol.SaveState, Protocol.RequestResize,
            Protocol.RequestFocus, Protocol.SetTitle, Protocol.SetFrameless, Protocol.RequestClose, Protocol.OpenFile, Protocol.BeginDrag,
            Protocol.MeasureText, Protocol.HitTestText, Protocol.ShowWindowLive, Protocol.SharePicture, Protocol.PictureChanged,
            Protocol.ShareTexture, Protocol.TexturePresented, Protocol.Log, Protocol.Echo, Protocol.OpenPlugin, Protocol.ToLinked,
        };
        private static readonly HashSet<string> WindowTypes = new HashSet<string>
        {
            Protocol.Present, Protocol.SaveState, Protocol.RequestResize, Protocol.RequestFocus, Protocol.SetTitle, Protocol.SetFrameless,
            Protocol.RequestClose, Protocol.BeginDrag, Protocol.ShowWindowLive, Protocol.OpenPlugin,
        };

        private readonly HarnessOptions _o;
        private readonly HarnessResult _r = new HarnessResult();
        private readonly BlockingCollection<PluginMessage> _inbox = new BlockingCollection<PluginMessage>();
        private readonly HashSet<string> _attached = new HashSet<string>();
        private readonly Dictionary<string, DateTime> _detachedAt = new Dictionary<string, DateTime>();
        private readonly HashSet<int> _images = new HashSet<int>();
        private readonly HashSet<string> _warned = new HashSet<string>();
        private readonly StringBuilder _output = new StringBuilder();
        private IMessageTransport _transport;
        private Process _process;
        private bool _helloSeen, _shuttingDown;

        private Harness(HarnessOptions o) { _o = o ?? new HarnessOptions(); }

        /// <summary>Runs the session with the plugin in <paramref name="folder"/> (or the folder of a plugin.json path).</summary>
        public static HarnessResult Run(string folder, HarnessOptions options = null) => new Harness(options).RunSession(folder);

        private HarnessResult RunSession(string folder)
        {
            if (File.Exists(folder)) folder = Path.GetDirectoryName(Path.GetFullPath(folder));
            if (!File.Exists(Path.Combine(folder ?? "", PluginManifest.FileName))) { Error($"No {PluginManifest.FileName} in {folder}"); return _r; }
            var m = PluginManifest.Load(folder);
            if (m == null) { Error($"{PluginManifest.FileName} can't be used: it needs \"id\" and \"executable\" (a file in that folder), as JSON"); return _r; }
            Say($"Plugin {m.Id} ({m.Executable}) in {m.Folder}");

            string pipeName = "InfiniDesktop.Harness." + Guid.NewGuid().ToString("N");
            System.IO.Pipes.NamedPipeServerStream server;
            try
            {
                server = PipeTransport.CreateServer(pipeName);
                var start = m.StartInfo("--pipe " + pipeName);
                start.RedirectStandardError = start.RedirectStandardOutput = true;
                _process = Process.Start(start);
                _process.OutputDataReceived += (s, e) => { if (e.Data != null) lock (_output) _output.AppendLine(e.Data); };
                _process.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (_output) _output.AppendLine(e.Data); };
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
            }
            catch (Exception ex) { Error($"Couldn't start it: {ex.Message}"); return _r; }

            try
            {
                var started = DateTime.UtcNow;
                try { _transport = PipeTransport.WaitForPlugin(server, () => !_process.HasExited && DateTime.UtcNow - started < TimeSpan.FromSeconds(15)); }
                catch (TimeoutException) { Error(_process.HasExited ? $"It ended (exit code {_process.ExitCode}) without connecting to the pipe" : "It didn't connect to the pipe within 15 s"); return _r; }
                new Thread(ReadLoop) { IsBackground = true, Name = "Harness reader" }.Start();
                Session();
            }
            catch (Exception ex) { Error("The harness failed: " + ex.Message); }
            finally
            {
                try { if (!_process.HasExited) _process.Kill(); } catch { }
                try { _process.WaitForExit(2000); } catch { }
                try { _transport?.Dispose(); } catch { }
                lock (_output) _r.Output = _output.ToString();
                if (_r.Output.Trim().Length > 0) Say("Its output (stdout/stderr):\n    " + _r.Output.TrimEnd().Replace("\n", "\n    "));
                Say(_r.Passed ? $"PASSED ({_r.Warnings.Count} warning(s))" : $"FAILED: {_r.Errors.Count} error(s), {_r.Warnings.Count} warning(s)");
            }
            return _r;
        }

        private void Session()
        {
            _sampling = true;
            new Thread(SampleSharedPictures) { IsBackground = true, Name = "Harness picture sampler" }.Start();
            try { Steps(); }
            finally { _sampling = false; }
        }

        private void Steps()
        {
            // hello
            if (!WaitFor(10, x => x.Type == Protocol.Hello)) { Error("No hello within 10 s of connecting"); return; }
            Ok($"Said hello: \"{_r.PluginName}\", protocol {Protocol.Version}");

            // Window A: attach, resize
            Send(new PluginMessage { Type = Protocol.Attach, Instance = A, Width = 320, Height = 200, Scale = 1.5 });
            Opened(A);
            if (!WaitFor(3, x => x.Type == Protocol.Present && x.Instance == A)) { Error("Window A: nothing drawn (no present) within 3 s of attach"); return; }
            Ok("Window A drawn after attach");
            Send(new PluginMessage { Type = Protocol.Resize, Instance = A, Width = 420, Height = 260, Scale = 2 });
            if (WaitFor(3, x => x.Type == Protocol.Present && x.Instance == A)) Ok("Window A drawn again after resize");
            else Warn("Window A wasn't drawn again after a resize (InfiniDesktop stretches nothing: the old picture stays as it was)");

            // Input on A
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "move", X = 40, Y = 40 });
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "move", X = 200, Y = 230 });
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "down", X = 210, Y = 230, Code = 1 });
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "up", X = 210, Y = 230, Code = 1 });
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "down", X = 60, Y = 60, Code = 1, Modifiers = Modifiers.Shift });
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "move", X = 500, Y = -20 }); // dragged outside
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "up", X = 500, Y = -20, Code = 1 });
            Send(new PluginMessage { Type = Protocol.Pointer, Instance = A, Kind = "leave" });
            Send(new PluginMessage { Type = Protocol.Wheel, Instance = A, X = 100, Y = 100, Delta = 120 });
            Send(new PluginMessage { Type = Protocol.Wheel, Instance = A, X = 100, Y = 100, Delta = -240, Modifiers = Modifiers.Ctrl });
            Send(new PluginMessage { Type = Protocol.Focus, Instance = A, Flag = true });
            Send(new PluginMessage { Type = Protocol.Key, Instance = A, Code = 0x41, Flag = true });
            Send(new PluginMessage { Type = Protocol.Char, Instance = A, Text = "aé€😀" });
            Send(new PluginMessage { Type = Protocol.Key, Instance = A, Code = 0x41, Flag = false });
            Send(new PluginMessage { Type = Protocol.Focus, Instance = A, Flag = false });
            Send(new PluginMessage { Type = Protocol.Frame, Instance = A, Flag = true });
            Send(new PluginMessage { Type = Protocol.Frame, Instance = A, Flag = false });
            Send(new PluginMessage { Type = Protocol.Visibility, Instance = A, Flag = false });
            Send(new PluginMessage { Type = Protocol.Visibility, Instance = A, Flag = true });
            Send(new PluginMessage { Type = "harnessUnknown", Instance = A, Text = "a message type from a newer InfiniDesktop" });
            Drain(1.0);
            if (!Alive("after pointer, wheel, keys, focus, frame and visibility messages")) return;
            Ok("Took pointer, wheel, key, char, focus, frame and visibility messages (and an unknown one) without failing");

            // Window B: attach with saved state, a drop
            Send(new PluginMessage { Type = Protocol.Attach, Instance = B, Width = 240, Height = 160, Scale = 1, State = "count=41" });
            Opened(B);
            if (!WaitFor(3, x => x.Type == Protocol.Present && x.Instance == B)) { Error("Window B: nothing drawn within 3 s of attach (with a saved state)"); return; }
            Ok("Window B (a second window, with a saved state) drawn");
            string dropFile = Path.Combine(Path.GetTempPath(), "harness drop é.txt");
            try { File.WriteAllText(dropFile, "dropped by the plugin harness"); } catch { }
            Send(new PluginMessage { Type = Protocol.Drop, Instance = B, X = 50, Y = 50, Paths = new List<string> { dropFile, Path.GetTempPath().TrimEnd('\\') } });
            Drain(1.0);
            if (!Alive("after a drop")) return;
            Ok("Took a drop of a file and a folder");

            if (_o.WatchSeconds > 0)
            {
                int start = Count(A);
                Say($"Watching window A for {_o.WatchSeconds:0.#} s…");
                Drain(_o.WatchSeconds);
                Say($"  it was drawn {Count(A) - start} more time(s)");
            }

            // Close both
            Send(new PluginMessage { Type = Protocol.Detach, Instance = A });
            Closed(A);
            Send(new PluginMessage { Type = Protocol.Detach, Instance = B });
            Closed(B);
            Drain(0.5);
            if (!Alive("after its windows were closed")) return;
            Ok("Both windows closed (detach)");
            CheckSharedWriting();

            // Shutdown
            _shuttingDown = true;
            Send(new PluginMessage { Type = Protocol.Shutdown });
            var sw = Stopwatch.StartNew();
            if (_process.WaitForExit(1000)) Ok($"Exited {sw.ElapsedMilliseconds} ms after shutdown (exit code {_process.ExitCode})");
            else if (_process.WaitForExit(4000)) Warn($"Took {sw.ElapsedMilliseconds} ms to exit after shutdown; InfiniDesktop ends a plugin after about 1 s");
            else Error("Didn't exit within 5 s of shutdown");
            try { File.Delete(dropFile); } catch { }
            Say($"Drawn: window A {Count(A)} time(s), window B {Count(B)} time(s); {_r.SavedStates.Count} saved state(s), {_r.Titles.Count} title(s), {_images.Count} picture(s)");
        }

        /// <summary>Open, or closed so recently that the message crossed the detach in the pipe.</summary>
        private bool IsOpen(string id)
        {
            lock (_attached)
                return _attached.Contains(id ?? "") || id != null && _detachedAt.TryGetValue(id, out var t) && DateTime.UtcNow - t < TimeSpan.FromSeconds(1);
        }

        private void Opened(string id) { lock (_attached) _attached.Add(id); }
        private void Closed(string id) { lock (_attached) { _attached.Remove(id); _detachedAt[id] = DateTime.UtcNow; } }

        private int Count(string id) { lock (_r.Presents) return _r.Presents.TryGetValue(id, out int n) ? n : 0; }

        private bool Alive(string when)
        {
            if (!_process.HasExited) return true;
            Error($"It ended {when} (exit code {_process.ExitCode})");
            return false;
        }

        // ───────────────────────── Messages ─────────────────────────

        private void Send(PluginMessage m)
        {
            if (_o.Trace) Say("  → " + Json(m));
            try { _transport.Send(m); }
            catch (Exception ex) when (!_shuttingDown) { Error($"Sending {m.Type} failed: {ex.Message} (did it close the pipe?)"); throw; }
            catch { }
        }

        private void ReadLoop()
        {
            try
            {
                PluginMessage m;
                while ((m = _transport.Receive()) != null)
                {
                    if (_o.Trace) Say("  ← " + Json(m) + (m.Payload != null ? $" + {m.Payload.Length} bytes" : ""));
                    Check(m);
                    _inbox.Add(m);
                }
            }
            catch (InvalidDataException ex) { Error("It sent a message InfiniDesktop can't read: " + ex.Message); }
            catch (System.Runtime.Serialization.SerializationException ex) { Error("It sent JSON InfiniDesktop can't read: " + ex.Message); }
            catch (Exception) { }
            _inbox.CompleteAdding();
        }

        /// <summary>Waits for a message (handling everything before it); false on timeout or if the plugin went away.</summary>
        private bool WaitFor(double seconds, Func<PluginMessage, bool> wanted)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) return false;
                try { if (!_inbox.TryTake(out var m, left)) return false; if (wanted(m)) return true; }
                catch (InvalidOperationException) { return false; } // completed: it's gone
            }
        }

        private void Drain(double seconds) => WaitFor(seconds, _ => false);

        /// <summary>Checks one message from the plugin (reader thread) and answers requests, as InfiniDesktop would.</summary>
        private void Check(PluginMessage m)
        {
            if (!_helloSeen)
            {
                if (m.Type != Protocol.Hello) Error($"The first message must be hello (got {m.Type})");
                _helloSeen = true;
            }
            if (m.Type == Protocol.Hello)
            {
                if (m.Version != Protocol.Version) Error($"hello says protocol {m.Version}; InfiniDesktop speaks {Protocol.Version} (it would close the connection)");
                if (string.IsNullOrWhiteSpace(m.Name)) Warn("hello has no Name (InfiniDesktop then uses plugin.json's)");
                _r.PluginName = m.Name;
                return;
            }
            if (!PluginTypes.Contains(m.Type)) { WarnOnce("type:" + m.Type, $"Unknown message type \"{m.Type}\" (InfiniDesktop ignores it); types are case-sensitive"); return; }
            if (WindowTypes.Contains(m.Type) && !IsOpen(m.Instance))
                WarnOnce("window:" + m.Type, $"{m.Type} for a window that isn't open (\"{m.Instance}\"): InfiniDesktop ignores it");

            switch (m.Type)
            {
                case Protocol.Present:
                    lock (_r.Presents) _r.Presents[m.Instance ?? "?"] = (_r.Presents.TryGetValue(m.Instance ?? "?", out int n) ? n : 0) + 1;
                    CheckOps(m.Ops ?? new List<DrawOp>());
                    break;
                case Protocol.StoreImage:
                    if (m.Width < 1 || m.Height < 1 || m.Width > PluginBase.MaxImageSide || m.Height > PluginBase.MaxImageSide)
                        Error($"storeImage {m.ImageId}: {m.Width}×{m.Height} (pictures are 1..{PluginBase.MaxImageSide} pixels per side)");
                    else if ((m.Payload?.LongLength ?? 0) != (long)m.Width * m.Height * 4)
                        Error($"storeImage {m.ImageId}: {m.Payload?.Length ?? 0} bytes for {m.Width}×{m.Height}; expected width·height·4 = {(long)m.Width * m.Height * 4}");
                    else if (m.Width != Math.Floor(m.Width) || m.Height != Math.Floor(m.Height)) Error($"storeImage {m.ImageId}: Width and Height must be whole numbers");
                    if (m.ImageId <= 0) Error("storeImage: ImageId must be above 0");
                    lock (_images) _images.Add(m.ImageId);
                    break;
                case Protocol.SharePicture: CheckSharedPicture(m); break;
                case Protocol.ShareTexture: lock (_images) _images.Add(m.ImageId); break; // GPU textures: not opened here
                case Protocol.PictureChanged:
                    bool known;
                    lock (_images) known = _images.Contains(m.ImageId);
                    if (!known) WarnOnce("changed:" + m.ImageId, $"pictureChanged for picture {m.ImageId}, which wasn't shared");
                    lock (_shared) if (_shared.TryGetValue(m.ImageId, out var watch)) watch.Changed = true;
                    break;
                case Protocol.ReleaseImage:
                    lock (_images) _images.Remove(m.ImageId);
                    lock (_shared) if (_shared.TryGetValue(m.ImageId, out var gone)) { _sharedDone.Add(gone); gone.Close(); _shared.Remove(m.ImageId); }
                    break;
                case Protocol.SaveState:
                    if ((m.State?.Length ?? 0) > Protocol.MaxStateChars) Error($"saveState: {m.State.Length} characters (at most {Protocol.MaxStateChars})");
                    lock (_r.SavedStates) _r.SavedStates.Add(m.State);
                    break;
                case Protocol.SetTitle:
                    if ((m.Text?.Length ?? 0) > Protocol.MaxTitleChars) Warn($"setTitle: {m.Text.Length} characters; InfiniDesktop shows the first {Protocol.MaxTitleChars}");
                    lock (_r.Titles) _r.Titles.Add(m.Text);
                    break;
                case Protocol.RequestResize:
                    if (m.Width <= 0 || m.Height <= 0) Warn($"requestResize to {m.Width}×{m.Height}");
                    double w = Math.Max(80, Math.Min(4000, m.Width)), h = Math.Max(80, Math.Min(4000, m.Height));
                    Send(new PluginMessage { Type = Protocol.Resize, Instance = m.Instance, Width = w, Height = h, Scale = 2 });
                    break;
                case Protocol.MeasureText:
                case Protocol.HitTestText:
                    if (m.RequestId == 0) Warn($"{m.Type} without a RequestId: its answer can't be matched");
                    if (m.FontSize <= 0) Warn($"{m.Type} with FontSize {m.FontSize}");
                    // A rough answer, like the host's for Segoe UI: about half the size per character, 1.33 lines high.
                    int chars = m.Text?.Length ?? 0;
                    double width = chars * m.FontSize * 0.55, height = m.FontSize * 1.33;
                    if (m.MaxWidth > 0 && width > m.MaxWidth) { height *= Math.Ceiling(width / m.MaxWidth); width = m.MaxWidth; }
                    Send(new PluginMessage { Type = Protocol.Measured, RequestId = m.RequestId, Width = width, Height = height });
                    break;
                case Protocol.Log:
                    lock (_r.Logs) _r.Logs.Add(m.Text);
                    Say("  log: " + m.Text);
                    break;
                case Protocol.Echo:
                    if (m.Flag) Send(new PluginMessage { Type = Protocol.Echoed, RequestId = m.RequestId, Flag = true, Text = "the harness doesn't do speed tests" });
                    break;
            }
        }

        private void CheckOps(List<DrawOp> ops)
        {
            if (ops.Count > 20000) WarnOnce("many", $"present with {ops.Count} ops: a lot to draw every time");
            foreach (var op in ops)
            {
                if ((int)op.Kind < 0 || (int)op.Kind > (int)DrawKind.Image) { Error($"A display-list op with Kind {(int)op.Kind} (0..6)"); continue; }
                if (op.Kind != DrawKind.Line && (op.W < 0 || op.H < 0)) WarnOnce("negative", $"A {op.Kind} op with a negative size ({op.W}×{op.H}): nothing is drawn");
                if (float.IsNaN(op.X) || float.IsNaN(op.Y) || float.IsNaN(op.W) || float.IsNaN(op.H)) Error($"A {op.Kind} op with NaN in it");
                switch (op.Kind)
                {
                    case DrawKind.Image:
                        bool known;
                        lock (_images) known = _images.Contains(op.ImageId);
                        if (!known) WarnOnce("image:" + op.ImageId, $"An Image op shows picture {op.ImageId}, which wasn't stored or shared (yet)");
                        if (op.Opacity < 0 || op.Opacity > 1) WarnOnce("opacity", $"An Image op with Opacity {op.Opacity} (0..1; 0 = opaque)");
                        break;
                    case DrawKind.Text:
                        if (op.FontSize <= 0) WarnOnce("fontsize", "A Text op without a FontSize");
                        if (string.IsNullOrEmpty(op.Text)) WarnOnce("emptytext", "A Text op without text");
                        if (op.Runs != null)
                            foreach (var run in op.Runs)
                                if (run.Start < 0 || run.Length < 0 || run.Start + run.Length > (op.Text?.Length ?? 0))
                                    WarnOnce("runs", $"A text run [{run.Start}, +{run.Length}) outside the text's {op.Text?.Length ?? 0} characters (UTF-16)");
                        goto default;
                    default:
                        if (op.Color == 0) WarnOnce("color0", $"A {op.Kind} op with Color 0: fully transparent, so invisible (colors are 0xAARRGGBB: 0xFF… is opaque)");
                        else if (op.Color >> 24 == 0) WarnOnce("alpha0", $"A {op.Kind} op with color 0x{op.Color:X8}: its alpha is 0, so it's invisible (colors are 0xAARRGGBB: 0xFF… is opaque)");
                        if ((op.Kind == DrawKind.StrokeRect || op.Kind == DrawKind.StrokeRoundRect || op.Kind == DrawKind.Line) && op.Thickness <= 0)
                            WarnOnce("thickness", $"A {op.Kind} op without a Thickness (nothing is drawn)");
                        break;
                }
            }
        }

        private void CheckSharedPicture(PluginMessage m)
        {
            lock (_images) _images.Add(m.ImageId);
            if (m.Text == null || !m.Text.StartsWith(@"Local\InfiniDesktop.Picture.", StringComparison.Ordinal))
            {
                Error($"sharePicture {m.ImageId}: the mapping's name must start with Local\\InfiniDesktop.Picture. (got \"{m.Text}\")");
                return;
            }
            try
            {
                var map = MemoryMappedFile.OpenExisting(m.Text, MemoryMappedFileRights.Read);
                var view = map.CreateViewAccessor(0, 64, MemoryMappedFileAccess.Read);
                int magic = view.ReadInt32(0), version = view.ReadInt32(4), w = view.ReadInt32(8), h = view.ReadInt32(12), stride = view.ReadInt32(16);
                if (magic != 0x50534449 || version != 1) Error($"sharePicture {m.ImageId}: header magic 0x{magic:X8} version {version} (expected 0x50534449, 1)");
                else if (w != (int)m.Width || h != (int)m.Height || stride != w * 4) Error($"sharePicture {m.ImageId}: the header says {w}×{h} stride {stride}; the message {m.Width}×{m.Height}");
                lock (_shared)
                {
                    if (_shared.TryGetValue(m.ImageId, out var old)) { _sharedDone.Add(old); old.Close(); }
                    _shared[m.ImageId] = new SharedWatch { Id = m.ImageId, Map = map, View = view };
                }
            }
            catch (Exception ex) { Error($"sharePicture {m.ImageId}: can't open the mapping {m.Text}: {ex.Message}"); }
        }

        /// <summary>
        /// A shared picture, watched while the session runs: how often it's caught being written (the sequence number odd).
        /// InfiniDesktop doesn't copy a picture while it's being written, so one written into most of the time (drawn
        /// straight into the shared memory, slowly) hardly ever updates on the canvas.
        /// </summary>
        private sealed class SharedWatch
        {
            public int Id, Samples, Writing;
            public bool Changed;
            public MemoryMappedFile Map;
            public MemoryMappedViewAccessor View;
            public void Close() { try { View.Dispose(); Map.Dispose(); } catch { } View = null; }
        }

        private readonly Dictionary<int, SharedWatch> _shared = new Dictionary<int, SharedWatch>();
        private readonly List<SharedWatch> _sharedDone = new List<SharedWatch>();
        private volatile bool _sampling;

        private void SampleSharedPictures()
        {
            while (_sampling)
            {
                lock (_shared)
                    foreach (var s in _shared.Values)
                        if (s.Changed && s.View != null)
                        {
                            try { if ((s.View.ReadInt64(24) & 1) != 0) s.Writing++; s.Samples++; } catch { }
                        }
                Thread.Sleep(3);
            }
        }

        private void CheckSharedWriting()
        {
            _sampling = false;
            lock (_shared)
            {
                foreach (var s in _sharedDone.Concat(_shared.Values).Where(s => s.Samples >= 40 && s.Writing * 2 > s.Samples))
                    WarnOnce("writing:" + s.Id, $"Shared picture {s.Id} was being written {100 * s.Writing / s.Samples}% of the time: InfiniDesktop shows a " +
                        "shared picture only between writes, so it will hardly update. Draw each frame into your own buffer, then copy it in " +
                        "(C++: SharedPicture::Write; C#: SharedPicture.Write).");
                foreach (var s in _shared.Values) s.Close();
                _shared.Clear();
            }
        }

        private static string Json(PluginMessage m)
        {
            var frame = Framing.Encode(new PluginMessage
            {
                Type = m.Type, Instance = m.Instance, Version = m.Version, Name = m.Name, X = m.X, Y = m.Y, Width = m.Width, Height = m.Height,
                Scale = m.Scale, Kind = m.Kind, Text = m.Text, Ops = m.Ops, State = m.State, Paths = m.Paths, Path = m.Path, Code = m.Code,
                Delta = m.Delta, Modifiers = m.Modifiers, Flag = m.Flag, ImageId = m.ImageId, RequestId = m.RequestId, FontSize = m.FontSize,
                Bold = m.Bold, MaxWidth = m.MaxWidth, Size = m.Size, Runs = m.Runs, Italic = m.Italic, Mono = m.Mono, Index = m.Index,
            });
            string json = Encoding.UTF8.GetString(frame, 8, BitConverter.ToInt32(frame, 0));
            return json.Length > 400 ? json.Substring(0, 400) + "…" : json;
        }

        // ───────────────────────── The report ─────────────────────────

        private void Say(string line) { lock (_r) _o.Out?.WriteLine(line); }
        private void Ok(string line) => Say("  OK       " + line);
        private void Error(string line) { lock (_r.Errors) _r.Errors.Add(line); Say("  ERROR    " + line); }
        private void Warn(string line) { lock (_r.Warnings) _r.Warnings.Add(line); Say("  WARNING  " + line); }
        private void WarnOnce(string key, string line) { lock (_warned) if (!_warned.Add(key)) return; Warn(line); }
    }
}
