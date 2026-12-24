using System;
using System.Diagnostics;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Phase 35: where a plugin frame's time goes inside InfiniDesktop, when INFINI_TRACE_FRAMES=1: from the frame arriving
    /// on the pipe, to being handled on the UI thread, to being drawn, to being presented. One log line per traced frame.
    /// </summary>
    internal static class FrameTrace
    {
        public static readonly bool On = Environment.GetEnvironmentVariable("INFINI_TRACE_FRAMES") == "1";
        private static long _arrived, _handled, _drawn;

        private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

        /// <summary>A plugin's Present arrived on its pipe (reader thread).</summary>
        public static void Arrived() { if (On) System.Threading.Interlocked.CompareExchange(ref _arrived, Stopwatch.GetTimestamp(), 0); }

        /// <summary>It was handled on the UI thread.</summary>
        public static void Handled() { if (On && _arrived != 0 && _handled == 0) _handled = Stopwatch.GetTimestamp(); }

        /// <summary>A frame was drawn (before Present).</summary>
        public static void Drawn() { if (On && _handled != 0 && _drawn == 0) _drawn = Stopwatch.GetTimestamp(); }

        /// <summary>It was presented: the trace is logged and a new one can start.</summary>
        public static void Presented()
        {
            if (!On || _drawn == 0) return;
            long now = Stopwatch.GetTimestamp();
            Log.Info($"Frame trace: arrived → handled {Ms(_arrived, _handled):0.0} ms → drawn {Ms(_handled, _drawn):0.0} ms → presented {Ms(_drawn, now):0.0} ms (total {Ms(_arrived, now):0.0})");
            _handled = _drawn = 0;
            System.Threading.Interlocked.Exchange(ref _arrived, 0);
        }
    }
}
