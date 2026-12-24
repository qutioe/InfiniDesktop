using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DualTest
{
    /// <summary>
    /// DualTest in its own window: the same card, drawn with the same Direct2D renderer, into a flip-model swap chain on a
    /// plain Win32 window (what a standalone launcher would use). Frames come from the same 15 ms timer as in the plugin;
    /// a press is answered at once. Fingers are taken as pointer messages (no wait for Windows' mouse emulation).
    /// </summary>
    internal sealed class WindowMode
    {
        private const int WM_DESTROY = 0x0002, WM_SIZE = 0x0005, WM_CLOSE = 0x0010, WM_LBUTTONDOWN = 0x0201, WM_POINTERDOWN = 0x0246,
                          WM_DPICHANGED = 0x02E0, WM_APP_FRAME = 0x8001, WM_ERASEBKGND = 0x0014;
        private const int WS_OVERLAPPEDWINDOW = 0x00CF0000, WS_VISIBLE = 0x10000000, CW_USEDEFAULT = unchecked((int)0x80000000);

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public int cbSize, style; public WndProcDelegate lpfnWndProc; public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
        }
        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public int message; public IntPtr wParam, lParam; public int time; public int x, y; }
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX c);
        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int ex, string cls, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetMessage(out MSG msg, IntPtr hwnd, int min, int max);
        [DllImport("user32")] private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32")] private static extern void PostQuitMessage(int code);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32")] private static extern bool GetClientRect(IntPtr hwnd, out RECT r);
        [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT p);
        [DllImport("user32")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32")] private static extern bool AdjustWindowRectExForDpi(ref RECT r, int style, bool menu, int ex, uint dpi);
        [DllImport("user32")] private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32")] private static extern IntPtr LoadCursor(IntPtr inst, IntPtr name);
        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);

        private static WndProcDelegate s_proc; // kept alive for the window class
        private readonly TestCard _card = new TestCard();
        private IntPtr _hwnd;
        private IDXGISwapChain1 _swapChain;
        private ID2D1RenderTarget _target;
        private OpRenderer _renderer;
        private int _pixelW, _pixelH;
        private float _scale = 1;
        private bool _dirty = true;
        private int _lastFps = -1;
        private Timer _timer;

        public int Run()
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4)); // per-monitor v2: real pixels, like InfiniDesktop
            s_proc = WndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = s_proc, hInstance = GetModuleHandle(null),
                hCursor = LoadCursor(IntPtr.Zero, new IntPtr(32512)), lpszClassName = "DualTestWindow",
            };
            RegisterClassEx(ref wc);
            _hwnd = CreateWindowEx(0, "DualTestWindow", "DualTest (own window)", WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT, 400, 300,
                                   IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            // The card's size at this monitor's scale, as the window's inside.
            uint dpi = GetDpiForWindow(_hwnd);
            var r = new RECT { Right = (int)Math.Round(TestCard.DefaultWidth * dpi / 96), Bottom = (int)Math.Round(TestCard.DefaultHeight * dpi / 96) };
            AdjustWindowRectExForDpi(ref r, WS_OVERLAPPEDWINDOW, false, 0, dpi);
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, r.Right - r.Left, r.Bottom - r.Top, 0x0002 /* NOMOVE */ | 0x0004 /* NOZORDER */ | 0x0040 /* SHOWWINDOW */);
            _timer = new Timer(_ => PostMessage(_hwnd, WM_APP_FRAME, IntPtr.Zero, IntPtr.Zero), null, 0, 15); // as the plugin
            Status.Write(_card, Delivery.Window, plugin: false);
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            _timer.Dispose();
            return 0;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                switch (msg)
                {
                    case WM_APP_FRAME:
                        bool newSecond = _lastFps != _card.FramesPerSecond;
                        if (_card.Animating || _dirty || _lastFps != _card.FramesPerSecond) Frame();
                        if (newSecond) Status.Write(_card, Delivery.Window, plugin: false); // after the frame: never inside a press's timing
                        return IntPtr.Zero;
                    case WM_POINTERDOWN:
                    {
                        // Screen pixels: into the window's.
                        var p = new POINT { X = (short)(lParam.ToInt64() & 0xFFFF), Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) };
                        ScreenToClient(hwnd, ref p);
                        Pressed(p.X, p.Y);
                        return IntPtr.Zero; // taken: no mouse emulation afterwards
                    }
                    case WM_LBUTTONDOWN:
                        Pressed((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                        return IntPtr.Zero;
                    case WM_SIZE:
                    case WM_DPICHANGED:
                        if (msg == WM_DPICHANGED)
                        {
                            var suggested = Marshal.PtrToStructure<RECT>(lParam);
                            SetWindowPos(hwnd, IntPtr.Zero, suggested.Left, suggested.Top, suggested.Right - suggested.Left, suggested.Bottom - suggested.Top, 0x0004 | 0x0010);
                        }
                        _dirty = true;
                        if (_swapChain != null) Frame();
                        return IntPtr.Zero;
                    case WM_ERASEBKGND: return new IntPtr(1);
                    case WM_CLOSE: DestroyWindow(hwnd); return IntPtr.Zero;
                    case WM_DESTROY: PostQuitMessage(0); return IntPtr.Zero;
                }
            }
            catch (SharpGen.Runtime.SharpGenException)
            {
                ReleaseSwapChain(); // the device was lost: everything again on the next frame
                Gpu.Reset();
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private void Pressed(int x, int y)
        {
            long received = Stopwatch.GetTimestamp();
            switch (TestCard.HitTest(x / _scale, y / _scale, _pixelW / _scale, canSwitch: false))
            {
                case "press":
                    _card.On = !_card.On;
                    _card.Presses++;
                    Frame();
                    long handedOver = Stopwatch.GetTimestamp();
                    _card.LastResponseMs = (handedOver - received) * 1000.0 / Stopwatch.Frequency;
                    Status.Write(_card, Delivery.Window, plugin: false, received, handedOver);
                    _dirty = true;
                    break;
                case "animation":
                    _card.Animating = !_card.Animating;
                    _dirty = true;
                    Frame();
                    Status.Write(_card, Delivery.Window, plugin: false);
                    break;
            }
        }

        private void Frame()
        {
            _dirty = false;
            _lastFps = _card.FramesPerSecond;
            EnsureSwapChain();
            _card.Counted();
            var ops = _card.Build(_pixelW / _scale, _pixelH / _scale, Delivery.Window, canSwitch: false);
            _target.BeginDraw();
            _target.Clear(new Color4(0, 0, 0, 1));
            _renderer.Draw(ops, _scale);
            var hr = _target.EndDraw();
            if (hr.Failure) throw new SharpGen.Runtime.SharpGenException(hr);
            // Sync interval 0 on a flip-model chain: shown at the next composition, never waiting here (as InfiniDesktop's
            // pictures and textures, which the canvas picks up when it next draws).
            _swapChain.Present(0, PresentFlags.None).CheckError();
        }

        private void EnsureSwapChain()
        {
            GetClientRect(_hwnd, out var c);
            int w = Math.Max(1, c.Right - c.Left), h = Math.Max(1, c.Bottom - c.Top);
            _scale = GetDpiForWindow(_hwnd) / 96f;
            if (_swapChain != null && w == _pixelW && h == _pixelH) return;
            _renderer?.Dispose(); _renderer = null;
            _target?.Dispose(); _target = null;
            Gpu.Ensure();
            if (_swapChain == null)
            {
                using (var dxgiDevice = Gpu.Device.QueryInterface<IDXGIDevice>())
                using (var adapter = dxgiDevice.GetAdapter())
                using (var factory = adapter.GetParent<IDXGIFactory2>())
                    _swapChain = factory.CreateSwapChainForHwnd(Gpu.Device, _hwnd, new SwapChainDescription1
                    {
                        Width = w, Height = h, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                        BufferUsage = Usage.RenderTargetOutput, BufferCount = 3, Scaling = Scaling.Stretch,
                        SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Ignore,
                    }, null, null);
            }
            else _swapChain.ResizeBuffers(3, w, h, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
            using (var back = _swapChain.GetBuffer<ID3D11Texture2D>(0)) _target = Gpu.Target(back);
            _renderer = new OpRenderer(_target);
            _pixelW = w;
            _pixelH = h;
        }

        private void ReleaseSwapChain()
        {
            _renderer?.Dispose(); _target?.Dispose(); _swapChain?.Dispose();
            _renderer = null; _target = null; _swapChain = null;
            _pixelW = _pixelH = 0;
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // Started by InfiniDesktop (it passes --pipe): a plugin. Otherwise its own window.
            bool plugin = Array.IndexOf(args, "--pipe") >= 0;
            return plugin ? new DualTestPlugin().Run(args) : new WindowMode().Run();
        }
    }
}
