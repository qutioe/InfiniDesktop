using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using InfiniDesktop.PluginSdk;

namespace ImageViewer
{
    /// <summary>
    /// Shows one image file, fitted to the instance (Phase 5, F1).
    ///   Drop an image on it (or "Show on canvas with Image viewer") to show it · wheel or ←/→ steps through the other
    ///   images in the same folder · double-click opens it in its usual app · drag it out to copy the file elsewhere.
    /// State: the image's path.
    /// </summary>
    internal sealed class ImageViewerPlugin : PluginBase
    {
        private static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff", ".ico" };
        private const float Caption = 22;

        private sealed class View
        {
            public string Path;
            public Bitmap Original;   // decoded once per file
            public int ImageId;       // stored at the size it's shown at
            public int StoredW, StoredH;
            public string Error;
            public bool Pressed, Hover;
            public double PressX, PressY;
            public int WheelRest;
            public DateTime LastClick;
        }

        public override string Name => "Image viewer";

        private static View V(PluginInstance i) => (View)(i.Tag ?? (i.Tag = new View()));

        protected override void OnAttach(PluginInstance inst)
        {
            if (!string.IsNullOrEmpty(inst.State) && File.Exists(inst.State)) Load(inst, inst.State, save: false);
            else Draw(inst);
        }

        protected override void OnDetach(PluginInstance inst)
        {
            var v = V(inst);
            if (v.ImageId != 0) ReleaseImage(v.ImageId);
            v.Original?.Dispose();
        }

        protected override void OnResize(PluginInstance inst) { Upload(inst); Draw(inst); }

        protected override void OnDrop(PluginInstance inst, IReadOnlyList<string> paths, double x, double y, Modifiers modifiers)
        {
            var image = paths.FirstOrDefault(IsImage);
            if (image != null) Load(inst, image, save: true);
        }

        protected override void OnWheel(PluginInstance inst, double x, double y, int delta, Modifiers modifiers)
        {
            var v = V(inst);
            if (Math.Sign(delta) != Math.Sign(v.WheelRest)) v.WheelRest = 0;
            v.WheelRest += delta; // touchpads and fine wheels send parts of a notch
            if (Math.Abs(v.WheelRest) < 120) return;
            v.WheelRest = 0;
            Step(inst, delta > 0 ? -1 : 1);
        }

        protected override void OnKey(PluginInstance inst, int virtualKey, bool down, Modifiers modifiers)
        {
            if (!down) return;
            if (virtualKey == 0x25 || virtualKey == 0x21) Step(inst, -1);      // ← / PgUp
            else if (virtualKey == 0x27 || virtualKey == 0x22) Step(inst, +1); // → / PgDn
            else if (virtualKey == 0x0D && V(inst).Path != null) OpenFile(V(inst).Path); // Enter
        }

        protected override void OnFocus(PluginInstance inst) => Draw(inst);

        protected override void OnPointer(PluginInstance inst, PointerArgs e)
        {
            var v = V(inst);
            switch (e.Kind)
            {
                case "down" when e.Button == 1:
                    v.Pressed = true; v.PressX = e.X; v.PressY = e.Y;
                    if (DateTime.UtcNow - v.LastClick < TimeSpan.FromMilliseconds(500) && v.Path != null) { OpenFile(v.Path); v.Pressed = false; }
                    v.LastClick = DateTime.UtcNow;
                    break;
                case "move" when v.Pressed && v.Path != null && (Math.Abs(e.X - v.PressX) > 6 || Math.Abs(e.Y - v.PressY) > 6):
                    v.Pressed = false;
                    inst.BeginDrag(new[] { v.Path }); // drag the file out (D4)
                    break;
                case "up": v.Pressed = false; break;
                case "move" when !v.Hover: v.Hover = true; Draw(inst); break;
                case "leave": v.Hover = false; Draw(inst); break;
            }
        }

        private static bool IsImage(string p) => File.Exists(p) && Extensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase);

