using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using D3D = Vortice.Direct3D;

namespace InfiniDesktop.LiveWindows
{
    /// <summary>
    /// #12 (Phase 23, docs/phase23-live-windows-decisions.md): one window captured with Windows.Graphics.Capture. Windows
    /// draws every window on its own before combining them, so this gets the whole window even while covered.
    ///
    /// Frames arrive on a worker thread, on a capture device of our own; each is copied into one of two shared textures
    /// (double-buffered), which the canvas opens on its own device(s) and draws as a bitmap (see the renderer). Frames come
    /// only when the window's picture changes, and at most <see cref="MaxFps"/> a second; while nobody draws the picture
    /// (<see cref="Wanted"/> false) they're dropped.
    /// </summary>
    internal sealed class WindowCapture : IDisposable
    {
        public readonly IntPtr Hwnd;
        private GraphicsCaptureItem _item;
        private Direct3D11CaptureFramePool _pool;
        private GraphicsCaptureSession _session;
        private Windows.Graphics.SizeInt32 _poolSize;
        private readonly object _gate = new object();
        private ID3D11Texture2D[] _textures;
        private bool _disposed;

        /// <summary>Raised (worker thread) after a new frame is in <see cref="Front"/>, or when the window closed.</summary>
        public event Action FrameReady;

