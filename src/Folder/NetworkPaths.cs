using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace InfiniDesktop.Folder
{
    /// <summary>
    /// Asking whether something on a network share exists can block for 20 seconds and more while the other computer is off
    /// (a VPN that's down, a NAS asleep). On the UI thread that freezes the desktop, long enough for the watcher (#76) to
    /// take it for hung. So network paths are asked about on another thread, with a short wait; until the answer comes, the
    /// last known one counts. Local paths are asked directly.
    /// </summary>
    internal static class NetworkPaths
    {
        /// <summary>How long a caller waits for a first answer, and how long an answer is used before asking again.</summary>
        public static int WaitMs = 1500;
        public static TimeSpan Fresh = TimeSpan.FromSeconds(20);

        /// <summary>The probes themselves (overridable for tests).</summary>
        internal static Func<string, bool> FileProbe = File.Exists, DirectoryProbe = Directory.Exists;
        internal static Func<string, bool> IsNetworkProbe = Probe;

        private sealed class Answer { public bool Known, File, Directory; public DateTime At; public Task Asking; }

        private static readonly Dictionary<string, Answer> Answers = new Dictionary<string, Answer>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> SlowRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // a question there is taking long

        /// <summary>A share (\\server\…) or a mapped network drive. Never blocks.</summary>
        public static bool IsNetwork(string path) => !string.IsNullOrEmpty(path) && IsNetworkProbe(path);

        public static bool FileExists(string path) => !IsNetwork(path) ? File.Exists(path) : Ask(path).file;

        public static bool DirectoryExists(string path) => !IsNetwork(path) ? Directory.Exists(path) : Ask(path).directory;

        private static bool Probe(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                return path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            return path.Length >= 2 && path[1] == ':' && GetDriveType(path.Substring(0, 2) + "\\") == 4 /* DRIVE_REMOTE */;
        }

        private static (bool file, bool directory) Ask(string path)
        {
            string root = Root(path);
            Answer a;
            Task asking;
            bool wait;
            lock (Answers)
            {
                if (!Answers.TryGetValue(path, out a)) Answers[path] = a = new Answer();
                if (a.Asking == null && (!a.Known || DateTime.UtcNow - a.At > Fresh))
                {
                    var mine = a;
                    a.Asking = Task.Run(() =>
                    {
                        bool dir = false, file = false;
                        try { dir = DirectoryProbe(path); file = !dir && FileProbe(path); } catch { } // (neither throws; a test's might)
                        lock (Answers)
                        {
                            (mine.File, mine.Directory, mine.Known, mine.At, mine.Asking) = (file, dir, true, DateTime.UtcNow, null);
                            SlowRoots.Remove(root);
                        }
                    });
                }
                asking = a.Asking;
                wait = asking != null && !a.Known && !SlowRoots.Contains(root); // a stale answer is good enough meanwhile
            }
            // One short wait per unreachable computer, not one per file on it.
            if (wait && !asking.Wait(WaitMs)) lock (Answers) if (a.Asking != null) SlowRoots.Add(root);
            lock (Answers) return (a.File, a.Directory);
        }

        private static string Root(string path)
        {
            try { return Path.GetPathRoot(path) ?? path; } catch (ArgumentException) { return path; }
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern uint GetDriveType(string root);
    }
}
