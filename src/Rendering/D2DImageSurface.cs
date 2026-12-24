using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using D3D9Api = Vortice.Direct3D9;
using Vortice.DXGI;
using D3D = Vortice.Direct3D;
using DxgiFormat = Vortice.DXGI.Format;
using D3D9Format = Vortice.Direct3D9.Format;
using IDirect3D9Ex = Vortice.Direct3D9.IDirect3D9Ex;
using IDirect3DDevice9Ex = Vortice.Direct3D9.IDirect3DDevice9Ex;
using IDirect3DTexture9 = Vortice.Direct3D9.IDirect3DTexture9;
using IDirect3DSurface9 = Vortice.Direct3D9.IDirect3DSurface9;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Direct2D drawing surface exposed to WPF through <see cref="D3DImage"/> (Phase 1 spec §3, option 1).
    ///
    ///   D2D → render target on a shared D3D11 texture (BGRA)
    ///       → the same texture opened on a D3D9Ex device (D3DImage only accepts IDirect3DSurface9)
    ///       → D3DImage.SetBackBuffer → WPF composes it.
    ///
    /// The surface is viewport-sized only (design doc §1.4); the logical canvas never exists as a texture.
    /// Known cost of this path: each frame waits for the GPU and for WPF's render thread (accepted for Phase 1).
    /// #63 (Phase 29): normally the texture is shown through a swap chain instead (<see cref="SwapChainPresenter"/>,
    /// <see cref="PresentIn"/>); this WPF path stays for Remote Desktop, Windows before 8.1, "Renderer": "WPF", and a failed swap chain.
    /// </summary>
    internal sealed class D2DImageSurface : IDisposable
    {
        private readonly IntPtr _focusHwnd;

        private ID3D11Device _d3d11;
        private ID3D11DeviceContext _d3d11Context;
        private ID3D11Query _gpuDoneQuery;
        // Windows 10 1703+: a fence lets the CPU sleep until the GPU is done instead of spinning (~1.7 ms per frame at 4K).
        private ID3D11Fence _fence;
        private ID3D11DeviceContext4 _context4;
        private ulong _fenceValue;
        private readonly System.Threading.AutoResetEvent _fenceDone = new System.Threading.AutoResetEvent(false);
        private IDirect3D9Ex _d3d9;
        private IDirect3DDevice9Ex _d3d9Device;

        private ID3D11Texture2D _texture11;
        private IDirect3DTexture9 _texture9;
        private IDirect3DSurface9 _surface9;
        private ID2D1RenderTarget _renderTarget;

        public D3DImage Image { get; } = new D3DImage();
        public ID2D1Factory D2DFactory { get; private set; }
        public Vortice.DirectWrite.IDWriteFactory DWriteFactory { get; private set; }
        public int PixelWidth { get; private set; }
        public int PixelHeight { get; private set; }
        public float Dpi { get; private set; } = 96;

        /// <summary>Raised after device-dependent resources (brushes etc.) must be recreated against a new render target.</summary>
        public event Action<ID2D1RenderTarget> RenderTargetCreated;

        public D2DImageSurface(IntPtr focusHwnd)
        {
            _focusHwnd = focusHwnd;
            D2DFactory = D2D1.D2D1CreateFactory<ID2D1Factory>(Vortice.Direct2D1.FactoryType.SingleThreaded, DebugLevel.None);
            DWriteFactory = Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
            CreateDevices();
            Image.IsFrontBufferAvailableChanged += OnFrontBufferAvailableChanged;
        }

        private void CreateDevices()
        {
            var levels = new[] { D3D.FeatureLevel.Level_11_0, D3D.FeatureLevel.Level_10_1, D3D.FeatureLevel.Level_10_0, D3D.FeatureLevel.Level_9_3 };
            _software = Environment.GetEnvironmentVariable("INFINI_SOFTWARE_3D") == "1"; // for tests
            if (!_software)
            {
                var hr = D3D11.D3D11CreateDevice(IntPtr.Zero, D3D.DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out _d3d11, out _d3d11Context);
                if (hr.Failure) { Log.Info($"No usable graphics card (0x{hr.Code:X8}): Windows' software renderer draws the canvas"); _software = true; }
            }
            if (_software) D3D11.D3D11CreateDevice(IntPtr.Zero, D3D.DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out _d3d11, out _d3d11Context).CheckError();
            _gpuDoneQuery = _d3d11.CreateQuery(QueryType.Event, QueryFlags.None);
            CreateFence();

            // The D3D9 side is only for WPF's path: without it (a virtual machine, a basic display driver, the software
            // renderer) the canvas is shown through a swap chain.
            if (!_software)
            {
                try { CreateD3D9(); }
                catch (Exception ex)
                {
                    Log.Info("No D3D9Ex device: " + ex.Message);
                    ReleaseD3D9();
                }
            }
            Log.Info($"D3D11 feature level {_d3d11.FeatureLevel}{(_software ? " (software)" : "")}; {(_d3d9Device != null ? "D3D9Ex device created" : "no D3D9Ex device")}");
        }

        private bool _software;

        /// <summary>WPF can show the frames (else only a swap chain can).</summary>
        public bool WpfPathWorks => _d3d9Device != null;

        private void CreateD3D9()
        {
            _d3d9 = D3D9Api.D3D9.Direct3DCreate9Ex();
            var pp = new D3D9Api.PresentParameters
            {
                Windowed = true,
                SwapEffect = D3D9Api.SwapEffect.Discard,
                DeviceWindowHandle = _focusHwnd,
                PresentationInterval = D3D9Api.PresentInterval.Default,
                BackBufferWidth = 1,
                BackBufferHeight = 1,
                BackBufferFormat = D3D9Format.Unknown,
            };
            _d3d9Device = _d3d9.CreateDeviceEx(0, D3D9Api.DeviceType.Hardware, _focusHwnd,
                D3D9Api.CreateFlags.HardwareVertexProcessing | D3D9Api.CreateFlags.Multithreaded | D3D9Api.CreateFlags.FpuPreserve, pp);
        }

        /// <summary>(Re)creates the shared surface at the given pixel size. No-op if unchanged.</summary>
        public void Resize(int pixelWidth, int pixelHeight, float dpi)
        {
            pixelWidth = Math.Max(1, pixelWidth);
            pixelHeight = Math.Max(1, pixelHeight);
            if (_renderTarget != null && pixelWidth == PixelWidth && pixelHeight == PixelHeight && dpi == Dpi) return;

            PixelWidth = pixelWidth;
            PixelHeight = pixelHeight;
            Dpi = dpi;
            try
            {
                CreateSurface();
            }
            catch (Exception ex)
            {
                // Leave the surface empty; Render() retries through Recover().
                Log.Info($"CreateSurface failed: {ex.Message}");
                ReleaseSurface();
            }
        }

        private void CreateSurface()
        {
            ReleaseSurface();

            _texture11 = _d3d11.CreateTexture2D(new Texture2DDescription
            {
                Width = PixelWidth,
                Height = PixelHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = DxgiFormat.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = _d3d9Device != null ? ResourceOptionFlags.Shared : ResourceOptionFlags.None,
            });

            if (_d3d9Device != null)
            {
                IntPtr sharedHandle;
                using (var dxgiResource = _texture11.QueryInterface<IDXGIResource>())
                    sharedHandle = dxgiResource.SharedHandle;

                _texture9 = _d3d9Device.CreateTexture(PixelWidth, PixelHeight, 1, D3D9Api.Usage.RenderTarget, D3D9Format.A8R8G8B8, D3D9Api.Pool.Default, ref sharedHandle);
                _surface9 = _texture9.GetSurfaceLevel(0);
            }

            using (var dxgiSurface = _texture11.QueryInterface<IDXGISurface>())
            {
                var props = new RenderTargetProperties(
                    RenderTargetType.Default,
                    new Vortice.DCommon.PixelFormat(DxgiFormat.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    Dpi, Dpi, RenderTargetUsage.None, Vortice.Direct2D1.FeatureLevel.Default);
                _renderTarget = D2DFactory.CreateDxgiSurfaceRenderTarget(dxgiSurface, props);
            }
            // Shared/premultiplied targets can't do ClearType.
            _renderTarget.TextAntialiasMode = TextAntialiasMode.Grayscale;

            AttachBackBuffer();
            RenderTargetCreated?.Invoke(_renderTarget);
            Log.Info($"Render surface {PixelWidth}x{PixelHeight} @ {Dpi} dpi");
        }

        private void AttachBackBuffer()
        {
            if (_surface9 == null) return;
            Image.Lock();
            // enableSoftwareFallback: keep working if WPF drops to software rendering (e.g. RDP, some layered-window cases).
            Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _surface9.NativePointer, true);
            Image.Unlock();
        }

        /// <summary>
        /// The current render target, for creating compatible off-screen surfaces (transitions). Null while recovering.
        /// It is replaced if the device is lost, so don't hold resources made from it across RenderTargetCreated.
        /// </summary>
        public ID2D1RenderTarget RenderTarget => _renderTarget;

        /// <summary>Phase 23: the Direct3D 11 device the render target draws with (live window frames are opened on it).</summary>
        public ID3D11Device Device => _d3d11;

        /// <summary>False after a failure that recovery hasn't fixed yet; the owner should keep requesting frames (throttled).</summary>
        public bool IsHealthy => _renderTarget != null;

        /// <summary>Draws one frame. Returns false if nothing could be drawn (no surface / front buffer unavailable).</summary>
        /// <param name="clipDip">Redraw only this rectangle (DIPs). The surface keeps last frame's pixels, so drawing the frame
        /// clipped to it and marking only it dirty is equivalent, and much cheaper for small changes (a plugin's update).</param>
        public bool Render(Action<ID2D1RenderTarget> draw, System.Drawing.RectangleF? clipDip = null)
        {
            if (_presenter != null) return RenderToSwapChain(draw, clipDip);
            if (_surface9 == null && _renderTarget != null || !Image.IsFrontBufferAvailable) return false;
            if (_renderTarget == null)
            {
                Recover("no render surface");
                if (_renderTarget == null) return false;
            }

            bool ok = false;
            string failure = null;
            Image.Lock();
            try
            {
                ok = DrawFrame(draw, clipDip, out failure);
                if (ok)
                {
                    WaitForGpu();
                    var dirty = clipDip is System.Drawing.RectangleF c ? ToPixels(c) : new Int32Rect(0, 0, PixelWidth, PixelHeight);
                    if (dirty.Width > 0 && dirty.Height > 0) Image.AddDirtyRect(dirty);
                }
            }
            catch (SharpGen.Runtime.SharpGenException ex)
            {
                ok = false;
                failure = "render threw " + ex.Message;
            }
            finally
            {
                Image.Unlock();
            }

            if (!ok) Recover(failure); // e.g. D2DERR_RECREATE_TARGET or DXGI_ERROR_DEVICE_REMOVED after a driver reset/TDR
            return ok;
        }

        /// <summary>Draws the frame into the texture (clipped to <paramref name="clipDip"/> if given). False on failure.</summary>
        private bool DrawFrame(Action<ID2D1RenderTarget> draw, System.Drawing.RectangleF? clipDip, out string failure)
        {
            failure = null;
            _renderTarget.BeginDraw();
            try
            {
                if (clipDip is System.Drawing.RectangleF clip)
                {
                    _renderTarget.Transform = System.Numerics.Matrix3x2.Identity; // the clip is in screen DIPs
                    _renderTarget.PushAxisAlignedClip(clip, AntialiasMode.Aliased);
                    try { draw(_renderTarget); }
                    finally { _renderTarget.Transform = System.Numerics.Matrix3x2.Identity; _renderTarget.PopAxisAlignedClip(); }
                }
                else draw(_renderTarget);
            }
            finally
            {
                var hr = _renderTarget.EndDraw();
                if (hr.Failure) failure = $"EndDraw failed 0x{hr.Code:X8}";
            }
            return failure == null;
        }

        // ───────────────────────── #63 (Phase 29): presenting through a swap chain ─────────────────────────

        private SwapChainPresenter _presenter;
        private IntPtr _presentWindow;
        private bool _swapChainGaveUp;
        private int _swapChainFailures;
        private long _lastSwapChainFailure;
        private const int MaxSwapChainRestarts = 3;

        /// <summary>
        /// Shows frames through a swap chain on <paramref name="window"/> (the canvas's WPF window) instead of WPF's D3DImage.
        /// Zero, or after the swap chain failed: WPF's path.
        /// </summary>
        public void PresentIn(IntPtr window)
        {
            _presentWindow = window;
            if (window == IntPtr.Zero || _swapChainGaveUp) { StopSwapChain(); return; }
            if (_presenter == null && _d3d11 != null) _presenter = new SwapChainPresenter(_d3d11, _d3d11Context);
            _presenter?.SetParent(window);
        }

        /// <summary>The swap chain is in use (false: WPF's D3DImage shows the frames).</summary>
        /// <summary>For a bug report: the graphics card, its driver, and how the canvas is drawn and shown.</summary>
        public string Description
        {
            get
            {
                string card = "unknown card";
                try
                {
                    using (var dxgi = _d3d11.QueryInterface<Vortice.DXGI.IDXGIDevice>())
                    using (var adapter = dxgi.GetAdapter())
                    {
                        card = adapter.Description.Description.TrimEnd('\0').Trim();
                        if (adapter.CheckInterfaceSupport(typeof(Vortice.DXGI.IDXGIDevice), out long v))
                            card += $", driver {v >> 48 & 0xFFFF}.{v >> 32 & 0xFFFF}.{v >> 16 & 0xFFFF}.{v & 0xFFFF}";
                    }
                }
                catch (SharpGen.Runtime.SharpGenException ex) { Log.Info("Graphics card: " + ex.Message); }
                return $"{card}, feature level {_d3d11.FeatureLevel.ToString().Replace("Level_", "").Replace('_', '.')}, {(_software ? "drawn without it (software)" : "hardware")}, shown through {(UsingSwapChain ? "a swap chain" : "WPF")}";
            }
        }

        public bool UsingSwapChain => _presenter != null;

        /// <summary>
        /// Whether a frame drawn now would be shown: with a swap chain, the screen paces the drawing (a frame not drawn this
        /// tick is drawn on a later one, with everything that changed meanwhile). Always true on WPF's path.
        /// </summary>
        public bool ReadyForFrame => _presenter == null || _presenter.Ready;

        /// <summary>With a swap chain: calls <paramref name="ready"/> (any thread) as soon as a frame can be shown; see <see cref="SwapChainPresenter.CallWhenReady"/>.</summary>
        public void CallWhenReady(Action ready) => _presenter?.CallWhenReady(ready);

        private bool RenderToSwapChain(Action<ID2D1RenderTarget> draw, System.Drawing.RectangleF? clipDip)
        {
            if (_renderTarget == null)
            {
                Recover("no render surface");
                if (_renderTarget == null || _presenter == null) return false;
            }
            string failure;
            try
            {
                if (!DrawFrame(draw, clipDip, out failure)) { Recover(failure); return false; }
                FrameTrace.Drawn();
                var dirty = clipDip is System.Drawing.RectangleF c ? ToPixels(c) : (Int32Rect?)null;
                bool shown = _presenter.Present(_texture11, PixelWidth, PixelHeight, dirty is Int32Rect d ? (d.X, d.Y, d.Width, d.Height) : ((int, int, int, int)?)null);
                if (shown) FrameTrace.Presented();
                return shown;
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException || ex is InvalidOperationException)
            {
                if (_d3d11 != null && _d3d11.DeviceRemovedReason.Failure) { Recover("GPU device removed: " + ex.Message); return false; }
                // Review 2.7 (Phase 35): anything else: a new swap chain, a few times (a monitor change, a driver hiccup). After
                // that, give it up for this run and show frames through WPF again.
                long now = Stopwatch.GetTimestamp();
                if (now - _lastSwapChainFailure > 60 * Stopwatch.Frequency) _swapChainFailures = 0; // hiccups far apart don't add up
                _lastSwapChainFailure = now;
                if (++_swapChainFailures <= MaxSwapChainRestarts || !WpfPathWorks)
                {
                    Log.Info($"Swap chain failed ({ex.Message}); starting a new one ({_swapChainFailures} of {MaxSwapChainRestarts})");
                    var window = _presentWindow;
                    StopSwapChain();
                    PresentIn(window);
                    return false;
                }
                Log.Info($"Swap chain failed ({ex.Message}); drawing through WPF from now on");
                _swapChainGaveUp = true;
                StopSwapChain();
                return false;
            }
        }

        private void StopSwapChain()
        {
            if (_presenter == null) return;
            _presenter.Dispose();
            _presenter = null;
            // WPF shows the texture again: all of it is new to WPF.
            if (_renderTarget != null && _surface9 != null && Image.IsFrontBufferAvailable)
            {
                Image.Lock();
                try { WaitForGpu(); Image.AddDirtyRect(new Int32Rect(0, 0, PixelWidth, PixelHeight)); }
                finally { Image.Unlock(); }
            }
        }

        /// <summary>A DIP rectangle → the device pixels it touches, clamped to the surface.</summary>
        private Int32Rect ToPixels(System.Drawing.RectangleF dip)
        {
            float s = Dpi / 96f;
            int x0 = Math.Max(0, (int)Math.Floor(dip.Left * s)), y0 = Math.Max(0, (int)Math.Floor(dip.Top * s));
            int x1 = Math.Min(PixelWidth, (int)Math.Ceiling(dip.Right * s)), y1 = Math.Min(PixelHeight, (int)Math.Ceiling(dip.Bottom * s));
            return new Int32Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
        }

        private long _nextRecoveryTimestamp;

        /// <summary>
        /// Rebuilds the surface, and the devices too if the GPU device was removed (driver update, TDR). Throttled to once
        /// a second so a persistent failure can't spin.
        /// </summary>
        private void Recover(string reason)
        {
            long now = Stopwatch.GetTimestamp();
            if (now < _nextRecoveryTimestamp) return;
            _nextRecoveryTimestamp = now + Stopwatch.Frequency;

            Log.Info($"Render recovery: {reason}");
            try
            {
                bool deviceLost = _d3d11 == null || _d3d11.DeviceRemovedReason.Failure;
                if (deviceLost)
                {
                    Log.Info("GPU device was removed; recreating devices");
                    ReleaseSurface();
                    _presenter?.Dispose(); _presenter = null; // made on the old device
                    ReleaseDevices();
                    CreateDevices();
                    if (_presentWindow != IntPtr.Zero) PresentIn(_presentWindow);
                }
                CreateSurface();
            }
            catch (Exception ex)
            {
                Log.Info($"Render recovery failed: {ex.Message}");
                ReleaseSurface();
            }
        }

        /// <summary>
        /// D3D11 and WPF's D3D9 device share the texture with no implicit sync; make sure D3D11 is done
        /// writing before WPF samples it, or the user sees torn/partial frames.
        /// </summary>
        private void WaitForGpu()
        {
            if (_fence != null && _context4 != null)
            {
                _context4.Signal(_fence, ++_fenceValue);
                _d3d11Context.Flush();
                if (_fence.CompletedValue >= _fenceValue) return;
                _fence.SetEventOnCompletion(_fenceValue, _fenceDone.SafeWaitHandle.DangerousGetHandle());
                if (!_fenceDone.WaitOne(100)) Log.Info("GPU sync timed out (fence)");
                return;
            }
            _d3d11Context.End(_gpuDoneQuery);
            _d3d11Context.Flush();
            var sw = Stopwatch.StartNew();
            while (!_d3d11Context.GetData(_gpuDoneQuery, AsyncGetDataFlags.None, out int done) || done == 0)
            {
                if (sw.ElapsedMilliseconds > 100) { Log.Info("GPU sync timed out"); break; }
            }
        }

        /// <summary>Uses a D3D11 fence when the system has one (ID3D11Device5, Windows 10 1703+); otherwise the event-query spin.</summary>
        private void CreateFence()
        {
            try
            {
                using (var device5 = _d3d11.QueryInterfaceOrNull<ID3D11Device5>())
                {
                    if (device5 == null) { Log.Info("GPU sync: event query (no ID3D11Device5)"); return; }
                    _context4 = _d3d11Context.QueryInterfaceOrNull<ID3D11DeviceContext4>();
                    if (_context4 == null) { Log.Info("GPU sync: event query (no ID3D11DeviceContext4)"); return; }
                    _fence = device5.CreateFence(0, FenceFlags.None);
                    _fenceValue = 0;
                    Log.Info("GPU sync: fence");
                }
            }
            catch (Exception ex)
            {
                Log.Info("GPU sync: event query (fence unavailable: " + ex.Message + ")");
                _fence?.Dispose(); _fence = null;
                _context4?.Dispose(); _context4 = null;
            }
        }

        private void OnFrontBufferAvailableChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Log.Info($"D3DImage front buffer available: {Image.IsFrontBufferAvailable}");
            if (Image.IsFrontBufferAvailable && _renderTarget != null)
            {
                // D3D9Ex rarely loses devices, but WPF may have dropped our back buffer; rebuild it.
                try { CreateSurface(); }
                catch (Exception ex) { Log.Info($"CreateSurface failed: {ex.Message}"); ReleaseSurface(); } // the next frame recovers
                FrontBufferRestored?.Invoke();
            }
        }

        /// <summary>Raised when WPF hands the front buffer back; the owner should redraw.</summary>
        public event Action FrontBufferRestored;

        private void ReleaseDevices()
        {
            _gpuDoneQuery?.Dispose(); _gpuDoneQuery = null;
            _fence?.Dispose(); _fence = null;
            _context4?.Dispose(); _context4 = null;
            _d3d11Context?.Dispose(); _d3d11Context = null;
            _d3d11?.Dispose(); _d3d11 = null;
            ReleaseD3D9();
        }

        private void ReleaseD3D9()
        {
            _d3d9Device?.Dispose(); _d3d9Device = null;
            _d3d9?.Dispose(); _d3d9 = null;
        }

        private void ReleaseSurface()
        {
            if (_surface9 != null)
            {
                // Don't leave WPF pointing at a surface we're about to free.
                Image.Lock();
                Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
                Image.Unlock();
            }
            _renderTarget?.Dispose(); _renderTarget = null;
            _surface9?.Dispose(); _surface9 = null;
            _texture9?.Dispose(); _texture9 = null;
            _texture11?.Dispose(); _texture11 = null;
        }

        public void Dispose()
        {
            Image.IsFrontBufferAvailableChanged -= OnFrontBufferAvailableChanged;
            _presenter?.Dispose(); _presenter = null;
            ReleaseSurface();
            ReleaseDevices();
            DWriteFactory?.Dispose();
            D2DFactory?.Dispose();
        }
    }
}
