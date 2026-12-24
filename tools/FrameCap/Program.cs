// FrameCap (Phase 36, faster in Phase 37): catches a short glitch on screen. It records every frame Windows composes on
// one monitor (Desktop Duplication) and saves, as pictures:
//   - "jumps": the screen changed and came back within 1–4 frames (a glitch), with the frames around it;
//   - "big changes": a frame where much of the screen changed at once (in case a jump didn't come back exactly).
//
//   FrameCap                      watch the main monitor for 60 s; you click around meanwhile
//   FrameCap watch 120 2          watch DISPLAY2 for 120 s
//   FrameCap click X Y DIR [ms] [at] [clicks]
//                                 (for testing) inject left clicks at pixel X,Y of the main monitor and record around them
//
// Results go to %LOCALAPPDATA%\InfiniDesktop\framecap\<date-time>\ : frames.txt (one line per frame) and the pictures
// (half size). The mouse pointer isn't in them.
//
// Speed: each frame is kept on the GPU (a ring of the last few); only a sample (every 16th row) is read back to look
// for changes, so a 4K monitor at 60 Hz keeps up. A frame is read back in full only when it's saved.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

static class Program
{
    [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    const int RowStep = 16, ColStep = 4;   // the sample read back every frame
    const int Ring = 8;                    // frames kept on the GPU
    const int MaxJumpFrames = 4;           // a jump that lasts up to this many frames
    const double BigShare = 0.02;          // "big change": this share of the sample changed
    const int MaxSavedEvents = 40;

    sealed class Frame { public int N; public double T; public byte[] Sample; public string Fg; public int Acc; }
    sealed class Pending { public string Name; public int First, Last; public string Why; }

    static ID3D11Device _device;
    static ID3D11DeviceContext _ctx;
    static ID3D11Texture2D[] _ring;
    static ID3D11Texture2D _sampleStaging, _fullStaging;
    static int W, H, SW, SH;

    static string Fg()
    {
        var sb = new System.Text.StringBuilder(64); GetClassName(GetForegroundWindow(), sb, 64);
        string s = sb.ToString(); return s.Length > 24 ? s.Substring(0, 24) : s;
    }

    static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception ex) { Console.WriteLine("FrameCap failed: " + ex.Message); return 1; }
    }

    static int Run(string[] args)
    {
        if (args.Length > 0 && args[0] == "click")
        {
            int cx = int.Parse(args[1]), cy = int.Parse(args[2]);
            int totalMs = args.Length > 4 ? int.Parse(args[4]) : 1800;
            int clickAt = args.Length > 5 ? int.Parse(args[5]) : 500;
            int clicks = args.Length > 6 ? int.Parse(args[6]) : 1;
            return Record(args[3], 0, totalMs, cx, cy, clickAt, clicks);
        }
        int seconds = 60, monitor = 0;
        if (args.Length > 1 && args[0] == "watch") int.TryParse(args[1], out seconds);
        if (args.Length > 2) int.TryParse(args[2], out monitor);
        string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "framecap", DateTime.Now.ToString("yyyy-MM-dd HHmmss"));
        Console.WriteLine($"Watching {(monitor == 0 ? "the main monitor" : "DISPLAY" + monitor)} for {seconds} s. Click around as usual; Esc stops early.");
        int r = Record(outDir, monitor, seconds * 1000, 0, 0, 0, 0);
        Console.WriteLine("Results: " + outDir);
        return r;
    }

    static unsafe int Record(string outDir, int monitor, int totalMs, int cx, int cy, int clickAt, int clicks)
    {
        Directory.CreateDirectory(outDir);
        var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1 adapter = null; IDXGIOutput output = null;
        for (int a = 0; factory.EnumAdapters1(a, out var ad).Success; a++)
            for (int o = 0; ad.EnumOutputs(o, out var op).Success; o++)
            {
                var d = op.Description.DesktopCoordinates;
                bool want = monitor == 0 ? d.Left == 0 && d.Top == 0 : op.Description.DeviceName.EndsWith("DISPLAY" + monitor, StringComparison.OrdinalIgnoreCase);
                if (want && output == null) { output = op; adapter = ad; }
            }
        if (output == null) { Console.WriteLine("That monitor wasn't found."); return 1; }
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, new[] { FeatureLevel.Level_11_0 }, out _device).CheckError();
        _ctx = _device.ImmediateContext;
        var dup = output.QueryInterface<IDXGIOutput1>().DuplicateOutput(_device);
        W = dup.Description.ModeDescription.Width; H = dup.Description.ModeDescription.Height;
        SW = W / ColStep; SH = (H + RowStep - 1) / RowStep;
        Texture2DDescription Desc(int w, int h, bool staging) => new Texture2DDescription
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = staging ? ResourceUsage.Staging : ResourceUsage.Default, CPUAccessFlags = staging ? CpuAccessFlags.Read : CpuAccessFlags.None,
        };
        _ring = Enumerable.Range(0, Ring).Select(_ => _device.CreateTexture2D(Desc(W, H, false))).ToArray();
        _sampleStaging = _device.CreateTexture2D(Desc(W, SH, true));
        _fullStaging = _device.CreateTexture2D(Desc(W, H, true));

        var log = new StreamWriter(Path.Combine(outDir, "frames.txt"));
        log.WriteLine($"{output.Description.DeviceName} {W}x{H}; started {DateTime.Now:HH:mm:ss.fff}");
        var frames = new List<Frame>();       // the last Ring frames (same order as on the GPU ring)
        var pending = new List<Pending>();
        int count = 0, jumps = 0, bigs = 0, missed = 0, saved = 0, lastJumpEnd = -1;
        int bigThreshold = (int)(SW * SH * BigShare);
        var sw = Stopwatch.StartNew();
        int clicked = 0;
        int sx = (int)((cx + 0.5) * 65536.0 / GetSystemMetrics(0)), sy = (int)((cy + 0.5) * 65536.0 / GetSystemMetrics(1));
        if (clicks > 0) mouse_event(0x8001, sx, sy, 0, IntPtr.Zero);
        while (sw.ElapsedMilliseconds < totalMs)
        {
            if (clicks == 0 && (GetAsyncKeyState(0x1B) & 0x8000) != 0) break; // Esc
            if (clicked < clicks && sw.ElapsedMilliseconds >= clickAt + clicked * 600)
            {
                log.WriteLine($"click {clicked + 1} at {sw.Elapsed.TotalMilliseconds:F0} ms, foreground {Fg()}");
                mouse_event(0x8001 | 0x0002, sx, sy, 0, IntPtr.Zero);
                mouse_event(0x8001 | 0x0004, sx, sy, 0, IntPtr.Zero);
                clicked++;
            }
            var r = dup.AcquireNextFrame(50, out var info, out var res);
            if (r.Failure) continue;
            Frame f;
            try
            {
                if (info.LastPresentTime == 0) continue; // only the pointer moved
                var slot = _ring[count % Ring];
                using (var tex = res.QueryInterface<ID3D11Texture2D>()) _ctx.CopyResource(slot, tex);
                for (int j = 0; j < SH; j++) // every RowStep-th row into the sample
                    _ctx.CopySubresourceRegion(_sampleStaging, 0, 0, j, 0, slot, 0, new Box(0, j * RowStep, 0, W, Math.Min(H, j * RowStep + 1), 1));
                var sample = new byte[SW * SH * 4];
                var map = _ctx.Map(_sampleStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                fixed (byte* dst = sample)
                    for (int y = 0; y < SH; y++)
                    {
                        uint* s = (uint*)((byte*)map.DataPointer + (long)y * map.RowPitch);
                        uint* d = (uint*)(dst + (long)y * SW * 4);
                        for (int x = 0; x < SW; x++) d[x] = s[x * ColStep];
                    }
                _ctx.Unmap(_sampleStaging, 0);
                f = new Frame { N = count++, T = sw.Elapsed.TotalMilliseconds, Sample = sample, Fg = Fg(), Acc = (int)info.AccumulatedFrames };
                if (f.Acc > 1) missed += f.Acc - 1;
            }
            finally { res?.Dispose(); dup.ReleaseFrame(); }

            frames.Add(f);
            if (frames.Count > Ring) frames.RemoveAt(0);
            Frame Back(int k) => frames.Count > k ? frames[frames.Count - 1 - k] : null; // Back(0) = f

            string line = $"{f.N,5} t={f.T,9:F1} fg={f.Fg,-24} acc={f.Acc}";
            if (Back(1) is Frame prev)
            {
                var d = Diff(prev, f);
                line += $"  changed={d.n,7} box={Box(d.box)}";
                if (d.n >= bigThreshold && saved < MaxSavedEvents)
                {
                    bigs++; saved++;
                    pending.Add(new Pending { Name = $"big{bigs:D2}", First = f.N - 1, Last = f.N + 2, Why = $"big change at frame {f.N} ({d.n} samples, {Box(d.box)})" });
                    line += "   <<< big change";
                }
            }
            // A jump: the screen now matches a frame 2..MaxJumpFrames+1 back, and differed from it in between.
            for (int k = 2; k <= MaxJumpFrames + 1 && Back(k) is Frame before; k++)
            {
                if (before.N <= lastJumpEnd) break;
                var back = Diff(before, f);
                var away = Diff(before, Back(k - 1));
                if (away.n > 200 && back.n < away.n / 4)
                {
                    jumps++; lastJumpEnd = f.N;
                    string why = $"jump: frames {before.N + 1}–{f.N - 1} differed ({away.n} samples, {Box(away.box)}), then frame {f.N} was back as {before.N}";
                    line += "   <<< " + why;
                    Console.WriteLine($"Caught a jump at {f.T / 1000:F1} s ({k - 1} frame(s), {Box(away.box)})");
                    if (saved < MaxSavedEvents) { saved++; pending.Add(new Pending { Name = $"jump{jumps:D2}", First = before.N, Last = f.N, Why = why }); }
                    break;
                }
            }
            log.WriteLine(line);

            // Save events whose last frame has arrived (still on the GPU ring).
            foreach (var p in pending.Where(p => p.Last <= f.N).ToList())
            {
                pending.Remove(p);
                log.WriteLine($"saved {p.Name}: {p.Why}");
                for (int n = Math.Max(p.First, f.N - Ring + 1); n <= p.Last; n++) Save(_ring[n % Ring], Path.Combine(outDir, $"{p.Name}-f{n:D5}.png"));
            }
        }
        foreach (var p in pending) // the recording ended first
            for (int n = Math.Max(p.First, count - Ring); n < count; n++) Save(_ring[n % Ring], Path.Combine(outDir, $"{p.Name}-f{n:D5}.png"));
        string summary = $"{count} frames, {missed} missed, {jumps} jump(s), {bigs} big change(s)";
        log.WriteLine(summary);
        log.Dispose();
        Console.WriteLine(summary);
        return 0;
    }

    static string Box(Rectangle r) => r.IsEmpty ? "-" : $"{r.X},{r.Y} {r.Width}x{r.Height}";

    /// <summary>How many sampled pixels changed noticeably, and their bounds in screen pixels.</summary>
    static unsafe (int n, Rectangle box) Diff(Frame a, Frame b)
    {
        int n = 0, l = int.MaxValue, t = int.MaxValue, rr = -1, bb = -1;
        fixed (byte* pa = a.Sample) fixed (byte* pb = b.Sample)
            for (int i = 0; i < a.Sample.Length; i += 4)
            {
                int dd = Math.Abs(pa[i] - pb[i]) + Math.Abs(pa[i + 1] - pb[i + 1]) + Math.Abs(pa[i + 2] - pb[i + 2]);
                if (dd <= 24) continue;
                n++; int p = i / 4, x = p % SW, y = p / SW;
                if (x < l) l = x; if (y < t) t = y; if (x > rr) rr = x; if (y > bb) bb = y;
            }
        return (n, n == 0 ? Rectangle.Empty : Rectangle.FromLTRB(l * ColStep, t * RowStep, (rr + 1) * ColStep, Math.Min(H, (bb + 1) * RowStep)));
    }

    /// <summary>A frame from the GPU ring as a half-size picture.</summary>
    static unsafe void Save(ID3D11Texture2D frame, string path)
    {
        _ctx.CopyResource(_fullStaging, frame);
        var map = _ctx.Map(_fullStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        int w = W / 2, h = H / 2;
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb))
        {
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            for (int y = 0; y < h; y++)
            {
                uint* s = (uint*)((byte*)map.DataPointer + (long)y * 2 * map.RowPitch);
                uint* d = (uint*)((byte*)bd.Scan0 + (long)y * bd.Stride);
                for (int x = 0; x < w; x++) d[x] = s[x * 2];
            }
            bmp.UnlockBits(bd);
            _ctx.Unmap(_fullStaging, 0);
            bmp.Save(path);
        }
    }
}
