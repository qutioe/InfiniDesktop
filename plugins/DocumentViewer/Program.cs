using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using InfiniDesktop.PluginSdk;

namespace DocumentViewer
{
    /// <summary>
    /// The Document viewer (Phase 22, backlog #44+45, docs/phase22-document-viewer-decisions.md): .txt, .md and .pdf on
    /// the canvas, read-only, replacing the Text viewer (whose instances open here).
    ///   • Shared: a bar at the bottom (‹ back, name, place, zoom − 100% +, open in its own app), scrolling (wheel, ↑↓, PgUp/PgDn, Space,
    ///     Home/End), zoom (Ctrl+wheel, Ctrl +/−/0), the place in each document remembered, file drops, following edits
    ///     to the file, dragging the file out by its name (a double-click on it opens it in its own app).
    ///   • Separate readers: plain text (a block per line), Markdown (Markdig, styled text the host lays out, so it's sharp
    ///     at any zoom; links clickable) and PDF (Windows' renderer, pages as pictures at the size shown). One failing
    ///     can't break the others.
    /// State: the current document "path|block|offset|zoom", then recent documents "path|block|zoom", a line each.
    /// </summary>
    internal sealed class DocumentViewerPlugin : PluginBase
    {
        // The controls are in a bar at the bottom: InfiniDesktop's own bar (move, pin, close) covers the top while hovered.
        private const float Bar = 28, Top0 = 6, Pad = 12, PdfPad = 8;
        private const long MaxTextBytes = 2 * 1024 * 1024;
        private const int MaxRecent = 12;
        private const double MinZoom = 0.25, MaxZoom = 4;

