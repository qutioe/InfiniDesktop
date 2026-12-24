using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace InfiniDesktop
{
    /// <summary>
    /// The log (InfiniDesktop.log, with the run before it as InfiniDesktop.log.1), next to the executable, or in
    /// %LOCALAPPDATA%\InfiniDesktop\logs when that folder can't be written (under Program Files). <see cref="Info"/> only
    /// enqueues; a background thread does the file I/O, so logging is safe from time-critical places like the low-level
    /// mouse hook callback.
    /// </summary>
    internal static class Log
    {
        // Named after the program (InfiniDesktop.log; InfiniDesktop.Agent.log for the agent, which shares this file).
        private static readonly string Name = (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "InfiniDesktop") + ".log";

        /// <summary>Where the log is written. Overridable for tests (before the first line).</summary>
        public static string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Name);

        private static readonly string ElsewherePath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "logs", Name);

        private static readonly BlockingCollection<string> Pending = new BlockingCollection<string>(new ConcurrentQueue<string>(), 10000);
        private static int _unwritten; // lines queued or being written (Flush waits for zero, not just an empty queue)

        static Log()
        {
            new Thread(WriteLoop) { IsBackground = true, Name = "Log writer", Priority = ThreadPriority.BelowNormal }.Start();
        }

        /// <summary>
        /// A new run: the last run's log is kept as ".1" (what happened before a crash is still there after the restart;
        /// Phase 32), and this one starts empty.
        /// </summary>
        public static void Reset()
        {
            if (!TryStart(FilePath))
            {
                // The program's folder can't be written: log where it always can.
                try { Directory.CreateDirectory(Path.GetDirectoryName(ElsewherePath)); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                FilePath = ElsewherePath;
                TryStart(FilePath);
            }
        }

        private static bool TryStart(string path)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 0)
                {
                    string previous = path + ".1";
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(path, previous);
                }
                File.WriteAllText(path, string.Empty);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        public static void Info(string message)
        {
            Interlocked.Increment(ref _unwritten);
            if (!Pending.TryAdd($"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}")) // drop rather than block if flooded
                Interlocked.Decrement(ref _unwritten);
        }

        /// <summary>Waits briefly for queued lines to be in the file (call on shutdown and from the crash handler).</summary>
        public static void Flush(int timeoutMs = 500)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (Volatile.Read(ref _unwritten) > 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
        }

        private static void WriteLoop()
        {
            foreach (string first in Pending.GetConsumingEnumerable())
            {
                string batch = first;
                int lines = 1;
                while (Pending.TryTake(out string more)) { batch += more; lines++; }
                try { File.AppendAllText(FilePath, batch); } catch { }
                Interlocked.Add(ref _unwritten, -lines);
            }
        }
    }
}
