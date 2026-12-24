using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace InfiniDesktop.PluginSdk
{
    /// <summary>One instance of a plugin on some desktop, as seen from the plugin process.</summary>
    public sealed class PluginInstance
    {
        private readonly PluginBase _owner;
        internal PluginInstance(PluginBase owner, string id) { _owner = owner; Id = id; }

        public string Id { get; }
        /// <summary>Size in DIPs (A3).</summary>
        public double Width { get; internal set; }
        public double Height { get; internal set; }
        /// <summary>Device pixels per DIP: supply images at Width·Scale pixels for full sharpness.</summary>
        public double Scale { get; internal set; } = 1;
        /// <summary>The state string last saved with <see cref="SaveState"/> (restored on attach), or null.</summary>
        public string State { get; internal set; }
        public bool Visible { get; internal set; } = true;
        public bool Focused { get; internal set; }
        /// <summary>Phase 39: the user made this window frameless (nothing drawn around it); draw only the content then.</summary>
        public bool Frameless { get; internal set; }
        /// <summary>For the plugin's own per-instance data.</summary>
        public object Tag;

        /// <summary>Replaces what the host draws for this instance. Send only when the picture changes (design doc §1.3).</summary>
        public void Present(List<DrawOp> ops) =>
            _owner.Send(new PluginMessage { Type = Protocol.Present, Instance = Id, Ops = ops, Sent = Stopwatch.GetTimestamp() });

        /// <summary>Saved in the owning desktop's layout file and handed back in <see cref="PluginBase.OnAttach"/> (D3).</summary>
        public void SaveState(string state)
        {
            if (state != null && state.Length > Protocol.MaxStateChars) throw new ArgumentException($"State is limited to {Protocol.MaxStateChars} characters");
            State = state;
            _owner.Send(new PluginMessage { Type = Protocol.SaveState, Instance = Id, State = state });
        }

        public void RequestResize(double width, double height) =>
            _owner.Send(new PluginMessage { Type = Protocol.RequestResize, Instance = Id, Width = width, Height = height });

        public void RequestFocus() => _owner.Send(new PluginMessage { Type = Protocol.RequestFocus, Instance = Id });

        /// <summary>Phase 39: makes this window frameless (true) or gives it its frame back (e.g. from another of your instances' menus).</summary>
        public void SetFrameless(bool frameless) => _owner.Send(new PluginMessage { Type = Protocol.SetFrameless, Instance = Id, Flag = frameless });

        /// <summary>Phase 39: closes this window, as its ✕ would (it's in the closed-recently list, to open again).</summary>
        public void Close() => _owner.Send(new PluginMessage { Type = Protocol.RequestClose, Instance = Id });

        /// <summary>
        /// Phase 36 (#85): a short text about what this instance shows now (a file name, "page 3 of 12"), shown after the
        /// plugin's name in its window's title bar and in InfiniDesktop's window lists. Null or empty clears it.
        /// </summary>
        public void SetTitle(string title) =>
            _owner.Send(new PluginMessage { Type = Protocol.SetTitle, Instance = Id, Text = title ?? "" });

        /// <summary>Phase 23 (#12): a live picture of one of this computer's windows, beside the instance (only right after a press).</summary>
        public void ShowWindowLive(IntPtr hwnd) =>
            _owner.Send(new PluginMessage { Type = Protocol.ShowWindowLive, Instance = Id, Text = hwnd.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) });

        /// <summary>
        /// Opens another plugin (installed on the InfiniDesktop computer) next to this instance, with <paramref name="state"/>
        /// as its saved state. Only right after the user pressed on this instance. <paramref name="link"/>: an id of your
        /// choosing to send it updates later with <see cref="PluginBase.SendToLinked"/>. In the state, "{address}" and
        /// "{computer}" become this plugin's computer.
        /// </summary>
        public void OpenPlugin(string pluginId, string state, string link = null) =>
            _owner.Send(new PluginMessage { Type = Protocol.OpenPlugin, Instance = Id, Name = pluginId, State = state, Text = link });

        /// <summary>Starts dragging files out of the instance (call while handling a pointer down/move). D4 drag-and-drop.</summary>
        public void BeginDrag(IEnumerable<string> paths) =>
            _owner.Send(new PluginMessage { Type = Protocol.BeginDrag, Instance = Id, Paths = new List<string>(paths) });
    }

    public struct PointerArgs
    {
        /// <summary>down | move | up | leave</summary>
        public string Kind;
        public double X, Y;    // instance DIPs
        public int Button;     // down/up: 1 left, 2 right (only with "rightClick" in plugin.json); 0 on move/leave
        public Modifiers Modifiers;
    }

    /// <summary>
    /// Base class for a plugin process (decision B4). The host starts the plugin with <c>--pipe &lt;name&gt;</c>;
    /// <see cref="Run"/> connects, says hello, and calls the virtual methods.
    ///
    /// Threading: all virtual methods run on one dedicated thread, in order, so a plugin needs no locking of its own state.
    /// Messages are read on a separate thread, so <see cref="MeasureText"/> (which waits for the host's reply) may be called
    /// from inside a handler. Timers or other threads that touch instance state should use <see cref="Post"/>.
    /// </summary>
    public abstract class PluginBase
    {
        private IMessageTransport _transport;
        private readonly BlockingCollection<Action> _work = new BlockingCollection<Action>();
        private readonly Dictionary<string, PluginInstance> _instances = new Dictionary<string, PluginInstance>();
        private readonly ConcurrentDictionary<int, TaskCompletionSourceLite> _pendingMeasures = new ConcurrentDictionary<int, TaskCompletionSourceLite>();
        private int _nextRequest, _nextImage;

        public abstract string Name { get; }

        /// <summary>The instances currently attached (handler thread only).</summary>
        public IReadOnlyCollection<PluginInstance> Instances => _instances.Values;

        protected virtual void OnAttach(PluginInstance instance) { }
        protected virtual void OnDetach(PluginInstance instance) { }
        protected virtual void OnResize(PluginInstance instance) { }
        protected virtual void OnVisibility(PluginInstance instance) { }
        protected virtual void OnPointer(PluginInstance instance, PointerArgs e) { }
        protected virtual void OnWheel(PluginInstance instance, double x, double y, int delta, Modifiers modifiers) { }
        protected virtual void OnKey(PluginInstance instance, int virtualKey, bool down, Modifiers modifiers) { }
        protected virtual void OnChar(PluginInstance instance, string text) { }
        protected virtual void OnFocus(PluginInstance instance) { }
        /// <summary>Phase 39: <see cref="PluginInstance.Frameless"/> changed (also sent right after attach when it's on).</summary>
        protected virtual void OnFrame(PluginInstance instance) { }
        protected virtual void OnDrop(PluginInstance instance, IReadOnlyList<string> paths, double x, double y, Modifiers modifiers) { }
        /// <summary>A message from the plugin that opened this instance with a link (<see cref="SendToLinked"/>).</summary>
        protected virtual void OnLinked(PluginInstance instance, string data) { }

        /// <summary>Sends <paramref name="data"/> to the instances opened with <paramref name="link"/> (<see cref="PluginInstance.OpenPlugin"/>).</summary>
        public void SendToLinked(string link, string data)
        {
            if (data != null && data.Length > Protocol.MaxStateChars) throw new ArgumentException($"Linked messages are limited to {Protocol.MaxStateChars} characters");
            Send(new PluginMessage { Type = Protocol.ToLinked, Text = link, State = data });
        }

        /// <summary>Runs <paramref name="action"/> on the handler thread (e.g. from a timer).</summary>
        public void Post(Action action)
        {
            try { _work.TryAdd(action); }
            catch (InvalidOperationException) { } // shutting down: nothing runs any more anyway
        }

        /// <summary>Uploads an image (premultiplied BGRA, stride 4·width) and returns its id for <see cref="DrawOp.Picture"/>.</summary>
        public int StoreImage(int width, int height, byte[] bgra)
        {
            if (width < 1 || height < 1 || width > MaxImageSide || height > MaxImageSide)
                throw new ArgumentException($"Images are 1..{MaxImageSide} pixels per side (got {width}×{height})");
            if (bgra == null || bgra.LongLength != (long)width * height * 4) throw new ArgumentException("Expected width·height·4 bytes of BGRA");
            int id = Interlocked.Increment(ref _nextImage);
            Send(new PluginMessage { Type = Protocol.StoreImage, ImageId = id, Width = width, Height = height, Payload = bgra });
            return id;
        }

        /// <summary>
        /// Replaces the pixels of an image stored before (same id, so display lists using it show the new picture). For
        /// pictures that change in place, e.g. tiles of a remote screen.
        /// </summary>
        public void ReplaceImage(int id, int width, int height, byte[] bgra)
        {
            if (width < 1 || height < 1 || width > MaxImageSide || height > MaxImageSide)
                throw new ArgumentException($"Images are 1..{MaxImageSide} pixels per side (got {width}×{height})");
            if (bgra == null || bgra.LongLength != (long)width * height * 4) throw new ArgumentException("Expected width·height·4 bytes of BGRA");
            Send(new PluginMessage { Type = Protocol.StoreImage, ImageId = id, Width = width, Height = height, Payload = bgra });
        }

        /// <summary>The host's limit per image side (larger images are refused).</summary>
        public const int MaxImageSide = 16384;

        public void ReleaseImage(int id) => Send(new PluginMessage { Type = Protocol.ReleaseImage, ImageId = id });

        /// <summary>Asks the host to open a file as if it was double-clicked.</summary>
        public void OpenFile(string path) => Send(new PluginMessage { Type = Protocol.OpenFile, Path = path });

        public void Log(string text) => Send(new PluginMessage { Type = Protocol.Log, Text = text });

        /// <summary>
        /// Size of <paramref name="text"/> as the host will draw it (A4), in DIPs. <paramref name="maxWidth"/> 0 = one line.
        /// Waits up to 2 s for the host; returns (0, 0) if it doesn't answer.
        /// </summary>
        public (double width, double height) MeasureText(string text, double fontSize, bool bold = false, double maxWidth = 0)
        {
            var p = Ask(new PluginMessage { Type = Protocol.MeasureText, Text = text, FontSize = fontSize, Bold = bold, MaxWidth = maxWidth });
            return p == null ? (0, 0) : (p.Width, p.Height);
        }

        /// <summary>Phase 22: size of styled text (as <see cref="DrawOp.RichText"/> draws it, wrapped at <paramref name="maxWidth"/>).</summary>
        public (double width, double height) MeasureText(string text, IList<TextRun> runs, double fontSize, double maxWidth, bool bold = false, bool italic = false, bool mono = false)
        {
            var p = Ask(new PluginMessage { Type = Protocol.MeasureText, Text = text, Runs = runs == null || runs.Count == 0 ? null : new List<TextRun>(runs), FontSize = fontSize, MaxWidth = maxWidth, Bold = bold, Italic = italic, Mono = mono });
            return p == null ? (0, 0) : (p.Width, p.Height);
        }

        /// <summary>Phase 22: which character of the styled text (laid out as drawn, wrapped at <paramref name="maxWidth"/>)
        /// is at (x, y), relative to the text's top-left; −1 if none (or the host doesn't answer).</summary>
        public int HitTestText(string text, IList<TextRun> runs, double fontSize, double maxWidth, double x, double y, bool bold = false, bool italic = false, bool mono = false)
        {
            var p = Ask(new PluginMessage { Type = Protocol.HitTestText, Text = text, Runs = runs == null || runs.Count == 0 ? null : new List<TextRun>(runs), FontSize = fontSize, MaxWidth = maxWidth, Bold = bold, Italic = italic, Mono = mono, X = x, Y = y });
            return p?.Index ?? -1;
        }

        /// <summary>Sends a request and waits up to 2 s for the host's <see cref="Protocol.Measured"/> answer (null if none).</summary>
        private TaskCompletionSourceLite Ask(PluginMessage m)
        {
            int id = Interlocked.Increment(ref _nextRequest);
            var pending = new TaskCompletionSourceLite();
            _pendingMeasures[id] = pending;
            m.RequestId = id;
            Send(m);
            bool answered = pending.Done.Wait(2000);
            _pendingMeasures.TryRemove(id, out _);
            return answered ? pending : null;
        }

        // ───────────────────────── Link speed tests (echo) ─────────────────────────

        private sealed class EchoWait
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim();
            public long Received;
            public string Refused;
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, EchoWait> _pendingEchoes = new System.Collections.Concurrent.ConcurrentDictionary<int, EchoWait>();

        /// <summary>
        /// One echo exchange with the host: sends <paramref name="upBytes"/> (in chunks), asks for <paramref name="downBytes"/>
        /// back, and returns the seconds from the first byte sent to the last byte received, or null if the host refused
        /// (over its allowance), the link broke, or it took longer than <paramref name="timeoutSeconds"/>. Blocks: call it
        /// from your own thread, not a handler (handlers would wait on themselves).
        /// </summary>
        public double? Echo(long upBytes, long downBytes, double timeoutSeconds = 60)
        {
            if (upBytes < 0 || downBytes < 0 || downBytes > Protocol.MaxEchoSize || upBytes > Protocol.MaxEchoSize) throw new ArgumentOutOfRangeException();
            int id = Interlocked.Increment(ref _nextRequest);
            var wait = new EchoWait();
            _pendingEchoes[id] = wait;
            try
            {
                var started = Stopwatch.GetTimestamp();
                var chunk = new byte[(int)Math.Min(Protocol.MaxEchoChunk, Math.Max(upBytes, 0))];
                long left = upBytes;
                do
                {
                    int n = (int)Math.Min(chunk.Length, left);
                    left -= n;
                    Send(new PluginMessage { Type = Protocol.Echo, RequestId = id, Size = downBytes, Flag = left == 0, Payload = n == 0 ? null : n == chunk.Length ? chunk : SubArray(chunk, n) });
                } while (left > 0);
                if (!wait.Done.Wait(TimeSpan.FromSeconds(timeoutSeconds)) || wait.Refused != null) return null;
                return (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency;
            }
            finally { _pendingEchoes.TryRemove(id, out _); }
        }

        /// <summary>Why the host refused the last refused echo (null if none was).</summary>
        public string LastEchoRefusal { get; private set; }

        private static byte[] SubArray(byte[] a, int n) { var b = new byte[n]; Array.Copy(a, b, n); return b; }

        internal void Send(PluginMessage message)
        {
            try { _transport?.Send(message); }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                Exit(); // the host is gone
            }
            // Anything else (e.g. a message over the size limit) is the plugin's mistake: it surfaces to the caller instead
            // of silently ending the plugin.
        }

        /// <summary>Connects to the host and runs until it says shutdown or disconnects. Returns the process exit code.</summary>
        public int Run(string[] args)
        {
            try { _transport = ConnectFromArgs(args); }
            catch (Exception ex) { Console.Error.WriteLine("Couldn't connect to InfiniDesktop: " + ex.Message); return 2; }
            if (_transport == null) { Console.Error.WriteLine("Usage: --pipe <name> (started by InfiniDesktop)"); return 2; }

            using (_transport)
            {
                Send(new PluginMessage { Type = Protocol.Hello, Version = Protocol.Version, Name = Name });
                new Thread(ReadLoop) { IsBackground = true, Name = "Plugin reader" }.Start();
                foreach (var action in _work.GetConsumingEnumerable())
                {
                    try { action(); }
                    catch (Exception ex) { Log($"{Name}: handler failed: {ex}"); }
                }
            }
            return 0;
        }

        /// <summary>Ends <see cref="Run"/>.</summary>
        protected void Exit() => _work.CompleteAdding();

        internal static IMessageTransport ConnectFromArgs(string[] args)
        {
            int pipe = Array.IndexOf(args, "--pipe");
            if (pipe >= 0 && pipe + 1 < args.Length) return PipeTransport.Connect(args[pipe + 1]);
            return null;
        }

        private void ReadLoop()
        {
            try
            {
                PluginMessage m;
                while ((m = _transport.Receive()) != null)
                {
                    if (m.Type == Protocol.Measured)
                    {
                        if (_pendingMeasures.TryGetValue(m.RequestId, out var p)) { p.Width = m.Width; p.Height = m.Height; p.Index = m.Index; p.Done.Set(); }
                        continue;
                    }
                    if (m.Type == Protocol.Echoed)
                    {
                        if (_pendingEchoes.TryGetValue(m.RequestId, out var e))
                        {
                            e.Received += m.Payload?.LongLength ?? 0;
                            if (m.Text != null) { e.Refused = m.Text; LastEchoRefusal = m.Text; }
                            if (m.Flag) e.Done.Set();
                        }
                        continue;
                    }
                    if (m.Type == Protocol.Shutdown) break;
                    var message = m;
                    Post(() => Dispatch(message));
                }
            }
            catch (Exception) { }
            Exit(); // host gone or shutting down: don't linger as an orphan
        }

        private void Dispatch(PluginMessage m)
        {
            PluginInstance inst = null;
            if (m.Instance != null && !_instances.TryGetValue(m.Instance, out inst) && m.Type != Protocol.Attach) return;
            switch (m.Type)
            {
                case Protocol.Attach:
                    inst = inst ?? new PluginInstance(this, m.Instance);
                    inst.Width = m.Width; inst.Height = m.Height; inst.Scale = m.Scale > 0 ? m.Scale : 1; inst.State = m.State;
                    _instances[m.Instance] = inst;
                    OnAttach(inst);
                    break;
                case Protocol.Detach:
                    _instances.Remove(m.Instance);
                    OnDetach(inst);
                    break;
                case Protocol.Resize:
                    inst.Width = m.Width; inst.Height = m.Height; if (m.Scale > 0) inst.Scale = m.Scale;
                    OnResize(inst);
                    break;
                case Protocol.Visibility: inst.Visible = m.Flag; OnVisibility(inst); break;
                case Protocol.Pointer: OnPointer(inst, new PointerArgs { Kind = m.Kind, X = m.X, Y = m.Y, Button = m.Code, Modifiers = m.Modifiers }); break;
                case Protocol.Wheel: OnWheel(inst, m.X, m.Y, m.Delta, m.Modifiers); break;
                case Protocol.Key: OnKey(inst, m.Code, m.Flag, m.Modifiers); break;
                case Protocol.Char: OnChar(inst, m.Text); break;
                case Protocol.Focus: inst.Focused = m.Flag; OnFocus(inst); break;
                case Protocol.Frame: inst.Frameless = m.Flag; OnFrame(inst); break; // Phase 39
                case Protocol.Drop: OnDrop(inst, (IReadOnlyList<string>)m.Paths ?? new string[0], m.X, m.Y, m.Modifiers); break;
                case Protocol.Linked: OnLinked(inst, m.State); break;
                case Protocol.TextureLost: OnTextureLost(m.ImageId); break; // Phase 25
            }
        }

        // ───────────────────────── Phase 25 (#54): shared pictures and GPU textures ─────────────────────────

        /// <summary>
        /// True when this plugin runs on the computer InfiniDesktop shows it on (not through InfiniDesktop Agent on another
        /// one). Shared pictures are read directly and GPU textures work only then.
        /// </summary>
        public static bool IsLocal => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INFINIDESKTOP_LINK"));

        /// <summary>
        /// A picture InfiniDesktop reads straight from this plugin's memory (see <see cref="SharedPicture"/>); on another
        /// computer it's sent through the connection instead, with the same calls.
        /// </summary>
        public SharedPicture CreateSharedPicture(int width, int height)
        {
            if (width < 1 || height < 1 || width > MaxImageSide || height > MaxImageSide)
                throw new ArgumentException($"Pictures are 1..{MaxImageSide} pixels per side (got {width}×{height})");
            return new SharedPicture(this, Interlocked.Increment(ref _nextImage), width, height, IsLocal);
        }

        /// <summary>
        /// Shares two Direct3D 11 textures the plugin renders into (B8G8R8A8, premultiplied, made with
        /// D3D11_RESOURCE_MISC_SHARED; <paramref name="handle0"/>/<paramref name="handle1"/> from IDXGIResource.GetSharedHandle).
        /// Returns the id to draw with <c>DrawOp.Picture</c>; after rendering into one (and flushing), call
        /// <see cref="PresentTexture"/>. This computer only: on another one it throws (use pictures there).
        /// If InfiniDesktop loses them (a graphics reset), <see cref="OnTextureLost"/> asks for new ones.
        /// </summary>
        public int ShareTexture(int width, int height, IntPtr handle0, IntPtr handle1)
        {
            if (!IsLocal) throw new InvalidOperationException("GPU textures work only on InfiniDesktop's own computer.");
            int id = Interlocked.Increment(ref _nextImage);
            Send(new PluginMessage { Type = Protocol.ShareTexture, ImageId = id, Width = width, Height = height, Text = handle0.ToInt64() + ";" + handle1.ToInt64() });
            return id;
        }

        /// <summary>Texture <paramref name="index"/> (0 or 1) of <paramref name="id"/> now holds the newest frame.</summary>
        public void PresentTexture(int id, int index) => Send(new PluginMessage { Type = Protocol.TexturePresented, ImageId = id, Index = index });

        /// <summary>InfiniDesktop can't show texture <paramref name="id"/> any more: share new textures (a new id).</summary>
        protected virtual void OnTextureLost(int id) { }

        internal void SendMessage(PluginMessage m) => Send(m);

        /// <summary>A stored image under an id already taken (a shared picture's fallback).</summary>
        internal void StoreImageWithId(int id, int width, int height, byte[] bgra) =>
            Send(new PluginMessage { Type = Protocol.StoreImage, ImageId = id, Width = width, Height = height, Payload = bgra });

        private sealed class TaskCompletionSourceLite
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim();
            public double Width, Height;
            public int Index;
        }
    }
}
