using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using InfiniDesktop.PluginSdk;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D3D = Vortice.Direct3D;

namespace GpuDemo
{
    /// <summary>
    /// Phase 25 (#54, docs/phase25-plugin-pictures-decisions.md): an example of a plugin drawing with the graphics card into
    /// textures InfiniDesktop shows directly (no copying). It renders a little animation with Direct2D on its own Direct3D
    /// device into two shared textures (one shown while the other is drawn), 60 times a second while visible, with a label
    /// from the display list on top (the two kinds layered).
    ///
    /// It survives graphics resets both ways: if its own device is lost it makes everything again, and if InfiniDesktop
    /// can't open its textures any more (OnTextureLost) it shares new ones. On another computer GPU textures can't work,
    /// so it says so.
    /// </summary>
    internal sealed class GpuDemoPlugin : PluginBase
    {
        public override string Name => "GPU demo";

        private sealed class View
        {
            public PluginInstance Inst;
            public ID3D11Texture2D[] Textures;
            public ID2D1RenderTarget[] Targets;
            public ID2D1SolidColorBrush[] Brushes;
            public int Id, Back, PixelW, PixelH;
            public bool Rebuild = true;
            public long Frames, FramesAtSecond;
            public DateTime SecondStarted = DateTime.UtcNow;
            public int Fps;
        }

        private readonly Dictionary<PluginInstance, View> _views = new Dictionary<PluginInstance, View>();
        private ID3D11Device _device;
        private ID3D11DeviceContext _context;
        private ID2D1Factory _d2d;
        private Timer _timer;
        private readonly DateTime _start = DateTime.UtcNow;

        protected override void OnAttach(PluginInstance inst)
        {
            var v = new View { Inst = inst };
            _views[inst] = v;
            if (!IsLocal) { PresentList(v, "A GPU texture can't come from another computer"); return; }
            // 15 ms: the system timer ticks every 15.6 ms, so 16 would mean every other tick (about 32 frames a second).
            if (_timer == null) _timer = new Timer(_ => Post(Tick), null, 0, 15);
        }

        protected override void OnDetach(PluginInstance inst)
        {
            if (_views.TryGetValue(inst, out var v)) { Release(v); _views.Remove(inst); }
            if (_views.Count == 0) { _timer?.Dispose(); _timer = null; }
        }

        protected override void OnResize(PluginInstance inst) { if (_views.TryGetValue(inst, out var v)) v.Rebuild = true; }

        protected override void OnTextureLost(int id)
        {
            foreach (var v in _views.Values) if (v.Id == id) v.Rebuild = true; // share new textures
        }

        private void Tick()
        {
            if (!IsLocal) return;
            foreach (var v in new List<View>(_views.Values))
            {
                if (!v.Inst.Visible) continue; // nothing to draw for a frame nobody sees
                try { Frame(v); }
                catch (Exception ex)
                {
                    // Our own device is gone (a driver reset, a GPU removed): start over with a new one.
                    Log("GPU demo: starting over after " + ex.Message);
                    foreach (var other in _views.Values) { Release(other); other.Rebuild = true; }
                    _context?.Dispose(); _device?.Dispose(); _d2d?.Dispose();
                    _context = null; _device = null; _d2d = null;
                }
            }
        }

        private void EnsureDevice()
        {
            if (_device != null) return;
            D3D11.D3D11CreateDevice(IntPtr.Zero, D3D.DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { D3D.FeatureLevel.Level_11_0, D3D.FeatureLevel.Level_10_1, D3D.FeatureLevel.Level_10_0 }, out _device, out _context).CheckError();
            _d2d = D2D1.D2D1CreateFactory<ID2D1Factory>(FactoryType.SingleThreaded);
        }

