using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using InfiniDesktop.Plugins;
using InfiniDesktop.Shell;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace InfiniDesktop.Rendering
{
    /// <summary>Phase 44: a small picture of a plugin window, for its button on Windows' taskbar; and its icon.</summary>
    internal sealed partial class CanvasRenderer
    {
        /// <summary>The size of a w×h window's picture within maxW×maxH, keeping its shape (never enlarged).</summary>
        internal static (int w, int h) PictureSize(double w, double h, int maxW, int maxH)
        {
            if (!(w > 0) || !(h > 0) || maxW < 1 || maxH < 1) return (Math.Max(1, maxW), Math.Max(1, maxH));
            double s = Math.Min(1, Math.Min(maxW / w, maxH / h));
            return (Math.Max(1, Math.Min(maxW, (int)Math.Round(w * s))), Math.Max(1, Math.Min(maxH, (int)Math.Round(h * s))));
        }

        /// <summary>
        /// The window's content as it is now, as a 32-bit bitmap (the caller frees it with DeleteObject), or zero. Drawn by
        /// Direct2D into an off-screen target that shares this renderer's bitmaps, then copied out through GDI.
        /// </summary>
        public IntPtr WindowPicture(ID2D1RenderTarget rt, HostedInstance inst, int maxW, int maxH)
        {
            double w = inst.Width, h = inst.Height;
            var (pw, ph) = PictureSize(w, h, maxW, maxH);
            IntPtr result = IntPtr.Zero;
            using (var target = rt.CreateCompatibleRenderTarget(new SizeF((float)w, (float)h), new Size(pw, ph), null, CompatibleRenderTargetOptions.GdiCompatible))
            {
                target.BeginDraw();
                bool ended = false;
                try
                {
                    target.Clear(PluginPanel);
                    var all = new RectangleF(0, 0, (float)w, (float)h);
                    if (inst.Ops != null) DrawDisplayList(target, inst.Ops, inst.Process, all);
                    else DrawPluginStandIn(target, inst, all);
                    using (var gdi = target.QueryInterface<ID2D1GdiInteropRenderTarget>())
                    {
                        IntPtr source = gdi.GetDC(DcInitializeMode.Copy);
                        try { result = CopyToBitmap(source, pw, ph); }
                        finally { gdi.ReleaseDC(null); }
                    }
                    ended = true;
                    target.EndDraw();
                }
                catch (Exception) when (result != IntPtr.Zero) { DeleteObject(result); throw; }
                finally { if (!ended) try { target.EndDraw(); } catch (Exception) { } }
            }
            return result;
        }

        private static IntPtr CopyToBitmap(IntPtr source, int w, int h)
        {
            var info = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            IntPtr bitmap = CreateDIBSection(IntPtr.Zero, ref info, 0, out _, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) return IntPtr.Zero;
            IntPtr dc = CreateCompatibleDC(source);
            IntPtr old = SelectObject(dc, bitmap);
            BitBlt(dc, 0, 0, w, h, source, 0, 0, 0x00CC0020 /* SRCCOPY */);
            SelectObject(dc, old);
            DeleteDC(dc);
            return bitmap;
        }

        /// <summary>A plugin's icon at a size as an HICON (the caller destroys it), or zero if it has none.</summary>
        public IntPtr PluginIconHandle(PluginManifest manifest, int size)
        {
            var pixels = ManifestIcon(manifest);
            if (pixels == null || pixels.Bgra == null || pixels.Width < 1 || pixels.Height < 1) return IntPtr.Zero;
            var pin = GCHandle.Alloc(pixels.Bgra, GCHandleType.Pinned);
            try
            {
                using (var source = new Bitmap(pixels.Width, pixels.Height, pixels.Width * 4, PixelFormat.Format32bppPArgb, pin.AddrOfPinnedObject()))
                using (var scaled = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(scaled))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        double s = Math.Min((double)size / pixels.Width, (double)size / pixels.Height);
                        float w = (float)(pixels.Width * s), h = (float)(pixels.Height * s);
                        g.DrawImage(source, (size - w) / 2, (size - h) / 2, w, h);
                    }
                    return scaled.GetHicon();
                }
            }
            finally { pin.Free(); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }

        [DllImport("gdi32")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32")] private static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int fx, int fy, uint op);
    }
}
