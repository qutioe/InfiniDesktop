using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using InfiniDesktop.PluginSdk;

namespace VncViewer
{
    /// <summary>
    /// VNC viewer plugin (backlog #42/#43, Phase 15, docs/phase15-computers-decisions.md): a remote screen, or one window
    /// of it (opened from the window list), in a canvas frame. Fit to the frame or 1:1; mouse and keys go to the remote
    /// computer through its VNC server (UltraVNC, for example).
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args) => new VncPlugin().Run(args);
    }

    /// <summary>What an instance saves with its desktop.</summary>
    [DataContract]
    internal sealed class ViewState
    {
        [DataMember(Order = 0, EmitDefaultValue = false)] public string Host;
        [DataMember(Order = 1, EmitDefaultValue = false)] public int Port;
        [DataMember(Order = 2, EmitDefaultValue = false)] public string Computer;
        /// <summary>One window: its rectangle in the remote computer's screen coordinates (x, y, w, h).</summary>
        [DataMember(Order = 3, EmitDefaultValue = false)] public int[] Crop;
        /// <summary>The remote computer's whole desktop (x, y, w, h), to place <see cref="Crop"/> when VNC shows all its monitors.</summary>
        [DataMember(Order = 4, EmitDefaultValue = false)] public int[] Virtual;
        [DataMember(Order = 5, EmitDefaultValue = false)] public string Title;
        /// <summary>1:1 pixels instead of fit to the frame.</summary>
        [DataMember(Order = 6, EmitDefaultValue = false)] public bool Actual;
        [DataMember(Order = 7, EmitDefaultValue = false)] public bool Sized;
        /// <summary>The window was closed over there.</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public bool Gone;

        public static ViewState Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new ViewState();
            try
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    return (ViewState)new DataContractJsonSerializer(typeof(ViewState)).ReadObject(ms) ?? new ViewState();
            }
            catch (Exception) { return new ViewState(); }
        }

        public string ToJson()
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(ViewState)).WriteObject(ms, this);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }

    internal sealed class VncPlugin : PluginBase
    {
        public override string Name => "VNC viewer";

        private const float Header = 22;
        /// <summary>Space around the picture, so the frame's own edges and corner (to resize it) aren't on top of the remote screen.</summary>
        private const float Margin = 8;
        private const int Tile = 256;
        private const uint Back = 0xFF101318, HeaderBack = 0xE0181C24, Text = 0xFFE6E9EF, Dim = 0xFF8C96A8, Accent = 0xFF73A6FF;

        private sealed class Session
        {
            public PluginInstance Inst;
            public ViewState State;
            public RfbClient Client;
            public bool Connecting, WrongPassword;
            public int Attempt;                   // the newest try; an older one's result is dropped
            public int WheelRest;                 // less than a notch so far (touchpads, fine wheels)
            public string Status;                 // null while connected and showing the screen
            public int[] Region;                  // the part of the VNC screen shown (x, y, w, h)
            public readonly Dictionary<(int, int), int> Tiles = new Dictionary<(int, int), int>(); // from another computer: tiles through the connection
            public SharedPicture Screen;          // Phase 25: on this computer, the whole region in shared memory
            public readonly HashSet<(int, int)> Dirty = new HashSet<(int, int)>();
            public readonly object DirtyLock = new object();
            public bool RenderPending;
            public double PanX, PanY;             // 1:1: the region's pixel at the content's top-left
            public int Buttons;
            public double PointerX = -1, PointerY = -1;
            public Timer EdgeTimer;
            public Timer RenderTimer; // kept here: a timer nothing refers to can be collected before it fires
            public readonly HashSet<uint> HeldKeys = new HashSet<uint>();
            public string SentTitle; // Phase 36: the title last given to InfiniDesktop
        }

        private static Session S(PluginInstance i) => i?.Tag as Session;

        protected override void OnAttach(PluginInstance inst)
        {
            var s = new Session { Inst = inst, State = ViewState.Parse(inst.State) };
            inst.Tag = s;
            if (string.IsNullOrEmpty(s.State.Host)) s.Status = "Click to choose the computer to connect to";
            else Connect(s);
            Render(s);
        }

        protected override void OnDetach(PluginInstance inst)
        {
            var s = S(inst);
            if (s == null) return;
            s.EdgeTimer?.Dispose();
            s.RenderTimer?.Dispose();
            s.Client?.Dispose();
            s.Client = null;
            foreach (int id in s.Tiles.Values) ReleaseImage(id);
            s.Screen?.Dispose(); s.Screen = null;
            s.Tiles.Clear();
        }

        protected override void OnResize(PluginInstance inst) { if (S(inst) is Session s) { ClampPan(s); Render(s); } }

        protected override void OnVisibility(PluginInstance inst)
        {
            var s = S(inst);
            if (s?.Client == null) return;
            if (inst.Visible) s.Client.Resume(); else s.Client.Paused = true; // no updates for a frame that isn't shown
        }

        // ───────────────────────── Connecting ─────────────────────────

        private string Target(Session s) => s.State.Computer != null && s.State.Computer != s.State.Host ? $"{s.State.Computer} ({s.State.Host})" : s.State.Host;

        private void Connect(Session s)
        {
            if (s.Connecting || s.Client != null || string.IsNullOrEmpty(s.State.Host)) return;
            s.Connecting = true;
            int attempt = ++s.Attempt;
            s.Status = $"Connecting to {Target(s)}…";
            string host = s.State.Host, target = Target(s);
            int port = s.State.Port > 0 ? s.State.Port : 5900;
            bool wasWrong = s.WrongPassword;
            var t = new Thread(() =>
            {
                RfbClient client = null;
                try
                {
                    client = RfbClient.Connect(host, port, 8000);
                    string password = PasswordStore.Load(host, port);
                    bool stored = password != null, remember = false;
                    client.Handshake(() =>
                    {
                        if (password == null)
                        {
                            var answer = Prompts.AskPassword(target, wasWrong);
                            if (answer == null) return null;
                            (password, remember) = answer.Value;
                        }
                        return password;
                    });
                    if (!stored && remember && password != null) PasswordStore.Save(host, port, password);
                    var ok = client;
                    Post(() => Connected(s, ok, attempt));
                }
                catch (Exception ex)
                {
                    client?.Dispose();
                    var rfb = ex as RfbException;
                    if (rfb?.AuthFailed == true) PasswordStore.Forget(host, port);
                    string why = rfb?.AuthFailed == true ? "Wrong password: click to try again"
                               : rfb?.NeedsPassword == true ? "A password is needed: click to enter it"
                               : $"Couldn't connect to {target}: {ex.Message} Click to try again.";
                    Post(() => { if (attempt == s.Attempt) Failed(s, why, rfb?.AuthFailed == true); });
                }
            }) { IsBackground = true, Name = "VNC connect" };
            t.SetApartmentState(ApartmentState.STA); // the password dialog runs here
            t.Start();
        }

        private void Connected(Session s, RfbClient client, int attempt)
        {
            if (attempt != s.Attempt) { client.Dispose(); return; } // another computer was chosen meanwhile
            s.Connecting = false;
            s.WrongPassword = false;
            if (!Instances.Contains(s.Inst)) { client.Dispose(); return; } // closed meanwhile
            s.Client = client;
            s.Status = null;
            Log($"Connected to {Target(s)} ({client.Width}×{client.Height}, \"{client.Name}\")");
            client.Updated += (x, y, w, h) => MarkDirty(s, x, y, w, h);
            client.Resized += () => Post(() => { ResetRegion(s); Render(s); });
            client.Closed += why => Post(() => Disconnected(s, client, why));
            ResetRegion(s);
            client.Paused = !s.Inst.Visible;
            new Thread(client.Run) { IsBackground = true, Name = "VNC reader" }.Start();
            if (s.State.Crop != null && !s.State.Sized) SizeToWindow(s);
            Render(s);
        }

        private void Failed(Session s, string why, bool wrongPassword)
        {
            s.Connecting = false;
            s.WrongPassword = wrongPassword;
            s.Status = why;
            Render(s);
        }

        private void Disconnected(Session s, RfbClient client, string why)
        {
            if (s.Client != client) return;
            client.Dispose();
            s.Client = null;
            s.Status = $"{why}. Click to reconnect.";
            Render(s);
        }

        private void ChooseComputer(Session s)
        {
            var current = string.IsNullOrEmpty(s.State.Host) ? "" : s.State.Host + (s.State.Port > 0 && s.State.Port != 5900 ? ":" + s.State.Port : "");
            new Thread(() =>
            {
                var chosen = Prompts.AskComputer(current);
                if (chosen == null) return;
                Post(() =>
                {
                    s.Client?.Dispose();
                    s.Client = null;
                    s.Attempt++; s.Connecting = false; s.WrongPassword = false; // a try under way is for the old computer
                    s.State.Host = chosen.Value.host;
                    s.State.Port = chosen.Value.port;
                    s.State.Computer = null;
                    s.Inst.SaveState(s.State.ToJson());
                    Connect(s);
                    Render(s);
                });
            }) { IsBackground = true }.Start();
        }

        // ───────────────────────── The picture ─────────────────────────

        /// <summary>The part of the VNC screen shown: the window's rectangle, or all of it.</summary>
        private static int[] RegionFor(ViewState st, RfbClient c)
        {
            if (c == null) return null;
            if (st.Crop == null || st.Crop.Length != 4) return new[] { 0, 0, c.Width, c.Height };
            int x = st.Crop[0], y = st.Crop[1];
            // VNC shows all the monitors (its screen is the whole desktop): window coordinates are from the desktop's corner.
            if (st.Virtual != null && st.Virtual.Length == 4 && c.Width == st.Virtual[2] && c.Height == st.Virtual[3]) { x -= st.Virtual[0]; y -= st.Virtual[1]; }
            int x0 = Math.Max(0, Math.Min(c.Width - 1, x)), y0 = Math.Max(0, Math.Min(c.Height - 1, y));
            int x1 = Math.Max(x0 + 1, Math.Min(c.Width, x + st.Crop[2])), y1 = Math.Max(y0 + 1, Math.Min(c.Height, y + st.Crop[3]));
            return new[] { x0, y0, x1 - x0, y1 - y0 };
        }

        private void ResetRegion(Session s)
        {
            s.Region = RegionFor(s.State, s.Client);
            foreach (int id in s.Tiles.Values) ReleaseImage(id);
            s.Screen?.Dispose(); s.Screen = null;
            s.Tiles.Clear();
            lock (s.DirtyLock) s.Dirty.Clear();
            if (s.Client != null)
            {
                s.Client.Region = s.Region;
                if (!s.Client.Paused) s.Client.RequestUpdate(false);
            }
            ClampPan(s);
        }

        /// <summary>Reader thread: those screen pixels changed. The tiles they touch are redrawn soon (at most ~30 times a second).</summary>
        private void MarkDirty(Session s, int x, int y, int w, int h)
        {
            var r = s.Region;
            if (r == null) return;
            int ax = Math.Max(x, r[0]), ay = Math.Max(y, r[1]), bx = Math.Min(x + w, r[0] + r[2]), by = Math.Min(y + h, r[1] + r[3]);
            if (ax >= bx || ay >= by) return;
            bool schedule;
            lock (s.DirtyLock)
            {
                for (int j = (ay - r[1]) / Tile; j <= (by - 1 - r[1]) / Tile; j++)
                    for (int i = (ax - r[0]) / Tile; i <= (bx - 1 - r[0]) / Tile; i++) s.Dirty.Add((i, j));
                schedule = !s.RenderPending;
                s.RenderPending = true;
            }
            if (schedule)
            {
                if (s.RenderTimer == null) s.RenderTimer = new Timer(_ => Post(() => { lock (s.DirtyLock) s.RenderPending = false; Render(s); }), null, Timeout.Infinite, Timeout.Infinite);
                s.RenderTimer.Change(33, Timeout.Infinite);
            }
        }

        private (double scale, double ox, double oy, double cw, double ch) Layout(Session s)
        {
            double cw = Math.Max(1, s.Inst.Width - 2 * Margin), ch = Math.Max(1, s.Inst.Height - Header - Margin);
            var r = s.Region;
            if (r == null) return (1, Margin, Header, cw, ch);
            if (s.State.Actual)
            {
                double scale = 1 / Math.Max(0.25, s.Inst.Scale); // one remote pixel per screen pixel
                return (scale, Margin - s.PanX * scale, Header - s.PanY * scale, cw, ch);
            }
            double fit = Math.Min(cw / r[2], ch / r[3]);
            return (fit, Margin + (cw - r[2] * fit) / 2, Header + (ch - r[3] * fit) / 2, cw, ch);
        }

        private void ClampPan(Session s)
        {
            var r = s.Region;
            if (r == null || !s.State.Actual) { s.PanX = s.PanY = 0; return; }
            var (scale, _, _, cw, ch) = Layout(s);
            s.PanX = Math.Max(0, Math.Min(r[2] - cw / scale, s.PanX));
            s.PanY = Math.Max(0, Math.Min(r[3] - ch / scale, s.PanY));
        }

        private void Render(Session s)
        {
            if (!Instances.Contains(s.Inst)) return;
            var ops = new List<DrawOp> { DrawOp.Rect(0, 0, (float)s.Inst.Width, (float)s.Inst.Height, Back) };
            var r = s.Region;
            var (scale, ox, oy, cw, ch) = Layout(s);
            if (r != null && s.Client != null && IsLocal)
            {
                // Phase 25 (#54): on InfiniDesktop's own computer, the whole region is one shared picture, read straight from
                // memory; only the changed tiles are copied into it, announced in one message per redraw.
                bool fresh = s.Screen == null || s.Screen.Width != r[2] || s.Screen.Height != r[3];
                if (fresh) { s.Screen?.Dispose(); s.Screen = CreateSharedPicture(r[2], r[3]); }
                HashSet<(int, int)> dirty;
                lock (s.DirtyLock) { dirty = new HashSet<(int, int)>(s.Dirty); s.Dirty.Clear(); }
                if (fresh || dirty.Count > 0)
                {
                    var pixels = s.Screen.BeginWrite();
                    int x0 = int.MaxValue, y0 = int.MaxValue, x1 = 0, y1 = 0;
                    void CopyTile(int i, int j)
                    {
                        int tx = i * Tile, ty = j * Tile, tw = Math.Min(Tile, r[2] - tx), th = Math.Min(Tile, r[3] - ty);
                        if (tw <= 0 || th <= 0) return;
                        s.Client.CopyTo(r[0] + tx, r[1] + ty, tw, th, pixels + ty * s.Screen.Stride + tx * 4, s.Screen.Stride);
                        x0 = Math.Min(x0, tx); y0 = Math.Min(y0, ty); x1 = Math.Max(x1, tx + tw); y1 = Math.Max(y1, ty + th);
                    }
                    if (fresh) { for (int j = 0; j * Tile < r[3]; j++) for (int i = 0; i * Tile < r[2]; i++) CopyTile(i, j); }
                    else foreach (var (i, j) in dirty) CopyTile(i, j);
                    if (x1 > x0) s.Screen.EndWrite(x0, y0, x1 - x0, y1 - y0);
                    else s.Screen.EndWrite(0, 0, 0, 0);
                }
                ops.Add(DrawOp.Picture(s.Screen.Id, (float)ox, (float)oy, (float)(r[2] * scale), (float)(r[3] * scale)));
            }
            else if (r != null && s.Screen != null && s.Client == null && IsLocal)
                ops.Add(DrawOp.Picture(s.Screen.Id, (float)ox, (float)oy, (float)(r[2] * scale), (float)(r[3] * scale), 0.35f)); // disconnected: the last picture, dimmed
            else if (r != null && s.Client != null)
            {
                HashSet<(int, int)> dirty;
                lock (s.DirtyLock) { dirty = new HashSet<(int, int)>(s.Dirty); s.Dirty.Clear(); }
                int cols = (r[2] + Tile - 1) / Tile, rows = (r[3] + Tile - 1) / Tile;
                for (int j = 0; j < rows; j++)
                    for (int i = 0; i < cols; i++)
                    {
                        int tw = Math.Min(Tile, r[2] - i * Tile), th = Math.Min(Tile, r[3] - j * Tile);
                        double dx = ox + i * Tile * scale, dy = oy + j * Tile * scale, dw = tw * scale, dh = th * scale;
                        if (dx > Margin + cw || dy > Header + ch || dx + dw < Margin || dy + dh < Header) { if (s.Tiles.ContainsKey((i, j))) lock (s.DirtyLock) s.Dirty.Add((i, j)); continue; } // off the frame (1:1)
                        if (!s.Tiles.TryGetValue((i, j), out int id) || dirty.Contains((i, j)))
                        {
                            var px = new byte[tw * th * 4];
                            s.Client.Copy(r[0] + i * Tile, r[1] + j * Tile, tw, th, px);
                            if (id == 0) s.Tiles[(i, j)] = id = StoreImage(tw, th, px);
                            else ReplaceImage(id, tw, th, px);
                        }
                        ops.Add(DrawOp.Picture(id, (float)dx, (float)dy, (float)dw, (float)dh));
                    }
            }
            else if (s.Tiles.Count > 0 && r != null)
            {
                // Disconnected: the last picture, dimmed.
                foreach (var kv in s.Tiles)
                {
                    var (i, j) = kv.Key;
                    int tw = Math.Min(Tile, r[2] - i * Tile), th = Math.Min(Tile, r[3] - j * Tile);
                    ops.Add(DrawOp.Picture(kv.Value, (float)(ox + i * Tile * scale), (float)(oy + j * Tile * scale), (float)(tw * scale), (float)(th * scale), 0.35f));
                }
            }

            // The margin, over anything of the picture that reaches into it (1:1).
            float fw = (float)s.Inst.Width, fh = (float)s.Inst.Height;
            ops.Add(DrawOp.Rect(0, Header, Margin, fh - Header, Back));
            ops.Add(DrawOp.Rect(fw - Margin, Header, Margin, fh - Header, Back));
            ops.Add(DrawOp.Rect(0, fh - Margin, fw, Margin, Back));

            string message = s.State.Gone ? "The window was closed on the other computer" : s.Status;
            if (message != null)
                ops.Add(DrawOp.Label(message, 16, Header + 8, (float)s.Inst.Width - 32, (float)s.Inst.Height - Header - 16, 13, Text, align: 1, valign: 1, wrap: true));

            // Header: title, then the buttons on the right.
            ops.Add(DrawOp.Rect(0, 0, (float)s.Inst.Width, Header, HeaderBack));
            string title = s.State.Title ?? (string.IsNullOrEmpty(s.State.Host) ? "VNC viewer" : $"{Target(s)}{(s.Client != null ? "" : " (not connected)")}");
            if (title != s.SentTitle) { s.SentTitle = title; s.Inst.SetTitle(title); } // Phase 36: its title bar and the window lists
            float w = (float)s.Inst.Width;
            ops.Add(DrawOp.Label(title, 6, 0, Math.Max(10, w - 120), Header, 11, s.Client != null ? Text : Dim));
            ops.Add(DrawOp.Label(s.State.Actual ? "1:1" : "Fit", w - 108, 0, 44, Header, 11, Accent, bold: true, align: 1));
            ops.Add(DrawOp.Label("Computer…", w - 64, 0, 62, Header, 11, Dim, align: 1));
            s.Inst.Present(ops);
        }

        private void SizeToWindow(Session s)
        {
            var r = s.Region;
            if (r == null) return;
            double scale = Math.Max(0.25, s.Inst.Scale);
            double width = Math.Min(1000, Math.Max(240, r[2] / scale));
            s.Inst.RequestResize(width + 2 * Margin, width * r[3] / r[2] + Header + Margin);
            s.State.Sized = true;
            s.Inst.SaveState(s.State.ToJson());
        }

        // ───────────────────────── Input ─────────────────────────

        protected override void OnPointer(PluginInstance inst, PointerArgs e)
        {
            var s = S(inst);
            if (s == null) return;
            s.PointerX = e.X; s.PointerY = e.Y;
            if (e.Kind == "leave") { s.PointerX = s.PointerY = -1; return; }

            if (e.Y < Header && e.Kind == "up" && s.Buttons == 0)
            {
                double w = inst.Width;
                if (e.X >= w - 108 && e.X < w - 64) { s.State.Actual = !s.State.Actual; ClampPan(s); inst.SaveState(s.State.ToJson()); Render(s); }
                else if (e.X >= w - 64) ChooseComputer(s);
                return;
            }

            // The margin belongs to the frame (moving and resizing it), not to the remote screen.
            bool inMargin = e.X < Margin || e.X > inst.Width - Margin || e.Y > inst.Height - Margin;
            if (inMargin && s.Buttons == 0 && e.Kind != "up") return;

            if (s.Client == null)
            {
                if (e.Kind == "up" && !s.Connecting && !s.State.Gone) { if (string.IsNullOrEmpty(s.State.Host)) ChooseComputer(s); else { Connect(s); Render(s); } }
                return;
            }

            int bit = e.Button == 1 ? 1 : e.Button == 3 ? 2 : e.Button == 2 ? 4 : 0;
            if (e.Kind == "down") { s.Buttons |= bit; inst.RequestFocus(); }
            else if (e.Kind == "up") s.Buttons &= ~bit;
            var (rx, ry) = ToRemote(s, e.X, e.Y);
            try { s.Client.SendPointer(rx, ry, s.Buttons); } catch (IOException) { }
            if (s.State.Actual) EdgeScroll(s);
        }

        protected override void OnWheel(PluginInstance inst, double x, double y, int delta, Modifiers modifiers)
        {
            var s = S(inst);
            if (s?.Client == null) return;
            var (rx, ry) = ToRemote(s, x, y);
            int button = delta > 0 ? 8 : 16;
            if (Math.Sign(delta) != Math.Sign(s.WheelRest)) s.WheelRest = 0;
            s.WheelRest += delta;
            int notches = Math.Abs(s.WheelRest) / 120;
            s.WheelRest %= 120;
            for (int n = notches; n > 0; n--)
            {
                try { s.Client.SendPointer(rx, ry, s.Buttons | button); s.Client.SendPointer(rx, ry, s.Buttons); } catch (IOException) { }
            }
        }

        private (int x, int y) ToRemote(Session s, double x, double y)
        {
            var r = s.Region;
            if (r == null) return (0, 0);
            var (scale, ox, oy, _, _) = Layout(s);
            int rx = r[0] + (int)Math.Floor((x - ox) / scale), ry = r[1] + (int)Math.Floor((y - oy) / scale);
            return (Math.Max(r[0], Math.Min(r[0] + r[2] - 1, rx)), Math.Max(r[1], Math.Min(r[1] + r[3] - 1, ry)));
        }

        /// <summary>1:1: the pointer near an edge of the frame scrolls the remote screen that way.</summary>
        private void EdgeScroll(Session s)
        {
            if (s.EdgeTimer != null) return;
            s.EdgeTimer = new Timer(_ => Post(() =>
            {
                double margin = 28, step = 24;
                double dx = s.PointerX < 0 ? 0 : s.PointerX < margin ? -step : s.PointerX > s.Inst.Width - margin ? step : 0;
                double dy = s.PointerY < Header ? 0 : s.PointerY < Header + margin ? -step : s.PointerY > s.Inst.Height - margin ? step : 0;
                if (!s.State.Actual || s.Client == null || (dx == 0 && dy == 0)) { s.EdgeTimer?.Dispose(); s.EdgeTimer = null; return; }
                var (scale, _, _, _, _) = Layout(s);
                double px = s.PanX, py = s.PanY;
                s.PanX += dx / scale; s.PanY += dy / scale;
                ClampPan(s);
                if (px != s.PanX || py != s.PanY) Render(s);
            }), null, 0, 30);
        }

        protected override void OnKey(PluginInstance inst, int vk, bool down, Modifiers modifiers)
        {
            var s = S(inst);
            if (s?.Client == null) return;
            uint key = Keysyms.ForKey(vk);
            bool ctrl = (modifiers & Modifiers.Ctrl) != 0, alt = (modifiers & Modifiers.Alt) != 0;
            if (key == 0 && (ctrl || alt) && !(ctrl && alt)) key = Keysyms.ForShortcut(vk); // Ctrl+C, Alt+F… (Ctrl+Alt is AltGr: a typed character)
            if (key == 0) return; // a typed character: it comes as one (OnChar)
            if (down) s.HeldKeys.Add(key); else s.HeldKeys.Remove(key);
            try { s.Client.SendKey(key, down); } catch (IOException) { }
        }

        protected override void OnChar(PluginInstance inst, string text)
        {
            var s = S(inst);
            if (s?.Client == null || text == null) return;
            foreach (char c in text)
            {
                if (c < 0x20 || c == 0x7F) continue; // Enter, Tab, Backspace… came as keys
                uint key = Keysyms.ForChar(c);
                try { s.Client.SendKey(key, true); s.Client.SendKey(key, false); } catch (IOException) { }
            }
        }

        protected override void OnFocus(PluginInstance inst)
        {
            var s = S(inst);
            if (s == null || inst.Focused || s.Client == null) return;
            // Losing the keyboard mid-shortcut: let go of what's held over there, or it stays down.
            foreach (uint key in s.HeldKeys.ToList()) try { s.Client.SendKey(key, false); } catch (IOException) { }
            s.HeldKeys.Clear();
        }

        // ───────────────────────── From the window list ─────────────────────────

        /// <summary>The window list follows the window: where it is now, its title, or that it was closed.</summary>
        protected override void OnLinked(PluginInstance inst, string data)
        {
            var s = S(inst);
            if (s == null) return;
            var update = ViewState.Parse(data);
            bool moved = update.Crop != null && (s.State.Crop == null || !update.Crop.SequenceEqual(s.State.Crop));
            if (update.Crop != null) s.State.Crop = update.Crop;
            if (update.Virtual != null) s.State.Virtual = update.Virtual;
            if (update.Title != null) s.State.Title = update.Title;
            s.State.Gone = update.Gone;
            inst.SaveState(s.State.ToJson());
            if (moved && s.Client != null) ResetRegion(s);
            Render(s);
        }
    }
}