        /// <summary>The shared textures' handles, size and which one holds the latest frame. <see cref="Generation"/>
        /// changes when they're replaced (the window changed size): the renderer opens them again.</summary>
        public IntPtr[] SharedHandles { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public volatile int Front;
        public volatile int Generation;
        public volatile bool HasFrame;
        /// <summary>The window closed (or can't be captured any more).</summary>
        public volatile bool Closed;

        /// <summary>Frames per second at most; and whether the picture is being drawn at all (else frames are dropped).</summary>
        public volatile int MaxFps = 30;
        public volatile bool Wanted = true;

        private WindowCapture(IntPtr hwnd) { Hwnd = hwnd; }

        /// <summary>Starts capturing; throws with the reason if Windows won't (the window can't be captured).</summary>
        public static WindowCapture Start(IntPtr hwnd)
        {
            if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("Windows.Graphics.Capture isn't available on this Windows.");
            var c = new WindowCapture(hwnd);
            try { c.Begin(); }
            catch { c.Dispose(); throw; }
            return c;
        }

        private CaptureDevice _device; // the one this capture began with

        /// <summary>The graphics card was reset (a new driver, a hang): this capture gets no more frames; start another.</summary>
        public bool DeviceLost => _device != null && _device.Device.DeviceRemovedReason.Failure;

        private void Begin()
        {
            _item = CreateItem(Hwnd);
            _item.Closed += (s, e) => { Closed = true; FrameReady?.Invoke(); };
            var device = _device = CaptureDevice.Shared;
            _poolSize = _item.Size;
            // A minimized window reports nonsense (978×65524 was seen): start small; the first frame brings the real size.
            if (_poolSize.Width <= 0 || _poolSize.Height <= 0 || _poolSize.Width > 16384 || _poolSize.Height > 16384)
                _poolSize = new Windows.Graphics.SizeInt32 { Width = 64, Height = 64 };
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
            _pool.FrameArrived += OnFrameArrived;
            _session = _pool.CreateCaptureSession(_item);
            // These settings are newer than the capture itself: each is set from a method of its own, so on a Windows
            // without it the MissingMethodException (thrown when .NET compiles the caller, before any try runs) is caught
            // here and the capture goes on without it. On 22H2, MinUpdateInterval stopped every capture that way.
            if (!Try(() => NoCursor(_session))) Log.Info("Live window: this Windows can't leave the pointer out of captures");
            // No yellow border (Windows 11). Windows may refuse, or ask once; the capture works either way.
            if (!Try(() => NoBorder(_session))) Log.Info("Live window: the capture border stays");
            ApplyRate();
            _session.StartCapture();
        }

        /// <summary>Windows' own limit on how often frames come (24H2+); without it, the app's redraw limit is all there is.</summary>
        public void ApplyRate()
        {
            var session = _session;
            if (session != null) Try(() => MinInterval(session, TimeSpan.FromSeconds(1.0 / Math.Max(1, MaxFps))));
        }

        private static bool Try(Action a)
        {
            try { a(); return true; }
            catch (Exception) { return false; }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void NoCursor(GraphicsCaptureSession s) => s.IsCursorCaptureEnabled = false;   // 2004+
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void NoBorder(GraphicsCaptureSession s) => s.IsBorderRequired = false;         // Windows 11
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void MinInterval(GraphicsCaptureSession s, TimeSpan t) => s.MinUpdateInterval = t; // 24H2+

        private void OnFrameArrived(Direct3D11CaptureFramePool pool, object _)
        {
            // Every frame is kept (a copy on the graphics card is cheap): Windows sends one only when the window's picture
            // changes, so a dropped frame of a still window would never be replaced. The rate limit applies to redraws (the
            // app), and Windows' own MinUpdateInterval keeps it from making frames faster than that.
            var frame = pool.TryGetNextFrame();
            if (frame == null) return;
            bool copied = false, resized = false;
            var size = frame.ContentSize;
            try
            {
                if (size.Width <= 0 || size.Height <= 0 || size.Width > 16384 || size.Height > 16384) return; // minimized: nonsense sizes
                resized = size.Width != _poolSize.Width || size.Height != _poolSize.Height;
                lock (_gate)
                {
                    if (_disposed) return;
                    try
                    {
                        using (var source = TextureOf(frame.Surface))
                        {
                            // A window that grew: its frame still has the old buffer's size; the new size comes next frame.
                            var desc = source.Description;
                            int w = Math.Min(size.Width, desc.Width), h = Math.Min(size.Height, desc.Height);
                            EnsureTextures(w, h);
                            int back = 1 - Front;
                            var ctx = _device.Context;
                            ctx.CopySubresourceRegion(_textures[back], 0, 0, 0, 0, source, 0, new Vortice.Mathematics.Box(0, 0, 0, w, h, 1));
                            ctx.Flush(); // the canvas's device reads it next: the copy must have been submitted
                            Front = back;
                        }
                        HasFrame = true;
                        copied = true;
                    }
                    catch (Exception ex) { Log.Info($"Live window frame failed: {ex.Message}"); }
                }
            }
            finally { frame.Dispose(); }
            // After the frame is let go: recreating the pool frees the buffer it lived in (closing it afterwards crashed in d3d11).
            if (resized && !_disposed)
            {
                _poolSize = size;
                try { pool.Recreate(_device.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size); } catch (Exception) { }
            }
            if (copied && Wanted) FrameReady?.Invoke();
        }

        private ID3D11Texture2D _staging;

        /// <summary>
        /// #61: the newest frame, shrunk to at most <paramref name="maxWidth"/> pixels wide (box-averaged, opaque BGRA), for the
        /// control surface's map. Read back from the graphics card, so call it rarely (the app does, once a second at most).
        /// </summary>
        public Shell.IconPixels Snapshot(int maxWidth)
        {
            lock (_gate)
            {
                if (_disposed || !HasFrame || _textures == null || Width <= 0 || Height <= 0) return null;
                var device = _device;
                try
                {
                    if (_staging == null || _staging.Description.Width != Width || _staging.Description.Height != Height)
                    {
                        _staging?.Dispose();
                        _staging = device.Device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = Width, Height = Height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
                            BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read,
                        });
                    }
                    device.Context.CopyResource(_staging, _textures[Front]);
                    var map = device.Context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try { return Shrink(map.DataPointer, map.RowPitch, Width, Height, maxWidth); }
                    finally { device.Context.Unmap(_staging, 0); }
                }
                catch (Exception ex) { Log.Info($"Live window map picture failed: {ex.Message}"); return null; }
            }
        }

        /// <summary>A BGRA image (rows <paramref name="pitch"/> bytes apart) box-averaged down to at most <paramref name="maxWidth"/> wide, made opaque.</summary>
        internal static unsafe Shell.IconPixels Shrink(IntPtr data, int pitch, int w, int h, int maxWidth)
        {
            int tw = Math.Max(1, Math.Min(maxWidth, w)), th = Math.Max(1, (int)Math.Round((double)h * tw / w));
            var px = new byte[tw * th * 4];
            byte* src = (byte*)data;
            for (int ty = 0; ty < th; ty++)
            {
                int y0 = ty * h / th, y1 = Math.Max(y0 + 1, (ty + 1) * h / th);
                for (int tx = 0; tx < tw; tx++)
                {
                    int x0 = tx * w / tw, x1 = Math.Max(x0 + 1, (tx + 1) * w / tw);
                    long b = 0, g = 0, r = 0, n = 0;
                    for (int y = y0; y < y1; y += 2) // every other row and column is plenty for a map picture
                    {
                        byte* row = src + (long)y * pitch;
                        for (int x = x0; x < x1; x += 2) { b += row[x * 4]; g += row[x * 4 + 1]; r += row[x * 4 + 2]; n++; }
                    }
                    int o = (ty * tw + tx) * 4;
                    px[o] = (byte)(b / n); px[o + 1] = (byte)(g / n); px[o + 2] = (byte)(r / n); px[o + 3] = 255;
                }
            }
            return new Shell.IconPixels { Width = tw, Height = th, Bgra = px };
        }

