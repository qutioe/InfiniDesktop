using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using InfiniDesktop.PluginSdk;

namespace StressPlugin
{
    /// <summary>
    /// A plugin that misbehaves on purpose, to check the host survives it (Phase 5 review findings 1–3). The mode comes
    /// from the executable's name, so one build can be installed three times:
    ///   StressFlood.exe  — sends frames, log lines and measure requests in a tight loop;
    ///   StressNoRead.exe — connects, says hello, then never reads its pipe again (the host's writes back up);
    ///   StressNaN.exe    — sends display lists full of NaN/∞ values next to one valid label.
    /// </summary>
    internal sealed class Stress : PluginBase
    {
        private readonly string _mode;
        public Stress(string mode) { _mode = mode; }
        public override string Name => "Stress: " + _mode;

        protected override void OnAttach(PluginInstance inst)
        {
            if (_mode == "Flood")
                new Thread(() =>
                {
                    long n = 0;
                    while (true)
                    {
                        n++;
                        var ops = new List<DrawOp> { DrawOp.Rect(0, 0, (float)inst.Width, (float)inst.Height, 0xFF402020) };
                        for (int i = 0; i < 100; i++) ops.Add(DrawOp.Label($"flood {n}", 5, 5 + i * 2, 200, 14, 11, 0xFFFFFFFF));
                        inst.Present(ops);
                        Log("flood log line " + n + new string('x', 5000));
                        if (n % 10 == 0) ThreadPool.QueueUserWorkItem(_ => MeasureText(new string('w', 100000), 12, false, 200));
                    }
                }) { IsBackground = true }.Start();
            else if (_mode == "NaN")
                inst.Present(new List<DrawOp>
                {
                    DrawOp.Rect(0, 0, (float)inst.Width, (float)inst.Height, 0xFF203040),
                    DrawOp.Label("bad font", 0, 0, 100, 20, float.NaN, 0xFFFFFFFF),
                    DrawOp.Rect(float.NaN, 0, 10, 10, 0xFFFF0000),
                    DrawOp.Rect(0, 0, float.PositiveInfinity, 10, 0xFFFF0000),
                    new DrawOp { Kind = DrawKind.FillRoundRect, X = 10, Y = 40, W = 50, H = 50, Radius = float.NaN, Color = 0xFFFF0000 },
                    DrawOp.Line(0, 0, 1e30f, -1e30f, 0xFFFF0000, 1e20f),
                    DrawOp.Label("NaN plugin: still drawing", 10, 100, 300, 24, 14, 0xFF80FF80, bold: true),
                });
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string mode = Path.GetFileNameWithoutExtension(Process.GetCurrentProcess().MainModule.FileName).Replace("Stress", "");
            if (mode == "NoRead")
            {
                // Speak just enough protocol to be "running", then never read: the host's pipe writes must not hang it.
                int i = Array.IndexOf(args, "--pipe");
                var t = PipeTransport.Connect(args[i + 1]);
                t.Send(new PluginMessage { Type = Protocol.Hello, Version = Protocol.Version, Name = "Stress: NoRead" });
                Thread.Sleep(Timeout.Infinite);
                return 0;
            }
            return new Stress(mode).Run(args);
        }
    }
}
