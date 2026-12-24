using System;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using D3D = Vortice.Direct3D;

namespace DualTest
{
    /// <summary>
    /// One Direct3D 11 device and Direct2D factory for the app, and targets on textures. Every mode that draws the card itself
    /// draws it the same way, with Direct2D on the GPU; only how the result reaches the screen differs.
    /// </summary>
    internal static class Gpu
    {
        public static ID3D11Device Device { get; private set; }
        public static ID3D11DeviceContext Context { get; private set; }
        public static ID2D1Factory D2D { get; private set; }

        public static void Ensure()
        {
            if (Device != null) return;
            D3D11.D3D11CreateDevice(IntPtr.Zero, D3D.DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { D3D.FeatureLevel.Level_11_0, D3D.FeatureLevel.Level_10_1, D3D.FeatureLevel.Level_10_0 }, out var device, out var context).CheckError();
            Device = device;
            Context = context;
            D2D = D2D1.D2D1CreateFactory<ID2D1Factory>(FactoryType.SingleThreaded);
        }

        /// <summary>Starts over after the device was lost (a driver reset): the next <see cref="Ensure"/> makes a new one.</summary>
        public static void Reset()
        {
            Context?.Dispose(); Device?.Dispose(); D2D?.Dispose();
            Context = null; Device = null; D2D = null;
        }

        /// <summary>A BGRA texture to draw into; shared (for InfiniDesktop) or not.</summary>
        public static ID3D11Texture2D Texture(int width, int height, bool shared) =>
            Device.CreateTexture2D(new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                MiscFlags = shared ? ResourceOptionFlags.Shared : ResourceOptionFlags.None,
            });

        /// <summary>A texture the CPU can read (for the shared-memory mode's copy back).</summary>
        public static ID3D11Texture2D Staging(int width, int height) =>
            Device.CreateTexture2D(new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read,
            });

        /// <summary>A Direct2D target on a texture (or a swap chain's buffer).</summary>
        public static ID2D1RenderTarget Target(ID3D11Texture2D texture)
        {
            using (var surface = texture.QueryInterface<IDXGISurface>())
                return D2D.CreateDxgiSurfaceRenderTarget(surface, new RenderTargetProperties(
                    new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied)));
        }
    }
}
