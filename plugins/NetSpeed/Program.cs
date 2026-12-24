using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniDesktop.PluginSdk;

namespace NetSpeed
{
    /// <summary>
    /// Network speed: measures the link between the computer this plugin runs on and InfiniDesktop, over the very route a
    /// remote plugin uses (InfiniDesktop Agent's connection, e.g. through a VPN), and keeps a history to compare routes.
    ///
    /// A test: latency (median of 5 tiny round trips), then the speed each way, growing the amount sent until a transfer
    /// takes at least a second (up to 32 MB each way). It runs every hour (adjustable by clicking the interval), whenever
    /// "Test now" is clicked, and as soon as the tile is back on screen if a test fell due meanwhile.
    /// Run on the same computer as InfiniDesktop, it just measures the local pipe.
    ///
    /// State (saved with the desktop): the interval and the last 200 results.
    /// </summary>
    internal sealed class NetSpeedPlugin : PluginBase
    {
        public override string Name => "Network speed";

        // Who's at the other end: InfiniDesktop Agent tells its plugins which address it reached InfiniDesktop at.
        private static readonly string Link = Environment.GetEnvironmentVariable("INFINIDESKTOP_LINK");
        private static readonly string Here = Environment.MachineName;
        private static readonly int[] IntervalChoices = { 15, 30, 60, 120, 240 };

        [DataContract]
        private sealed class Result
        {
            [DataMember(Order = 0)] public long T;          // unix seconds
            [DataMember(Order = 1)] public double Ms;       // latency
            [DataMember(Order = 2)] public double To;       // Mbit/s, InfiniDesktop → this computer
            [DataMember(Order = 3)] public double From;     // Mbit/s, this computer → InfiniDesktop
            [DataMember(Order = 4, EmitDefaultValue = false)] public string Error;
        }

        [DataContract]
        private sealed class Saved
        {
            [DataMember(Order = 0)] public int IntervalMinutes = 60;
            [DataMember(Order = 1)] public List<Result> Results = new List<Result>();
        }

        private sealed class View
        {
            public Saved Data = new Saved();
            public bool Testing;
            public string Phase;
            public string Pressed;          // the button under a press
            public Timer Timer;
        }

        private static View V(PluginInstance i) => (View)(i.Tag ?? (i.Tag = new View()));

        // ───────────────────────── Lifecycle ─────────────────────────

        protected override void OnAttach(PluginInstance inst)
        {
            var v = V(inst);
            v.Data = Load(inst.State) ?? v.Data;
            // A ticking clock for "next test in …" and for running the test when it falls due (also overdue ones).
            v.Timer = v.Timer ?? new Timer(_ => Post(() => Tick(inst)), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30));
            Draw(inst);
        }

        protected override void OnDetach(PluginInstance inst)
        {
            var v = V(inst);
            v.Timer?.Dispose();
            v.Timer = null;
        }

        protected override void OnResize(PluginInstance inst) => Draw(inst);

        private void Tick(PluginInstance inst)
        {
            if (!Instances.Contains(inst)) return;
            var v = V(inst);
            var last = v.Data.Results.LastOrDefault();
            bool due = last == null || Now() - last.T >= v.Data.IntervalMinutes * 60;
            if (due && !v.Testing) StartTest(inst);
            else Draw(inst); // "next test in …" counts down
        }

        // ───────────────────────── The test ─────────────────────────

        private void StartTest(PluginInstance inst)
        {
            var v = V(inst);
            if (v.Testing) return;
            v.Testing = true;
            v.Phase = "measuring latency…";
            Draw(inst);
            // Echo blocks until the host answers: off the handler thread, reporting progress back onto it.
            Task.Run(() =>
            {
                var r = new Result { T = Now() };
                try { Measure(r, phase => Post(() => { v.Phase = phase; Draw(inst); })); }
                catch (Exception ex) { r.Error = ex.Message; }
                Post(() => Finish(inst, r));
            });
        }

