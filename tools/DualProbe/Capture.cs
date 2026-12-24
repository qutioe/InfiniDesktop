using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using D3D = Vortice.Direct3D;

namespace DualProbe
{
    /// <summary>
    /// The screen as Windows composes it, through desktop duplication: each update comes with the time it reached the
    /// screen (QueryPerformanceCounter, the same clock as everywhere else), and only small regions are copied out to read.
    /// One output (monitor) at a time; coordinates are physical pixels on the virtual screen.
    /// </summary>
    internal sealed class Capture : IDisposable
    {
        public readonly RawRect Bounds;          // the monitor, virtual-screen pixels
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly IDXGIOutputDuplication _dup;
        private ID3D11Texture2D _full;           // a whole image, when asked for (finding the card)

        private Capture(IDXGIAdapter1 adapter, IDXGIOutput1 output, RawRect bounds)
        {
            Bounds = bounds;
            D3D11.D3D11CreateDevice(adapter, D3D.DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                new[] { D3D.FeatureLevel.Level_11_0, D3D.FeatureLevel.Level_10_1 }, out _device, out _context).CheckError();
            _dup = output.DuplicateOutput(_device);
        }

        /// <summary>Every monitor, as (bounds, open it).</summary>
        public static List<(RawRect bounds, Func<Capture> open)> Monitors()
        {
            var list = new List<(RawRect, Func<Capture>)>();
            using (var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>())
                for (int a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
                    for (int o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    {
                        var d = output.Description;
                        if (!d.AttachedToDesktop) { output.Dispose(); continue; }
                        var r = d.DesktopCoordinates;
                        var bounds = new RawRect(r.Left, r.Top, r.Right, r.Bottom);
                        var ad = adapter; var op = output;
                        list.Add((bounds, () => new Capture(ad, op.QueryInterface<IDXGIOutput1>(), bounds)));
                    }
            return list;
        }

        /// <summary>
        /// The next screen update (up to <paramref name="timeoutMs"/>): the time it reached the screen (QPC ticks, 0 if it
        /// carried no new image) and whether it did. The image is then in <see cref="Read"/>'s reach until the next call.
        /// </summary>
        /// <summary>
        /// Frames presented to this monitor but replaced by a newer one before they reached the screen (desktop duplication's
        /// AccumulatedFrames beyond the first). Not the probe being slow: a program drawing faster than the screen refreshes.
        /// </summary>
        public long Missed;
        private bool _wantFull;

        /// <summary>
        /// The next screen update (up to <paramref name="timeoutMs"/>): the time it reached the screen (QPC ticks) and
        /// whether there was one with a new image. Only the watched regions (<see cref="Watch"/>) are copied out of it, a few
        /// pixels each, so the probe keeps up with every update; the whole image only when <see cref="ReadFull"/> asks.
        /// </summary>
        public bool Next(int timeoutMs, out long presentedQpc)
        {
            presentedQpc = 0;
            var hr = _dup.AcquireNextFrame(timeoutMs, out OutduplFrameInfo info, out IDXGIResource resource);
            if (hr.Code == unchecked((int)0x887A0027)) return false; // DXGI_ERROR_WAIT_TIMEOUT: nothing changed
            hr.CheckError();
            try
            {
                if (info.LastPresentTime == 0) return false; // only the pointer moved
                presentedQpc = info.LastPresentTime;
                if (info.AccumulatedFrames > 1) Missed += info.AccumulatedFrames - 1;
                using (var texture = resource.QueryInterface<ID3D11Texture2D>())
                {
                    foreach (var w in _watched.Values)
                        _context.CopySubresourceRegion(w.staging, 0, 0, 0, 0, texture, 0, new Vortice.Mathematics.Box(w.x, w.y, 0, w.x + w.w, w.y + w.h, 1));
                    if (_wantFull)
                    {
                        if (_full == null)
                        {
                            var desc = texture.Description;
                            desc.BindFlags = BindFlags.None; desc.MiscFlags = ResourceOptionFlags.None; desc.Usage = ResourceUsage.Staging; desc.CPUAccessFlags = CpuAccessFlags.Read;
                            _full = _device.CreateTexture2D(desc);
                        }
                        _context.CopyResource(_full, texture);
                        _wantFull = false;
                        _haveFull = true;
                    }
                }
                return true;
            }
            finally
            {
                resource?.Dispose();
                _dup.ReleaseFrame();
            }
        }

        private readonly Dictionary<(int, int, int, int), (int x, int y, int w, int h, ID3D11Texture2D staging)> _watched = new Dictionary<(int, int, int, int), (int, int, int, int, ID3D11Texture2D)>();
        private bool _haveFull;

        /// <summary>A rectangle (virtual-screen pixels) to copy out of every update from now on (read it with <see cref="Read"/>).</summary>
        public void Watch(int x, int y, int w, int h)
        {
            if (_watched.ContainsKey((x, y, w, h))) return;
            var staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
            });
            _watched[(x, y, w, h)] = (x - Bounds.Left, y - Bounds.Top, w, h, staging);
        }

        /// <summary>The whole monitor's image from the next update with one (up to <paramref name="timeoutMs"/>), or null.</summary>
        public uint[] ReadFull(int timeoutMs)
        {
            _wantFull = true;
            _haveFull = false;
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!_haveFull && wait.ElapsedMilliseconds < timeoutMs) Next(100, out _);
            _wantFull = false;
            return _haveFull ? Map(_full, Width, Height) : null;
        }

        /// <summary>A watched rectangle as it was in the latest update, as 0xAARRGGBB rows.</summary>
        public uint[] Read(int x, int y, int w, int h)
        {
            if (!_watched.TryGetValue((x, y, w, h), out var watched)) throw new InvalidOperationException("not watched: " + (x, y, w, h));
            return Map(watched.staging, w, h);
        }

        private uint[] Map(ID3D11Texture2D staging, int w, int h)
        {
            var map = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var pixels = new uint[w * h];
                for (int row = 0; row < h; row++)
                {
                    var line = new int[w];
                    Marshal.Copy(map.DataPointer + row * map.RowPitch, line, 0, w);
                    for (int i = 0; i < w; i++) pixels[row * w + i] = (uint)line[i];
                }
                return pixels;
            }
            finally { _context.Unmap(staging, 0); }
        }

        public int Width => Bounds.Right - Bounds.Left;
        public int Height => Bounds.Bottom - Bounds.Top;

        public void Dispose()
        {
            foreach (var w in _watched.Values) w.staging.Dispose();
            _full?.Dispose();
            _dup?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
        }
    }

    internal struct RawRect
    {
        public int Left, Top, Right, Bottom;
        public RawRect(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
        public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
        public override string ToString() => $"({Left},{Top})-({Right},{Bottom})";
    }
}
