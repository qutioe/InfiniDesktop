using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using InfiniDesktop.PluginSdk;

namespace WindowList
{
    /// <summary>
    /// Window list plugin (backlog #51, Phase 15, docs/phase15-computers-decisions.md): the open windows of the computer
    /// it runs on, with small pictures refreshed every few seconds while it's shown. Run on another computer through
    /// InfiniDesktop Agent, a click brings the window to the front there and opens a VNC view of just that window next
    /// to the list, which then follows the window. Run locally, a click brings the window to the front.
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { } // window rectangles in real pixels
            return new WindowListPlugin().Run(args);
        }

        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    }

    /// <summary>What a VNC view opened from the list is told about its window (the VNC viewer's own state fields).</summary>
    [DataContract]
    internal sealed class ViewUpdate
    {
        [DataMember(Order = 0, EmitDefaultValue = false)] public string Host;
        [DataMember(Order = 2, EmitDefaultValue = false)] public string Computer;
        [DataMember(Order = 3, EmitDefaultValue = false)] public int[] Crop;
        [DataMember(Order = 4, EmitDefaultValue = false)] public int[] Virtual;
        [DataMember(Order = 5, EmitDefaultValue = false)] public string Title;
        [DataMember(Order = 8, EmitDefaultValue = false)] public bool Gone;

        public string ToJson()
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(ViewUpdate)).WriteObject(ms, this);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }

    internal sealed class WindowListPlugin : PluginBase
    {
        public override string Name => "Window list";

        private const float Head = 26, CardW = 176, CardH = 146, Gap = 8, ThumbH = 104;
        private const int ThumbPxW = 192, ThumbPxH = 120;
        private const uint Back = 0xFF14171D, Card = 0xFF1C212A, CardHover = 0xFF263040, Text = 0xFFE6E9EF, Dim = 0xFF8C96A8, Accent = 0xFF73A6FF;

        /// <summary>Through InfiniDesktop Agent (the agent sets this): another computer's windows, shown with VNC.</summary>
        private static readonly bool Remote = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INFINIDESKTOP_LINK"));

        private sealed class Win
        {
            public IntPtr Hwnd;
            public string Title, Process;
            public Rectangle Rect;
            public bool Minimized;
            public int Thumb, Icon;     // image ids (0: none yet)
            public SharedPicture ThumbPicture; // Phase 25 (#54): the thumbnail, in shared memory (through the connection from another computer)
            public long ThumbHash;
        }

        private readonly Dictionary<IntPtr, Win> _windows = new Dictionary<IntPtr, Win>();
        private List<IntPtr> _order = new List<IntPtr>();
        private readonly Dictionary<IntPtr, string> _links = new Dictionary<IntPtr, string>(); // windows with a VNC view open
        private readonly Dictionary<IntPtr, (Rectangle rect, string title)> _sent = new Dictionary<IntPtr, (Rectangle, string)>();
        private Timer _refresh, _follow;
        private int _capturing;
        private DateTime _updated;

        private sealed class View { public double ScrollY; public int Hover = -1; }

        protected override void OnAttach(PluginInstance inst)
        {
            inst.Tag = new View();
            if (_refresh == null)
            {
                _refresh = new Timer(_ => Refresh(), null, 0, 5000);
                _follow = new Timer(_ => Post(Follow), null, 1000, 1000);
            }
            Render(inst);
        }

        protected override void OnDetach(PluginInstance inst)
        {
            if (Instances.Count == 0) { _refresh?.Dispose(); _refresh = null; _follow?.Dispose(); _follow = null; }
        }

        protected override void OnResize(PluginInstance inst) => Render(inst);
        protected override void OnVisibility(PluginInstance inst) { if (inst.Visible) Refresh(); }

        // ───────────────────────── Collecting ─────────────────────────

        /// <summary>The windows and their pictures, on a thread of its own (a hung program can hold up a capture).</summary>
        private void Refresh()
        {
            if (!Instances.Any(i => i.Visible)) return; // nobody's looking: nothing to send
            if (Interlocked.Exchange(ref _capturing, 1) == 1) return;
            new Thread(() =>
            {
                try
                {
                    var found = Enumerate();
                    var pictures = new Dictionary<IntPtr, (byte[] px, long hash)>();
                    foreach (var w in found.Where(w => !w.Minimized).Take(40))
                        if (Capture(w.Hwnd) is byte[] px) pictures[w.Hwnd] = (px, Hash(px));
                    var icons = found.Where(w => !_windows.ContainsKey(w.Hwnd)).Select(w => (w.Hwnd, Icon(w.Hwnd))).Where(t => t.Item2 != null).ToList();
                    Post(() => Apply(found, pictures, icons));
                }
                catch (Exception ex) { Log("Window list: " + ex.Message); }
                finally { Interlocked.Exchange(ref _capturing, 0); }
            }) { IsBackground = true, Name = "Window capture" }.Start();
        }

        private void Apply(List<Win> found, Dictionary<IntPtr, (byte[] px, long hash)> pictures, List<(IntPtr hwnd, byte[] px)> icons)
        {
            foreach (var gone in _windows.Keys.Except(found.Select(w => w.Hwnd)).ToList())
            {
                var old = _windows[gone];
                old.ThumbPicture?.Dispose();
                if (old.Icon != 0) ReleaseImage(old.Icon);
                _windows.Remove(gone);
            }
            foreach (var w in found)
            {
                if (!_windows.TryGetValue(w.Hwnd, out var known)) _windows[w.Hwnd] = known = w;
                known.Title = w.Title; known.Rect = w.Rect; known.Minimized = w.Minimized; known.Process = w.Process;
                if (pictures.TryGetValue(w.Hwnd, out var pic) && pic.hash != known.ThumbHash)
                {
                    // Only pictures that changed travel (to another computer, over the VPN).
                    if (known.ThumbPicture == null) known.ThumbPicture = CreateSharedPicture(ThumbPxW, ThumbPxH);
                    known.ThumbPicture.Write(pic.px);
                    known.Thumb = known.ThumbPicture.Id;
                    known.ThumbHash = pic.hash;
                }
            }
            foreach (var (hwnd, px) in icons)
                if (_windows.TryGetValue(hwnd, out var w) && w.Icon == 0) w.Icon = StoreImage(32, 32, px);
            _order = found.Select(w => w.Hwnd).ToList();
            _updated = DateTime.Now;
            foreach (var inst in Instances) Render(inst);
        }

        private static List<Win> Enumerate()
        {
            var list = new List<Win>();
            int self = System.Diagnostics.Process.GetCurrentProcess().Id;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                int ex = GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */);
                if ((ex & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return true;
                if (GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero && (ex & 0x40000 /* WS_EX_APPWINDOW */) == 0) return true;
                if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true; // other virtual desktops, hidden apps
                var cls = new StringBuilder(64); GetClassName(hwnd, cls, 64);
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "InfiniDesktopTaskbarButton") return true;
                int len = GetWindowTextLength(hwnd);
                if (len == 0) return true;
                var title = new StringBuilder(len + 1); GetWindowText(hwnd, title, title.Capacity);
                GetWindowThreadProcessId(hwnd, out int pid);
                if (pid == self) return true;
                string process = "";
                try { process = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch (Exception) { }
                Rectangle rect = DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) == 0 || GetWindowRect(hwnd, out r)
                    ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
                list.Add(new Win { Hwnd = hwnd, Title = title.ToString(), Process = process, Rect = rect, Minimized = IsIconic(hwnd) });
                return true;
            }, IntPtr.Zero);
            return list;
        }

        /// <summary>A small picture of the window (premultiplied BGRA, <see cref="ThumbPxW"/>×<see cref="ThumbPxH"/>, letterboxed), or null.</summary>
        private static byte[] Capture(IntPtr hwnd)
        {
            if (!GetWindowRect(hwnd, out RECT r)) return null;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w < 8 || h < 8 || w > 16384 || h > 16384) return null;
            using (var full = new Bitmap(w, h, PixelFormat.Format32bppRgb))
            {
                using (var g = Graphics.FromImage(full))
                {
                    IntPtr dc = g.GetHdc();
                    bool ok;
                    try { ok = PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */); }
                    finally { g.ReleaseHdc(dc); }
                    if (!ok) return null;
                }
                using (var thumb = new Bitmap(ThumbPxW, ThumbPxH, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(thumb))
                    {
                        g.Clear(Color.FromArgb(255, 16, 19, 24));
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        double s = Math.Min((double)ThumbPxW / w, (double)ThumbPxH / h);
                        int dw = Math.Max(1, (int)(w * s)), dh = Math.Max(1, (int)(h * s));
                        g.DrawImage(full, (ThumbPxW - dw) / 2, (ThumbPxH - dh) / 2, dw, dh);
                    }
                    return Pixels(thumb);
                }
            }
        }

        private static byte[] Icon(IntPtr hwnd)
        {
            IntPtr h = IntPtr.Zero;
            if (SendMessageTimeout(hwnd, 0x7F /* WM_GETICON */, new IntPtr(1) /* ICON_BIG */, IntPtr.Zero, 2 /* SMTO_ABORTIFHUNG */, 200, out IntPtr res) != IntPtr.Zero) h = res;
            if (h == IntPtr.Zero) h = GetClassLongPtr(hwnd, -14 /* GCLP_HICON */);
            if (h == IntPtr.Zero) return null;
            try
            {
                using (var icon = System.Drawing.Icon.FromHandle(h))
                using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Transparent); g.DrawIcon(icon, new Rectangle(0, 0, 32, 32)); }
                    return Pixels(bmp);
                }
            }
            catch (Exception) { return null; }
        }

        private static byte[] Pixels(Bitmap bmp)
        {
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var px = new byte[bmp.Width * bmp.Height * 4];
                for (int y = 0; y < bmp.Height; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * bmp.Width * 4, bmp.Width * 4);
                return px;
            }
            finally { bmp.UnlockBits(data); }
        }

        private static long Hash(byte[] px)
        {
            unchecked
            {
                long h = (long)14695981039346656037UL;
                for (int i = 0; i < px.Length; i += 7) h = (h ^ px[i]) * 1099511628211L;
                return h;
            }
        }

        // ───────────────────────── Drawing ─────────────────────────

        private (int cols, float x0) Grid(PluginInstance inst)
        {
            int cols = Math.Max(1, (int)((inst.Width - Gap) / (CardW + Gap)));
            return (cols, (float)(inst.Width - cols * (CardW + Gap) + Gap) / 2);
        }

        private void Render(PluginInstance inst)
        {
            var v = (View)inst.Tag;
            float w = (float)inst.Width, h = (float)inst.Height;
            var ops = new List<DrawOp> { DrawOp.Rect(0, 0, w, h, Back) };
            var (cols, x0) = Grid(inst);
            for (int i = 0; i < _order.Count; i++)
            {
                if (!_windows.TryGetValue(_order[i], out var win)) continue;
                float x = x0 + (i % cols) * (CardW + Gap), y = Head + Gap + (i / cols) * (CardH + Gap) - (float)v.ScrollY;
                if (y + CardH < Head || y > h) continue;
                ops.Add(DrawOp.RoundRect(x, y, CardW, CardH, 4, i == v.Hover ? CardHover : Card));
                if (win.Minimized || win.Thumb == 0)
                {
                    if (win.Icon != 0) ops.Add(DrawOp.Picture(win.Icon, x + CardW / 2 - 16, y + ThumbH / 2 - 22, 32, 32));
                    ops.Add(DrawOp.Label(win.Minimized ? "minimized" : "", x, y + ThumbH / 2 + 14, CardW, 16, 10, Dim, align: 1));
                }
                else ops.Add(DrawOp.Picture(win.Thumb, x + 4, y + 4, CardW - 8, ThumbH - 8));
                if (win.Icon != 0) ops.Add(DrawOp.Picture(win.Icon, x + 6, y + ThumbH + 6, 16, 16));
                ops.Add(DrawOp.Label(win.Title, x + 26, y + ThumbH + 2, CardW - 30, CardH - ThumbH - 4, 11, _links.ContainsKey(win.Hwnd) ? Accent : Text, wrap: true, valign: 0));
                if (!Remote && i == v.Hover) // Phase 23 (#12): a live picture of it on the canvas
                {
                    var (lx, ly, lw, lh) = LiveButton(x, y);
                    ops.Add(DrawOp.RoundRect(lx, ly, lw, lh, 4, 0xE0101318));
                    ops.Add(DrawOp.Label("◉ Live", lx, ly, lw, lh, 10, Accent, bold: true, align: 1));
                }
            }
            ops.Add(DrawOp.Rect(0, 0, w, Head, Back));
            string where = Remote ? Environment.MachineName : $"{Environment.MachineName} (this computer)";
            ops.Add(DrawOp.Label($"Windows on {where}: {_order.Count}", 8, 0, w - 90, Head, 12, Text, bold: true));
            ops.Add(DrawOp.Label(_updated == default ? "…" : _updated.ToString("HH:mm:ss"), w - 80, 0, 72, Head, 10, Dim, align: 2));
            if (_order.Count == 0) ops.Add(DrawOp.Label("Looking for windows…", 0, Head, w, h - Head, 12, Dim, align: 1));
            inst.Present(ops);
        }

        /// <summary>A card's "Live" button (this computer's windows only), in the thumbnail's top-right corner.</summary>
        private static (float x, float y, float w, float h) LiveButton(float cardX, float cardY) => (cardX + CardW - 54, cardY + 8, 46, 20);

        private int CardAt(PluginInstance inst, double px, double py)
        {
            var v = (View)inst.Tag;
            var (cols, x0) = Grid(inst);
            double y = py - Head - Gap + v.ScrollY, x = px - x0;
            if (py < Head || x < 0 || y < 0) return -1;
            int col = (int)(x / (CardW + Gap)), row = (int)(y / (CardH + Gap));
            if (col >= cols || x - col * (CardW + Gap) > CardW || y - row * (CardH + Gap) > CardH) return -1;
            int i = row * cols + col;
            return i < _order.Count ? i : -1;
        }

        // ───────────────────────── Input ─────────────────────────

        protected override void OnPointer(PluginInstance inst, PointerArgs e)
        {
            var v = (View)inst.Tag;
            int at = e.Kind == "leave" ? -1 : CardAt(inst, e.X, e.Y);
            if (at != v.Hover) { v.Hover = at; Render(inst); }
            if (e.Kind != "up" || e.Button != 1 || at < 0 || !_windows.TryGetValue(_order[at], out var win)) return;
            if (!Remote)
            {
                // Phase 23: the card's "Live" button puts a live picture of the window beside this list.
                var (cols, x0) = Grid(inst);
                float cx = x0 + (at % cols) * (CardW + Gap), cy = Head + Gap + (at / cols) * (CardH + Gap) - (float)v.ScrollY;
                var (lx, ly, lw, lh) = LiveButton(cx, cy);
                if (e.X >= lx && e.X < lx + lw && e.Y >= ly && e.Y < ly + lh) { inst.ShowWindowLive(win.Hwnd); return; }
            }
            BringToFront(win.Hwnd);
            if (!Remote) return; // this computer's own window: in front is all it takes
            if (!_links.TryGetValue(win.Hwnd, out string link)) _links[win.Hwnd] = link = Guid.NewGuid().ToString("N");
            var rect = Current(win.Hwnd) ?? win.Rect;
            _sent[win.Hwnd] = (rect, win.Title);
            var state = new ViewUpdate { Host = "{address}", Computer = "{computer}", Crop = Box(rect), Virtual = VirtualScreen(), Title = win.Title };
            inst.OpenPlugin("infinidesktop.vnc", state.ToJson(), link);
            Render(inst);
        }

        protected override void OnWheel(PluginInstance inst, double x, double y, int delta, Modifiers modifiers)
        {
            var v = (View)inst.Tag;
            var (cols, _) = Grid(inst);
            double content = Head + Gap + Math.Ceiling(_order.Count / (double)cols) * (CardH + Gap);
            v.ScrollY = Math.Max(0, Math.Min(Math.Max(0, content - inst.Height), v.ScrollY - delta / 120.0 * (CardH + Gap) / 2));
            Render(inst);
        }

        /// <summary>Every second: windows with a VNC view open tell it where they are now, or that they closed.</summary>
        private void Follow()
        {
            foreach (var kv in _links.ToList())
            {
                var hwnd = kv.Key;
                if (!IsWindow(hwnd))
                {
                    SendToLinked(kv.Value, new ViewUpdate { Gone = true }.ToJson());
                    _links.Remove(hwnd);
                    _sent.Remove(hwnd);
                    continue;
                }
                if (IsIconic(hwnd) || !(Current(hwnd) is Rectangle rect)) continue; // minimized: the view keeps its place
                var title = new StringBuilder(512); GetWindowText(hwnd, title, title.Capacity);
                if (_sent.TryGetValue(hwnd, out var last) && last.rect == rect && last.title == title.ToString()) continue;
                _sent[hwnd] = (rect, title.ToString());
                SendToLinked(kv.Value, new ViewUpdate { Crop = Box(rect), Virtual = VirtualScreen(), Title = title.ToString() }.ToJson());
            }
        }

        private static Rectangle? Current(IntPtr hwnd) =>
            DwmGetWindowAttribute(hwnd, 9, out RECT r, Marshal.SizeOf<RECT>()) == 0 || GetWindowRect(hwnd, out r)
                ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : (Rectangle?)null;

        private static int[] Box(Rectangle r) => new[] { r.X, r.Y, r.Width, r.Height };
        private static int[] VirtualScreen() => new[] { GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79) };

        /// <summary>Restores it if minimized and brings it to the front (VNC shows what's on screen).</summary>
        private static void BringToFront(IntPtr hwnd)
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /* SW_RESTORE */);
            // Windows only lets the program the user is using bring a window forward; a tap of Alt counts as using it.
            keybd_event(0x12, 0, 0, IntPtr.Zero);
            keybd_event(0x12, 0, 2, IntPtr.Zero);
            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
        }

        // ───────────────────────── Win32 ─────────────────────────

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
    }
}
