using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Plugins;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Phase 25 (#54, docs/phase25-plugin-pictures-decisions.md): plugins' shared-memory pictures and GPU textures.
    ///   • A shared picture is copied into a bitmap on this canvas's device when it changed, only the changed rectangle. A
    ///     copy made while the plugin was writing is redone on the next frame (<see cref="NeedsAnotherFrame"/>).
    ///   • A plugin's two shared textures are opened on this canvas's device once, and the newest one is drawn: no copy.
    ///     If they can't be opened (a graphics reset), the plugin is asked for new ones, and only its frame is blank.
    /// </summary>
    internal sealed partial class CanvasRenderer
    {
        private readonly Dictionary<SharedPictureView, (ID2D1Bitmap bitmap, long version)> _sharedBitmaps = new Dictionary<SharedPictureView, (ID2D1Bitmap, long)>();
        private readonly Dictionary<SharedTextureInfo, (ID3D11Device device, ID2D1Bitmap[] bitmaps)> _textureBitmaps = new Dictionary<SharedTextureInfo, (ID3D11Device, ID2D1Bitmap[])>();

        /// <summary>A shared picture was being written while copied: draw again soon (the app checks this after a frame).</summary>
        public bool NeedsAnotherFrame { get; set; }

        private ID2D1Bitmap SharedPictureBitmap(ID2D1RenderTarget rt, SharedPictureView picture)
        {
            if (picture.Disposed) return null;
            if (!_sharedBitmaps.TryGetValue(picture, out var entry))
            {
                try
                {
                    var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied));
                    entry = (rt.CreateBitmap(new System.Drawing.Size(picture.Width, picture.Height), IntPtr.Zero, 0, props), 0);
                }
                catch (Exception ex) { Log.Info($"Shared plugin picture {picture.Width}×{picture.Height} couldn't be made: {ex.Message}"); return null; }
                _sharedBitmaps[picture] = entry;
            }
            long version = picture.Version;
            if (entry.version != version)
            {
                long sequence = picture.Sequence;
                if ((sequence & 1) != 0) { NeedsAnotherFrame = true; return entry.bitmap; } // being written: the old pixels this frame
                var (x, y, w, h) = picture.DirtySince(entry.version);
                if (w > 0 && h > 0)
                {
                    try
                    {
                        CopyRect(entry.bitmap, x, y, w, h,
                                 picture.Pixels, picture.Stride, picture.Width, picture.Height);
                    }
                    catch (Exception ex) { Log.Info($"Shared plugin picture copy failed: {ex.Message}"); return entry.bitmap; }
                }
                if (picture.Sequence != sequence) NeedsAnotherFrame = true; // written meanwhile: copied again next frame
                else _sharedBitmaps[picture] = (entry.bitmap, version);
            }
            return entry.bitmap;
        }

        private ID2D1Bitmap TextureBitmap(ID2D1RenderTarget rt, SharedTextureInfo texture, PluginProcess process, int id)
        {
            if (texture.Disposed || texture.Lost) return null;
            var device = RenderDevice?.Invoke();
            if (device == null) return null;
            if (!_textureBitmaps.TryGetValue(texture, out var entry) || entry.device != device)
            {
                if (entry.bitmaps != null) foreach (var b in entry.bitmaps) b?.Dispose();
                var bitmaps = new ID2D1Bitmap[2];
                try
                {
                    var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied));
                    for (int i = 0; i < 2; i++)
                        using (var t = device.OpenSharedResource<ID3D11Texture2D>(texture.Handles[i]))
                        using (var s = t.QueryInterface<IDXGISurface>())
                            bitmaps[i] = rt.CreateSharedBitmap(s, props);
                }
                catch (Exception ex)
                {
                    foreach (var b in bitmaps) b?.Dispose();
                    _textureBitmaps.Remove(texture);
                    Log.Info($"Plugin texture {id} couldn't be opened: {ex.Message}");
                    Plugins?.TextureFailed(process, id);
                    return null;
                }
                _textureBitmaps[texture] = entry = (device, bitmaps);
            }
            return entry.bitmaps[texture.Front & 1];
        }

        private byte[] _rectBuffer = new byte[0];

        /// <summary>Copies a rectangle of the shared pixels into the bitmap: straight from memory for the whole picture, through
        /// a small buffer for a part (this Vortice exposes no rectangle-from-pointer copy).</summary>
        private void CopyRect(ID2D1Bitmap bitmap, int x, int y, int w, int h, IntPtr source, int pitch, int width, int height)
        {
            if (x == 0 && y == 0 && w == width && h == height) { bitmap.CopyFromMemory(source, pitch); return; }
            int rowBytes = w * 4;
            if (_rectBuffer.Length < rowBytes * h) _rectBuffer = new byte[rowBytes * h];
            for (int row = 0; row < h; row++)
                System.Runtime.InteropServices.Marshal.Copy(source + (y + row) * pitch + x * 4, _rectBuffer, row * rowBytes, rowBytes);
            bitmap.CopyFromMemory(new System.Drawing.Rectangle(x, y, w, h), _rectBuffer, rowBytes);
        }

        /// <summary>Bitmaps of shared pictures and textures that went away; all of them when the device does.</summary>
        private void EvictSharedSurfaces(bool all)
        {
            foreach (var kv in _sharedBitmaps.Where(kv => all || kv.Key.Disposed).ToList()) { kv.Value.bitmap.Dispose(); _sharedBitmaps.Remove(kv.Key); }
            foreach (var kv in _textureBitmaps.Where(kv => all || kv.Key.Disposed || kv.Key.Lost).ToList())
            {
                foreach (var b in kv.Value.bitmaps) b?.Dispose();
                _textureBitmaps.Remove(kv.Key);
            }
        }
    }
}