        private static readonly HashSet<string> MarkdownTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".md", ".markdown", ".mdown", ".mkd", ".mkdn" };
        private static readonly HashSet<string> ProportionalTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".txt", "" };

        internal enum Kind { Text, Markdown, Pdf }

        private sealed class Recent { public string Path; public int Top; public double Zoom = 1; }

        private sealed class View
        {
            public string Path, Error, Notice;
            public Kind Kind;
            public List<Block> Blocks = new List<Block>();
            public PdfFile Pdf;
            public PdfPictures Pictures;
            public bool Truncated;
            public int Generation; // a newer load makes a slower one's result stale

            public int Top;
            public double TopOffset, Zoom = 1, ScrollX;
            public readonly Dictionary<Block, double> Heights = new Dictionary<Block, double>();
            public (double width, double zoom) MeasuredFor;
            public readonly List<Recent> Recents = new List<Recent>();

            public FileSystemWatcher Watcher;
            public bool BarPressed, ContentPressed;
            public double PressX, PressY;
            public DateTime LastBarClick;
        }

        public override string Name => "Document viewer";

        private static View V(PluginInstance i) => (View)(i.Tag ?? (i.Tag = new View()));

        // ───────────────────────── Lifecycle ─────────────────────────

        protected override void OnAttach(PluginInstance inst)
        {
            var v = V(inst);
            var lines = (inst.State ?? "").Split('\n');
            foreach (var line in lines.Skip(1))
            {
                var p = line.Split('|');
                if (p.Length >= 1 && p[0].Length > 0)
                    v.Recents.Add(new Recent { Path = p[0], Top = p.Length > 1 && int.TryParse(p[1], out int t) ? t : 0, Zoom = p.Length > 2 ? ParseZoom(p[2]) : 1 });
            }
            var cur = lines[0].Split('|'); // the Text viewer's "path|paragraph" reads the same way
            if (cur.Length >= 1 && File.Exists(cur[0]))
            {
                int top = cur.Length > 1 && int.TryParse(cur[1], out int t) ? t : 0;
                double offset = cur.Length > 2 && double.TryParse(cur[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double o) ? o : 0;
                Load(inst, cur[0], top, offset, cur.Length > 3 ? ParseZoom(cur[3]) : 1, save: false);
            }
            Draw(inst);
        }

        protected override void OnDetach(PluginInstance inst)
        {
            var v = V(inst);
            v.Watcher?.Dispose();
            v.Pictures?.Dispose();
            v.Generation++;
        }

        protected override void OnResize(PluginInstance inst) => Draw(inst);
        protected override void OnFocus(PluginInstance inst) => Draw(inst);

        protected override void OnDrop(PluginInstance inst, IReadOnlyList<string> paths, double x, double y, Modifiers modifiers)
        {
            var file = paths.FirstOrDefault(File.Exists);
            if (file != null) Open(inst, file);
        }

        private static double ParseZoom(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double z) && z >= MinZoom && z <= MaxZoom ? z : 1;

        // ───────────────────────── Loading ─────────────────────────

        /// <summary>Shows another document, remembering where this one was (and going back to where that one was).</summary>
        private void Open(PluginInstance inst, string path)
        {
            var v = V(inst);
            if (v.Path != null && string.Equals(Path.GetFullPath(v.Path), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
            Remember(v);
            var r = v.Recents.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
            Load(inst, path, r?.Top ?? 0, 0, r?.Zoom ?? 1, save: true);
            Draw(inst);
        }

        private static void Remember(View v)
        {
            if (v.Path == null) return;
            v.Recents.RemoveAll(x => string.Equals(x.Path, v.Path, StringComparison.OrdinalIgnoreCase));
            v.Recents.Insert(0, new Recent { Path = v.Path, Top = v.Top, Zoom = v.Zoom });
            if (v.Recents.Count > MaxRecent) v.Recents.RemoveRange(MaxRecent, v.Recents.Count - MaxRecent);
        }

        internal static Kind KindOf(string path)
        {
            string ext = Path.GetExtension(path) ?? "";
            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return Kind.Pdf;
            return MarkdownTypes.Contains(ext) ? Kind.Markdown : Kind.Text;
        }

        private void Load(PluginInstance inst, string path, int top, double offset, double zoom, bool save)
        {
            var v = V(inst);
            v.Pictures?.Dispose();
            v.Pictures = null;
            v.Pdf = null;
            v.Path = path; v.Error = null; v.Notice = null; v.Kind = KindOf(path); v.Truncated = false;
            inst.SetTitle(Path.GetFileName(path)); // Phase 36: shown in its title bar and the window lists
            v.Zoom = zoom; v.ScrollX = 0; v.Heights.Clear();
            v.Blocks = new List<Block>();
            int generation = ++v.Generation;
            v.Recents.RemoveAll(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));

            if (v.Kind == Kind.Pdf)
            {
                v.Notice = "Opening…";
                Task.Run(() => PdfFile.OpenAsync(path)).ContinueWith(t => Post(() =>
                {
                    if (v.Generation != generation || !Instances.Contains(inst)) return;
                    if (t.IsFaulted) { v.Notice = null; v.Error = "Can't open this PDF: " + Inner(t.Exception).Message; Draw(inst); return; }
                    v.Notice = null;
                    v.Pdf = t.Result;
                    v.Pictures = new PdfPictures(this, inst, v.Pdf, () => Draw(inst));
                    v.Blocks = v.Pdf.Pages.Select((p, i) => (Block)new PageBlock { Index = i, PageWidth = p.width, PageHeight = p.height, Pictures = v.Pictures }).ToList();
                    if (v.Blocks.Count == 0) v.Error = "This PDF has no pages.";
                    SetTop(v, top, offset);
                    Draw(inst);
                }));
            }
            else
            {
                try
                {
                    string text = ReadText(path, out bool truncated);
                    v.Truncated = truncated;
                    // The Markdown reader and the plain one are separate: a document Markdig chokes on still shows, as text.
                    if (v.Kind == Kind.Markdown)
                    {
                        try { v.Blocks = MarkdownLayout.Build(text); }
                        catch (Exception ex) { Log("Markdown failed, showing it as text: " + ex.Message); v.Kind = Kind.Text; }
                    }
                    if (v.Kind == Kind.Text) v.Blocks = MarkdownLayout.PlainText(text, mono: !ProportionalTypes.Contains(Path.GetExtension(path) ?? ""));
                }
                catch (Exception ex) { v.Error = "Can't read this file: " + ex.Message; }
                SetTop(v, top, offset);
            }
            Watch(inst, path);
            if (save) SaveState(inst);
        }

        private static Exception Inner(AggregateException e) => e?.InnerExceptions.Count == 1 ? e.InnerExceptions[0] : (Exception)e ?? new Exception("unknown error");

        private static void SetTop(View v, int top, double offset)
        {
            v.Top = Math.Max(0, Math.Min(Math.Max(0, v.Blocks.Count - 1), top));
            v.TopOffset = Math.Max(0, offset);
        }

        private static string ReadText(string path, out bool truncated)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long length = stream.Length;
                var buffer = new byte[Math.Min(length, MaxTextBytes)];
                int read = 0, n;
                while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
                truncated = length > MaxTextBytes;
                using (var reader = new StreamReader(new MemoryStream(buffer, 0, read), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    return reader.ReadToEnd();
            }
        }

        /// <summary>Follow changes to the file (an editor saving it), keeping the place.</summary>
        private void Watch(PluginInstance inst, string path)
        {
            var v = V(inst);
            v.Watcher?.Dispose();
            v.Watcher = null;
            try
            {
                var w = new FileSystemWatcher(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFileName(path))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                };
                System.Threading.Timer soon = null;
                void Changed() // editors write in bursts: once, half a second after the last
                {
                    soon?.Dispose();
                    soon = new System.Threading.Timer(_ => Post(() => Reload(inst, path)), null, 500, System.Threading.Timeout.Infinite);
                }
                w.Changed += (s, e) => Changed();
                w.Renamed += (s, e) => Changed();
                w.Created += (s, e) => Changed();
                w.EnableRaisingEvents = true;
                v.Watcher = w;
            }
            catch { }
        }

        private void Reload(PluginInstance inst, string path)
        {
            var v = V(inst);
            if (!Instances.Contains(inst) || v.Path != path || !File.Exists(path)) return;
            Load(inst, path, v.Top, v.TopOffset, v.Zoom, save: false);
            Draw(inst);
        }

        private void SaveState(PluginInstance inst)
        {
            var v = V(inst);
            if (v.Path == null) return;
            var sb = new StringBuilder();
            sb.Append(v.Path).Append('|').Append(v.Top).Append('|').Append(Math.Round(v.TopOffset).ToString(CultureInfo.InvariantCulture)).Append('|').Append(v.Zoom.ToString("0.###", CultureInfo.InvariantCulture));
            foreach (var r in v.Recents) sb.Append('\n').Append(r.Path).Append('|').Append(r.Top).Append('|').Append(r.Zoom.ToString("0.###", CultureInfo.InvariantCulture));
            inst.SaveState(sb.ToString());
        }

        // ───────────────────────── Layout ─────────────────────────

        private Ctx ContextFor(PluginInstance inst)
        {
            var v = V(inst);
            double side = v.Kind == Kind.Pdf ? PdfPad : Pad;
            return new Ctx { Plugin = this, Inst = inst, Width = Math.Max(40, inst.Width - 2 * side - (v.Kind == Kind.Pdf ? 0 : 4)), Zoom = v.Zoom };
        }

        private double HeightOf(PluginInstance inst, Ctx c, int i)
        {
            var v = V(inst);
            if (v.MeasuredFor != (c.Width, c.Zoom)) { v.Heights.Clear(); v.MeasuredFor = (c.Width, c.Zoom); }
            var b = v.Blocks[i];
            if (v.Heights.TryGetValue(b, out double h)) return h;
            try { h = Math.Max(1, b.Measure(c)); }
            catch (Exception ex) { Log("Measuring failed: " + ex.Message); h = 20; }
            v.Heights[b] = h;
            return h;
        }

        private double ViewHeight(PluginInstance inst) => Math.Max(20, inst.Height - Bar - Top0);

        private static double LineStep(View v) => 40 * v.Zoom;

        private void Scroll(PluginInstance inst, double dy)
        {
            var v = V(inst);
            if (v.Blocks.Count == 0) return;
            var c = ContextFor(inst);
            v.TopOffset += dy;
            while (v.TopOffset < 0 && v.Top > 0) { v.Top--; v.TopOffset += HeightOf(inst, c, v.Top); }
            if (v.TopOffset < 0) v.TopOffset = 0;
            while (v.Top < v.Blocks.Count - 1 && v.TopOffset >= HeightOf(inst, c, v.Top)) { v.TopOffset -= HeightOf(inst, c, v.Top); v.Top++; }
            if (v.Top == v.Blocks.Count - 1) v.TopOffset = Math.Min(v.TopOffset, Math.Max(0, HeightOf(inst, c, v.Top) - 40));
            Draw(inst);
            SaveState(inst);
        }

        private void ScrollToEnd(PluginInstance inst)
        {
            var v = V(inst);
            if (v.Blocks.Count == 0) return;
            var c = ContextFor(inst);
            double room = ViewHeight(inst) - 8, used = 0;
            int i = v.Blocks.Count - 1;
            while (i > 0 && used + HeightOf(inst, c, i) <= room) used += HeightOf(inst, c, i--);
            v.Top = Math.Max(0, i + (used > 0 && i < v.Blocks.Count - 1 ? 1 : 0));
            v.TopOffset = 0;
            Draw(inst);
            SaveState(inst);
        }

        /// <summary>Back to the document shown before this one (after following a link, or dropping another), where it was.</summary>
        private void GoBack(PluginInstance inst)
        {
            var v = V(inst);
            var previous = v.Recents.FirstOrDefault(r => File.Exists(r.Path));
            if (previous != null) Open(inst, previous.Path);
        }

        private void GoTo(PluginInstance inst, int block)
        {
            var v = V(inst);
            v.Top = Math.Max(0, Math.Min(v.Blocks.Count - 1, block));
            v.TopOffset = 0;
            Draw(inst);
            SaveState(inst);
        }

        private void SetZoom(PluginInstance inst, double zoom)
        {
            var v = V(inst);
            zoom = Math.Max(MinZoom, Math.Min(MaxZoom, Math.Round(zoom * 100) / 100));
            if (Math.Abs(zoom - v.Zoom) < 0.001) return;
            // Keep the same place: the offset into the top block scales with it.
            v.TopOffset *= zoom / v.Zoom;
            v.Zoom = zoom;
            v.ScrollX = 0;
            Draw(inst);
            SaveState(inst);
        }

        // ───────────────────────── Input ─────────────────────────

        protected override void OnWheel(PluginInstance inst, double x, double y, int delta, Modifiers modifiers)
        {
            var v = V(inst);
            if ((modifiers & Modifiers.Ctrl) != 0) { SetZoom(inst, v.Zoom * Math.Pow(1.1, delta / 120.0)); return; }
            if ((modifiers & Modifiers.Shift) != 0) { ScrollSideways(inst, -delta / 120.0 * 60); return; }
            Scroll(inst, -delta / 120.0 * 3 * LineStep(v));
        }

        private void ScrollSideways(PluginInstance inst, double dx)
        {
            var v = V(inst);
            if (v.Kind != Kind.Pdf) return;
            var c = ContextFor(inst);
            double extra = Math.Max(0, c.Width * v.Zoom - c.Width);
            v.ScrollX = Math.Max(0, Math.Min(extra, v.ScrollX + dx));
            Draw(inst);
        }

        protected override void OnKey(PluginInstance inst, int vk, bool down, Modifiers modifiers)
        {
            if (!down) return;
            var v = V(inst);
            double page = ViewHeight(inst) - LineStep(v);
            bool ctrl = (modifiers & Modifiers.Ctrl) != 0;
            switch (vk)
            {
                case 0x26: Scroll(inst, -LineStep(v)); break;                           // ↑
                case 0x28: Scroll(inst, LineStep(v)); break;                            // ↓
                case 0x25 when (modifiers & Modifiers.Alt) == 0: ScrollSideways(inst, -60); break; // ←
                case 0x27: ScrollSideways(inst, 60); break;                             // →
                case 0x21: Scroll(inst, -page); break;                                  // PgUp
                case 0x22: Scroll(inst, page); break;                                   // PgDn
                case 0x20: Scroll(inst, (modifiers & Modifiers.Shift) != 0 ? -page : page); break; // Space
                case 0x08: GoBack(inst); break;                                         // Backspace
                case 0x25 when (modifiers & Modifiers.Alt) != 0: GoBack(inst); break;  // Alt+←
                case 0x24: GoTo(inst, 0); break;                                        // Home
                case 0x23: ScrollToEnd(inst); break;                                    // End
                case 0xBB: case 0x6B: if (ctrl) SetZoom(inst, v.Zoom * 1.1); break;     // Ctrl +
                case 0xBD: case 0x6D: if (ctrl) SetZoom(inst, v.Zoom / 1.1); break;     // Ctrl −
                case 0x30: case 0x60: if (ctrl) SetZoom(inst, 1); break;                // Ctrl 0
            }
        }

        // Bar buttons, from the right (clear of the resize grip): open in its own app, +, the zoom (back to 100%), −.
        private const float Btn = 24, ZoomLabel = 46, BackW = 24;
        private static float OpenX(PluginInstance i) => (float)i.Width - 18 - Btn;
        private static float PlusX(PluginInstance i) => OpenX(i) - Btn - 4;
        private static float ZoomX(PluginInstance i) => PlusX(i) - ZoomLabel;
        private static float MinusX(PluginInstance i) => ZoomX(i) - Btn;

        protected override void OnPointer(PluginInstance inst, PointerArgs e)
        {
            var v = V(inst);
            bool onBar = e.Y >= inst.Height - Bar;
            switch (e.Kind)
            {
                case "down" when e.Button == 1 && onBar:
                    if (e.X >= OpenX(inst)) { if (v.Path != null) OpenFile(v.Path); return; }
                    if (e.X >= PlusX(inst)) { SetZoom(inst, v.Zoom * 1.25); return; }
                    if (e.X >= ZoomX(inst)) { SetZoom(inst, 1); return; }
                    if (e.X >= MinusX(inst)) { SetZoom(inst, v.Zoom / 1.25); return; }
                    if (e.X < BackW && v.Recents.Count > 0) { GoBack(inst); return; }
                    if (DateTime.UtcNow - v.LastBarClick < TimeSpan.FromMilliseconds(500) && v.Path != null) OpenFile(v.Path);
                    v.LastBarClick = DateTime.UtcNow;
                    v.BarPressed = true; v.PressX = e.X; v.PressY = e.Y;
                    break;
                case "down" when e.Button == 1:
                    v.ContentPressed = true; v.PressX = e.X; v.PressY = e.Y;
                    break;
                case "move" when v.BarPressed && v.Path != null && (Math.Abs(e.X - v.PressX) > 6 || Math.Abs(e.Y - v.PressY) > 6):
                    v.BarPressed = false;
                    inst.BeginDrag(new[] { v.Path }); // drag the file out
                    break;
                case "up":
                    bool click = v.ContentPressed && e.Button == 1 && Math.Abs(e.X - v.PressX) <= 5 && Math.Abs(e.Y - v.PressY) <= 5;
                    v.BarPressed = v.ContentPressed = false;
                    if (click) ClickContent(inst, e.X, e.Y);
                    break;
                case "leave":
                    v.BarPressed = v.ContentPressed = false;
                    break;
            }
        }

        /// <summary>A click in the document: follows a link under it.</summary>
        private void ClickContent(PluginInstance inst, double x, double y)
        {
            var v = V(inst);
            if (v.Blocks.Count == 0 || v.Kind == Kind.Pdf) return;
            var c = ContextFor(inst);
            if (y >= inst.Height - Bar) return;
            double by = Top0 - v.TopOffset;
            for (int i = v.Top; i < v.Blocks.Count && by < inst.Height; i++)
            {
                double h = HeightOf(inst, c, i);
                if (y >= by && y < by + h)
                {
                    string target = null;
                    try { target = v.Blocks[i].LinkAt(c, x - Pad, y - by); }
                    catch (Exception ex) { Log("Link lookup failed: " + ex.Message); }
                    if (target != null) FollowLink(inst, target);
                    return;
                }
                by += h;
            }
        }

        /// <summary>
        /// A link: "#heading" scrolls there; web and mail addresses open in their usual app; a file (relative to the
        /// document) opens here if it's a document this viewer shows, otherwise as if double-clicked.
        /// </summary>
        private void FollowLink(PluginInstance inst, string target)
        {
            var v = V(inst);
            target = target.Trim();
            if (target.Length == 0) return;
            if (target.StartsWith("#"))
            {
                string id = Uri.UnescapeDataString(target.Substring(1));
                int at = v.Blocks.FindIndex(b => b.Anchor != null && string.Equals(b.Anchor, id, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) GoTo(inst, at);
                return;
            }
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https" || uri.Scheme == "mailto"))
            {
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
                catch (Exception ex) { Log("Opening the link failed: " + ex.Message); }
                return;
            }
            string file = uri != null && uri.IsFile ? uri.LocalPath : null;
            if (file == null)
            {
                string rel = target.Split('#')[0];
                if (rel.Length == 0 || rel.IndexOf(':') > 1) return; // another scheme: not followed
                try { file = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(v.Path) ?? "", Uri.UnescapeDataString(rel.Replace('/', '\\')))); }
                catch { return; }
            }
            if (file.StartsWith(@"\\") || AssocIsDangerous(Path.GetExtension(file) ?? "")) { AskThenOpen(file); return; } // a program, or another computer: not on one click
            if (Directory.Exists(file)) OpenFile(file);              // a folder: as if double-clicked
            else if (!File.Exists(file)) Log("Link to a missing file: " + file);
            else if (IsDocumentType(file)) Open(inst, file);         // another document: here (‹ goes back)
            else OpenFile(file);                                     // anything else: its usual app
        }

        /// <summary>The document may come from anywhere, and its link's text can say anything: shows where it really goes first.</summary>
        private void AskThenOpen(string file)
        {
            new System.Threading.Thread(() =>
            {
                const uint OkCancel = 1, Warning = 0x30, SecondIsDefault = 0x100, Topmost = 0x40000, Foreground = 0x10000;
                if (MessageBox(IntPtr.Zero, $"This link opens:\n\n{file}\n\nOpen it only if you trust this document.", "Document viewer", OkCancel | Warning | SecondIsDefault | Topmost | Foreground) == 1)
                    Post(() => { if (File.Exists(file) || Directory.Exists(file)) OpenFile(file); else Log("Link to a missing file: " + file); });
            }) { IsBackground = true, Name = "Link question" }.Start();
        }

        [System.Runtime.InteropServices.DllImport("user32", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "MessageBoxW")]
        private static extern int MessageBox(IntPtr owner, string text, string title, uint type);
        /// <summary>Windows' own list of file types that can do harm when opened (programs, scripts, shortcuts…).</summary>
        [System.Runtime.InteropServices.DllImport("shlwapi", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "AssocIsDangerous")]
        private static extern bool AssocIsDangerous(string extension);

        private static bool IsDocumentType(string path)
        {
            string ext = Path.GetExtension(path) ?? "";
            return KindOf(path) != Kind.Text || ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) || ext.Equals(".log", StringComparison.OrdinalIgnoreCase);
        }

        // ───────────────────────── Drawing ─────────────────────────

        private void Draw(PluginInstance inst)
        {
            var v = V(inst);
            float w = (float)inst.Width, h = (float)inst.Height;
            var ops = new List<DrawOp> { DrawOp.RoundRect(0, 0, w, h, 8, v.Kind == Kind.Pdf && v.Path != null ? 0xFF2A2E36 : 0xFF181C24) };
            string place = "";

            if (v.Error != null || v.Path == null || v.Notice != null)
                ops.Add(DrawOp.Label(v.Error ?? v.Notice ?? "Drop a document here (text, Markdown or PDF)", Pad, Top0, w - 2 * Pad, h - Bar - Top0, 12, 0xFF9AA6BC, align: 1, wrap: true));
            else if (v.Blocks.Count > 0)
            {
                var c = ContextFor(inst);
                double side = v.Kind == Kind.Pdf ? PdfPad : Pad;
                double y = Top0 - v.TopOffset, bottom = h - Bar;
                int last = v.Top, current = v.Top; // current: the block a third of the way down (what the place says)
                double third = Top0 + (h - Bar - Top0) / 3;
                for (int i = v.Top; i < v.Blocks.Count && y < bottom; i++)
                {
                    double bh = HeightOf(inst, c, i);
                    try { v.Blocks[i].Draw(c, ops, side - (v.Kind == Kind.Pdf ? v.ScrollX : 0), y, bh); }
                    catch (Exception ex) { Log("Drawing failed: " + ex.Message); }
                    last = i;
                    if (y <= third) current = i;
                    y += bh;
                }
                v.Pictures?.Keep(v.Top, last);
                if (v.Truncated) ops.Add(DrawOp.Label("(only the first 2 MB are shown)", Pad, h - Bar - 18, w - 2 * Pad, 16, 10, 0xFFE0A050, align: 2));
                if (v.Blocks.Count > 1)
                {
                    float track = h - Bar - Top0 - 4, pos = (float)v.Top / (v.Blocks.Count - 1);
                    ops.Add(DrawOp.RoundRect(w - 5, Top0 + pos * (track - 24), 3, 24, 1.5f, 0x50FFFFFF));
                }
                place = v.Kind == Kind.Pdf ? $"page {current + 1} / {v.Blocks.Count}"
                      : v.Kind == Kind.Text ? $"line {v.Top + 1} / {v.Blocks.Count}"
                      : $"{(int)Math.Round(100.0 * v.Top / Math.Max(1, v.Blocks.Count - 1))}%";
            }

            // The bar goes on last, over an opaque band (content scrolled partly out of view would show through it).
            uint band = 0xFF181C24;
            float by = h - Bar;
            ops.Add(DrawOp.RoundRect(0, by, w, Bar, 8, band));
            ops.Add(DrawOp.Rect(0, by, w, 8, band)); // square top corners
            ops.Add(DrawOp.Rect(0, by, w, 1, 0x30FFFFFF));
            float nameRight = MinusX(inst) - 70, nameLeft = v.Recents.Count > 0 ? BackW : Pad;
            if (v.Recents.Count > 0) ops.Add(DrawOp.Label("‹", 2, by, BackW - 4, Bar, 16, 0xFFB8C2D6, align: 1)); // back to the previous document
            ops.Add(DrawOp.Label(v.Path == null ? "Document viewer" : Path.GetFileName(v.Path), nameLeft, by, Math.Max(20, nameRight - nameLeft), Bar, 11.5f, inst.Focused ? 0xFFE6ECF8 : 0xFFAAB4C8, bold: true));
            if (place.Length > 0) ops.Add(DrawOp.Label(place, nameRight, by, 66, Bar, 10, 0xFF7D889C, align: 2));
            if (v.Path != null)
            {
                uint glyph = 0xFFB8C2D6;
                ops.Add(DrawOp.Label("−", MinusX(inst), by, Btn, Bar, 14, glyph, align: 1));
                ops.Add(DrawOp.Label($"{Math.Round(v.Zoom * 100)}%", ZoomX(inst), by, ZoomLabel, Bar, 10, Math.Abs(v.Zoom - 1) < 0.001 ? 0xFF7D889C : glyph, align: 1));
                ops.Add(DrawOp.Label("+", PlusX(inst), by, Btn, Bar, 14, glyph, align: 1));
                ops.Add(DrawOp.Label("↗", OpenX(inst), by, Btn, Bar, 13, glyph, align: 1));
            }
            if (inst.Focused) ops.Add(DrawOp.Outline(0.5f, 0.5f, w - 1, h - 1, 8, 0x60609CFF));
            inst.Present(ops);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args) => new DocumentViewerPlugin().Run(args);
    }
}
