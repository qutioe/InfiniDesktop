using System;
using System.Drawing;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Off-screen surfaces for one desktop transition (design doc §5.3), all compatible with the main render target so
    /// they share its brushes and icon bitmaps:
    ///   Outgoing: a snapshot of the old desktop, taken once when navigation starts;
    ///   Incoming: the new desktop, redrawn every frame (icons keep loading in during the transition);
    ///   Blur chain: the incoming image halved three times. Scaled back up, that reads as a soft blur. It's cheap, and works
    ///     on Direct2D 1.0 / Windows 7 (Phase 3 draft D9; a real Gaussian blur effect needs D2D 1.1).
    /// Every layer keeps the full DIP size, so drawing code is identical; only the pixel resolution differs.
    /// </summary>
    internal sealed class TransitionLayers : IDisposable
    {
        public ID2D1BitmapRenderTarget Outgoing { get; }
        public ID2D1BitmapRenderTarget Incoming { get; }
        private readonly ID2D1BitmapRenderTarget[] _blur;
        private readonly SizeF _dipSize;

        /// <param name="halvings">Blur chain length (0 = no blur; 3, the default look, ends at 1/8 resolution).</param>
        public TransitionLayers(ID2D1RenderTarget rt, int halvings = 3)
        {
            _dipSize = new SizeF(rt.Size.Width, rt.Size.Height);
            var px = rt.PixelSize;
            Outgoing = rt.CreateCompatibleRenderTarget(_dipSize, new Size(px.Width, px.Height), null, CompatibleRenderTargetOptions.None);
            Incoming = rt.CreateCompatibleRenderTarget(_dipSize, new Size(px.Width, px.Height), null, CompatibleRenderTargetOptions.None);
            _blur = new ID2D1BitmapRenderTarget[Math.Max(0, Math.Min(6, halvings))];
            for (int i = 0; i < _blur.Length; i++)
            {
                int div = 2 << i; // 1/2, 1/4, 1/8 … resolution
                _blur[i] = rt.CreateCompatibleRenderTarget(_dipSize, new Size(Math.Max(1, px.Width / div), Math.Max(1, px.Height / div)), null, CompatibleRenderTargetOptions.None);
            }
        }

        /// <summary>Downsamples the current Incoming image through the chain; returns the softest version (Incoming itself without a chain).</summary>
        public ID2D1Bitmap BlurIncoming()
        {
            var source = Incoming.Bitmap;
            var full = new Vortice.RawRectF(0, 0, _dipSize.Width, _dipSize.Height);
            foreach (var level in _blur)
            {
                level.BeginDraw();
                level.Clear(new Color4(0f, 0f, 0f, 0f));
                level.DrawBitmap(source, full, 1f, BitmapInterpolationMode.Linear, null);
                level.EndDraw();
                source = level.Bitmap;
            }
            return source;
        }

        public void Dispose()
        {
            Outgoing.Dispose();
            Incoming.Dispose();
            foreach (var b in _blur) b.Dispose();
        }
    }
}
