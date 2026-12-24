using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using InfiniDesktop.PluginSdk;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DualTest
{
    /// <summary>
    /// DualTest as an InfiniDesktop plugin. The card reaches the canvas in one of three ways, switched with the card's
    /// "Picture" button (and remembered with the instance):
    /// - display list: the card's list goes to InfiniDesktop, which draws it;
    /// - shared memory: the app draws the card on the GPU, reads the changed part back and writes it into shared memory;
    /// - GPU texture: the app draws the card into one of two shared textures InfiniDesktop shows directly.
    /// </summary>
    internal sealed class DualTestPlugin : PluginBase
    {
        public override string Name => "DualTest";

        private sealed class View
        {
            public PluginInstance Inst;
            public readonly TestCard Card = new TestCard();
            public Delivery Delivery = Delivery.DisplayList;
            public bool Rebuild = true, Dirty = true;
            public int PixelW, PixelH, LastFps = -1, StatusFps = -1;
            // Shared memory: one texture to draw into, one the CPU reads, and the shared picture.
            public ID3D11Texture2D Texture, Staging;
            public SharedPicture Picture;
            // GPU texture: two shared textures, one shown while the other is drawn.
            public ID3D11Texture2D[] Textures;
            public int TextureId, Back;
            // A Direct2D target and renderer per texture.
            public ID2D1RenderTarget[] Targets;
            public OpRenderer[] Renderers;
        }

        private readonly Dictionary<PluginInstance, View> _views = new Dictionary<PluginInstance, View>();
        private Timer _timer;

        protected override void OnAttach(PluginInstance inst)
        {
            var v = new View { Inst = inst };
            if (Enum.TryParse(inst.State, out Delivery saved) && saved != Delivery.Window) v.Delivery = saved;
            if (!IsLocal) v.Delivery = Delivery.DisplayList; // pictures and textures don't travel to another computer
            _views[inst] = v;
            Status.Write(v.Card, v.Delivery, plugin: true);
            // 15 ms: the system timer ticks every 15.6 ms, so 16 would mean every other tick. The same in every mode.
            if (_timer == null) _timer = new Timer(_ => Post(Tick), null, 0, 15);
        }

        protected override void OnDetach(PluginInstance inst)
        {
            if (_views.TryGetValue(inst, out var v)) { Release(v); _views.Remove(inst); }
            if (_views.Count == 0) { _timer?.Dispose(); _timer = null; }
        }

        protected override void OnResize(PluginInstance inst) { if (_views.TryGetValue(inst, out var v)) { v.Rebuild = true; v.Dirty = true; } }
        protected override void OnVisibility(PluginInstance inst) { if (_views.TryGetValue(inst, out var v)) v.Dirty = true; }
        protected override void OnTextureLost(int id) { foreach (var v in _views.Values) if (v.TextureId == id) v.Rebuild = true; }

        protected override void OnPointer(PluginInstance inst, PointerArgs e)
        {
            if (e.Kind != "down" || e.Button != 1 || !_views.TryGetValue(inst, out var v)) return;
            long received = Stopwatch.GetTimestamp();
            switch (TestCard.HitTest(e.X, e.Y, inst.Width, canSwitch: IsLocal))
            {
                case "press":
                    v.Card.On = !v.Card.On;
                    v.Card.Presses++;
                    Frame(v); // at once, not at the next tick: as fast as this mode can answer
                    long handedOver = Stopwatch.GetTimestamp();
                    v.Card.LastResponseMs = (handedOver - received) * 1000.0 / Stopwatch.Frequency;
                    Status.Write(v.Card, v.Delivery, plugin: true, received, handedOver);
                    v.Dirty = true; // the "last press" line
                    break;
                case "picture":
                    v.Delivery = v.Delivery == Delivery.DisplayList ? Delivery.SharedMemory : v.Delivery == Delivery.SharedMemory ? Delivery.GpuTexture : Delivery.DisplayList;
                    inst.SaveState(v.Delivery.ToString());
                    v.Rebuild = v.Dirty = true;
                    Frame(v);
                    Status.Write(v.Card, v.Delivery, plugin: true);
                    break;
                case "animation":
                    v.Card.Animating = !v.Card.Animating;
                    v.Dirty = true;
                    Frame(v);
                    Status.Write(v.Card, v.Delivery, plugin: true);
                    break;
            }
        }

        private void Tick()
        {
            foreach (var v in new List<View>(_views.Values))
            {
                if (!v.Inst.Visible) continue; // nothing to draw for a frame nobody sees
                // Animating: a frame every tick. Still: only when something changed (a press, a new per-second count).
                if (!v.Card.Animating && !v.Dirty && v.LastFps == v.Card.FramesPerSecond) continue;
                try
                {
                    Frame(v);
                    // Once a second, after the frame (never inside a press's timing): the probe finds us.
                    if (v.StatusFps != v.Card.FramesPerSecond) { v.StatusFps = v.Card.FramesPerSecond; Status.Write(v.Card, v.Delivery, plugin: true); }
                }
                catch (Exception ex)
                {
                    Log("DualTest: starting over after " + ex.Message); // our GPU device was lost
                    foreach (var other in _views.Values) { Release(other); other.Rebuild = true; }
                    Gpu.Reset();
                }
            }
        }

        private void Frame(View v)
        {
            v.LastFps = v.Card.FramesPerSecond;
            v.Dirty = false;
            v.Card.Counted();
            var ops = v.Card.Build(v.Inst.Width, v.Inst.Height, v.Delivery, canSwitch: IsLocal);
            if (v.Delivery == Delivery.DisplayList)
            {
                if (v.Rebuild) Release(v);
                v.Rebuild = false;
                v.Inst.Present(ops);
                return;
            }
            int pw = Math.Max(16, Math.Min(4096, (int)Math.Round(v.Inst.Width * v.Inst.Scale)));
            int ph = Math.Max(16, Math.Min(4096, (int)Math.Round(v.Inst.Height * v.Inst.Scale)));
            if (v.Rebuild || pw != v.PixelW || ph != v.PixelH) Build(v, pw, ph);
            float scale = (float)v.Inst.Scale;

            if (v.Delivery == Delivery.GpuTexture)
            {
                int i = v.Back;
                Draw(v, i, ops, scale);
                Gpu.Context.Flush(); // on its way to the GPU before InfiniDesktop draws it
                PresentTexture(v.TextureId, i);
                v.Back = 1 - i;
                return;
            }

            // Shared memory: draw, copy to the CPU-readable texture, and write the rows into the shared picture.
            Draw(v, 0, ops, scale);
            Gpu.Context.CopyResource(v.Staging, v.Texture);
            var mapped = Gpu.Context.Map(v.Staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var pixels = v.Picture.BeginWrite();
                int rowBytes = v.PixelW * 4;
                var row = new byte[rowBytes];
                for (int y = 0; y < v.PixelH; y++)
                {
                    Marshal.Copy(mapped.DataPointer + y * mapped.RowPitch, row, 0, rowBytes);
                    Marshal.Copy(row, 0, pixels + y * v.Picture.Stride, rowBytes);
                }
                v.Picture.EndWrite();
            }
            finally { Gpu.Context.Unmap(v.Staging, 0); }
        }

        private void Draw(View v, int i, List<DrawOp> ops, float scale)
        {
            var rt = v.Targets[i];
            rt.BeginDraw();
            rt.Clear(new Color4(0, 0, 0, 0));
            v.Renderers[i].Draw(ops, scale);
            var hr = rt.EndDraw();
            if (hr.Failure) throw new InvalidOperationException($"drawing failed (0x{hr.Code:X8})");
        }

        private void Build(View v, int pw, int ph)
        {
            Release(v);
            Gpu.Ensure();
            v.PixelW = pw;
            v.PixelH = ph;
            if (v.Delivery == Delivery.GpuTexture)
            {
                v.Textures = new ID3D11Texture2D[2];
                v.Targets = new ID2D1RenderTarget[2];
                v.Renderers = new OpRenderer[2];
                var handles = new IntPtr[2];
                for (int i = 0; i < 2; i++)
                {
                    v.Textures[i] = Gpu.Texture(pw, ph, shared: true);
                    using (var r = v.Textures[i].QueryInterface<IDXGIResource>()) handles[i] = r.SharedHandle;
                    v.Targets[i] = Gpu.Target(v.Textures[i]);
                    v.Renderers[i] = new OpRenderer(v.Targets[i]);
                }
                v.TextureId = ShareTexture(pw, ph, handles[0], handles[1]);
                v.Back = 0;
                ShowPicture(v, v.TextureId);
            }
            else
            {
                v.Texture = Gpu.Texture(pw, ph, shared: false);
                v.Staging = Gpu.Staging(pw, ph);
                v.Targets = new[] { Gpu.Target(v.Texture) };
                v.Renderers = new[] { new OpRenderer(v.Targets[0]) };
                v.Picture = CreateSharedPicture(pw, ph);
                ShowPicture(v, v.Picture.Id);
            }
            v.Rebuild = false;
        }

        /// <summary>The display list of a picture mode: just the picture, over the whole frame (sent once, not per frame).</summary>
        private static void ShowPicture(View v, int id) =>
            v.Inst.Present(new List<DrawOp> { DrawOp.Picture(id, 0, 0, (float)v.Inst.Width, (float)v.Inst.Height) });

        private void Release(View v)
        {
            if (v.Renderers != null) foreach (var r in v.Renderers) r?.Dispose();
            if (v.Targets != null) foreach (var t in v.Targets) t?.Dispose();
            if (v.Textures != null) foreach (var t in v.Textures) t?.Dispose();
            v.Texture?.Dispose(); v.Staging?.Dispose(); v.Picture?.Dispose();
            if (v.Picture != null) ReleaseImage(v.Picture.Id);
            v.Renderers = null; v.Targets = null; v.Textures = null; v.Texture = null; v.Staging = null; v.Picture = null;
            v.TextureId = 0;
            v.PixelW = v.PixelH = 0;
        }
    }
}
