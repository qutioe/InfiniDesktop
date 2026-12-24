using System;
using System.Collections.Generic;
using System.Diagnostics;
using InfiniDesktop.PluginSdk;

namespace DualTest
{
    /// <summary>The ways the card reaches the screen. The first three are plugin modes (InfiniDesktop shows it).</summary>
    internal enum Delivery { DisplayList, SharedMemory, GpuTexture, Window }

    /// <summary>
    /// The test card, the same in every mode (docs/phase30-dual-test.md): a press button that switches between two pure
    /// colours, a block sweeping along a track at constant speed, and counters. It's described as a display list; the
    /// display-list mode sends it as it is, and the other modes draw that same list themselves (OpRenderer), so every mode
    /// shows identical content and does identical work to make it.
    ///
    /// The probe (tools/DualProbe) finds the button and the block by their colours, so those stay pure and unlabelled.
    /// </summary>
    internal sealed class TestCard
    {
        public const uint ButtonOff = 0xFFFF00FF, ButtonOn = 0xFF00FFFF, Block = 0xFFFFFF00;
        private const uint Background = 0xFF15181E, Panel = 0xFF2A2F3A, Track = 0xFF22262E, Text = 0xFFE6E9EF, Dim = 0xFF9AA6BC;
        public const double DefaultWidth = 480, DefaultHeight = 320;
        /// <summary>The block crosses the track in this many seconds, then starts over.</summary>
        private const double SweepSeconds = 2.0;

        public bool On;                  // the button's colour
        public bool Animating = true;
        public int Presses;
        public long Frames;              // frames made (in any mode)
        public int FramesPerSecond;
        public double LastResponseMs;    // a press: from receiving it to handing the frame over
        private long _secondStart = Stopwatch.GetTimestamp(), _framesAtSecond;
        private readonly long _start = Stopwatch.GetTimestamp();

        // The areas a press or the animation changes (for the modes that send only what changed).
        public static (float x, float y, float w, float h) ButtonRect => (16, 40, 140, 140);

        /// <summary>
        /// The card at a size (DIPs) as a display list. <paramref name="deliveryName"/> is shown in the title, and
        /// <paramref name="canSwitch"/> adds the picture-kind button (plugin modes only).
        /// </summary>
        public List<DrawOp> Build(double width, double height, Delivery delivery, bool canSwitch)
        {
            float w = (float)width, h = (float)height;
            var ops = new List<DrawOp>
            {
                DrawOp.Rect(0, 0, w, h, Background),
                DrawOp.Label("DualTest · " + Describe(delivery), 16, 8, w - 32, 24, 13, Text, bold: true),
            };
            var (bx, by, bw, bh) = ButtonRect;
            ops.Add(DrawOp.Rect(bx, by, bw, bh, On ? ButtonOn : ButtonOff));
            ops.Add(DrawOp.Label("press the square", bx, by + bh + 2, bw, 16, 10, Dim, align: 1));

            float px = bx + bw + 16, pw = Math.Max(40, w - px - 16);
            if (canSwitch) AddButton(ops, px, 40, pw, "Picture: " + Describe(delivery) + "  ▸");
            AddButton(ops, px, canSwitch ? 88 : 40, pw, "Animation: " + (Animating ? "on" : "off") + "  ▸");
            ops.Add(DrawOp.Label($"{Frames} frames · {FramesPerSecond}/s · {Presses} presses", px, canSwitch ? 136 : 88, pw, 20, 11, Dim));
            ops.Add(DrawOp.Label(LastResponseMs > 0 ? $"last press: {LastResponseMs:0.0} ms here" : "last press: –", px, canSwitch ? 158 : 110, pw, 20, 11, Dim));

            // The track and its block (a sawtooth: left to right at constant speed, then back to the start).
            float ty = 206, th = 40, tw = w - 32, block = 24;
            ops.Add(DrawOp.Rect(16, ty, tw, th, Track));
            ops.Add(DrawOp.Rect(16 + (float)(BlockFraction() * (tw - block)), ty, block, th, Block));
            ops.Add(DrawOp.Label("the probe follows the yellow block", 16, ty + th + 4, tw, 16, 10, Dim));
            return ops;
        }

        private static void AddButton(List<DrawOp> ops, float x, float y, float w, string label)
        {
            ops.Add(DrawOp.RoundRect(x, y, w, 40, 6, Panel));
            ops.Add(DrawOp.Label(label, x + 12, y, w - 24, 40, 12, Text));
        }

        /// <summary>Which control is at a point (DIPs): the press square, the picture-kind button, the animation button.</summary>
        public static string HitTest(double x, double y, double width, bool canSwitch)
        {
            var (bx, by, bw, bh) = ButtonRect;
            if (x >= bx && x < bx + bw && y >= by && y < by + bh) return "press";
            double px = bx + bw + 16;
            if (x < px || x > width - 16) return null;
            if (canSwitch && y >= 40 && y < 80) return "picture";
            if (y >= (canSwitch ? 88 : 40) && y < (canSwitch ? 128 : 80)) return "animation";
            return null;
        }

        /// <summary>Where the block is, 0..1 along the track; it stays put while the animation is off.</summary>
        private double _frozen;
        public double BlockFraction()
        {
            if (!Animating) return _frozen;
            double t = (Stopwatch.GetTimestamp() - _start) / (double)Stopwatch.Frequency;
            return _frozen = t / SweepSeconds % 1.0;
        }

        /// <summary>Counts a frame made.</summary>
        public void Counted()
        {
            Frames++;
            long now = Stopwatch.GetTimestamp();
            if (now - _secondStart >= Stopwatch.Frequency)
            {
                FramesPerSecond = (int)Math.Round((Frames - _framesAtSecond) * Stopwatch.Frequency / (double)(now - _secondStart));
                _framesAtSecond = Frames;
                _secondStart = now;
            }
        }

        public static string Describe(Delivery d) =>
            d == Delivery.DisplayList ? "display list" : d == Delivery.SharedMemory ? "shared memory" : d == Delivery.GpuTexture ? "GPU texture" : "own window";
    }
}