        /// <summary>Two shared textures at the instance's size in pixels, a Direct2D target on each, shared with InfiniDesktop.</summary>
        private void Build(View v)
        {
            Release(v);
            EnsureDevice();
            v.PixelW = Math.Max(16, Math.Min(4096, (int)Math.Round(v.Inst.Width * v.Inst.Scale)));
            v.PixelH = Math.Max(16, Math.Min(4096, (int)Math.Round(v.Inst.Height * v.Inst.Scale)));
            v.Textures = new ID3D11Texture2D[2];
            v.Targets = new ID2D1RenderTarget[2];
            v.Brushes = new ID2D1SolidColorBrush[2];
            var handles = new IntPtr[2];
            for (int i = 0; i < 2; i++)
            {
                v.Textures[i] = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = v.PixelW, Height = v.PixelH, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource, MiscFlags = ResourceOptionFlags.Shared,
                });
                using (var r = v.Textures[i].QueryInterface<IDXGIResource>()) handles[i] = r.SharedHandle;
                using (var surface = v.Textures[i].QueryInterface<IDXGISurface>())
                    v.Targets[i] = _d2d.CreateDxgiSurfaceRenderTarget(surface, new RenderTargetProperties(
                        new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied)));
                v.Brushes[i] = v.Targets[i].CreateSolidColorBrush(new Color4(1, 1, 1, 1));
            }
            v.Id = ShareTexture(v.PixelW, v.PixelH, handles[0], handles[1]);
            v.Rebuild = false;
            PresentList(v, null);
        }

        private void Frame(View v)
        {
            if (v.Rebuild || v.PixelW != Math.Max(16, Math.Min(4096, (int)Math.Round(v.Inst.Width * v.Inst.Scale)))) Build(v);
            int i = v.Back;
            var rt = v.Targets[i];
            var brush = v.Brushes[i];
            float w = v.PixelW, h = v.PixelH, t = (float)(DateTime.UtcNow - _start).TotalSeconds;
            rt.BeginDraw();
            rt.Clear(new Color4(0.06f, 0.08f, 0.12f, 1f));
            // A ring of turning squares, changing colour.
            var centre = new Vector2(w / 2, h / 2);
            float radius = Math.Min(w, h) * 0.32f, size = Math.Min(w, h) * 0.07f;
            for (int k = 0; k < 12; k++)
            {
                float a = t * 1.3f + k * (float)(Math.PI / 6);
                var p = centre + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * radius;
                float hue = (k / 12f + t * 0.1f) % 1f;
                brush.Color = Hsv(hue, 0.7f, 1f);
                rt.Transform = Matrix3x2.CreateRotation(a * 2, p);
                rt.FillRectangle(new System.Drawing.RectangleF(p.X - size / 2, p.Y - size / 2, size, size), brush);
            }
            rt.Transform = Matrix3x2.Identity;
            var hr = rt.EndDraw();
            if (hr.Failure) throw new InvalidOperationException($"drawing failed (0x{hr.Code:X8})");
            _context.Flush(); // the frame must be on its way to the GPU before InfiniDesktop draws it
            PresentTexture(v.Id, i);
            v.Back = 1 - i;

            v.Frames++;
            if ((DateTime.UtcNow - v.SecondStarted).TotalSeconds >= 1)
            {
                v.Fps = (int)(v.Frames - v.FramesAtSecond);
                v.FramesAtSecond = v.Frames;
                v.SecondStarted = DateTime.UtcNow;
                PresentList(v, null); // the label's count, once a second
            }
        }

        /// <summary>The display list: the texture, and a label drawn by InfiniDesktop on top of it.</summary>
        private void PresentList(View v, string message)
        {
            float w = (float)v.Inst.Width, h = (float)v.Inst.Height;
            var ops = new List<DrawOp> { DrawOp.Rect(0, 0, w, h, 0xFF101318) };
            if (message == null && v.Id != 0)
            {
                ops.Add(DrawOp.Picture(v.Id, 0, 0, w, h));
                ops.Add(DrawOp.RoundRect(8, h - 30, 210, 22, 6, 0xC0101318));
                ops.Add(DrawOp.Label($"GPU texture · {v.Fps} frames a second", 14, h - 30, 200, 22, 11, 0xFFE6E9EF));
            }
            else ops.Add(DrawOp.Label(message ?? "Starting…", 10, 0, w - 20, h, 12, 0xFF9AA6BC, align: 1, wrap: true));
            v.Inst.Present(ops);
        }

        private void Release(View v)
        {
            if (v.Id != 0) ReleaseImage(v.Id); // InfiniDesktop has them open too, until told
            v.Id = 0;
            if (v.Brushes != null) foreach (var b in v.Brushes) b?.Dispose();
            if (v.Targets != null) foreach (var t in v.Targets) t?.Dispose();
            if (v.Textures != null) foreach (var t in v.Textures) t?.Dispose();
            v.Brushes = null; v.Targets = null; v.Textures = null;
        }

        private static Color4 Hsv(float hue, float s, float value)
        {
            float c = value * s, x = c * (1 - Math.Abs(hue * 6 % 2 - 1)), m = value - c;
            float r, g, b;
            switch ((int)(hue * 6))
            {
                case 0: r = c; g = x; b = 0; break;
                case 1: r = x; g = c; b = 0; break;
                case 2: r = 0; g = c; b = x; break;
                case 3: r = 0; g = x; b = c; break;
                case 4: r = x; g = 0; b = c; break;
                default: r = c; g = 0; b = x; break;
            }
            return new Color4(r + m, g + m, b + m, 1);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args) => new GpuDemoPlugin().Run(args);
    }
}
