using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.LiveWindows;
using InfiniDesktop.Plugins;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// #12 (Phase 23): live window pictures. A captured window's frames sit in two shared textures (see
    /// <see cref="WindowCapture"/>); each canvas opens them on its own device once and draws the newest. A DWM-thumbnail
    /// picture is drawn by Windows on top, so the canvas only draws its panel.
    /// </summary>
    internal sealed partial class CanvasRenderer
    {
        /// <summary>The Direct3D device this renderer's target draws with (set by the app; it changes after a device loss).</summary>
        public Func<ID3D11Device> RenderDevice { get; set; }

        private readonly Dictionary<WindowCapture, (int generation, ID3D11Device device, ID2D1Bitmap[] bitmaps)> _liveBitmaps =
            new Dictionary<WindowCapture, (int, ID3D11Device, ID2D1Bitmap[])>();

        private void DrawLiveWindow(ID2D1RenderTarget rt, HostedInstance inst, Rect rect)
        {
            var lw = inst.Window;
            lw.LastDrawn = Environment.TickCount;
            _brush.Color = new Color4(0.06f, 0.07f, 0.09f, 1f);
            rt.FillRoundedRectangle(new RoundedRectangle(rect, 6, 6), _brush);

            string note = null;
            if (lw.Error != null) note = lw.Error;
            else if (lw.Mode == LiveMode.Thumbnail) note = "Live (DWM thumbnail): shown on the canvas itself";
            else if (lw.Capture == null || !lw.Capture.HasFrame) note = "Waiting for the window's picture…";
            else if (LiveBitmap(rt, lw.Capture) is ID2D1Bitmap bitmap)
            {
                var cap = lw.Capture;
                double s = Math.Min(rect.Width / cap.Width, rect.Height / cap.Height);
                float w = (float)(cap.Width * s), h = (float)(cap.Height * s);
                float x = rect.X + (rect.Width - w) / 2, y = rect.Y + (rect.Height - h) / 2;
                rt.DrawBitmap(bitmap, new Vortice.RawRectF(x, y, x + w, y + h), 1f, BitmapInterpolationMode.Linear, null);
            }
            else note = "The picture can't be shown here";

            if (note != null)
            {
                _brush.Color = new Color4(0.75f, 0.79f, 0.87f, 0.85f);
                rt.DrawText(note, PluginFont(11, false, 1, 1, true), new Rect(rect.X + 8, rect.Y, Math.Max(10, rect.Width - 16), rect.Height), _brush);
            }
            if (lw.Minimized && lw.Mode == LiveMode.Capture) DrawStatusBanner(rt, rect, "Minimized: its last picture", true);
        }

        /// <summary>#61: on the corner map, the captured frame itself, else the small picture the maps share (a DWM thumbnail's
        /// is drawn by the window once a second); a panel otherwise (already drawn).</summary>
        private void DrawLiveOnMap(ID2D1RenderTarget rt, HostedInstance inst, Rect m)
        {
            var lw = inst.Window;
            ID2D1Bitmap bitmap = null;
            int w = 0, h = 0;
            if (lw.Capture != null && lw.Capture.HasFrame && LiveBitmap(rt, lw.Capture) is ID2D1Bitmap live) { bitmap = live; (w, h) = (lw.Capture.Width, lw.Capture.Height); }
            else if (lw.MapPixels is Shell.IconPixels px && PluginBitmap(rt, px) is ID2D1Bitmap small) { bitmap = small; (w, h) = (px.Width, px.Height); }
            if (bitmap == null || w <= 0 || h <= 0) return;
            double s = Math.Min(m.Width / w, m.Height / h);
            float dw = (float)(w * s), dh = (float)(h * s), x = m.X + (m.Width - dw) / 2, y = m.Y + (m.Height - dh) / 2;
            rt.DrawBitmap(bitmap, new Vortice.RawRectF(x, y, x + dw, y + dh), 1f, BitmapInterpolationMode.Linear, null);
        }

        /// <summary>The capture's newest frame as a bitmap on this target's device (opened once per texture pair).</summary>
        private ID2D1Bitmap LiveBitmap(ID2D1RenderTarget rt, WindowCapture cap)
        {
            var device = RenderDevice?.Invoke();
            var handles = cap.SharedHandles;
            if (device == null || handles == null) return null;
            int generation = cap.Generation;
            if (!_liveBitmaps.TryGetValue(cap, out var entry) || entry.generation != generation || entry.device != device)
            {
                if (entry.bitmaps != null) foreach (var b in entry.bitmaps) b?.Dispose();
                _liveBitmaps.Remove(cap);
                var bitmaps = new ID2D1Bitmap[handles.Length];
                try
                {
                    // Opaque: windows drawn with GDI leave alpha at 0 (premultiplied, they'd be invisible).
                    var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore));
                    for (int i = 0; i < handles.Length; i++)
                        using (var texture = device.OpenSharedResource<ID3D11Texture2D>(handles[i]))
                        using (var surface = texture.QueryInterface<IDXGISurface>())
                            bitmaps[i] = rt.CreateSharedBitmap(surface, props);
                }
                catch (Exception ex)
                {
                    foreach (var b in bitmaps) b?.Dispose();
                    Log.Info($"Live window picture couldn't be opened: {ex.Message}");
                    return null;
                }
                _liveBitmaps[cap] = entry = (generation, device, bitmaps);
            }
            int front = cap.Front;
            return front >= 0 && front < entry.bitmaps.Length ? entry.bitmaps[front] : null;
        }

        /// <summary>Pictures of captures that ended (or were replaced) let go of their textures.</summary>
        private void EvictLiveBitmaps(bool all)
        {
            foreach (var kv in _liveBitmaps.Where(kv => all || kv.Key.SharedHandles == null).ToList())
            {
                foreach (var b in kv.Value.bitmaps) b?.Dispose();
                _liveBitmaps.Remove(kv.Key);
            }
        }
    }
}
