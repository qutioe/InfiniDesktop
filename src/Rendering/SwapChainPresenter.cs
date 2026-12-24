using System;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// #63 (Phase 29, docs/phase29-swap-chain-decisions.md): shows the canvas through a flip-model DXGI swap chain instead
    /// of WPF's D3DImage. The frame is still drawn into <see cref="D2DImageSurface"/>'s texture (which keeps its pixels, so a
    /// plugin's update redraws only its rectangle); this copies that texture into the back buffer on the GPU and presents
    /// it with the changed rectangle, so Windows recomposes only that part. Nothing waits for the GPU or for WPF.
    ///
    /// The swap chain lives on a child window over the canvas's WPF window. It's disabled, so clicks and fingers fall through
    /// to the canvas window as before. Its frame-latency wait says when the screen can take another frame: the render loop
    /// draws only then (<see cref="Ready"/>), so it neither blocks in Present nor draws frames that are never shown.
    /// </summary>
    internal sealed class SwapChainPresenter : IDisposable
    {
        private const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_DISABLED = 0x08000000, SS_BLACKRECT = 0x4;
        private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
        // Three buffers and two frames in waiting: with room for only one, a frame drawn just after the screen freed a buffer
        // still missed the next refresh (DWM composes on its own clock), and a 29 Hz screen got a new frame every other
        // refresh. Measured: one frame each refresh, gaps within about 1 ms (docs/phase29-swap-chain-decisions.md).
        private const int BufferCount = 3;
        // Phase 35: INFINI_FRAME_LATENCY (1–3) overrides it, for measuring with DualProbe.
        private static readonly int Latency = int.TryParse(Environment.GetEnvironmentVariable("INFINI_FRAME_LATENCY"), out int l) && l >= 1 && l <= 3 ? l : 2;
        // Phase 35: INFINI_SYNC_INTERVAL=0 presents without waiting for the refresh (a newer frame replaces a waiting one), for measuring.
        private static readonly int SyncInterval = Environment.GetEnvironmentVariable("INFINI_SYNC_INTERVAL") == "0" ? 0 : 1;
        /// <summary>Phase 36: settings.json "CopyChangesOnly" (default on): copy only what changed into the back buffer (Phase 35).
        /// Off: the whole frame every time, as in Phase 34, to rule it out when looking for a flicker.</summary>
        public static bool CopyChangesOnly = true;
        private const SwapChainFlags Flags = SwapChainFlags.FrameLatencyWaitableObject;

        [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(int ex, string cls, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
        [DllImport("user32")] private static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32")] private static extern bool IsWindow(IntPtr h);
        [DllImport("kernel32")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);

        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private IntPtr _parent, _window;
        private IDXGISwapChain2 _swapChain;
        private IntPtr _waitable;
        private int _width, _height;
        private volatile bool _readyNow;
        private RegisteredWaitHandle _waitRegistration;
        private volatile bool _waiting;
        private volatile int _generation;

        /// <summary>The frame-latency handle as a WaitHandle (not owned: the swap chain's handle is closed in Release).</summary>
        private sealed class LatencyHandle : System.Threading.WaitHandle
        {
            public LatencyHandle(IntPtr handle) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(handle, ownsHandle: false); }
        }

        /// <summary>
        /// Calls <paramref name="ready"/> (on a thread-pool thread) the moment the screen frees a buffer, or after 100 ms
        /// whatever happens. Drawing then, rather than at the render loop's next tick (WPF's timer, not in step with the
        /// screen), puts every frame on screen the same time after it was drawn: an animation moves evenly. One at a time.
        /// </summary>
        public bool CallWhenReady(Action ready)
        {
            if (_swapChain == null || _waitable == IntPtr.Zero || _readyNow || _waiting) return false;
            _waiting = true;
            _waitRegistration?.Unregister(null);
            int generation = _generation;
            _waitRegistration = ThreadPool.RegisterWaitForSingleObject(new LatencyHandle(_waitable), (state, timedOut) =>
            {
                if (generation != _generation) return; // that swap chain is gone
                if (!timedOut) _readyNow = true; // the wait consumed the signal: remember it
                _waiting = false;
                ready();
            }, null, 100, executeOnlyOnce: true);
            return true;
        }

        public SwapChainPresenter(ID3D11Device device, ID3D11DeviceContext context)
        {
            _device = device;
            _context = context;
        }

        /// <summary>The window it shows in (the canvas's WPF window). A new one (the host was recreated) starts over.</summary>
        public void SetParent(IntPtr parent)
        {
            if (parent == _parent) return;
            Release();
            _parent = parent;
        }

        /// <summary>
        /// True when the screen can take another frame (or there's no swap chain yet). Asked once per tick, before drawing:
        /// a frame not drawn now is drawn on a later tick, with whatever has changed meanwhile.
        /// </summary>
        public bool Ready
        {
            get
            {
                if (_swapChain == null || _waitable == IntPtr.Zero) return true;
                if (_readyNow) return true;
                _readyNow = WaitForSingleObject(_waitable, 0) == 0; // signalled: a buffer is free (consumes the signal)
                if (_readyNow) { _askingSince = 0; _stuckLimit = 2000; return true; }
                // Asked again and again for a frame that can't be shown: a new swap chain, rather than a canvas that stays
                // still. Less and less often if that doesn't help (a screen that's asleep).
                long now = Environment.TickCount & int.MaxValue;
                if (_askingSince == 0 || now < _lastAsked || now - _lastAsked > 1000) _askingSince = Math.Max(1, now);
                _lastAsked = now;
                if (now - _askingSince < _stuckLimit) return false;
                Log.Info($"The screen took no frame for {now - _askingSince} ms; starting a new swap chain");
                _stuckLimit = Math.Min(60000, _stuckLimit * 4);
                Release();
                _askingSince = 0;
                return true;
            }
        }

        private long _askingSince, _lastAsked;
        private int _stuckLimit = 2000;

        // Review 2.4 (Phase 35): only the part that changed is copied into the back buffer. With the flip model the back
        // buffer we get is the one shown BufferCount presents ago, so it's stale by the changes of the frames since: the
        // copy covers what changed in those frames too. Null = a whole frame (or unknown: after a resize).
        private readonly System.Collections.Generic.Queue<(int x, int y, int w, int h)?> _recentDirty = new System.Collections.Generic.Queue<(int, int, int, int)?>();
        private int _wholeFramesOwed = BufferCount;

        /// <summary>
        /// Shows <paramref name="frame"/> (the whole texture), recomposing only <paramref name="dirty"/> if given (pixels).
        /// False if the screen can't take a frame yet. Throws if the swap chain fails (the owner falls back to WPF's path).
        /// </summary>
        public bool Present(ID3D11Texture2D frame, int width, int height, (int x, int y, int w, int h)? dirty)
        {
            if (_parent == IntPtr.Zero || !IsWindow(_parent)) throw new InvalidOperationException("no canvas window");
            Ensure(width, height);
            if (!Ready) return false; // the caller asks first; this keeps a stray call from blocking
            _readyNow = false;
            if (dirty is (int dx, int dy, int dw, int dh) && (dw <= 0 || dh <= 0 || dw * dh >= width * height)) dirty = null;

            // What this back buffer is missing: this frame's change and those of the frames shown since it was last ours.
            (int x, int y, int w, int h)? copy = dirty;
            if (!CopyChangesOnly) copy = null; // Phase 36: the whole frame, as before Phase 35
            else if (_wholeFramesOwed > 0) { copy = null; _wholeFramesOwed--; } // every buffer of a new or resized swap chain gets one whole frame first
            else foreach (var r in _recentDirty) copy = Union(copy, r);
            _recentDirty.Enqueue(dirty);
            while (_recentDirty.Count > BufferCount - 1) _recentDirty.Dequeue();

            using (var back = _swapChain.GetBuffer<ID3D11Texture2D>(0))
            {
                if (copy is (int cx, int cy, int cw, int ch))
                    _context.CopySubresourceRegion(back, 0, cx, cy, 0, frame, 0, new Vortice.Mathematics.Box(cx, cy, 0, cx + cw, cy + ch, 1));
                else
                    _context.CopyResource(back, frame);
            }
            var parameters = new PresentParameters();
            if (dirty is (int x, int y, int w, int h))
                parameters.DirtyRectangles = new[] { new Vortice.RawRect(x, y, x + w, y + h) };
            _swapChain.Present(SyncInterval, PresentFlags.None, parameters).CheckError();
            return true;
        }

        /// <summary>The smallest rectangle holding both; null (the whole frame) if either is.</summary>
        private static (int x, int y, int w, int h)? Union((int x, int y, int w, int h)? a, (int x, int y, int w, int h)? b)
        {
            if (!(a is (int ax, int ay, int aw, int ah)) || !(b is (int bx, int by, int bw, int bh))) return null;
            int l = Math.Min(ax, bx), t = Math.Min(ay, by), r = Math.Max(ax + aw, bx + bw), btm = Math.Max(ay + ah, by + bh);
            return (l, t, r - l, btm - t);
        }

        private void Ensure(int width, int height)
        {
            if (_window == IntPtr.Zero || !IsWindow(_window))
            {
                Release();
                // Disabled: clicks and fingers go to the canvas window under it. Black until the first frame.
                _window = CreateWindowEx(0, "Static", "InfiniDesktop canvas", WS_CHILD | WS_VISIBLE | WS_DISABLED | SS_BLACKRECT,
                                         0, 0, width, height, _parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (_window == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx failed: " + Marshal.GetLastWin32Error());
            }
            if (_swapChain != null && width == _width && height == _height) return;
            SetWindowPos(_window, IntPtr.Zero, 0, 0, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
            if (_swapChain == null)
            {
                using (var dxgiDevice = _device.QueryInterface<IDXGIDevice>())
                using (var adapter = dxgiDevice.GetAdapter())
                using (var factory = adapter.GetParent<IDXGIFactory2>())
                using (var chain = factory.CreateSwapChainForHwnd(_device, _window, new SwapChainDescription1
                {
                    Width = width,
                    Height = height,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = BufferCount,
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipSequential, // FlipDiscard refuses dirty rectangles
                    AlphaMode = AlphaMode.Ignore,
                    Flags = Flags,
                }, null, null))
                    _swapChain = chain.QueryInterface<IDXGISwapChain2>();
                _swapChain.MaximumFrameLatency = Latency;
                _waitable = _swapChain.FrameLatencyWaitableObject;
                using (var factory = _swapChain.GetParent<IDXGIFactory1>())
                    factory.MakeWindowAssociation(_window, WindowAssociationFlags.IgnoreAll); // no Alt+Enter full screen for a desktop
                Log.Info($"Canvas drawn through a swap chain ({width}x{height}, flip model, paced by the screen, {Latency} frame(s) in waiting)");
            }
            else
            {
                _swapChain.ResizeBuffers(BufferCount, width, height, Format.B8G8R8A8_UNorm, Flags).CheckError();
                _recentDirty.Clear(); _wholeFramesOwed = BufferCount; // new buffers: whole frames until they all hold one
                // _readyNow stays: the wait handle keeps its count through a resize, so a signal already taken for this
                // frame is still ours. (0.5: forgetting it lost one of the two for good; the second resize froze the canvas.)
            }
            _width = width;
            _height = height;
        }

        private void Release()
        {
            // Review 2.8 (Phase 35): wait for a registered wait to be gone before its handle is closed (a callback could still
            // be running on a pool thread), and let a late callback know its swap chain is gone (_generation).
            _generation++;
            if (_waitRegistration != null)
            {
                using (var gone = new ManualResetEvent(false))
                    if (_waitRegistration.Unregister(gone)) gone.WaitOne(200);
                _waitRegistration = null;
            }
            _waiting = false;
            if (_waitable != IntPtr.Zero) { CloseHandle(_waitable); _waitable = IntPtr.Zero; }
            _swapChain?.Dispose(); _swapChain = null;
            if (_window != IntPtr.Zero) { if (IsWindow(_window)) DestroyWindow(_window); _window = IntPtr.Zero; }
            _width = _height = 0;
            _readyNow = false;
            _recentDirty.Clear(); _wholeFramesOwed = BufferCount;
        }

        [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr h);

        public void Dispose() => Release();
    }
}