        /// <summary>Next/previous image in the same folder, by name.</summary>
        private void Step(PluginInstance inst, int dir)
        {
            var v = V(inst);
            if (v.Path == null) return;
            string folder = Path.GetDirectoryName(v.Path);
            List<string> files;
            try { files = Directory.EnumerateFiles(folder).Where(IsImage).OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase).ToList(); }
            catch { return; }
            int i = files.FindIndex(f => string.Equals(f, v.Path, StringComparison.OrdinalIgnoreCase));
            if (files.Count < 2) return;
            Load(inst, files[((i < 0 ? 0 : i) + dir + files.Count) % files.Count], save: true);
        }

        private void Load(PluginInstance inst, string path, bool save)
        {
            var v = V(inst);
            v.Original?.Dispose();
            v.Original = null;
            v.Error = null;
            v.Path = path;
            inst.SetTitle(Path.GetFileName(path)); // Phase 36: shown in its title bar and the window lists
            try
            {
                using (var fromFile = Image.FromFile(path))
                {
                    var turn = Turn(fromFile);
                    v.Original = new Bitmap(fromFile); // a copy, so the file isn't kept locked
                    if (turn != RotateFlipType.RotateNoneFlipNone) v.Original.RotateFlip(turn);
                }
            }
            catch (Exception ex) { v.Error = "Can't show this file: " + ex.Message; }
            v.StoredW = v.StoredH = 0;
            Upload(inst);
            Draw(inst);
            if (save) inst.SaveState(path);
        }

        /// <summary>Which way up a photo goes (its EXIF orientation: phones save them as the sensor saw them).</summary>
        private static RotateFlipType Turn(Image image)
        {
            const int Orientation = 0x0112;
            if (Array.IndexOf(image.PropertyIdList, Orientation) < 0) return RotateFlipType.RotateNoneFlipNone;
            var value = image.GetPropertyItem(Orientation).Value;
            switch (value != null && value.Length >= 2 ? BitConverter.ToUInt16(value, 0) : 1)
            {
                case 2: return RotateFlipType.RotateNoneFlipX;
                case 3: return RotateFlipType.Rotate180FlipNone;
                case 4: return RotateFlipType.Rotate180FlipX;
                case 5: return RotateFlipType.Rotate90FlipX;
                case 6: return RotateFlipType.Rotate90FlipNone;
                case 7: return RotateFlipType.Rotate270FlipX;
                case 8: return RotateFlipType.Rotate270FlipNone;
                default: return RotateFlipType.RotateNoneFlipNone;
            }
        }

        private static (float x, float y, float w, float h) Fit(int iw, int ih, double bw, double bh)
        {
            double s = Math.Min(bw / iw, bh / ih);
            float w = (float)(iw * s), h = (float)(ih * s);
            return ((float)(bw - w) / 2, (float)(bh - h) / 2, w, h);
        }

        /// <summary>Stores the image at the pixel size it's shown at (sharp, and no bigger than needed).</summary>
        private void Upload(PluginInstance inst)
        {
            var v = V(inst);
            if (v.Original == null) return;
            var (_, _, w, h) = Fit(v.Original.Width, v.Original.Height, inst.Width, inst.Height);
            int pw = Math.Max(1, Math.Min(v.Original.Width, (int)Math.Ceiling(w * inst.Scale)));
            int ph = Math.Max(1, Math.Min(v.Original.Height, (int)Math.Ceiling(h * inst.Scale)));
            // Stay well inside the host's limits (and memory): at most 4096 pixels on the longer side.
            double cap = Math.Min(1.0, 4096.0 / Math.Max(pw, ph));
            pw = Math.Max(1, (int)(pw * cap)); ph = Math.Max(1, (int)(ph * cap));
            if (v.ImageId != 0 && pw == v.StoredW && ph == v.StoredH) return;
            using (var scaled = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.DrawImage(v.Original, 0, 0, pw, ph);
                }
                var data = scaled.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                var bytes = new byte[pw * ph * 4];
                for (int row = 0; row < ph; row++)
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + row * data.Stride, bytes, row * pw * 4, pw * 4);
                scaled.UnlockBits(data);
                int old = v.ImageId;
                v.ImageId = StoreImage(pw, ph, bytes);
                if (old != 0) ReleaseImage(old);
            }
            v.StoredW = pw; v.StoredH = ph;
        }

        private void Draw(PluginInstance inst)
        {
            var v = V(inst);
            float w = (float)inst.Width, h = (float)inst.Height;
            var ops = new List<DrawOp>();
            bool showing = v.Original != null && v.ImageId != 0;
            if (showing)
            {
                // No panel behind the picture: transparent parts of a PNG show the desktop itself (per-pixel alpha;
                // the host draws premultiplied BGRA as-is). At rest it's just the image, using the whole instance.
                var (x, y, iw, ih) = Fit(v.Original.Width, v.Original.Height, w, h);
                ops.Add(DrawOp.Picture(v.ImageId, x, y, iw, ih));
            }
            else
            {
                ops.Add(DrawOp.RoundRect(0, 0, w, h, 8, 0xFF141820));
                ops.Add(DrawOp.Label(v.Error ?? "Drop an image here", 12, 0, w - 24, h - Caption, 12, 0xFF9AA6BC, align: 1, wrap: true));
            }
            // The caption (name, size, hints) only while hovered, i.e. together with the host's frame bar at the top.
            if (v.Hover || !showing)
            {
                string caption = v.Path == null ? "Image viewer" : Path.GetFileName(v.Path) + (v.Original != null ? $"   {v.Original.Width}×{v.Original.Height}" : "");
                if (showing) ops.Add(DrawOp.RoundRect(0, h - Caption, w, Caption, 6, 0xD0141820));
                ops.Add(DrawOp.Label(caption, 10, h - Caption, w - 20, Caption, 11, 0xFFE6ECF8));
                if (v.Hover && v.Path != null)
                    ops.Add(DrawOp.Label("wheel / ← → : other images   ·   double-click: open", 10, h - Caption, w - 20, Caption, 10, 0xFF8E9AB2, align: 2));
            }
            inst.Present(ops);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args) => new ImageViewerPlugin().Run(args);
    }
}