        private void Measure(Result r, Action<string> phase)
        {
            var rtts = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                double? t = Echo(0, 0, timeoutSeconds: 10);
                if (t == null) throw new IOException(LastEchoRefusal ?? "no answer from InfiniDesktop");
                rtts.Add(t.Value);
            }
            rtts.Sort();
            double rtt = rtts[2];
            r.Ms = rtt * 1000;
            phase($"receiving from InfiniDesktop…  (latency {r.Ms:0} ms)");
            r.To = Throughput(rtt, size => Echo(0, size));
            phase($"sending to InfiniDesktop…  (↓ {r.To:0.0} Mbit/s)");
            r.From = Throughput(rtt, size => Echo(size, 0));
        }

        /// <summary>
        /// Megabits per second: sends growing amounts (0.5, 2, 8, 32 MB) until one takes at least a second, so a fast link
        /// isn't measured on a blink and a slow one isn't kept busy for minutes. One round trip is the request or the
        /// acknowledgement, not data: it's taken off (but never more than half the time).
        /// </summary>
        private static double Throughput(double rtt, Func<long, double?> transfer)
        {
            long size = 512 * 1024;
            while (true)
            {
                double? t = transfer(size);
                if (t == null) throw new IOException("the test was cut short");
                if (t.Value >= 1.0 || size >= 32L * 1024 * 1024)
                {
                    double seconds = Math.Max(t.Value - rtt, t.Value / 2);
                    return size * 8 / seconds / 1e6;
                }
                size *= 4;
            }
        }

        private void Finish(PluginInstance inst, Result r)
        {
            var v = V(inst);
            v.Testing = false;
            v.Phase = null;
            v.Data.Results.Add(r);
            if (v.Data.Results.Count > 200) v.Data.Results.RemoveRange(0, v.Data.Results.Count - 200);
            Log(r.Error == null ? $"Network speed {Describe()}: latency {Ms(r.Ms)}, to {r.To:0.0} Mbit/s, from {r.From:0.0} Mbit/s"
                                : $"Network speed {Describe()}: test failed: {r.Error}");
            if (Instances.Contains(inst))
            {
                inst.SaveState(Store(v.Data));
                Draw(inst);
            }
        }

        // ───────────────────────── Input ─────────────────────────

        protected override void OnPointer(PluginInstance inst, PointerArgs e)
        {
            var v = V(inst);
            string hit = Button(inst, e.X, e.Y);
            switch (e.Kind)
            {
                case "down" when e.Button == 1: v.Pressed = hit; Draw(inst); break;
                case "up":
                    string pressed = v.Pressed;
                    v.Pressed = null;
                    if (pressed != null && pressed == hit)
                    {
                        if (hit == "test") StartTest(inst);
                        if (hit == "interval")
                        {
                            int i = Array.IndexOf(IntervalChoices, v.Data.IntervalMinutes);
                            v.Data.IntervalMinutes = IntervalChoices[(i + 1) % IntervalChoices.Length];
                            inst.SaveState(Store(v.Data));
                        }
                    }
                    Draw(inst);
                    break;
                case "leave": if (v.Pressed != null) { v.Pressed = null; Draw(inst); } break;
            }
        }

        // ───────────────────────── Drawing ─────────────────────────

        private const uint Panel = 0xF0181C24, Text = 0xFFE6EAF2, Dim = 0xFF8A93A6, Line = 0x30FFFFFF;
        private const uint ToColor = 0xFF5AA9FF, FromColor = 0xFF5FD38D, LatencyColor = 0xFFF2B35A, Bad = 0xFFFF7A6B;
        private const float Pad = 12, ButtonH = 26;

        private static (float x, float y, float w, float h) TestButton(PluginInstance i) => ((float)i.Width - Pad - 86, (float)i.Height - Pad - ButtonH, 86, ButtonH);
        private static (float x, float y, float w, float h) IntervalButton(PluginInstance i) => ((float)i.Width - Pad - 86 - 8 - 92, (float)i.Height - Pad - ButtonH, 92, ButtonH);

        private static string Button(PluginInstance i, double x, double y)
        {
            bool In((float x, float y, float w, float h) r) => x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h;
            return In(TestButton(i)) ? "test" : In(IntervalButton(i)) ? "interval" : null;
        }

        private static string Describe() => Link == null ? "on this computer" : $"{Here} ⇄ {Link}";
        private static string Other => Link == null ? "this computer" : Here;

        private void Draw(PluginInstance inst)
        {
            var v = V(inst);
            float w = (float)inst.Width, h = (float)inst.Height;
            var ops = new List<DrawOp> { DrawOp.RoundRect(0, 0, w, h, 8, Panel) };

            ops.Add(DrawOp.Label("Network speed", Pad, 8, w - 2 * Pad, 20, 13, Text, bold: true));
            ops.Add(DrawOp.Label(Describe(), Pad, 8, w - 2 * Pad, 20, 11, Dim, align: 2));

            var ok = v.Data.Results.Where(r => r.Error == null).ToList();
            var last = v.Data.Results.LastOrDefault();
            var lastOk = ok.LastOrDefault();

            // The latest result: three figures.
            float boxY = 36, boxH = 56, boxW = (w - 2 * Pad - 16) / 3;
            void Figure(int i, string title, string value, uint color)
            {
                float x = Pad + i * (boxW + 8);
                ops.Add(DrawOp.RoundRect(x, boxY, boxW, boxH, 6, 0x14FFFFFF));
                ops.Add(DrawOp.Label(title, x + 8, boxY + 4, boxW - 16, 16, 10.5f, Dim));
                ops.Add(DrawOp.Label(value, x + 8, boxY + 20, boxW - 16, 30, 17, color, bold: true));
            }
            Figure(0, "Latency", lastOk == null ? "—" : Ms(lastOk.Ms), LatencyColor);
            Figure(1, "↓ To " + Other, lastOk == null ? "—" : Mbit(lastOk.To), ToColor);
            Figure(2, "↑ From " + Other, lastOk == null ? "—" : Mbit(lastOk.From), FromColor);

            // 24-hour averages, the numbers to compare routes by.
            long day = Now() - 24 * 3600;
            var recent = ok.Where(r => r.T >= day).ToList();
            string avg = recent.Count == 0 ? "No results in the last 24 hours yet."
                       : $"24 h average ({recent.Count} test{(recent.Count == 1 ? "" : "s")}):  {Ms(recent.Average(r => r.Ms))} · ↓ {Mbit(recent.Average(r => r.To))} · ↑ {Mbit(recent.Average(r => r.From))}";
            ops.Add(DrawOp.Label(avg, Pad, boxY + boxH + 6, w - 2 * Pad, 18, 10.5f, Dim));

            // History graph: both directions over the last 48 tests.
            float gy = boxY + boxH + 28, gh = Math.Max(30, h - gy - Pad - ButtonH - 26);
            DrawGraph(ops, ok.Skip(Math.Max(0, ok.Count - 48)).ToList(), Pad, gy, w - 2 * Pad, gh);

            // Footer: when, and the two buttons.
            string footer = v.Testing ? "Testing: " + v.Phase
                          : last == null ? "First test in a moment…"
                          : (last.Error != null ? $"Last test failed ({Local(last.T)}): {last.Error}"
                             : $"Last test {Local(last.T)} · next {Local(last.T + v.Data.IntervalMinutes * 60)}");
            var tb = TestButton(inst);
            ops.Add(DrawOp.Label(footer, Pad, tb.y, Math.Max(10, IntervalButton(inst).x - Pad - 8), ButtonH, 10.5f, last?.Error != null && !v.Testing ? Bad : Dim, wrap: true));
            DrawButton(ops, IntervalButton(inst), "Every " + Every(v.Data.IntervalMinutes), v.Pressed == "interval", false);
            DrawButton(ops, tb, v.Testing ? "Testing…" : "Test now", v.Pressed == "test", true);
            inst.Present(ops);
        }

        private static void DrawGraph(List<DrawOp> ops, List<Result> results, float x, float y, float w, float h)
        {
            ops.Add(DrawOp.RoundRect(x, y, w, h, 6, 0x0EFFFFFF));
            if (results.Count < 2)
            {
                ops.Add(DrawOp.Label(results.Count == 0 ? "The history graph appears after a couple of tests." : "One more test for the graph…", x, y, w, h, 10.5f, Dim, align: 1));
                return;
            }
            double max = Math.Max(1, results.Max(r => Math.Max(r.To, r.From)));
            ops.Add(DrawOp.Label(Mbit(max), x + 4, y + 2, w - 8, 14, 9.5f, Dim, align: 2, valign: 0));
            ops.Add(DrawOp.Line(x + 4, y + 16, x + w - 4, y + 16, Line));
            float px(int i) => x + 6 + (w - 12) * i / (results.Count - 1);
            float py(double val) => y + h - 4 - (float)(val / max) * (h - 22);
            for (int i = 1; i < results.Count; i++)
            {
                ops.Add(DrawOp.Line(px(i - 1), py(results[i - 1].To), px(i), py(results[i].To), ToColor, 2));
                ops.Add(DrawOp.Line(px(i - 1), py(results[i - 1].From), px(i), py(results[i].From), FromColor, 2));
            }
        }

        private static void DrawButton(List<DrawOp> ops, (float x, float y, float w, float h) r, string text, bool pressed, bool primary)
        {
            uint fill = primary ? (pressed ? 0xFF3D7FD0u : 0xFF4A8FE0u) : (pressed ? 0x40FFFFFFu : 0x22FFFFFFu);
            ops.Add(DrawOp.RoundRect(r.x, r.y, r.w, r.h, 6, fill));
            ops.Add(DrawOp.Label(text, r.x, r.y, r.w, r.h, 11, Text, align: 1));
        }

        private static string Mbit(double v) => v >= 100 ? $"{v:0} Mbit/s" : v >= 10 ? $"{v:0.0} Mbit/s" : $"{v:0.00} Mbit/s";
        private static string Ms(double ms) => ms < 10 ? $"{ms:0.0} ms" : $"{ms:0} ms";
        private static string Every(int minutes) => minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes} min";
        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        private static string Local(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("HH:mm");

        // ───────────────────────── State ─────────────────────────

        private static readonly DataContractJsonSerializer Serializer = new DataContractJsonSerializer(typeof(Saved));

        private static string Store(Saved s)
        {
            using (var ms = new MemoryStream()) { Serializer.WriteObject(ms, s); return Encoding.UTF8.GetString(ms.ToArray()); }
        }

        private static Saved Load(string state)
        {
            if (string.IsNullOrEmpty(state)) return null;
            try
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(state)))
                {
                    var s = (Saved)Serializer.ReadObject(ms);
                    s.Results = s.Results ?? new List<Result>();
                    if (Array.IndexOf(IntervalChoices, s.IntervalMinutes) < 0) s.IntervalMinutes = 60;
                    return s;
                }
            }
            catch { return null; }
        }

        private static int Main(string[] args) => new NetSpeedPlugin().Run(args);
    }
}
