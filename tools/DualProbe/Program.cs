using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace DualProbe
{
    /// <summary>
    /// Phase 30 (docs/phase30-dual-test.md): measures DualTest wherever it is on screen, in its own window or on an
    /// InfiniDesktop canvas, the same way each time:
    ///   1. delay: presses the magenta/cyan square (mouse or finger) and times it to the screen update showing the new
    ///      colour (desktop duplication time-stamps each update), split with DualTest's own times into getting there,
    ///      inside the app, and from the app to the screen;
    ///   2. smoothness: follows the yellow block through the screen updates (how often it moves, how evenly);
    ///   3. resources: CPU, memory and GPU of DualTest, InfiniDesktop and Windows' compositor (dwm), animating and still,
    ///      while the probe sleeps.
    /// Usage: DualProbe [--input mouse|touch] [--trials 30] [--smooth 10] [--res 10]
    /// </summary>
    internal static class Program
    {
        [DllImport("user32")] private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr context);

        private static double Ms(long qpcTicks) => qpcTicks * 1000.0 / Stopwatch.Frequency;

        private static int Main(string[] args)
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4)); // real pixels everywhere, as DualTest and InfiniDesktop use
            string input = Arg(args, "--input", "mouse");
            int trials = int.Parse(Arg(args, "--trials", "30")), smooth = int.Parse(Arg(args, "--smooth", "10")), res = int.Parse(Arg(args, "--res", "10"));
            var report = new Report();
            try { return Run(input, trials, smooth, res, report); }
            catch (Exception ex)
            {
                Console.WriteLine("Probe failed: " + ex.Message);
                return 1;
            }
            finally { report.Save(); }
        }

        private static int Run(string input, int trials, int smoothSeconds, int resSeconds, Report report)
        {
            var status = Status.Read() ?? throw new InvalidOperationException("DualTest isn't running (no status file): start it in its own window or on the canvas first.");
            Console.WriteLine($"DualTest (pid {status.Pid}): {Describe(status)}. Don't touch the mouse until it's done (about {(trials * 0.6 + smoothSeconds + 2 * resSeconds + 10):0} s).");

            // ── Find the card ──
            var (capture, card) = Locate();
            using (capture)
            {
                report.Header(status, input, card, capture);
                Console.WriteLine($"Found the card on the monitor at {capture.Bounds}: square {card.Square}, scale {card.Scale:0.##}.");

                // ── 1. Delay, with the animation still (a launcher is mostly still) ──
                SetAnimation(capture, card, status, on: false);
                var delays = Delays(capture, card, input, trials);
                report.Delays(delays);

                // ── 2. Smoothness, animating ──
                SetAnimation(capture, card, status, on: true);
                Thread.Sleep(1000);
                report.Smoothness(Smoothness(capture, card, smoothSeconds));
            }

            // ── 3. Resources, animating then still (the probe asleep meanwhile) ──
            var who = new List<(string, int)> { ("DualTest", status.Pid) };
            if (status.Plugin) foreach (var p in Process.GetProcessesByName("InfiniDesktop")) who.Add(("InfiniDesktop", p.Id));
            foreach (var p in Process.GetProcessesByName("dwm")) who.Add(("dwm (compositor)", p.Id));
            Console.WriteLine($"Measuring resources: {resSeconds} s animating…");
            report.Resources("animating", Resources.Measure(who, resSeconds));
            var (capture2, card2) = Locate();
            using (capture2) SetAnimation(capture2, card2, Status.Read() ?? status, on: false);
            Thread.Sleep(2000); // let the switch settle (measured straight after it, DualTest still showed a few % of a core)
            Console.WriteLine($"…and {resSeconds} s still.");
            report.Resources("still", Resources.Measure(who, resSeconds));
            Console.WriteLine();
            Console.WriteLine(report.Text);
            return 0;
        }

        // ───────────────────────── Finding the card ─────────────────────────

        internal sealed class Card
        {
            public RawRect Square;                    // the press square (virtual-screen pixels)
            public double Scale;                      // pixels per DIP
            public int OriginX, OriginY;              // the card's top left
            public bool Plugin;
            public int TrackY, TrackLeft, TrackRight; // the block's row and the track's extent
            public int CenterX => (Square.Left + Square.Right) / 2;
            public int CenterY => (Square.Top + Square.Bottom) / 2;
            public (int x, int y) AnimationButton => (OriginX + (int)(200 * Scale), OriginY + (int)(((Plugin ? 88 : 40) + 20) * Scale));
        }

        private static bool Near(uint argb, uint target, int tolerance = 24)
        {
            int dr = Math.Abs((int)((argb >> 16) & 0xFF) - (int)((target >> 16) & 0xFF));
            int dg = Math.Abs((int)((argb >> 8) & 0xFF) - (int)((target >> 8) & 0xFF));
            int db = Math.Abs((int)(argb & 0xFF) - (int)(target & 0xFF));
            return dr <= tolerance && dg <= tolerance && db <= tolerance;
        }

        private const uint Magenta = 0xFFFF00FF, Cyan = 0xFF00FFFF, Yellow = 0xFFFFFF00, TrackColour = 0xFF22262E;

        /// <summary>
        /// A pixel of the track: its grey, the yellow block, or a blend of the two (the block's soft edges at fractional
        /// positions). Following only the two pure colours stopped at the block's edge and lost it for part of each sweep.
        /// </summary>
        private static bool OnTrack(uint c)
        {
            double r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
            double f = (r - 0x22) / (0xFF - 0x22); // how much yellow, judged by red
            if (f < -0.05 || f > 1.05) return false;
            return Math.Abs(g - (0x26 + f * (0xFF - 0x26))) <= 20 && Math.Abs(b - 0x2E * (1 - f)) <= 20;
        }

        /// <summary>Looks at every monitor for the square (magenta or cyan) and the yellow block below it.</summary>
        private static (Capture, Card) Locate()
        {
            var status = Status.Read();
            foreach (var (bounds, open) in Capture.Monitors())
            {
                var capture = open();
                var pixels = capture.ReadFull(3000);
                if (pixels == null) { capture.Dispose(); continue; }
                var card = Find(pixels, capture, status?.Plugin ?? false);
                if (card != null) return (capture, card);
                capture.Dispose();
            }
            throw new InvalidOperationException("Couldn't find the card's magenta or cyan square on any monitor. Is DualTest visible (not covered)?");
        }

        private static Card Find(uint[] px, Capture capture, bool plugin)
        {
            int w = capture.Width, h = capture.Height;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y += 2)
                for (int x = 0; x < w; x += 2)
                {
                    uint c = px[y * w + x];
                    if (Near(c, Magenta, 12) || Near(c, Cyan, 12))
                    {
                        if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
                }
            if (maxX < 0 || maxX - minX < 20 || maxY - minY < 20) return null;
            var card = new Card { Plugin = plugin };
            card.Square = new RawRect(capture.Bounds.Left + minX, capture.Bounds.Top + minY, capture.Bounds.Left + maxX + 2, capture.Bounds.Top + maxY + 2);
            card.Scale = (maxX + 2 - minX) / 140.0; // the square is 140 DIPs wide
            card.OriginX = card.Square.Left - (int)Math.Round(16 * card.Scale);
            card.OriginY = card.Square.Top - (int)Math.Round(40 * card.Scale);
            // The track: 40 DIPs tall from y = 206; find its ends along its middle row.
            int ty = (int)Math.Round(card.OriginY + 226 * card.Scale) - capture.Bounds.Top;
            if (ty < 0 || ty >= h) return null;
            int tx = (int)Math.Round(card.OriginX + 20 * card.Scale) - capture.Bounds.Left;
            int left = tx, right = tx;
            while (left > 0 && OnTrack(px[ty * w + left - 1])) left--;
            while (right < w - 1 && OnTrack(px[ty * w + right + 1])) right++;
            card.TrackY = capture.Bounds.Top + ty;
            card.TrackLeft = capture.Bounds.Left + left;
            card.TrackRight = capture.Bounds.Left + right;
            return card;
        }

        /// <summary>Turns the card's animation on or off with its own button, and waits for DualTest to say so.</summary>
        private static void SetAnimation(Capture capture, Card card, Status status, bool on)
        {
            if ((Status.Read() ?? status).Animating == on) return; // as DualTest says now (not as it was at the start)
            var (x, y) = card.AnimationButton;
            Inject.MouseTo(x, y);
            Thread.Sleep(80);
            Inject.MouseDown(x, y);
            Thread.Sleep(40);
            Inject.MouseUp(x, y);
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 3000)
            {
                Thread.Sleep(50);
                if ((Status.Read()?.Animating ?? !on) == on) { Thread.Sleep(300); return; }
            }
            throw new InvalidOperationException($"DualTest didn't turn its animation {(on ? "on" : "off")} (its button at {x},{y} wasn't hit?)");
        }

        // ───────────────────────── 1. Delay ─────────────────────────

        internal sealed class Delay { public double Total, Inbound = double.NaN, InApp = double.NaN, Outbound = double.NaN; }


        private static List<Delay> Delays(Capture capture, Card card, string input, int trials)
        {
            var list = new List<Delay>();
            var random = new Random(7);
            int x = card.CenterX, y = card.CenterY;
            capture.Watch(x - 1, y - 1, 3, 3);
            if (input == "mouse") { Inject.MouseTo(x, y); Thread.Sleep(500); } // any hover effect settles first
            Console.Write($"Delay ({input}), {trials} presses: ");
            for (int i = 0; i < trials; i++)
            {
                Thread.Sleep(150 + random.Next(250)); // not in step with the screen's refresh
                while (capture.Next(0, out _)) { } // nothing old waiting
                bool wasOn = Status.Read()?.On ?? false; // DualTest says (the screen may not have changed since the last read)
                uint want = wasOn ? Magenta : Cyan;
                int pressesBefore = Status.Read()?.Presses ?? 0;
                long t0 = input == "touch" ? Inject.TouchDown(x, y) : Inject.MouseDown(x, y);
                long seen = 0;
                var timeout = Stopwatch.StartNew();
                while (timeout.ElapsedMilliseconds < 2000)
                {
                    if (input == "touch") Inject.TouchHold(x, y);
                    if (!capture.Next(16, out long t)) continue;
                    var c = capture.Read(x - 1, y - 1, 3, 3);
                    if (c.All(p => Near(p, want))) { seen = t; break; }
                }
                if (input == "touch") Inject.TouchUp(x, y); else Inject.MouseUp(x, y);
                if (seen == 0) { Console.Write("x"); continue; }
                var d = new Delay { Total = Ms(seen - t0) };
                // DualTest's own times for this press (written just after it answered).
                var wait = Stopwatch.StartNew();
                Status s;
                while (((s = Status.Read())?.Presses ?? 0) <= pressesBefore && wait.ElapsedMilliseconds < 1000) Thread.Sleep(10);
                if (s != null && s.Presses > pressesBefore && s.PressReceived > 0)
                {
                    d.Inbound = Ms(s.PressReceived - t0);
                    d.InApp = Ms(s.PressHandedOver - s.PressReceived);
                    d.Outbound = Ms(seen - s.PressHandedOver);
                }
                list.Add(d);
                Console.Write(".");
            }
            Console.WriteLine();
            return list;
        }

        // ───────────────────────── 2. Smoothness ─────────────────────────

        internal sealed class Motion
        {
            public double Seconds;
            public int Updates;                    // screen updates where the block moved
            public long Missed;                    // frames presented but replaced before reaching the screen
            public List<double> Gaps = new List<double>();   // between them, ms
            public List<double> Errors = new List<double>(); // how far each step's motion was from its time on screen, ms
        }

        private static Motion Smoothness(Capture capture, Card card, int seconds)
        {
            Console.WriteLine($"Smoothness: following the block for {seconds} s…");
            int w = card.TrackRight - card.TrackLeft + 1;
            double blockPx = 24 * card.Scale, span = w - blockPx;
            double speed = span / 2.0 / 1000.0; // pixels per ms: the block crosses in 2 s
            var m = new Motion();
            capture.Watch(card.TrackLeft, card.TrackY, w, 1);
            long missedBefore = capture.Missed;
            double lastX = double.NaN;
            long lastT = 0;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                if (!capture.Next(100, out long t)) continue;
                var row = capture.Read(card.TrackLeft, card.TrackY, w, 1);
                int first = -1, last = -1;
                for (int i = 0; i < w; i++) if (Near(row[i], Yellow)) { if (first < 0) first = i; last = i; }
                if (first < 0) continue;
                double x = (first + last) / 2.0;
                if (!double.IsNaN(lastX) && Math.Abs(x - lastX) >= 0.5)
                {
                    double gap = Ms(t - lastT), dx = x - lastX;
                    if (dx < -span / 2) dx += span; // it started over at the left
                    m.Updates++;
                    m.Gaps.Add(gap);
                    m.Errors.Add(dx / speed - gap);
                }
                if (double.IsNaN(lastX) || Math.Abs(x - lastX) >= 0.5) { lastX = x; lastT = t; }
            }
            m.Seconds = watch.Elapsed.TotalSeconds;
            m.Missed = capture.Missed - missedBefore;
            return m;
        }

        // ───────────────────────── Bits ─────────────────────────

        private static string Arg(string[] args, string name, string fallback)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        internal static string Describe(Status s) =>
            s.Delivery == "Window" ? "its own window" : "on the InfiniDesktop canvas, " +
            (s.Delivery == "DisplayList" ? "display list" : s.Delivery == "SharedMemory" ? "shared memory" : "GPU texture");
    }

#pragma warning disable CS0649 // filled in by the JSON reader
    /// <summary>DualTest's status file (plugins/DualTest/Status.cs).</summary>
    [DataContract]
    internal sealed class Status
    {
        [DataMember] public int Pid;
        [DataMember] public string Delivery;
        [DataMember] public bool Plugin, Animating, On;
        [DataMember] public long Frames, PressReceived, PressHandedOver, QpcFrequency;
        [DataMember] public int FramesPerSecond, Presses;

        public static readonly string FilePath = Path.Combine(Path.GetTempPath(), "DualTest", "status.json");

        public static Status Read()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!File.Exists(FilePath)) return null;
                    using (var f = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        var s = (Status)new DataContractJsonSerializer(typeof(Status)).ReadObject(f);
                        try { Process.GetProcessById(s.Pid); } catch (ArgumentException) { return null; } // left behind by a closed DualTest
                        return s;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is SerializationException) { Thread.Sleep(20); }
            }
            return null;
        }
    }
}