        private void EnsureTextures(int w, int h)
        {
            if (_textures != null && Width == w && Height == h) return;
            ReleaseTextures();
            var device = _device.Device;
            _textures = new ID3D11Texture2D[2];
            var handles = new IntPtr[2];
            for (int i = 0; i < 2; i++)
            {
                _textures[i] = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget, MiscFlags = ResourceOptionFlags.Shared,
                });
                using (var r = _textures[i].QueryInterface<IDXGIResource>()) handles[i] = r.SharedHandle;
            }
            Width = w; Height = h;
            SharedHandles = handles;
            HasFrame = false;
            Generation++;
        }

        private void ReleaseTextures()
        {
            if (_textures != null) foreach (var t in _textures) t?.Dispose();
            _textures = null;
            SharedHandles = null;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                try { _session?.Dispose(); } catch (Exception) { }
                try { _pool?.Dispose(); } catch (Exception) { }
                _session = null; _pool = null; _item = null;
                ReleaseTextures();
                _staging?.Dispose(); _staging = null;
                Generation++;
            }
        }

        // ───────────────────────── WinRT ↔ Direct3D interop ─────────────────────────

        [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
            IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
        }

        [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDirect3DDxgiInterfaceAccess
        {
            IntPtr GetInterface([In] ref Guid iid);
        }

        private static readonly Guid IGraphicsCaptureItemGuid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");

        private static GraphicsCaptureItem CreateItem(IntPtr hwnd)
        {
            var factory = (IGraphicsCaptureItemInterop)WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            var iid = IGraphicsCaptureItemGuid;
            IntPtr ptr = factory.CreateForWindow(hwnd, ref iid);
            try { return (GraphicsCaptureItem)Marshal.GetObjectForIUnknown(ptr); }
            finally { Marshal.Release(ptr); }
        }

        private static ID3D11Texture2D TextureOf(IDirect3DSurface surface)
        {
            var access = (IDirect3DDxgiInterfaceAccess)surface;
            var iid = typeof(ID3D11Texture2D).GUID;
            return new ID3D11Texture2D(access.GetInterface(ref iid));
        }

        /// <summary>The capture side's Direct3D device, shared by every capture (multithread-protected: frames arrive on
        /// worker threads).</summary>
        private sealed class CaptureDevice
        {
            private static CaptureDevice s_shared;
            private static readonly object s_gate = new object();
            public readonly ID3D11Device Device;
            public readonly ID3D11DeviceContext Context;
            public readonly IDirect3DDevice WinRtDevice;

            public static CaptureDevice Shared
            {
                get
                {
                    lock (s_gate)
                    {
                        if (s_shared != null && s_shared.Device.DeviceRemovedReason.Failure) s_shared = null; // (its captures still hold the old one)
                        return s_shared ?? (s_shared = new CaptureDevice());
                    }
                }
            }

            private CaptureDevice()
            {
                var levels = new[] { D3D.FeatureLevel.Level_11_0, D3D.FeatureLevel.Level_10_1, D3D.FeatureLevel.Level_10_0 };
                D3D11.D3D11CreateDevice(IntPtr.Zero, D3D.DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out Device, out Context).CheckError();
                using (var mt = Device.QueryInterfaceOrNull<ID3D11Multithread>()) mt?.SetMultithreadProtected(true);
                using (var dxgi = Device.QueryInterface<IDXGIDevice>())
                {
                    int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out IntPtr inspectable);
                    if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                    try { WinRtDevice = (IDirect3DDevice)Marshal.GetObjectForIUnknown(inspectable); }
                    finally { Marshal.Release(inspectable); }
                }
                Log.Info("Live windows: capture device created");
            }

            [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
        }
    }
}
