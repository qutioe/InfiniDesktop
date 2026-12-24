using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace InfiniDesktop
{
    /// <summary>
    /// #76 (Phase 40): "comes back by itself". InfiniDesktop starts a second, tiny copy of itself in watch mode
    /// (<c>InfiniDesktop.exe --watch PID FROZEN -- ARGS</c>). It waits on the main process (no CPU) and:
    ///   • a clean exit (exit code 0: Exit in the tray, --stop, the updater, signing out): it quits too;
    ///   • any other end (a crash, a kill): it starts InfiniDesktop again with the same arguments;
    ///   • the canvas not answering for FROZEN seconds (0: never checked): it ends it, then starts it again;
    ///   • 3 restarts within 2 minutes: it stops trying, puts Explorer's icons back, and leaves a note shown at the next
    ///     start, so a broken build can't restart forever.
    /// Not the agent (decided with the user): the agent opens a network port and needn't run on a PC that only shows the
    /// desktop. One watcher at a time (a named mutex); InfiniDesktop starts a new one if it's gone (checked every minute).
    /// docs/phase40-decisions.md.
    /// </summary>
    internal static class Watcher
    {
        public const string Arg = "--watch";
        private const string MutexName = @"Local\InfiniDesktop.Watcher";
        /// <summary>Set by InfiniDesktop when the setting is turned off: the watcher quits.</summary>
        private const string StopEventName = @"Local\InfiniDesktop.Watcher.Stop";
        private const string MainMutexName = @"Local\InfiniDesktop.SingleInstance";

        public const int MaxRestarts = 3;
        public static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(2);
        private const int CheckMs = 5000;

        private static readonly string Folder =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop");
        /// <summary>A note for the next start ("started again after …"), shown as a notice and deleted. Overridable for tests.</summary>
        public static string NotePath = Path.Combine(Folder, "watcher-note.txt");
        private static readonly string LogPath = Path.Combine(Folder, "watcher.log");

        public static bool IsWatchRun(string[] args) => args.Length > 0 && string.Equals(args[0], Arg, StringComparison.OrdinalIgnoreCase);

        // ───────────────────────── From InfiniDesktop ─────────────────────────

        /// <summary>Starts a watcher for this process if none is running (and the setting is on).</summary>
        public static void EnsureRunning(bool on, int frozenSeconds, string[] args)
        {
            if (!on || Debugger.IsAttached) return; // a breakpoint would look frozen
            try
            {
                if (Mutex.TryOpenExisting(MutexName, out var m)) { m.Dispose(); return; }
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                string line = WatchCommandLine(Process.GetCurrentProcess().Id, frozenSeconds, args);
                Process.Start(new ProcessStartInfo(exe, line) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
                InfiniDesktop.Log.Info("Watcher started (#76)");
            }
            catch (Exception ex) { InfiniDesktop.Log.Info("Watcher couldn't start: " + ex.Message); }
        }

        /// <summary>Is a watcher running?</summary>
        public static bool IsOnDuty
        {
            get
            {
                if (!Mutex.TryOpenExisting(MutexName, out var m)) return false;
                m.Dispose();
                return true;
            }
        }

        /// <summary>Asks a running watcher to quit (the setting was turned off).</summary>
        public static void StopRunning()
        {
            try { if (EventWaitHandle.TryOpenExisting(StopEventName, out var e)) using (e) e.Set(); } catch { }
        }

        /// <summary>Shows the note a watcher left (it started InfiniDesktop again, or gave up), once.</summary>
        public static void ShowNote()
        {
            try
            {
                if (!File.Exists(NotePath)) return;
                string text = File.ReadAllText(NotePath).Trim();
                File.Delete(NotePath);
                if (text.Length > 0) Notices.Post(text);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>The watcher's command line. The arguments to restart with follow "--" (a view link isn't repeated:
        /// it was followed already).</summary>
        internal static string WatchCommandLine(int pid, int frozenSeconds, string[] args)
        {
            var keep = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--view", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
                keep.Add(args[i]);
            }
            return $"{Arg} {pid} {Math.Max(0, frozenSeconds)} --" + string.Concat(keep.Select(a => " " + Quote(a)));
        }

        internal static string Quote(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            // Windows' rules: backslashes before a quote are doubled, the quote escaped; trailing ones doubled too.
            var sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in a)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
                sb.Append('\\', slashes).Append(c); slashes = 0;
            }
            return sb.Append('\\', slashes * 2).Append('"').ToString();
        }

        /// <summary>The restarts kept within the window, and whether one more is allowed.</summary>
        internal static bool MayRestart(List<DateTime> restarts, DateTime now)
        {
            restarts.RemoveAll(t => now - t > RestartWindow);
            return restarts.Count < MaxRestarts;
        }

        // ───────────────────────── The watcher itself ─────────────────────────

        /// <summary>Watch mode (from Program.Main, before anything else starts).</summary>
        public static int Run(string[] args)
        {
            int sep = Array.IndexOf(args, "--");
            if (args.Length < 3 || !int.TryParse(args[1], out int pid) || !int.TryParse(args[2], out int frozen)) return 2;
            string[] restartArgs = sep < 0 ? new string[0] : args.Skip(sep + 1).ToArray();

            using (var mutex = new Mutex(true, MutexName, out bool first))
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName))
            {
                if (!first) return 0; // another watcher is on duty
                Process main;
                try { main = Process.GetProcessById(pid); _ = main.Handle; } // the handle now, so the exit code can be read later
                catch (Exception) { return 0; }
                Write($"Watching {pid} (frozen after {(frozen > 0 ? frozen + " s" : "never")})");
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                var restarts = new List<DateTime>();
                int unanswered = 0;
                string reason = null;
                while (true)
                {
                    if (stop.WaitOne(0)) { Write("Turned off in the settings"); return 0; }
                    if (!main.WaitForExit(CheckMs))
                    {
                        if (frozen <= 0) continue;
                        if (Answers(main.Id)) { unanswered = 0; continue; }
                        unanswered += CheckMs;
                        if (unanswered < frozen * 1000) continue;
                        Write($"Not answering for {frozen} s: ending it");
                        reason = $"it stopped responding for {frozen} seconds";
                        try { main.Kill(); main.WaitForExit(5000); } catch (Exception ex) { Write("Couldn't end it: " + ex.Message); return 0; }
                    }
                    int code;
                    try { code = main.ExitCode; } catch { code = -1; }
                    main.Dispose();
                    unanswered = 0;
                    if (code == 0 && reason == null) { Write("Clean exit"); return 0; }
                    reason = reason ?? $"it stopped unexpectedly (exit code {code})";
                    Write("Ended: " + reason);

                    // Not when Windows is shutting down or signing out, an update is replacing it, or it was started again already.
                    Thread.Sleep(1500);
                    if (GetSystemMetrics(SM_SHUTTINGDOWN) != 0) { Write("Windows is shutting down"); return 0; }
                    if (Process.GetProcessesByName("InfiniDesktop.Updater").Length > 0) { Write("An update is running"); return 0; }
                    if (Mutex.TryOpenExisting(MainMutexName, out var other)) { other.Dispose(); Write("Already running again"); return 0; }

                    if (!MayRestart(restarts, DateTime.UtcNow))
                    {
                        Write("Too many restarts: giving up");
                        InfiniDesktop.Shell.ExplorerDesktopIcons.RestoreAfterUncleanExit();
                        Note($"InfiniDesktop stopped {MaxRestarts + 1} times within {RestartWindow.TotalMinutes:0} minutes ({reason}), so it wasn't started again. Its log (InfiniDesktop.log.1) says what happened.");
                        return 0;
                    }
                    try
                    {
                        main = Process.Start(new ProcessStartInfo(exe, string.Join(" ", restartArgs.Select(Quote))) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
                        _ = main.Handle;
                    }
                    catch (Exception ex) { Write("Couldn't start it again: " + ex.Message); return 0; }
                    restarts.Add(DateTime.UtcNow);
                    Note($"InfiniDesktop was started again because {reason}.");
                    Write($"Started again as {main.Id}");
                    reason = null;
                }
            }
        }

        /// <summary>Do the program's WPF windows answer (any one not answering counts)?</summary>
        private static bool Answers(int pid)
        {
            bool ok = true;
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out int owner);
                if (owner != pid) return true;
                var cls = new StringBuilder(64);
                GetClassName(hwnd, cls, cls.Capacity);
                if (!cls.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal)) return true;
                if (SendMessageTimeout(hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG | SMTO_BLOCK, 3000, out _) == IntPtr.Zero)
                {
                    ok = false;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return ok;
        }

        private static void Note(string text)
        {
            try { Directory.CreateDirectory(Folder); File.WriteAllText(NotePath, text); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private static void Write(string line)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 256 * 1024) File.Delete(LogPath);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private const int SM_SHUTTINGDOWN = 0x2000;
        private const int SMTO_BLOCK = 0x1, SMTO_ABORTIFHUNG = 0x2;
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr w, IntPtr l, int flags, int timeoutMs, out IntPtr result);
    }

    /// <summary>
    /// #76 (Phase 40): start with Windows: a value in the user's own Run key (no admin rights), pointing at this program.
    /// Kept pointing at the right place if the folder moves (refreshed at each start while it's on).
    /// </summary>
    internal static class LoginStart
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "InfiniDesktop";

        internal static string Command(string exe) => "\"" + exe + "\"";

        public static void Apply(bool on)
        {
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (key == null) return;
                    if (on)
                    {
                        if (!string.Equals(key.GetValue(ValueName) as string, Command(exe), StringComparison.OrdinalIgnoreCase))
                        {
                            key.SetValue(ValueName, Command(exe));
                            InfiniDesktop.Log.Info("Starts with Windows: " + exe);
                        }
                    }
                    else if (key.GetValue(ValueName) != null)
                    {
                        key.DeleteValue(ValueName, false);
                        InfiniDesktop.Log.Info("No longer starts with Windows");
                    }
                }
            }
            catch (Exception ex) { InfiniDesktop.Log.Info("Start with Windows: " + ex.Message); }
        }
    }
}
