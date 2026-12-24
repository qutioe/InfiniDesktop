using System;
using System.Linq;
using System.Threading;
using System.Windows;

namespace InfiniDesktop
{
    internal static class Program
    {
        /// <summary>Signaled by "InfiniDesktop.exe --stop" to ask the running instance to shut down cleanly.</summary>
        private const string ShowEventName = @"Local\InfiniDesktop.Show";
        private const string StopEventName = @"Local\InfiniDesktop.Stop";
        private const string MutexName = @"Local\InfiniDesktop.SingleInstance";

        /// <summary>
        /// Asks the running copy to exit and waits for it and its watcher to be gone. False if one still runs after
        /// <paramref name="patience"/>.
        /// </summary>
        internal static bool CloseRunning(TimeSpan patience)
        {
            if (EventWaitHandle.TryOpenExisting(StopEventName, out var stop)) using (stop) stop.Set();
            var until = DateTime.UtcNow + patience;
            while (true)
            {
                bool running = Mutex.TryOpenExisting(MutexName, out var mutex);
                mutex?.Dispose();
                if (!running && !Watcher.IsOnDuty) return true;
                if (DateTime.UtcNow > until) return false;
                Thread.Sleep(200);
            }
        }

        /// <summary>Holds InfiniDesktop's lock (on this thread) until disposed: no copy can start meanwhile. Null if one runs.</summary>
        internal static IDisposable KeepFromStarting()
        {
            var mutex = new Mutex(true, MutexName, out bool ours);
            if (ours) return mutex;
            mutex.Dispose();
            return null;
        }

        /// <summary>
        /// Usage: InfiniDesktop.exe [options]  — see <see cref="AppOptions"/> for the options.
        ///   --stop  ask the running instance to exit cleanly (saves layouts, restores Explorer's icons) and return.
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
            // #64 (Phase 27): WPF windows get touch as pointer messages (its older touch input reads fingers by another route,
            // where Windows always moves the cursor). The control surface takes those itself (SurfaceTouch), so a finger there
            // doesn't move the cursor (or tip Deskflow onto this screen). Other WPF windows behave as before, and the canvas
            // windows hand every pointer message they don't take straight back to Windows (TouchWndProc).
            // #76 (Phase 40): the watcher (a second copy of this program that starts it again after a crash or freeze).
            if (Watcher.IsWatchRun(args)) return Watcher.Run(args);
            AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);
            // Phase 17: Explorer's Send to ▸ a virtual desktop. Never starts the app itself (decided).
            if (AddToCommand.IsAddTo(args)) return AddToCommand.Run(args, MutexName);
            // Phase 21 (#28): a view link opened in Explorer. The running copy follows it; otherwise this run starts
            // InfiniDesktop, which follows it once it's up.
            if (ViewCommand.LinkIn(args) is string link && ViewCommand.HandToRunning(link, MutexName)) return 0;

            // 0.5: Settings ▸ Starting ▸ Remove InfiniDesktop's traces: a window of its own, beside the running copy.
            if (args.Any(a => string.Equals(a, Surface.RemoveTracesWindow.Arg, StringComparison.OrdinalIgnoreCase))) return Surface.RemoveTracesWindow.Run();

            if (args.Any(a => string.Equals(a, "--stop", StringComparison.OrdinalIgnoreCase)))
            {
                // A reliable scripted stop. A polite taskkill only reaches the process's "main" window, which for an app
                // made of hidden windows is whichever happens to be first in Z-order.
                if (!EventWaitHandle.TryOpenExisting(StopEventName, out var stop)) return 1; // not running
                using (stop) stop.Set();
                return 0;
            }

            using (var mutex = new Mutex(true, MutexName, out bool isFirst))
            using (var showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
            using (var stopRequested = new EventWaitHandle(false, EventResetMode.AutoReset, StopEventName))
            {
                // A Send to run (--add-to) may hold the lock for a moment while it writes a virtual desktop's file: wait for it.
                if (!isFirst) { try { isFirst = mutex.WaitOne(3000); } catch (AbandonedMutexException) { isFirst = true; } }
                if (!isFirst)
                {
                    // Started again, perhaps because it can't be found: the running copy shows its control panel.
                    if (EventWaitHandle.TryOpenExisting(ShowEventName, out var show)) using (show) show.Set();
                    return 1;
                }

                Log.Reset();
                Log.Info($"InfiniDesktop {AppVersion.Line}, built {AppVersion.BuildDate ?? "(unknown)"}, on {AppVersion.WindowsName}"); // Phase 34: which build wrote this log
                // A crash on any thread (hook, icon loader, file operation) must not leave the user's desktop looking empty.
                // Hard kills (taskkill /F) can't be caught: the next start puts the icons back (Phase 32), as an Explorer restart does.
                InfiniDesktop.Shell.ExplorerDesktopIcons.RestoreAfterUncleanExit();
                AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                {
                    Log.Info("Fatal: " + e.ExceptionObject);
                    InfiniDesktop.Shell.ExplorerDesktopIcons.RestoreIfHiddenByUs();
                    InfiniDesktop.Surface.AppBar.UndockAll();
                    Log.Flush();
                };
                var controller = new AppController(AppOptions.Parse(args));
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Startup += (s, e) =>
                {
                    try
                    {
                        controller.Start();
                    }
                    catch (Exception ex)
                    {
                        // Don't linger as an invisible process holding the single-instance mutex.
                        Log.Info("Startup failed: " + ex);
                        Log.Flush();
                        InfiniDesktop.Shell.ExplorerDesktopIcons.RestoreIfHiddenByUs();
                        MessageBox.Show($"InfiniDesktop couldn't start:\n\n{ex.Message}\n\nIts log says more: {Log.FilePath}", "InfiniDesktop", MessageBoxButton.OK, MessageBoxImage.Error);
                        app.Shutdown(3);
                    }
                };
                app.Exit += (s, e) =>
                {
                    try { controller.Dispose(); } catch (Exception ex) { Log.Info("Dispose failed: " + ex.Message); }
                    Log.Flush();
                };
                // This app lives in the desktop layer, so one bad message (e.g. during an explorer restart) shouldn't kill it.
                // Log and carry on; only give up if errors keep coming, which means we're stuck in a broken state.
                var recentErrors = new System.Collections.Generic.Queue<DateTime>();
                app.DispatcherUnhandledException += (s, e) =>
                {
                    Log.Info("Unhandled: " + e.Exception);
                    e.Handled = true;
                    var now = DateTime.UtcNow;
                    recentErrors.Enqueue(now);
                    while (recentErrors.Count > 0 && now - recentErrors.Peek() > TimeSpan.FromMinutes(1)) recentErrors.Dequeue();
                    if (recentErrors.Count >= 5)
                    {
                        Log.Info("Too many errors in the last minute; shutting down");
                        app.Shutdown(2);
                    }
                };
                ThreadPool.RegisterWaitForSingleObject(stopRequested, (state, timedOut) =>
                {
                    Log.Info("Stop requested (--stop)");
                    app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown()));
                }, null, Timeout.Infinite, executeOnlyOnce: true);
                ThreadPool.RegisterWaitForSingleObject(showRequested, (state, timedOut) =>
                    app.Dispatcher.BeginInvoke(new Action(controller.ShowSurface)), null, Timeout.Infinite, executeOnlyOnce: false);
                return app.Run();
            }
        }
    }
}
