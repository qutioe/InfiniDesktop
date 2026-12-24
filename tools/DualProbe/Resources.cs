using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace DualProbe
{
    /// <summary>What one process used over a stretch of time.</summary>
    internal sealed class Usage
    {
        public string Name;
        public int Pid;
        public double CpuPercent;      // of one core
        public double WorkingSetMB, PrivateMB;
        public double GpuPercent;      // the 3D engine, from Windows' "GPU Engine" counters (-1: unavailable)
        public int Threads, Handles;
    }

    /// <summary>
    /// CPU, memory and GPU of a few processes over a stretch of time, while the probe itself sleeps (so its own work isn't
    /// in the picture). GPU use comes from Windows' per-process "GPU Engine" performance counters.
    /// </summary>
    internal static class Resources
    {
        public static List<Usage> Measure(IEnumerable<(string name, int pid)> processes, int seconds)
        {
            var list = processes.Where(p => p.pid > 0).ToList();
            var procs = list.Select(p => { try { return Process.GetProcessById(p.pid); } catch (ArgumentException) { return null; } }).ToList();
            var gpu = list.Select(p => GpuCounters(p.pid)).ToList();
            // CPU time straight from the process where Windows allows it; otherwise (the compositor, run by the system) from
            // the "Process" performance counters, which anyone may read.
            var cpu0 = procs.Select(p => { try { return p?.TotalProcessorTime; } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException) { return null; } }).ToList();
            var pdh = list.Select((p, i) => cpu0[i] == null && procs[i] != null ? ProcessCounters(p.pid) : null).ToList();
            foreach (var counters in gpu) foreach (var c in counters) c.NextValue(); // the first reading of a rate is always 0
            foreach (var c in pdh) c?.cpu.NextValue();
            var watch = Stopwatch.StartNew();
            Thread.Sleep(seconds * 1000);
            double elapsed = watch.Elapsed.TotalSeconds;
            var result = new List<Usage>();
            for (int i = 0; i < list.Count; i++)
            {
                var p = procs[i];
                if (p == null) continue;
                try { p.Refresh(); } catch (InvalidOperationException) { continue; } // it ended meanwhile
                double gpuPercent = -1;
                if (gpu[i].Count > 0)
                {
                    gpuPercent = 0;
                    foreach (var c in gpu[i]) { try { gpuPercent += c.NextValue(); } catch (InvalidOperationException) { } }
                }
                var u = new Usage { Name = list[i].name, Pid = list[i].pid, GpuPercent = gpuPercent };
                if (cpu0[i] is TimeSpan before)
                {
                    u.CpuPercent = (p.TotalProcessorTime - before).TotalSeconds / elapsed * 100;
                    u.WorkingSetMB = p.WorkingSet64 / 1048576.0;
                    u.PrivateMB = p.PrivateMemorySize64 / 1048576.0;
                    u.Threads = p.Threads.Count;
                    u.Handles = p.HandleCount;
                }
                else if (pdh[i] is var (cpu, ws, priv, threads))
                {
                    u.CpuPercent = cpu.NextValue(); // already "% of one core" over the stretch
                    u.WorkingSetMB = ws.NextValue() / 1048576.0;
                    u.PrivateMB = priv.NextValue() / 1048576.0;
                    u.Threads = (int)threads.NextValue();
                    cpu.Dispose(); ws.Dispose(); priv.Dispose(); threads.Dispose();
                }
                else continue;
                result.Add(u);
            }
            foreach (var counters in gpu) foreach (var c in counters) c.Dispose();
            return result;
        }

        /// <summary>The "Process" counters of a process (its instance name, e.g. "dwm#1", found by its id).</summary>
        private static (PerformanceCounter cpu, PerformanceCounter ws, PerformanceCounter priv, PerformanceCounter threads)? ProcessCounters(int pid)
        {
            try
            {
                var category = new PerformanceCounterCategory("Process");
                foreach (var instance in category.GetInstanceNames())
                {
                    using (var id = new PerformanceCounter("Process", "ID Process", instance, readOnly: true))
                    {
                        try { if ((int)id.RawValue != pid) continue; } catch (InvalidOperationException) { continue; }
                    }
                    return (new PerformanceCounter("Process", "% Processor Time", instance, true), new PerformanceCounter("Process", "Working Set", instance, true),
                            new PerformanceCounter("Process", "Private Bytes", instance, true), new PerformanceCounter("Process", "Thread Count", instance, true));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is UnauthorizedAccessException) { }
            return null;
        }

        /// <summary>The 3D-engine utilisation counters of a process (one per GPU and engine instance).</summary>
        private static List<PerformanceCounter> GpuCounters(int pid)
        {
            var list = new List<PerformanceCounter>();
            try
            {
                var category = new PerformanceCounterCategory("GPU Engine");
                foreach (var instance in category.GetInstanceNames())
                    if (instance.StartsWith("pid_" + pid + "_", StringComparison.Ordinal) && instance.EndsWith("engtype_3D", StringComparison.Ordinal))
                        list.Add(new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, readOnly: true));
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is UnauthorizedAccessException) { }
            return list;
        }
    }
}
